using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording.Gif;

namespace RoeSnip.Core.Recording;

/// <summary>Streams frames straight to a temp file as an animated GIF, building the LZW-compressed
/// bytes itself instead of round-tripping every frame through WPF's <c>GifBitmapEncoder</c> (the old
/// design - see git history for what that cost: a fresh managed byte[] per frame, routinely over the
/// 85,000-byte LOH threshold, at recording cadence). The whole delta/palette pipeline lives in
/// <c>RoeSnip.Core.Recording.Gif</c> (<see cref="GifOctreeQuantizer"/>, <see cref="GifNearestColorLut"/>,
/// <see cref="GifDelta"/>, <see cref="GifLzwEncoder"/>) - this class is orchestration only: it owns
/// the frame-to-frame state (the diff baseline, the current palette, the reusable scratch buffers)
/// and assembles each frame's GCE + Image Descriptor + Local Color Table + LZW data directly onto the
/// output stream.
///
/// PORTABLE CORE ENGINE: this class holds the entire from-scratch GIF pipeline (no WPF/PresentationCore
/// dependency anywhere - this file never used WPF's GifBitmapEncoder in the first place; that
/// reference in this doc comment and GifLzwEncoder's own is purely historical, describing the design
/// this pipeline replaced). The WPF app's own <c>RoeSnip.Recording.GifEncoder</c> is a thin wrapper
/// around this class: it exists only so the WPF-side <c>RoeSnip.Imaging.SdrImage</c> type (which
/// carries a WPF-only <c>ToBitmapSource()</c> plus a recording-cadence <c>reuseOutput</c> allocation
/// optimization this class doesn't need) can keep flowing through the WPF recording pipeline
/// unchanged - see that wrapper's own class doc comment for the adapter shape.
///
/// Size/quality scheme (the timestamped <see cref="AddFrame(SdrImage, long)"/> overload - the
/// recording path): a "last painted" canvas-sized BGRA8 buffer (allocated once, in <see cref="_lastPaintedPixelsBgra"/>)
/// tracks what a viewer's screen would actually show. Every incoming frame is diffed against it with a
/// per-channel tolerance (<see cref="GifEncoderOptions.ChannelTolerance"/>, Chebyshev) via
/// <see cref="TryGetChangedBounds"/> to find a tight changed bounding box; pixels inside that box that
/// are still within tolerance map to a reserved transparent palette index (disposal is already "do not
/// dispose", so untouched canvas pixels keep showing through) rather than being repainted, which is
/// exactly why the baseline must hold SOURCE pixel values, not palette-quantized ones - a pixel sitting
/// just inside tolerance has to keep comparing against the same reference every frame, or constant
/// quantization noise above tolerance would repaint "static" content forever. Per emitted frame, the
/// palette is an up-to-255-color octree built ONLY from the newly-painted pixels (plus one further
/// slot reserved for the transparent index), with a reuse-first fast path: if the existing palette
/// still fits the new painted set within <see cref="GifEncoderOptions.PaletteReuseErrorThreshold"/>,
/// it is kept byte-for-byte (no octree rebuild, no LUT invalidation) - an unavoidable per-frame LCT
/// write either way, since this file carries no Global Color Table for any frame to fall back on.
/// Frame delays are exact-by-construction: a frame is written once the next frame's timestamp gives its
/// real display duration (2cs floor - browsers clamp 0/1cs to 10cs). Every 15 media-clock seconds
/// (<see cref="GifEncoderOptions.EffectiveKeyframeInterval"/>), a frame that would emit anyway
/// instead re-baselines the WHOLE canvas opaquely (fresh palette, no transparency, baseline reset) -
/// keyframes only ever piggyback on an emit that was already happening, so a take that never changes
/// emits nothing and never drifts, by construction. The raw <see cref="AddFrame(SdrImage, ushort)"/>
/// primitive is the same full-canvas opaque quantize+encode path with a caller-supplied fixed delay
/// and no diffing at all (tests use it as an always-full-frame comparison baseline); do not interleave
/// the two overloads on one instance.
///
/// Optional quality levers (<see cref="GifEncoderOptions"/>): <c>StablePalette</c> seeds each new palette
/// from the previous one (<see cref="GifPaletteSeeder"/>); <c>DitherMode</c> picks Bayer or serpentine
/// error diffusion (<see cref="GifDelta"/>); <c>LoopCount</c> goes into the NETSCAPE2.0 block (0 keeps the
/// historical bytes). The baseline deliberately stays SOURCE values: with diffusion the displayed colour
/// differs from the source by more than the tolerance, so a displayed-colour baseline would repaint
/// static dithered areas every frame.
///
/// RATE CONTROL LIVES AT CAPTURE CADENCE, NOT HERE (quality/framerate decoupling workstream): this
/// class used to also shape emit rate itself - a candidate frame whose changed bbox covered a large
/// enough fraction of the canvas was held back behind a minimum delay floor, so a GIF's effective
/// framerate on motion-heavy content was an accidental side effect of whichever size/quality tier was
/// picked. That coupling is gone. Every candidate frame that clears the tolerance test above emits
/// immediately (subject only to the keyframe promotion above); how often a candidate frame ARRIVES at
/// all is controlled upstream, by RegionRecorder's own capture-cadence schedule throttle against the
/// user's chosen fps. This class has no framerate opinion of its own anymore.
///
/// LOH/Gen2 discipline: every scratch buffer this class or the Gif/ primitives touch per frame (the
/// diff baseline, the canvas-sized index buffer, the box-sized packed-index buffer, the dense
/// painted-pixel buffer fed to the octree, the palette array, the octree's node arena, the LUT's
/// bucket/version arrays, the LZW encoder's hash table and bit buffers) is a fixed-size field
/// allocated once in <see cref="Create"/> and reused frame to frame - nothing here allocates at
/// recording cadence. That is not a style preference: a Gen2/LOH collection stops every managed
/// thread, including the UI thread, which is what made RegionOutline's WM_NCHITTEST hit-testing (and
/// so click-through into the app being recorded) intermittently unresponsive specifically during GIF
/// takes under the old per-frame-allocating design.
///
/// Encoder thread only for <see cref="AddFrame(SdrImage, long)"/> and <see cref="FinalizeAndClose"/> - <see cref="Create"/>
/// runs on the UI thread before the encoder thread starts, and <see cref="Dispose"/> runs on the UI
/// thread after the encoder thread has joined, matching Mp4Encoder's documented discipline. No
/// locking: the two threads never touch the instance concurrently.</summary>
public sealed class GifEncoder : IDisposable
{
    /// <summary>Provisional delay written with every timestamped frame before its real duration is
    /// known. Patched: mid-take by the next emit, the final frame's by
    /// <see cref="FinalizeAndClose(long)"/>'s stop timestamp (the parameterless finalize skips that
    /// and leaves the final frame provisional).</summary>
    private const ushort ProvisionalDelayCs = 3;
    /// <summary>Browsers treat 0-1cs as "broken" and clamp to 10cs; 2cs (50fps) is the floor.</summary>
    private const int MinDelayCs = 2;
    /// <summary>GIF disposal method 1 = "do not dispose" - a frame's own pixels stay as the
    /// background for the next one, which is what the transparent-index delta scheme needs.</summary>
    private const byte DisposalDoNotDispose = 0x04; // bits 2-4 of the GCE packed byte

