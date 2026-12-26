using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RoeSnip.Core.Capture;

namespace RoeSnip.Core.Recording.Gif;

/// <summary>The one pixel-level pass that turns a changed bounding box into GIF palette indices,
/// combining three things that would otherwise each need their own scan over the same pixels:
/// deciding which pixels are close enough to the last-painted baseline to skip (mapped to the
/// reserved transparent index instead), mapping the rest through the nearest-color LUT with a
/// gated ordered dither, and advancing the last-painted baseline for exactly the pixels this frame
/// actually paints (see <see cref="RoeSnip.Core.Recording.GifEncoder"/>'s class doc for why the
/// baseline must hold SOURCE values, not quantized ones).
///
/// Every output buffer (<paramref name="indexScratch"/> and the baseline itself) is caller-owned
/// and reused frame to frame - this runs at recording cadence, so nothing here allocates.
///
/// LOSSY RUN-EXTENSION (quality/fps expansion workstream, <paramref name="lossyRunThresholdSq"/>
/// on the tiers that enable it - see <see cref="RoeSnip.Core.Recording.Gif.GifEncoderOptions.LossyRunThresholdSq"/>'s
/// own doc comment): a gifsicle-style lever, applied per row, left to right. Every row tracks the
/// most recently PAINTED pixel's palette index (never the transparent index - a pixel classified
/// transparent by the tolerance test above leaves that tracker untouched, so a lossy candidate can
/// still look back across a transparent gap to the last real paint). When a candidate pixel would
/// otherwise need a fresh LUT lookup, if the tracked index is a real palette entry and this pixel's
/// SOURCE color is within <paramref name="lossyRunThresholdSq"/> (redmean-squared) of THAT entry's
/// actual palette color, the pixel reuses the tracked index outright instead of resolving its own
/// nearest color - no dither, no new LUT bucket fill. This is what turns a near-solid run (a UI
/// fill, an anti-aliased glyph edge, a scroll-band background) into a genuinely long run of
/// IDENTICAL indices for the LZW stage to compress, rather than alternating between two or three
/// perceptually-indistinguishable-but-numerically-different palette entries. The baseline still
/// records the pixel's own SOURCE value on a reuse (same drift rule as every other painted pixel -
/// see the class doc above), so the bounded-error guarantee this buys is against the SOURCE, not
/// against whatever the run's first pixel happened to look like: every reused pixel's displayed
/// color is within threshold of its own true value, not just close to its neighbor.</summary>
public static class GifDelta
{
    // Standard 4x4 Bayer ordered-dither threshold matrix, values 0-15.
    private static readonly int[] Bayer4x4 =
    {
        0, 8, 2, 10,
        12, 4, 14, 6,
        3, 11, 1, 9,
        15, 7, 13, 5,
    };

    /// <summary>Processes every pixel inside <paramref name="box"/> (physical canvas coordinates)
    /// and writes its palette index into <paramref name="indexScratch"/> at the SAME canvas
    /// position (row stride <paramref name="canvasWidth"/>) - callers slice the box back out of it
    /// when building the LZW input, rather than this method packing a tightly-cropped buffer
    /// itself, so it never needs a box-sized scratch allocation of its own.
    ///
    /// When <paramref name="allowTransparency"/> is false (first frame / keyframe), every pixel in
    /// the box is unconditionally painted - no tolerance test, no transparent index anywhere in the
    /// output - matching the "keyframes are fully opaque" contract. When true, a pixel within
    /// <paramref name="channelTolerance"/> (per-channel, Chebyshev) of the baseline is left
    /// untouched: its index is written as <paramref name="transparentIndex"/> and the baseline is
    /// NOT updated for it (the whole point of the baseline holding source values - see the class
    /// doc - is that a pixel sitting just inside tolerance has to keep comparing against the same
    /// reference next frame, not silently drift).</summary>
    public static void ClassifyAndPaint(
        ReadOnlySpan<byte> currentPixelsBgra,
        byte[] lastPaintedPixelsBgra,
        byte[] indexScratch,
        int canvasWidth,
        RectPhysical box,
        GifNearestColorLut lut,
        byte[] paletteBgr,
        int transparentIndex,
        bool allowTransparency,
        byte channelTolerance,
        byte ditherErrorFloor,
        int lossyRunThresholdSq = 0,
        GifDitherMode ditherMode = GifDitherMode.Ordered,
        double ditherStrength = 1.0,
        GifDiffusionBuffers? diffusion = null)
    {
        for (int y = box.Top; y < box.Bottom; y++)
        {
            DiffRow(currentPixelsBgra, lastPaintedPixelsBgra, indexScratch, canvasWidth, y, box.Left, box.Right,
                paintAll: !allowTransparency, channelTolerance, out _, out _);
        }
        Paint(currentPixelsBgra, indexScratch, canvasWidth, box, lut, paletteBgr, transparentIndex,
            ditherErrorFloor, lossyRunThresholdSq, ditherMode, ditherStrength, diffusion);
    }

