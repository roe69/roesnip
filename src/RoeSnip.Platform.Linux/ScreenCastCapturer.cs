using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.Platform.Linux;

/// <summary>Wayland's primary capturer: copies the newest frame of the kept-open snapshot
/// screencast (<see cref="ScreenCastSession.Snapshot"/>), so a capture costs one memcpy instead of
/// a Screenshot portal round trip (~2.7 s on GNOME, plus a shutter sound and flash). The copy is
/// taken synchronously when the trigger's capture runs, before any overlay window exists.
///
/// The first call (the tray warmup capture) opens the session silently from a saved restore token.
/// Without a token nothing opens until the share dialog is asked for (<see cref="InstantCapture"/>:
/// the first user capture or Settings' "Allow instant capture"); the Screenshot portal is never the
/// stand-in on GNOME.
/// Every failure is a transient <see cref="CaptureException"/>, never memoized.</summary>
public sealed class ScreenCastCapturer : IScreenCapturer
{
    private static readonly TimeSpan FirstFrameWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CaptureLinger = TimeSpan.FromMilliseconds(1500);
    private static int s_sizeNoteLogged;

    private readonly Func<IReadOnlyList<MonitorInfo>> _enumerateMonitors;

    public ScreenCastCapturer(Func<IReadOnlyList<MonitorInfo>> enumerateMonitors)
    {
        _enumerateMonitors = enumerateMonitors;
    }

    /// <summary>The kept-open streams idle between captures (the compositor produces nothing for them):
    /// wake the node and take the first frame it sends, so the copy shows the screen as it is now.</summary>
    private static void WaitForFreshFrame(ScreenCastSession.Live live, IScreenCastStream stream, uint nodeId)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long baseline = live.Wake(nodeId, CaptureLinger);
        if (baseline < 0) return; // already running
        // A silent stream is kicked (off, on) and waited on again; the old buffer is never used.
        bool fresh = FreshFrameWait.Await(baseline, FreshFrameWait.DefaultSteps, stream.WaitForFrameAfter, () =>
        {
            FileLog.Write($"RoeSnip: screencast node {nodeId} sent no frame after the wake; re-activating");
            live.Reactivate(nodeId);
        }, out int kicks);
        if (!fresh)
        {
            ScreenCastSession.Snapshot.ReportStalledNode(live, nodeId);
            throw new CaptureException($"screencast node {nodeId} sent no fresh frame in {watch.ElapsedMilliseconds} ms");
        }
        FileLog.Write($"RoeSnip: screencast node {nodeId} woke, fresh frame in {watch.ElapsedMilliseconds} ms" +
            (kicks > 0 ? $" ({kicks} re-activations)" : ""));
    }

    public CapturedFrame Capture(MonitorInfo monitor)
    {
        var session = ScreenCastSession.Snapshot;
        // A background (warmup) capture starts the open but does not sit on it; a user's capture
        // waits for an open in flight (silent restore or share dialog) instead of failing.
        var live = session.Acquire(ScreenAccessWait.BoundFor(CaptureContext.IsBackground), out string reason);
        if (live is null)
        {
            throw new CaptureException("screencast unavailable: " + reason);
        }

        ScreenAccessWait.BeforeFrameRead(); // the waiting toast must not be in the picture
        var monitors = _enumerateMonitors();
        var geometry = live.StreamFor(monitor, monitors);
        if (geometry is null)
        {
            if (!CaptureContext.IsBackground) // a reopen may show the share dialog: only for a user's capture
            {
                session.ReportUnmappedMonitor(ScreenCastSession.MonitorsSignature(monitors));
            }
            throw new CaptureException(
                $"screencast has no stream for monitor {monitor.Index} ({monitor.DeviceName})");
        }

        var stream = live.GetStream(geometry.Value.NodeId);
        if (stream is null || !stream.WaitForFirstSample(FirstFrameWait))
        {
            throw new CaptureException(
                $"screencast stream node {geometry.Value.NodeId} has no frame" +
                (stream?.DeadReason is string why ? $" ({why})" : ""));
        }
        WaitForFreshFrame(live, stream, geometry.Value.NodeId);

        if (stream is HdrScreenCastStream { Is8Bit: false } hdr)
        {
            double peakNits = HdrDisplayProbe.PeakNits(monitor.DeviceName);
            CapturedFrame? frame = null;
            string why = "", timing = "";
            if (CaptureContext.SnapshotToneMap is { } snapshotOpts)
            {
                frame = hdr.ReadSnapshotToneMapped(monitor, peakNits, snapshotOpts, out why, out timing);
                if (frame is null)
                {
                    FileLog.Write($"RoeSnip: GPU snapshot tone map {monitor.DeviceName} unavailable ({why}); using the CPU path");
                }
            }
            frame ??= hdr.ReadFrame(monitor, peakNits, out why, out timing);
            if (frame is not null)
            {
                FileLog.Write($"RoeSnip: HDR screencast frame {monitor.DeviceName}: {timing}");
                return frame;
            }
            // The 8-bit stream is the fallback for this node from now on.
            live.DemoteHdr(geometry.Value.NodeId, why);
            stream = live.GetStream(geometry.Value.NodeId);
            if (stream is null || !stream.WaitForFirstSample(FirstFrameWait))
            {
                throw new CaptureException($"screencast stream node {geometry.Value.NodeId} has no frame after the HDR fallback");
            }
        }

        int width = monitor.BoundsPx.Width, height = monitor.BoundsPx.Height;
        var pixels = new byte[width * height * 4];
        if (!stream.TryCopy(0, 0, width, height, width, height, pixels, out _, out _, out string? sizeNote))
        {
            throw new CaptureException($"screencast stream node {geometry.Value.NodeId} frame could not be read");
        }
        if (sizeNote is not null && Interlocked.Exchange(ref s_sizeNoteLogged, 1) == 0)
        {
            FileLog.Write($"RoeSnip: screencast monitor {monitor.DeviceName}: {sizeNote}");
        }

        return new CapturedFrame(FrameFormat.Bgra8Srgb, width, height, width * 4, pixels,
            monitor, sdrWhiteInBufferUnits: 1.0);
    }
}