    private readonly FileStream _stream;
    private readonly int _width;
    private readonly int _height;
    private readonly long _timestampTicksPerSecond;
    private readonly GifEncoderOptions _options;

    private readonly byte[] _lastPaintedPixelsBgra;   // canvas-sized, SOURCE values of painted pixels
    private readonly GifFramePipeline _pipeline;

    private bool _hasFirstFrame;
    private bool _closed;

    private long _lastEmitTimestampTicks;
    private long _lastKeyframeTimestampTicks;
    private GifFramePipeline.Job? _lastJob; // its delay is known once the next frame comes
    private double _delayCarryCs;           // sub-centisecond remainder so rounding never drifts

    private GifEncoder(FileStream stream, int width, int height, long timestampTicksPerSecond, GifEncoderOptions options)
    {
        _stream = stream;
        _width = width;
        _height = height;
        _timestampTicksPerSecond = timestampTicksPerSecond;
        _options = options;
        _lastPaintedPixelsBgra = new byte[width * height * 4];
        _pipeline = new GifFramePipeline(stream, width, height, options);
    }

    /// <summary>Opens <paramref name="tempFilePath"/> and writes everything that comes before the
    /// first frame: the GIF89a header, a Logical Screen Descriptor with no Global Color Table (every
    /// frame carries its own Local Color Table instead), and the NETSCAPE2.0 loop-forever extension
    /// (without it the GIF plays once and stops).</summary>
    public static GifEncoder Create(string tempFilePath, int width, int height, long timestampTicksPerSecond = 0, GifEncoderOptions? options = null)
    {
        if (timestampTicksPerSecond <= 0)
        {
            timestampTicksPerSecond = System.Diagnostics.Stopwatch.Frequency;
        }
        options ??= new GifEncoderOptions();
        var stream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None);