    /// <summary>Marks what a new frame paints in one row (1 = painted, 0 = within tolerance of the
    /// baseline) and advances the baseline to the source value of exactly those pixels. This is all
    /// one frame needs from the one before it, whatever colours either ends up with, which is what
    /// lets the encoder work on several frames at once. Returns whether anything is painted, with the
    /// first and last painted column.</summary>
    internal static bool DiffRow(ReadOnlySpan<byte> current, byte[] baseline, byte[] mask, int canvasWidth, int y,
        int left, int right, bool paintAll, byte tolerance, out int first, out int last)
    {
        first = -1;
        last = -1;
        int row = y * canvasWidth;
        if (paintAll)
        {
            mask.AsSpan(row + left, right - left).Fill(1);
            var from = MemoryMarshal.Cast<byte, uint>(current).Slice(row + left, right - left);
            var to = MemoryMarshal.Cast<byte, uint>(baseline.AsSpan()).Slice(row + left, right - left);
            for (int i = 0; i < from.Length; i++) to[i] = from[i] | 0xFF000000u;
            first = left;
            last = right - 1;
            return right > left;
        }

        var cur = MemoryMarshal.Cast<byte, uint>(current).Slice(row, canvasWidth);
        var prev = MemoryMarshal.Cast<byte, uint>(baseline.AsSpan()).Slice(row, canvasWidth);
        var marks = mask.AsSpan(row, canvasWidth);
        int x = left;
        int lanes = Vector<uint>.Count;
        var tol = new Vector<byte>(tolerance);
        var color = new Vector<uint>(0x00FFFFFFu);
        while (x < right)
        {
            if (x + lanes <= right)
            {
                var a = Vector.AsVectorByte(new Vector<uint>(cur.Slice(x)) & color);
                var b = Vector.AsVectorByte(new Vector<uint>(prev.Slice(x)) & color);
                if (Vector.LessThanOrEqualAll(Vector.Max(a, b) - Vector.Min(a, b), tol))
                {
                    marks.Slice(x, lanes).Clear();
                    x += lanes;
                    continue;
                }
            }
            int stop = Math.Min(right, x + lanes);
            for (; x < stop; x++)
            {
                uint c = cur[x], q = prev[x];
                if (Math.Abs((int)(c & 0xFF) - (int)(q & 0xFF)) <= tolerance
                    && Math.Abs((int)((c >> 8) & 0xFF) - (int)((q >> 8) & 0xFF)) <= tolerance
                    && Math.Abs((int)((c >> 16) & 0xFF) - (int)((q >> 16) & 0xFF)) <= tolerance)
                {
                    marks[x] = 0;
                    continue;
                }
                marks[x] = 1;
                prev[x] = c | 0xFF000000u;
                if (first < 0) first = x;
                last = x;
            }
        }
        return first >= 0;
    }

