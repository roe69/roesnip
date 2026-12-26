using System.Diagnostics;
using System.Threading.Channels;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Recording;

namespace RoeSnip.Platform.Linux;

/// <summary>Wayland recording source: crops frames straight out of a screencast stream on the
/// <see cref="PresentedFrameSchedule"/> cadence, emitting only when the stream delivered a new frame
/// (same as WGC, which only fires on change). Uses the already-allowed
/// <see cref="ScreenCastSession.Snapshot"/> session, so a recording never opens a second share
/// dialog. Its pixels have no cursor, so the sprite from the session's cursor metadata
/// (<see cref="PipeWireCursorReader"/>) is drawn into each frame; a cursor-only move emits a frame
/// too. Without cursor metadata recordings have no cursor.</summary>
public sealed class LinuxRegionCaptureSource : IRegionCaptureSource
{
    private static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(10);

    private readonly MonitorInfo _monitor;
    private readonly int _width;
    private readonly int _height;
    private readonly int _targetFps;
    private readonly Channel<RegionCaptureFrame> _queue;
    private long _originPacked;
    private Thread? _pump;
    private int _started;
    private int _stopped;
    private IScreenCastStream? _stream;

    public bool Paused { get; set; }
    public event Action<Exception>? Faulted;
    public ChannelReader<RegionCaptureFrame> Frames => _queue.Reader;