        byte[] header =
        {
            (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a',
            (byte)(width & 0xFF), (byte)(width >> 8),
            (byte)(height & 0xFF), (byte)(height >> 8),
            0x00, // packed: no Global Color Table
            0x00, // background color index
            0x00, // pixel aspect ratio
        };
        stream.Write(header, 0, header.Length);

        byte[] netscape =
        {
            0x21, 0xFF, 0x0B,
            (byte)'N', (byte)'E', (byte)'T', (byte)'S', (byte)'C', (byte)'A', (byte)'P', (byte)'E', (byte)'2', (byte)'.', (byte)'0',
            0x03, 0x01,
            (byte)(options.LoopCount & 0xFF), (byte)(options.LoopCount >> 8), // loop count LE16, 0 => infinite
            0x00,                   // block terminator
        };
        stream.Write(netscape, 0, netscape.Length);

        return new GifEncoder(stream, width, height, timestampTicksPerSecond, options);
    }

    /// <summary>Encoder thread only - the recording path. The first call establishes the baseline as
    /// an opaque full-canvas keyframe. Every later call diffs <paramref name="frame"/> against the
    /// last-painted baseline (tolerance-gated - see the class doc); no change means no emit. A change
    /// always emits (no emit-rate shaping here - see the class doc's "rate control lives at capture
    /// cadence" note) and, once 15 media-clock seconds have passed since the last keyframe, is
    /// promoted to a full-canvas re-baseline instead of a changed-region delta.
    ///
    /// Returns true when the frame was EMITTED. Unlike the old design this method no longer retains a
    /// reference to <paramref name="frame"/>.Pixels - the diff baseline is this instance's own
    /// internal buffer, updated pixel-by-pixel for whatever was actually painted - so a double-
    /// buffering caller is free to reuse/overwrite <paramref name="frame"/>.Pixels immediately after
    /// this call returns, on either outcome.</summary>
    public bool AddFrame(SdrImage frame, long timestampTicks)
    {
        ValidateSize(frame);

        bool isKeyframe = !_hasFirstFrame || (timestampTicks - _lastKeyframeTimestampTicks)
            >= (long)(_options.EffectiveKeyframeInterval.TotalSeconds * _timestampTicksPerSecond);
        var job = _pipeline.Rent();
        if (!Diff(frame, job, isKeyframe))
        {
            _pipeline.GiveBack(job);
            return false; // nothing changed beyond tolerance - the previous frame just keeps displaying
        }
        if (_hasFirstFrame) SetLastDelay(timestampTicks);
        if (isKeyframe) _lastKeyframeTimestampTicks = timestampTicks;
        _hasFirstFrame = true;
        _lastEmitTimestampTicks = timestampTicks;
        _pipeline.Submit(job, forceRebuild: isKeyframe);
        _lastJob = job;
        return true;
    }