    /// <summary>Turns the marks of <see cref="DiffRow"/> inside <paramref name="box"/> into palette
    /// indices, in place: unmarked pixels become <paramref name="transparentIndex"/>.</summary>
    internal static void Paint(
        ReadOnlySpan<byte> currentPixelsBgra,
        byte[] indexScratch,
        int canvasWidth,
        RectPhysical box,
        GifNearestColorLut lut,
        byte[] paletteBgr,
        int transparentIndex,
        byte ditherErrorFloor,
        int lossyRunThresholdSq,
        GifDitherMode ditherMode,
        double ditherStrength,
        GifDiffusionBuffers? diffusion)
    {
        if (diffusion != null && ditherMode is GifDitherMode.FloydSteinberg or GifDitherMode.SierraLite)
        {
            PaintDiffused(
                currentPixelsBgra, indexScratch, canvasWidth, box, lut, paletteBgr,
                transparentIndex, ditherErrorFloor, lossyRunThresholdSq,
                ditherMode == GifDitherMode.FloydSteinberg, (float)ditherStrength, diffusion!);
            return;
        }

        for (int y = box.Top; y < box.Bottom; y++)
        {
            int rowOffset = y * canvasWidth * 4;
            int bayerRow = (y & 3) * 4;
            // Per-row run tracker (see class doc comment) - reset at the start of every row since a
            // run never spans a row boundary; -1 means "no real paint yet this row".
            int lastPaintedIndex = -1;
            for (int x = box.Left; x < box.Right; x++)
            {
                int po = rowOffset + x * 4;
                byte b = currentPixelsBgra[po];
                byte g = currentPixelsBgra[po + 1];
                byte r = currentPixelsBgra[po + 2];

                if (indexScratch[po >> 2] == 0)
                {
                    // Not painted - leave lastPaintedIndex untouched (see class doc: a lossy
                    // candidate later in the row can still look back across this gap).
                    indexScratch[po >> 2] = (byte)transparentIndex;
                    continue;
                }

                // Lossy run-extension fast path (disabled when lossyRunThresholdSq is 0, the default
                // for every tier that must stay bit-exact - Max/Quality). Tried BEFORE the normal LUT
                // lookup/dither below, never across the transparent index (lastPaintedIndex is only
                // ever a real palette entry - see the class doc for why that's true by construction).
                if (lossyRunThresholdSq > 0 && lastPaintedIndex >= 0)
                {
                    int rpo = lastPaintedIndex * 3;
                    byte rb = paletteBgr[rpo], rg = paletteBgr[rpo + 1], rr = paletteBgr[rpo + 2];
                    double runDist = GifColorDistance.RedmeanSquared(b, g, r, rb, rg, rr);
                    if (runDist <= lossyRunThresholdSq)
                    {
                        indexScratch[po >> 2] = (byte)lastPaintedIndex;
                        continue;
                    }
                }

                int nearest = lut.Lookup(b, g, r);
                int pbo = nearest * 3;
                byte pb = paletteBgr[pbo], pg = paletteBgr[pbo + 1], pr = paletteBgr[pbo + 2];
                int maxChannelError = Math.Max(Math.Abs(b - pb), Math.Max(Math.Abs(g - pg), Math.Abs(r - pr)));

                int finalIndex = nearest;
                if (ditherMode != GifDitherMode.None && maxChannelError > ditherErrorFloor)
                {
                    // Ordered dither: perturb the source color by a Bayer-thresholded fraction of
                    // its own quantization error (self-scaling - a barely-over-the-floor pixel gets
                    // a small nudge, a badly-matched one gets a big one) and re-quantize. The same
                    // per-pixel threshold is reused across all three channels so the perturbation is
                    // correlated (avoids introducing color fringing that independent per-channel
                    // thresholds would).
                    double t = ((Bayer4x4[bayerRow + (x & 3)] + 0.5) / 16.0 - 0.5) * ditherStrength; // +-0.47 at strength 1
                    byte db2 = ClampByte(b + t * maxChannelError);
                    byte dg2 = ClampByte(g + t * maxChannelError);
                    byte dr2 = ClampByte(r + t * maxChannelError);
                    finalIndex = lut.Lookup(db2, dg2, dr2);
                }

                indexScratch[po >> 2] = (byte)finalIndex;
                lastPaintedIndex = finalIndex; // always a real palette entry, never transparentIndex
            }
        }
    }

