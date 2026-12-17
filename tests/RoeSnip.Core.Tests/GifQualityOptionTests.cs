using System;
using System.Collections.Generic;
using System.IO;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording;
using RoeSnip.Core.Recording.Gif;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>GIF quality options: temporal palette stability, error-diffusion dither, loop count,
/// arbitrary downscale. Streams are walked with a small independent parser and decoded with
/// <see cref="GifLzwTestDecoder"/> (a classic string-table decoder, not the encoder's hash read
/// backwards); the real-decoder checks (WPF GifBitmapDecoder, GDI+) live in the WPF test project.</summary>
public class GifQualityOptionTests
{
    private const long Tps = 1000;

    private static string TempGifPath() => Path.Combine(Path.GetTempPath(), $"gifquality_{Guid.NewGuid():N}.gif");

    // ---- sequence generators ----

    /// <summary>Horizontal colour gradient sliding by <c>frame * 3</c> levels per frame; the bottom 8
    /// rows are a static strip of flat UI colours.</summary>
    private static byte[] GradientFrame(int w, int h, int frame)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                if (y >= h - 8)
                {
                    int k = (x / 8) % 8;
                    px[o] = (byte)(k * 30);
                    px[o + 1] = (byte)(255 - k * 30);
                    px[o + 2] = (byte)(40 + k * 20);
                }
                else
                {
                    int v = (x * 255 / (w - 1) + frame * 3 + y / 4) & 0xFF;
                    px[o] = (byte)v;
                    px[o + 1] = (byte)(255 - v);
                    px[o + 2] = (byte)((v * 2) & 0xFF);
                }
                px[o + 3] = 255;
            }
        }
        return px;
    }

    // ---- minimal parser / compositor ----

    private sealed record Frame(int Left, int Top, int Width, int Height, bool Transparent, int TransparentIndex, byte[] Lct, byte[] Indices);

    private static List<Frame> Parse(byte[] gif)
    {
        var frames = new List<Frame>();
        int pos = 13;
        bool transparent = false;
        int transparentIndex = 0;
        while (pos < gif.Length && gif[pos] != 0x3B)
        {
            if (gif[pos] == 0x21)
            {
                if (gif[pos + 1] == 0xF9)
                {
                    transparent = (gif[pos + 3] & 1) != 0;
                    transparentIndex = gif[pos + 6];
                }
                pos += 2;
                while (gif[pos] != 0) { pos += 1 + gif[pos]; }
                pos++;
            }
            else if (gif[pos] == 0x2C)
            {
                int left = gif[pos + 1] | (gif[pos + 2] << 8), top = gif[pos + 3] | (gif[pos + 4] << 8);
                int w = gif[pos + 5] | (gif[pos + 6] << 8), h = gif[pos + 7] | (gif[pos + 8] << 8);
                int entries = 1 << ((gif[pos + 9] & 7) + 1);
                var lct = new byte[entries * 3];
                Array.Copy(gif, pos + 10, lct, 0, lct.Length);
                byte[] idx = GifLzwTestDecoder.Decode(gif, pos + 10 + lct.Length, out int end);
                Assert.Equal(w * h, idx.Length);
                frames.Add(new Frame(left, top, w, h, transparent, transparentIndex, lct, idx));
                pos = end;
            }
            else
            {
                throw new InvalidOperationException($"Unexpected marker 0x{gif[pos]:X2} at {pos}");
            }
        }
        return frames;
    }

    /// <summary>Paints one parsed frame onto a BGRA canvas the way a viewer does (do not dispose).</summary>
    private static void Paint(byte[] canvas, int canvasWidth, Frame f)
    {
        for (int y = 0; y < f.Height; y++)
        {
            for (int x = 0; x < f.Width; x++)
            {
                int i = f.Indices[y * f.Width + x];
                if (f.Transparent && i == f.TransparentIndex)
                {
                    continue;
                }
                int o = ((f.Top + y) * canvasWidth + f.Left + x) * 4;
                canvas[o] = f.Lct[i * 3 + 2];
                canvas[o + 1] = f.Lct[i * 3 + 1];
                canvas[o + 2] = f.Lct[i * 3];
                canvas[o + 3] = 255;
            }
        }
    }

    /// <summary>PSNR after a 5x5 box blur of both images: dither noise averages out as it does for the
    /// eye, so this measures banding and tone error (plain PSNR rewards banding over dither).</summary>
    private static double BlurredPsnr(byte[] a, byte[] b, int w, int h) => Psnr(Blur(a, w, h), Blur(b, w, h));

    private static byte[] Blur(byte[] src, int w, int h)
    {
        var dst = new byte[src.Length];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0, n = 0;
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            int sx = Math.Clamp(x + dx, 0, w - 1), sy = Math.Clamp(y + dy, 0, h - 1);
                            sum += src[(sy * w + sx) * 4 + c];
                            n++;
                        }
                    }
                    dst[(y * w + x) * 4 + c] = (byte)((sum + n / 2) / n);
                }
            }
        }
        return dst;
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        double sum = 0;
        long n = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                double d = a[i + c] - b[i + c];
                sum += d * d;
                n++;
            }
        }
        double mse = sum / n;
        return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    /// <summary>Encodes <paramref name="frames"/> and returns the file bytes plus the viewer-composited
    /// canvas after every frame (frames the encoder dropped as unchanged repeat the previous canvas).</summary>
    private static (byte[] File, List<byte[]> Canvases) Encode(int w, int h, IReadOnlyList<byte[]> frames, GifEncoderOptions options)
    {
        string path = TempGifPath();
        try
        {
            var enc = GifEncoder.Create(path, w, h, Tps, options);
            for (int i = 0; i < frames.Count; i++)
            {
                enc.AddFrame(new SdrImage(w, h, (byte[])frames[i].Clone()), i * 100L);
            }
            enc.FinalizeAndClose(frames.Count * 100L);
            byte[] file = File.ReadAllBytes(path);

            var canvases = new List<byte[]>();
            var canvas = new byte[w * h * 4];
            var parsed = Parse(file);
            foreach (var f in parsed)
            {
                Paint(canvas, w, f);
                canvases.Add((byte[])canvas.Clone());
            }
            return (file, canvases);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- 1. Palette stability ----

    private static byte[] Paletteful(int frame, int count, byte[] pixelsOut)
    {
        var px = GradientFrame(64, 48, frame);
        Array.Copy(px, pixelsOut, px.Length);
        return pixelsOut;
    }

    private static double MeanError(byte[] pixelsBgra, byte[] palette, int count)
    {
        double total = 0;
        int n = pixelsBgra.Length / 4;
        for (int i = 0; i < n; i++)
        {
            int best = int.MaxValue;
            for (int p = 0; p < count; p++)
            {
                int d = Math.Max(Math.Abs(pixelsBgra[i * 4] - palette[p * 3]),
                    Math.Max(Math.Abs(pixelsBgra[i * 4 + 1] - palette[p * 3 + 1]), Math.Abs(pixelsBgra[i * 4 + 2] - palette[p * 3 + 2])));
                best = Math.Min(best, d);
            }
            total += best;
        }
        return total / n;
    }

    private static int ChangedEntries(byte[] prev, int prevCount, byte[] cur, int curCount)
    {
        int changed = Math.Abs(curCount - prevCount);
        for (int p = 0; p < Math.Min(prevCount, curCount); p++)
        {
            if (prev[p * 3] != cur[p * 3] || prev[p * 3 + 1] != cur[p * 3 + 1] || prev[p * 3 + 2] != cur[p * 3 + 2])
            {
                changed++;
            }
        }
        return changed;
    }

    [Fact]
    public void Seeder_MovingGradientWithStaticUi_ChangesFarFewerEntriesThanFreshOctree()
    {
        const int max = 64, frames = 12;
        var quantizer = new GifOctreeQuantizer();
        var seeder = new GifPaletteSeeder();
        var pixels = new byte[64 * 48 * 4];

        var octreePrev = new byte[max * 3];
        var octreeCur = new byte[max * 3];
        var seededPrev = new byte[max * 3];
        var seededCur = new byte[max * 3];

        Paletteful(0, max, pixels);
        int octreePrevCount = quantizer.BuildPalette(pixels, max, octreePrev);
        int seededPrevCount = quantizer.BuildPalette(pixels, max, seededPrev);

        int octreeChanges = 0, seededChanges = 0;
        double octreeErr = 0, seededErr = 0;
        for (int f = 1; f < frames; f++)
        {
            Paletteful(f, max, pixels);

            int oc = quantizer.BuildPalette(pixels, max, octreeCur);
            octreeChanges += ChangedEntries(octreePrev, octreePrevCount, octreeCur, oc);
            octreeErr += MeanError(pixels, octreeCur, oc);
            Array.Copy(octreeCur, octreePrev, octreeCur.Length);
            octreePrevCount = oc;

            Array.Copy(seededPrev, seededCur, seededPrev.Length);
            int sc = seeder.Seed(pixels, seededCur, seededPrevCount, max, 6);
            Assert.True(sc >= seededPrevCount && sc <= max, $"seeded count {sc}");
            seededChanges += ChangedEntries(seededPrev, seededPrevCount, seededCur, sc);
            seededErr += MeanError(pixels, seededCur, sc);
            Array.Copy(seededCur, seededPrev, seededCur.Length);
            seededPrevCount = sc;
        }

        Assert.True(seededChanges * 3 < octreeChanges, $"seeded changed {seededChanges}, octree {octreeChanges}");
        Assert.True(seededErr / (frames - 1) <= octreeErr / (frames - 1) + 3.0,
            $"mean error seeded {seededErr / (frames - 1):F2} vs octree {octreeErr / (frames - 1):F2}");
    }

    [Fact]
    public void Seeder_WithoutPreviousPalette_Declines()
    {
        var seeder = new GifPaletteSeeder();
        var pal = new byte[64 * 3];
        Assert.Equal(-1, seeder.Seed(GradientFrame(16, 16, 0), pal, 0, 64, 6));
    }

    [Fact]
    public void Seeder_NewColour_FillsUnusedEntryAndRespectsCap()
    {
        var seeder = new GifPaletteSeeder();
        // Two-entry palette (black, white); the frame is pure red. One of the two entries ends up
        // unused, so it is re-aimed at red (count stays 2); growth to the cap of 3 is also acceptable.
        var pal = new byte[3 * 3];
        pal[3] = pal[4] = pal[5] = 255;
        var px = new byte[16 * 4];
        for (int i = 0; i < 16; i++) { px[i * 4 + 2] = 255; px[i * 4 + 3] = 255; }
        int count = seeder.Seed(px, pal, 2, 3, 6);
        Assert.InRange(count, 2, 3);
        Assert.True(MeanError(px, pal, count) <= 6);
    }

    [Fact]
    public void StablePalette_Encoder_ProducesDecodableStreamWithSteadyTable()
    {
        var seq = new List<byte[]>();
        for (int f = 0; f < 8; f++) { seq.Add(GradientFrame(64, 48, f)); }
        var options = new GifEncoderOptions(ChannelTolerance: 0, PaletteReuseErrorThreshold: 0, MaxPaletteColors: 64, StablePalette: true);
        var (file, canvases) = Encode(64, 48, seq, options);
        Assert.Equal(8, canvases.Count);
        Assert.True(Psnr(canvases[^1], seq[^1]) > 24, "stable-palette output should still resemble the source");

        var frames = Parse(file);
        int steady = 0;
        for (int i = 1; i < frames.Count; i++)
        {
            if (frames[i].Lct.Length == frames[0].Lct.Length) { steady++; }
        }
        Assert.Equal(frames.Count - 1, steady); // the palette size (and so the transparent index) never jumps
    }

    // ---- 2. Dither modes ----

    [Theory]
    [InlineData(GifDitherMode.None)]
    [InlineData(GifDitherMode.Ordered)]
    [InlineData(GifDitherMode.FloydSteinberg)]
    [InlineData(GifDitherMode.SierraLite)]
    public void DitherModes_ProduceValidStreams(GifDitherMode mode)
    {
        var seq = new List<byte[]>();
        for (int f = 0; f < 4; f++) { seq.Add(GradientFrame(80, 48, f)); }
        var options = new GifEncoderOptions(ChannelTolerance: 2, MaxPaletteColors: 32, DitherMode: mode, DitherStrength: 0.8);
        var (file, canvases) = Encode(80, 48, seq, options);
        Assert.Equal(4, canvases.Count);
        Assert.Equal(0x3B, file[^1]);
        Assert.True(Psnr(canvases[^1], seq[^1]) > 20);
    }

    [Fact]
    public void ErrorDiffusion_BeatsOrderedDither_OnBlurredGradientPsnr()
    {
        var seq = new List<byte[]>();
        for (int f = 0; f < 4; f++) { seq.Add(GradientFrame(128, 96, f)); }
        double ordered = 0, sierra = 0, floyd = 0;
        int orderedBytes = 0, sierraBytes = 0;
        foreach (var (mode, strength) in new[] { (GifDitherMode.Ordered, 1.0), (GifDitherMode.SierraLite, 0.8), (GifDitherMode.FloydSteinberg, 0.8) })
        {
            var options = new GifEncoderOptions(ChannelTolerance: 0, PaletteReuseErrorThreshold: 0, MaxPaletteColors: 32, DitherMode: mode, DitherStrength: strength);
            var (file, canvases) = Encode(128, 96, seq, options);
            double p = BlurredPsnr(canvases[^1], seq[^1], 128, 96);
            if (mode == GifDitherMode.Ordered) { ordered = p; orderedBytes = file.Length; }
            else if (mode == GifDitherMode.SierraLite) { sierra = p; sierraBytes = file.Length; }
            else { floyd = p; }
        }
        Assert.True(sierra > ordered, $"SierraLite {sierra:F2} dB vs Ordered {ordered:F2} dB");
        Assert.True(floyd > ordered, $"FloydSteinberg {floyd:F2} dB vs Ordered {ordered:F2} dB");
        // Size guard behind the Max/Quality default: diffusion costs bytes on gradients but stays bounded.
        Assert.True(sierraBytes < orderedBytes * 2.5, $"Sierra {sierraBytes} B vs Ordered {orderedBytes} B");
    }

    [Theory]
    [InlineData(GifDitherMode.FloydSteinberg)]
    [InlineData(GifDitherMode.SierraLite)]
    public void ErrorDiffusion_NeverPaintsUnchangedPixels(GifDitherMode mode)
    {
        const int w = 96, h = 64;
        var first = GradientFrame(w, h, 0);
        var second = (byte[])first.Clone();
        // Two changed pixels far apart: everything between them in the bounding box must stay transparent.
        foreach (var (x, y) in new[] { (10, 10), (80, 40) })
        {
            int o = (y * w + x) * 4;
            second[o] = 0; second[o + 1] = 0; second[o + 2] = 255;
        }
        var options = new GifEncoderOptions(ChannelTolerance: 0, PaletteReuseErrorThreshold: 0, MaxPaletteColors: 32, DitherMode: mode, DitherStrength: 1.0);
        var (_, canvases) = Encode(w, h, new[] { first, second }, options);
        Assert.Equal(2, canvases.Count);

        int differing = 0;
        for (int i = 0; i < canvases[0].Length; i += 4)
        {
            if (canvases[0][i] != canvases[1][i] || canvases[0][i + 1] != canvases[1][i + 1] || canvases[0][i + 2] != canvases[1][i + 2])
            {
                differing++;
            }
        }
        Assert.InRange(differing, 1, 2); // only the two changed pixels may differ from the first canvas
    }

    // ---- 3. Loop count ----

    [Fact]
    public void LoopCount_DefaultIsForever_AndHeaderIsUnchanged()
    {
        var seq = new List<byte[]> { GradientFrame(16, 16, 0) };
        var (def, _) = Encode(16, 16, seq, new GifEncoderOptions());
        var (three, _) = Encode(16, 16, seq, new GifEncoderOptions(LoopCount: 3));

        // NETSCAPE2.0 block starts at 13: 21 FF 0B "NETSCAPE2.0" 03 01 lo hi 00
        Assert.Equal(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 }, def[27..32]);
        Assert.Equal(new byte[] { 0x03, 0x01, 0x03, 0x00, 0x00 }, three[27..32]);
        Assert.Equal(def[..29], three[..29]);
    }

    [Fact]
    public void LoopCount_IsWrittenLittleEndian()
    {
        var seq = new List<byte[]> { GradientFrame(16, 16, 0) };
        var (file, _) = Encode(16, 16, seq, new GifEncoderOptions(LoopCount: 0x1234));
        Assert.Equal(0x34, file[29]);
        Assert.Equal(0x12, file[30]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    public void LoopCount_OutOfRange_Throws(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions(LoopCount: value));
    }

    // ---- 4. Max colours ----

    [Theory]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(255)]
    public void MaxPaletteColors_IsHonouredByEveryPaletteMode(int max)
    {
        var seq = new List<byte[]>();
        for (int f = 0; f < 4; f++) { seq.Add(GradientFrame(64, 48, f)); }
        foreach (bool stable in new[] { false, true })
        {
            var options = new GifEncoderOptions(ChannelTolerance: 0, PaletteReuseErrorThreshold: 0, MaxPaletteColors: max,
                DitherMode: GifDitherMode.SierraLite, DitherStrength: 0.8, StablePalette: stable);
            var (file, _) = Encode(64, 48, seq, options);
            foreach (var f in Parse(file))
            {
                // Physical LCT = opaque colours + the reserved transparent slot, rounded up to a power of two.
                int entries = f.Lct.Length / 3;
                Assert.True(entries <= Math.Max(2, NextPow2(max + 1)), $"LCT {entries} entries for max {max} (stable {stable})");
            }
        }
    }

    private static int NextPow2(int n)
    {
        int p = 2;
        while (p < n) { p <<= 1; }
        return p;
    }

    // ---- 5. Downscale ----

    [Theory]
    [InlineData(1920, 1080, 1.0, 640, 640, 360)]
    [InlineData(1000, 500, 0.5, 800, 500, 250)]   // scale already narrower than the cap
    [InlineData(1000, 500, 1.0, 0, 1000, 500)]    // no scale, no cap
    [InlineData(801, 401, 1.0, 400, 400, 200)]
    [InlineData(300, 200, 1.0, 640, 300, 200)]    // a cap never upscales
    public void ResolveCanvas_ComputesEvenSizes(int sw, int sh, double scale, int cap, int expectedW, int expectedH)
    {
        GifRegionDownsample.ResolveCanvas(sw, sh, scale, cap, out int dw, out int dh);
        Assert.Equal(expectedW, dw);
        Assert.Equal(expectedH, dh);
    }

    [Fact]
    public void AreaDownsample_NonIntegerFactor_WeightsEdgePixelsByCoverage()
    {
        // 3 source pixels (B = 0, 90, 180) into 2: footprints are 1.5 wide.
        var src = new byte[3 * 4];
        src[0] = 0; src[4] = 90; src[8] = 180;
        for (int i = 0; i < 3; i++) { src[i * 4 + 3] = 255; }
        var dst = new byte[2 * 4];
        GifRegionDownsample.AreaDownsample(src, 3, 1, dst, 2, 1);
        Assert.Equal(30, dst[0]);   // (0*1 + 90*0.5) / 1.5
        Assert.Equal(150, dst[4]);  // (90*0.5 + 180*1) / 1.5
        Assert.Equal(255, dst[3]);
    }

    [Fact]
    public void AreaDownsample_IntegerFactor_MatchesBoxAverage_AndKeepsFlatColourExact()
    {
        var src = new byte[8 * 8 * 4];
        for (int i = 0; i < src.Length; i += 4) { src[i] = 200; src[i + 1] = 100; src[i + 2] = 7; src[i + 3] = 255; }
        var dst = new byte[4 * 4 * 4];
        GifRegionDownsample.AreaDownsample(src, 8, 8, dst, 4, 4);
        for (int i = 0; i < dst.Length; i += 4)
        {
            Assert.Equal(200, dst[i]);
            Assert.Equal(100, dst[i + 1]);
            Assert.Equal(7, dst[i + 2]);
        }
    }

    [Fact]
    public void MaxWidth_Validation()
    {
        Assert.Equal(0, new GifEncoderOptions().MaxWidth);
        Assert.Equal(640, new GifEncoderOptions(MaxWidth: 640).MaxWidth);
        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions(MaxWidth: 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions(DitherStrength: 1.5));
    }
}