    /// <summary>Compares the frame with what the viewer sees, marks what it paints into the job and
    /// advances the baseline. A keyframe paints the whole canvas, but only if anything changed.</summary>
    private bool Diff(SdrImage frame, GifFramePipeline.Job job, bool isKeyframe)
    {
        long t0 = GifEncoderStageTimings.Enabled ? Stopwatch.GetTimestamp() : 0;
        byte[] pixels = frame.Pixels;
        if (isKeyframe && _hasFirstFrame
            && !TryGetChangedBounds(_lastPaintedPixelsBgra, pixels, _width, _height, out _, _options.ChannelTolerance))
        {
            return false;
        }
        int bands = GifEncoderStageTimings.Enabled ? 1 : Math.Clamp(_width * _height / 200_000, 1, 8);
        int left = int.MaxValue, right = -1, top = int.MaxValue, bottom = -1;
        object gate = new();
        void Band(int band)
        {
            int l = int.MaxValue, r = -1, t = int.MaxValue, b = -1;
            for (int y = _height * band / bands, end = _height * (band + 1) / bands; y < end; y++)
            {
                if (!GifDelta.DiffRow(pixels, _lastPaintedPixelsBgra, job.Index, _width, y, 0, _width,
                    isKeyframe, _options.ChannelTolerance, out int first, out int last))
                {
                    continue;
                }
                Buffer.BlockCopy(pixels, y * _width * 4, job.Pixels, y * _width * 4, _width * 4);
                l = Math.Min(l, first);
                r = Math.Max(r, last);
                if (t == int.MaxValue) t = y;
                b = y;
            }
            lock (gate)
            {
                left = Math.Min(left, l);
                right = Math.Max(right, r);
                top = Math.Min(top, t);
                bottom = Math.Max(bottom, b);
            }
        }
        if (bands == 1) Band(0);
        else System.Threading.Tasks.Parallel.For(0, bands, Band);
        if (GifEncoderStageTimings.Enabled) GifEncoderStageTimings.BboxScanTicks += Stopwatch.GetTimestamp() - t0;
        if (right < 0) return false;
        job.Box = RectPhysical.FromSize(left, top, right - left + 1, bottom - top + 1);
        job.Opaque = isKeyframe;
        return true;
    }

    /// <summary>Raw primitive: quantizes and LZW-encodes <paramref name="frame"/> (must be
    /// full-canvas) as a single opaque frame with a fixed delay - no diffing against the baseline, no
    /// delay patching, no keyframe/emit-rate logic. Kept for tests; the recording path uses the
    /// timestamped overload, and the two must not be interleaved on one instance.</summary>
    public void AddFrame(SdrImage frame, ushort delayCentiseconds)
    {
        ValidateSize(frame);
        var job = _pipeline.Rent();
        _hasFirstFrame = false; // paints everything, changed or not
        Diff(frame, job, isKeyframe: true);
        job.SetDelay(delayCentiseconds);
        _pipeline.Submit(job, forceRebuild: false);
    }

    private void ValidateSize(SdrImage frame)
    {
        if (frame.Width != _width || frame.Height != _height)
        {
            throw new ArgumentException($"Frame is {frame.Width}x{frame.Height}; canvas is {_width}x{_height}.", nameof(frame));
        }
    }

    /// <summary>Gives the previous frame its actual display duration, in whole centiseconds with the
    /// sub-centisecond remainder carried forward (so long runs never drift), floored at
    /// <see cref="MinDelayCs"/>. Only then can it be written.</summary>
    private void SetLastDelay(long nowTicks)
    {
        if (_lastJob is null)
        {
            return;
        }
        double exactCs = Math.Max(0, nowTicks - _lastEmitTimestampTicks) * 100.0 / _timestampTicksPerSecond + _delayCarryCs;
        int delay = (int)Math.Clamp(Math.Round(exactCs), MinDelayCs, ushort.MaxValue);
        _delayCarryCs = Math.Clamp(exactCs - delay, -10.0, 10.0);
        _lastJob.SetDelay((ushort)delay);
        _lastJob = null;
    }

    /// <summary>Finds the tight bounding box of pixels that differ between two same-sized BGRA8
    /// canvases by more than <paramref name="tolerance"/> in ANY channel (Chebyshev/max-channel - the
    /// same test <see cref="GifDelta"/> uses for its own per-pixel classification, kept consistent so
    /// the bbox this returns and the transparent-pixel decisions made inside it agree). Returns false
    /// when no pixel differs beyond tolerance. Tolerance 0 (the default, matching every pre-existing
    /// caller/test) is exact-equality, vectorized 32-bit-at-a-time (row scans are one SequenceEqual;
    /// column scans are bounded by the best left/right found so far); nonzero tolerance runs a
    /// straightforward scalar per-pixel scan, since it is only ever called once per candidate frame.</summary>
    public static bool TryGetChangedBounds(byte[] prev, byte[] cur, int width, int height, out RectPhysical bounds, byte tolerance = 0)
    {
        if (prev.Length != cur.Length || prev.Length != width * 4 * height)
        {
            throw new ArgumentException("Canvas buffers must match width*4*height.", nameof(cur));
        }

        return tolerance == 0
            ? TryGetChangedBoundsExact(prev, cur, width, height, out bounds)
            : TryGetChangedBoundsTolerant(prev, cur, width, height, tolerance, out bounds);
    }