    private LinuxRegionCaptureSource(MonitorInfo monitor, RectPhysical selectionPx, int targetFps)
    {
        _monitor = monitor;
        _width = selectionPx.Width;
        _height = selectionPx.Height;
        _targetFps = targetFps;
        _originPacked = Pack(selectionPx.Left, selectionPx.Top);
        _queue = Channel.CreateBounded<RegionCaptureFrame>(new BoundedChannelOptions(Math.Max(3, targetFps / 12)) // a blend can finish several frames at once
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        }, dropped =>
        {
            dropped.Frame.Dispose();
            Interlocked.Increment(ref _dropped);
        });
        _pool = new FrameBufferPool(_width * _height * 4);
    }

    // Frames hand their array back on Dispose, so a buffer is never rewritten while the channel, the
    // encoder loop or its raw baseline still holds the frame.
    private readonly FrameBufferPool _pool;
    private readonly RecordingPumpStats _stats = new();
    private int _dropped;
    private ToneMapOptions _toneMap = new(0.90, null, 1e-3);

    /// <summary>The take's fixed tone-map options, used for every frame of an HDR stream.</summary>
    public void SetToneMap(ToneMapOptions options) => _toneMap = options;

    private volatile bool _showCursor = true;
    public void SetShowCursor(bool show) => _showCursor = show;

    private volatile bool _smoothMotion = true;
    private volatile bool _gif;
    public void SetSmoothMotion(bool smooth, bool gif)
    {
        _smoothMotion = smooth;
        _gif = gif;
    }

    /// <summary>A screencast-backed source, or the portable polled source when no stream for the
    /// monitor can be opened (the polled one then goes through the capture backend).</summary>
    public static IRegionCaptureSource Create(MonitorInfo monitor, RectPhysical selectionPx, int targetFps)
    {
        var source = new LinuxRegionCaptureSource(monitor, selectionPx, targetFps);
        string? why = source.TryAttach();
        if (why is null) return source;
        FileLog.Write($"RoeSnip: screencast recording source unavailable ({why}); using the polled capture source");
        return new PolledRegionCaptureSource(monitor, selectionPx, targetFps);
    }

    private string? TryAttach()
    {
        var monitors = X11Capturer.EnumerateMonitorsViaRandR();
        var live = ScreenCastSession.Snapshot.Acquire(OpenWait, out string reason);
        if (live is null) return reason;
        var geometry = live.StreamFor(_monitor, monitors);
        if (geometry is null) return $"no stream for monitor {_monitor.DeviceName}";
        var stream = live.GetStream(geometry.Value.NodeId);
        if (stream is null || !stream.WaitForFirstSample(TimeSpan.FromSeconds(2)))
        {
            return $"stream node {geometry.Value.NodeId} delivered no frame";
        }
        // The stream idles between captures: hold it for the recording and take a frame sent after the wake.
        _lease = live.Hold(geometry.Value.NodeId, out long baseline);
        if (baseline >= 0) stream.WaitForFrameAfter(baseline, TimeSpan.FromMilliseconds(400));
        _stream = stream;
        _live = live;
        _nodeId = geometry.Value.NodeId;
        FileLog.Write($"RoeSnip: recording from the snapshot screencast, node {geometry.Value.NodeId}, " +
            $"region {_width}x{_height} on {_monitor.DeviceName}, " +
            (live.Cursor is not null ? "cursor from screencast metadata" : "without cursor (no screencast cursor metadata)"));
        return null;
    }

    private ScreenCastSession.Live? _live;
    private IDisposable? _lease;
    private uint _nodeId;

    private static long Pack(int left, int top) => ((long)left << 32) | (uint)top;

    public void SetOrigin(int left, int top)
    {
        int maxL = Math.Max(0, _monitor.BoundsPx.Width - _width);
        int maxT = Math.Max(0, _monitor.BoundsPx.Height - _height);
        Volatile.Write(ref _originPacked, Pack(Math.Clamp(left, 0, maxL), Math.Clamp(top, 0, maxT)));
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "RoeSnip-ScreenCastRegionCapture" };
        _pump.Start();
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private void PumpLoop()
    {
        var stream = _stream!;
        // Selected and stamped on mutter's presentation clock (Header meta pts), not the poll time.
        var schedule = new PresentedFrameSchedule(_targetFps, Stopwatch.Frequency);
        int pollMs = Math.Clamp(250 / Math.Max(1, _targetFps), 2, 50);
        var poll = TimeSpan.FromMilliseconds(pollMs);
        long lastSequence = -1; // last frame copied
        long seenSequence = -1; // last frame fed to the cadence estimate
        long lastPacked = long.MinValue;
        PipeWireCursorReader.State? lastCursor = null;
        // Every buffer's pts and region damage (also frames never read): the stream and content cadence.
        var notes = stream.Notes;
        var noteBuffer = new FrameNote[64];
        long watchedPacked = long.MinValue;
        // A source faster than the take: every frame is blended into the output frames it was shown in.
        var clock = new MotionBlendClock(_targetFps, Stopwatch.Frequency, _gif ? Stopwatch.Frequency / 100 : 0);
        IRegionBlend? blend = null;
        bool canBlend = _smoothMotion;
        bool regionChanged = false; // a frame since the last one loaded (possibly) changed the region
        double blendMs = 0;
        void StopBlending()
        {
            if (!clock.Running) return;
            clock.End();
            blend!.Finish(null);
        }
        bool BlendTo(long until, long packed, PipeWireCursorReader.State? cursor)
        {
            while (clock.Step(until, out var step))
            {
                blend!.Add(step.Held, step.Next);
                if (!step.End) continue;
                var pixels = step.Emit ? _pool.Rent() : null;
                if (!blend.Finish(pixels)) return false;
                if (pixels is null) continue;
                schedule.NoteBlended(step.Stamp);
                Emit(pixels, step.Stamp, packed, cursor);
            }
            return true;
        }
        void Emit(byte[] pixels, long stamp, long packed, PipeWireCursorReader.State? cursor)
        {
            if (_showCursor && cursor is { Valid: true, Sprite: { } sprite })
            {
                var (mx, my) = ScreenCastCursor.ToMonitorPx(cursor, _monitor);
                CursorCompositor.Draw(pixels, _width, _height, sprite, mx - (int)(packed >> 32), my - (int)(uint)packed);
            }
            var frame = new CapturedFrame(FrameFormat.Bgra8Srgb, _width, _height, _width * 4, pixels,
                _monitor, sdrWhiteInBufferUnits: 1.0, _pool.Return);
            if (!_queue.Writer.TryWrite(new RegionCaptureFrame(frame, stamp, schedule.Pacing)))
            {
                frame.Dispose();
            }
        }
        void DrainNotes(long at)
        {
            int count;
            while ((count = notes!.Drain(noteBuffer)) > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    long pts = SpaFrameClock.ToTicks(noteBuffer[i].PresentedNs);
                    schedule.Observe(pts, at, 1, noteBuffer[i].Change);
                    if (noteBuffer[i].Change == RegionChange.Unchanged) continue;
                    clock.Observe(pts);
                    regionChanged = true;
                }
            }
        }
        try
        {
            while (Volatile.Read(ref _stopped) == 0)
            {
                if (stream.IsDead)
                {
                    throw new InvalidOperationException("screencast stream stopped: " + stream.DeadReason);
                }
                long packed = Volatile.Read(ref _originPacked);
                var cursor = _live?.Cursor?.Get(_nodeId);
                if (Paused)
                {
                    long pausedAt = Stopwatch.GetTimestamp();
                    if (clock.Running) BlendTo(pausedAt + schedule.Offset, lastPacked, lastCursor);
                    StopBlending();
                    schedule.Restart();
                    Thread.Sleep(pollMs);
                    continue;
                }
                if (notes is not null && packed != watchedPacked)
                {
                    notes.Watch((int)(packed >> 32), (int)(uint)packed, _width, _height,
                        _monitor.BoundsPx.Width, _monitor.BoundsPx.Height);
                    watchedPacked = packed;
                }
                long now = Stopwatch.GetTimestamp();
                long seq = stream.Sequence;
                long videoPts = SpaFrameClock.ToTicks(stream.PresentedNs);
                if (notes is not null)
                {
                    DrainNotes(now);
                }
                else if (seq != seenSequence)
                {
                    schedule.Observe(videoPts, now, seenSequence < 0 ? 1 : (int)Math.Min(seq - seenSequence, 1000));
                    seenSequence = seq;
                }
                bool newVideo = seq != lastSequence;
                bool moved = packed != lastPacked;
                bool newCursor = !ReferenceEquals(cursor, lastCursor);
                if (canBlend && notes is not null && schedule.Started && clock.Active(now))
                {
                    long b0 = Stopwatch.GetTimestamp();
                    blend ??= stream.CreateBlend(_width, _height, _monitor.BoundsPx.Width, _monitor.BoundsPx.Height, _toneMap);
                    canBlend = blend is not null;
                    bool starting = !clock.Running;
                    bool load = starting || moved || (newVideo && regionChanged);
                    // A moved region is new content now, a frame when the compositor showed it.
                    long shown = (moved || !newVideo ? now : videoPts) + schedule.Offset;
                    if (canBlend && newCursor && !starting) clock.Touch();
                    if (canBlend && load)
                    {
                        canBlend = blend!.Load((int)(packed >> 32), (int)(uint)packed, out long loaded, out long loadedNs);
                        if (canBlend)
                        {
                            // The read can hold a newer frame than the one announced.
                            if (loaded != seq && newVideo && !moved) shown = SpaFrameClock.ToTicks(loadedNs) + schedule.Offset;
                            if (starting)
                            {
                                clock.Begin(shown, schedule.LastStamp, schedule.Origin);
                            }
                            else
                            {
                                clock.Arrive(shown);
                                canBlend = BlendTo(shown, packed, cursor);
                                clock.Arrived();
                            }
                            blend.Swap();
                            lastSequence = loaded;
                            lastPacked = packed;
                            regionChanged = false;
                        }
                    }
                    else if (canBlend)
                    {
                        canBlend = BlendTo(now + schedule.Offset - clock.Lag, packed, cursor);
                        lastSequence = seq; // the region is the same in this frame
                    }
                    if (canBlend)
                    {
                        lastCursor = cursor;
                        blendMs += Ms(Stopwatch.GetTimestamp() - b0);
                        stream.WaitForFrameAfter(lastSequence, poll);
                        continue;
                    }
                }
                if (clock.Running)
                {
                    // Slower again: the picker goes on from here, starting with the picture as it is now.
                    if (canBlend) canBlend = BlendTo(now + schedule.Offset, packed, cursor);
                    StopBlending();
                }
                // A move or cursor-only change has no compositor pts: 0 stamps it now.
                long presented = newVideo && !moved ? videoPts : 0;
                if ((!newVideo && !moved && !newCursor) || !schedule.IsDue(presented, now))
                {
                    // Wake on the next frame's arrival rather than a fixed sleep: a late look
                    // copies a newer frame than the due one and breaks the cadence.
                    stream.WaitForFrameAfter(seq, poll);
                    continue;
                }

                int left = (int)(packed >> 32), top = (int)(uint)packed;
                long t0 = Stopwatch.GetTimestamp();
                var pixels = _pool.Rent();
                if (!stream.TryCopyRecording(left, top, _width, _height, _monitor.BoundsPx.Width, _monitor.BoundsPx.Height,
                        _toneMap, pixels, out long sequence, out long presentedNs, out _))
                {
                    _pool.Return(pixels);
                    Thread.Sleep(pollMs);
                    continue;
                }
                long t1 = Stopwatch.GetTimestamp();
                // The read can hold a newer frame than the one judged due; stamp what was read.
                long copiedPts = sequence != lastSequence && !moved ? SpaFrameClock.ToTicks(presentedNs) : 0;
                if (notes is not null)
                {
                    DrainNotes(now); // the copied frame was noted before it was imported
                }
                else if (copiedPts > 0 && sequence != seenSequence)
                {
                    schedule.Observe(copiedPts, now, (int)Math.Min(Math.Max(1, sequence - seenSequence), 1000));
                    seenSequence = sequence;
                }
                long stamp = schedule.Accept(copiedPts, now, sourceFrame: copiedPts > 0);
                lastSequence = sequence;
                lastPacked = packed;
                lastCursor = cursor;
                regionChanged = false;
                Emit(pixels, stamp, packed, cursor);
                long t2 = Stopwatch.GetTimestamp();
                // convert = cursor + hand-off here; the stream's own colour work is inside readback.
                _stats.Add(Ms(t1 - t0), Ms(t2 - t1), Ms(t2 - t0));
            }
            // The take ends: what was still waiting for a newer frame belongs to it.
            if (clock.Running) BlendTo(Stopwatch.GetTimestamp() + schedule.Offset, lastPacked, lastCursor);
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex);
        }
        finally
        {
            FileLog.Write("RoeSnip: " + _stats.Summary(Volatile.Read(ref _dropped)));
            FileLog.Write("RoeSnip: " + clock.Summary(blendMs));
            blend?.Dispose();
            if (notes is not null)
            {
                // Missed = queued by mutter, never dequeued here (consumer-side loss); frames mutter
                // itself skipped ("too early" throttle) leave no sequence gap.
                var (dequeued, missed) = notes.Buffers;
                FileLog.Write($"RoeSnip: recording node {_nodeId} buffers: {dequeued} dequeued, {missed} missed (sequence gaps)");
                notes.Stop();
            }
        }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _pump?.Join(TimeSpan.FromSeconds(2));
        Interlocked.Exchange(ref _lease, null)?.Dispose();
        _queue.Writer.TryComplete();
    }

    public void Dispose() => Stop();
}

file static class ModuleInit
{
#pragma warning disable CA2255
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        RegionCaptureSourceRegistry.Register(
            () => OperatingSystem.IsLinux() && ScreenCastSession.IsWaylandSession,
            (monitor, selectionPx, targetFps) => LinuxRegionCaptureSource.Create(monitor, selectionPx, targetFps));
        // X11 session: XGetImage frames have no pointer; XFixes supplies it.
        RegionCaptureSourceRegistry.Register(
            () => OperatingSystem.IsLinux() && !ScreenCastSession.IsWaylandSession,
            (monitor, selectionPx, targetFps) => new PolledRegionCaptureSource(monitor, selectionPx, targetFps,
                OperatingSystem.IsLinux() ? X11CursorImage.TryOpen() : null));
    }
}