    /// <summary>Error-diffusion twin of the main loop (same tolerance, lossy-run and baseline rules).
    /// Serpentine scan over the box (even rows left to right, odd rows right to left). A painted pixel
    /// whose plain nearest-colour error is within <paramref name="ditherErrorFloor"/> is mapped exactly
    /// and passes on no error, so flat UI stays clean; otherwise the error carried in is added to its
    /// source colour, the sum is re-quantised, and the new error (clamped, scaled by strength) goes to
    /// the forward pixel and the next row. Error is never carried across an unchanged (transparent)
    /// pixel or a lossy-run reuse, and whatever lands on an unchanged pixel is ignored when that pixel
    /// is classified - diffusion only ever touches pixels painted this frame.</summary>
    private static void PaintDiffused(
        ReadOnlySpan<byte> currentPixelsBgra,
        byte[] indexScratch,
        int canvasWidth,
        RectPhysical box,
        GifNearestColorLut lut,
        byte[] paletteBgr,
        int transparentIndex,
        byte ditherErrorFloor,
        int lossyRunThresholdSq,
        bool floydSteinberg,
        float strength,
        GifDiffusionBuffers buffers)
    {
        // B,G,R as the first three lanes of one vector: the same float operations in the same order as a
        // channel at a time.
        var maxCarry = Vector128.Create(32f);
        var top = Vector128.Create(255f);
        var half = Vector128.Create(0.5f);
        var gain = Vector128.Create(strength);
        var floor = Vector128.Create((float)ditherErrorFloor, ditherErrorFloor, ditherErrorFloor, float.MaxValue);
        var forward = Vector128.Create(floydSteinberg ? 7f / 16f : 0.5f);
        var behind = Vector128.Create(floydSteinberg ? 3f / 16f : 0.25f);
        var under = Vector128.Create(floydSteinberg ? 5f / 16f : 0.25f);
        var ahead = Vector128.Create(1f / 16f);
        int colors = Math.Min(paletteBgr.Length / 3, 256);
        Span<Vector128<float>> palette = stackalloc Vector128<float>[256];
        for (int i = 0; i < colors; i++)
        {
            palette[i] = Vector128.Create((float)paletteBgr[i * 3], paletteBgr[i * 3 + 1], paletteBgr[i * 3 + 2], 0f);
        }
        float[] cur = buffers.Current;
        float[] next = buffers.Next;
        Array.Clear(cur, 0, cur.Length);
        Array.Clear(next, 0, next.Length);
        var pixels = MemoryMarshal.Cast<byte, uint>(currentPixelsBgra);
        bool lossy = lossyRunThresholdSq > 0;

        for (int y = box.Top; y < box.Bottom; y++)
        {
            var row = pixels.Slice(y * canvasWidth, canvasWidth);
            var index = indexScratch.AsSpan(y * canvasWidth, canvasWidth);
            bool rightToLeft = ((y - box.Top) & 1) != 0;
            int dir = rightToLeft ? -1 : 1;
            int xStart = rightToLeft ? box.Right - 1 : box.Left;
            int xEnd = rightToLeft ? box.Left - 1 : box.Right;
            var carry = Vector128<float>.Zero;
            int lastPaintedIndex = -1;
            ref float above = ref MemoryMarshal.GetArrayDataReference(cur);
            ref float below = ref MemoryMarshal.GetArrayDataReference(next);

            for (int x = xStart; x != xEnd; x += dir)
            {
                if (index[x] == 0)
                {
                    index[x] = (byte)transparentIndex;
                    carry = Vector128<float>.Zero;
                    continue;
                }
                uint color = row[x];
                if (lossy && lastPaintedIndex >= 0)
                {
                    int rpo = lastPaintedIndex * 3;
                    if (GifColorDistance.RedmeanSquared((byte)color, (byte)(color >> 8), (byte)(color >> 16),
                        paletteBgr[rpo], paletteBgr[rpo + 1], paletteBgr[rpo + 2]) <= lossyRunThresholdSq)
                    {
                        index[x] = (byte)lastPaintedIndex;
                        carry = Vector128<float>.Zero;
                        continue;
                    }
                }

                int finalIndex = lut.Lookup(color);
                var source = Vector128.ConvertToSingle(Vector128.Create(
                    (int)(color & 0xFF), (int)((color >> 8) & 0xFF), (int)((color >> 16) & 0xFF), 0));
                if (!Vector128.GreaterThanAny(Vector128.Abs(source - palette[finalIndex]), floor))
                {
                    index[x] = (byte)finalIndex; // close enough: no error to pass on
                    lastPaintedIndex = finalIndex;
                    carry = Vector128<float>.Zero;
                    continue;
                }

                nuint slot = (nuint)(x + 1) * 4; // the buffers are padded by one pixel each side
                var v = Vector128.Min(Vector128.Max(
                    source + carry + Vector128.LoadUnsafe(ref above, slot), Vector128<float>.Zero), top);
                var rounded = Vector128.ConvertToInt32(v + half);
                finalIndex = lut.Lookup((uint)(rounded.GetElement(0) | (rounded.GetElement(1) << 8) | (rounded.GetElement(2) << 16)));
                index[x] = (byte)finalIndex;
                lastPaintedIndex = finalIndex;
                var error = Vector128.Min(Vector128.Max(v - palette[finalIndex], -maxCarry), maxCarry) * gain;

                carry = error * forward;
                nuint back = (nuint)(x - dir + 1) * 4;
                (Vector128.LoadUnsafe(ref below, back) + error * behind).StoreUnsafe(ref below, back);
                (Vector128.LoadUnsafe(ref below, slot) + error * under).StoreUnsafe(ref below, slot);
                if (floydSteinberg)
                {
                    nuint fwd = (nuint)(x + dir + 1) * 4;
                    (Vector128.LoadUnsafe(ref below, fwd) + error * ahead).StoreUnsafe(ref below, fwd);
                }
            }

            (cur, next) = (next, cur);
            Array.Clear(next, 0, next.Length);
        }
    }

    private static byte ClampByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);
}

/// <summary>Reusable row buffers for the error-diffusion dither (two rows of B,G,R,0 float error, padded one
/// pixel each side), allocated once per encoder. Only the encoder thread touches them.</summary>
public sealed class GifDiffusionBuffers
{
    public float[] Current { get; private set; }
    public float[] Next { get; private set; }

    public GifDiffusionBuffers(int canvasWidth)
    {
        Current = new float[(canvasWidth + 2) * 4];
        Next = new float[(canvasWidth + 2) * 4];
    }
}