    private static bool TryGetChangedBoundsExact(byte[] prev, byte[] cur, int width, int height, out RectPhysical bounds)
    {
        var p = MemoryMarshal.Cast<byte, uint>(prev.AsSpan());
        var c = MemoryMarshal.Cast<byte, uint>(cur.AsSpan());

        int top = -1;
        for (int y = 0; y < height; y++)
        {
            if (!p.Slice(y * width, width).SequenceEqual(c.Slice(y * width, width)))
            {
                top = y;
                break;
            }
        }
        if (top < 0)
        {
            bounds = default;
            return false;
        }

        int bottom = top;
        for (int y = height - 1; y > top; y--)
        {
            if (!p.Slice(y * width, width).SequenceEqual(c.Slice(y * width, width)))
            {
                bottom = y;
                break;
            }
        }

        const int ChunkPx = 64;
        int left = width, right = -1;
        for (int y = top; y <= bottom; y++)
        {
            var pr = p.Slice(y * width, width);
            var cr = c.Slice(y * width, width);

            int x = 0;
            while (x < left)
            {
                int len = Math.Min(ChunkPx, left - x);
                if (!pr.Slice(x, len).SequenceEqual(cr.Slice(x, len)))
                {
                    while (pr[x] == cr[x]) { x++; }
                    left = x;
                    break;
                }
                x += len;
            }

            int hi = width;
            while (hi > right + 1)
            {
                int len = Math.Min(ChunkPx, hi - (right + 1));
                int start = hi - len;
                if (!pr.Slice(start, len).SequenceEqual(cr.Slice(start, len)))
                {
                    int i = hi - 1;
                    while (pr[i] == cr[i]) { i--; }
                    right = i;
                    break;
                }
                hi = start;
            }
        }

        bounds = RectPhysical.FromSize(left, top, right - left + 1, bottom - top + 1);
        return true;
    }

    private static bool TryGetChangedBoundsTolerant(byte[] prev, byte[] cur, int width, int height, byte tolerance, out RectPhysical bounds)
    {
        int top = -1, bottom = -1, left = width, right = -1;
        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * width * 4;
            bool rowChanged = false;
            for (int x = 0; x < width; x++)
            {
                int po = rowOffset + x * 4;
                int db = Math.Abs(prev[po] - cur[po]);
                int dg = Math.Abs(prev[po + 1] - cur[po + 1]);
                int dr = Math.Abs(prev[po + 2] - cur[po + 2]);
                if (db <= tolerance && dg <= tolerance && dr <= tolerance)
                {
                    continue;
                }
                rowChanged = true;
                if (x < left) left = x;
                if (x > right) right = x;
            }
            if (rowChanged)
            {
                if (top < 0) top = y;
                bottom = y;
            }
        }

        if (top < 0)
        {
            bounds = default;
            return false;
        }
        bounds = RectPhysical.FromSize(left, top, right - left + 1, bottom - top + 1);
        return true;
    }

    /// <summary>Recording-path finalize: patches the LAST frame's delay to its real remaining display
    /// time (last emit to <paramref name="endTimestampTicks"/>, the take's stop moment) - without
    /// this, a recording that ends on a static tail (the common "hold the result, then Stop" flow)
    /// would snap off its final frame after the provisional delay on every loop - then writes the
    /// trailer and closes.</summary>
    public void FinalizeAndClose(long endTimestampTicks)
    {
        if (!_closed)
        {
            SetLastDelay(endTimestampTicks);
        }
        FinalizeAndClose();
    }

    /// <summary>Writes the trailer byte and flushes/closes the output stream. Idempotent - safe to
    /// call even if a prior call (or <see cref="Dispose"/>) already closed the stream, since Stop()
    /// paths and exception-cleanup paths can both reach this.</summary>
    public void FinalizeAndClose()
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        try
        {
            _lastJob?.SetDelay(ProvisionalDelayCs);
            _pipeline.Drain();
            _stream.WriteByte(0x3B);
            _stream.Flush();
        }
        finally
        {
            _pipeline.Dispose();
            _stream.Dispose();
        }
    }

    /// <summary>UI thread, after the encoder thread has joined. Idempotent and safe to call after
    /// <see cref="FinalizeAndClose"/> already ran (e.g. a failed Start() cleanup path that disposes
    /// unconditionally) - closing an already-closed stream is a no-op.</summary>
    public void Dispose()
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        _pipeline.Dispose();
        _stream.Dispose();
    }
}
