using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;
using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>The Linux recording path: the shader math (PqSdrMath) against ToneMapper, the frame buffer
/// pool and the per-take pump line.</summary>
public class RecordingGpuPathTests
{
    private const int W = 64;

    private static ushort Bits(float v) => BitConverter.HalfToUInt16Bits((Half)v);

    private static (float R, float G, float B)[] Sweep(bool withHighlight)
    {
        var px = new List<(float, float, float)>();
        // 0.5806 = SDR white (203 nits); 0.45 keeps the tinted pixels under it after the gamut matrix.
        float top = withHighlight ? 0.75f : 0.45f;
        for (int i = 0; i < 64; i++)
        {
            float e = top * i / 63f;
            px.Add((e, e, e));
            px.Add((e, e * 0.5f, 0f));
            px.Add((0f, e, e * 0.3f));
        }
        if (withHighlight) px.Add((0.75f, 0.74f, 0.7f));
        while (px.Count % W != 0) px.Add((0.1f, 0.2f, 0.3f));
        return px.ToArray();
    }

    private static void Compare(bool withHighlight, int tolerance)
    {
        var px = Sweep(withHighlight);
        int h = px.Length / W;
        var raw = new byte[px.Length * 8];
        for (int i = 0; i < px.Length; i++)
        {
            BitConverter.GetBytes(Bits(px[i].R)).CopyTo(raw, i * 8);
            BitConverter.GetBytes(Bits(px[i].G)).CopyTo(raw, i * 8 + 2);
            BitConverter.GetBytes(Bits(px[i].B)).CopyTo(raw, i * 8 + 4);
        }
        var monitor = new MonitorInfo(0, "t", "t", new RectPhysical(0, 0, W, h), 96, 96, 1.0, true, 203.0, 1000.0, false);
        var opts = new ToneMapOptions(0.90, 1000.0 / 203.0, 1e-3);
        using var frame = PqBt2020.CreateFrame(raw, W * 8, W, h, monitor, 1000.0);
        var cpu = ToneMapper.MapToSdr(frame, opts, new byte[W * h * 4]).Pixels;

        var lin = new (float R, float G, float B)[px.Length];
        float max = 0f;
        for (int i = 0; i < px.Length; i++)
        {
            // The shader reads the half-rounded value the stream holds.
            PqSdrMath.ToLinear((float)(Half)px[i].R, (float)(Half)px[i].G, (float)(Half)px[i].B,
                out lin[i].R, out lin[i].G, out lin[i].B);
            max = MathF.Max(max, MathF.Max(lin[i].R, MathF.Max(lin[i].G, lin[i].B)));
        }
        var (knee, peak, pass) = ToneMapper.ComputeCurveParams(max, opts, frame.Monitor);
        Assert.Equal(!withHighlight, pass);
        for (int i = 0; i < px.Length; i++)
        {
            PqSdrMath.ToBytes(lin[i].R, lin[i].G, lin[i].B, i % W, i / W, (float)knee, (float)peak, pass,
                out byte r, out byte g, out byte b);
            Assert.InRange(Math.Abs(r - cpu[i * 4 + 2]), 0, tolerance);
            Assert.InRange(Math.Abs(g - cpu[i * 4 + 1]), 0, tolerance);
            Assert.InRange(Math.Abs(b - cpu[i * 4]), 0, tolerance);
        }
    }

    [Fact]
    public void ShaderMathMatchesToneMapperOnAnSdrFrame() => Compare(withHighlight: false, tolerance: 1);

    [Fact]
    public void ShaderMathMatchesToneMapperWithHdrHighlights() => Compare(withHighlight: true, tolerance: 1);

    [Fact]
    public void PoolReusesAReturnedBufferOnly()
    {
        var pool = new FrameBufferPool(16);
        var a = pool.Rent();
        var b = pool.Rent();
        Assert.NotSame(a, b);
        pool.Return(a);
        Assert.Same(a, pool.Rent());
        pool.Return(new byte[8]); // wrong size is dropped
        Assert.NotSame(b, pool.Rent());
    }

    [Fact]
    public void FrameReturnsItsBufferOnceOnDispose()
    {
        var pool = new FrameBufferPool(4);
        var buf = pool.Rent();
        var monitor = new MonitorInfo(0, "t", "t", new RectPhysical(0, 0, 1, 1), 96, 96, 1.0, false, 80.0, 0.0, false);
        var frame = new CapturedFrame(FrameFormat.Bgra8Srgb, 1, 1, 4, buf, monitor, 1.0, pool.Return);
        frame.Dispose();
        frame.Dispose();
        Assert.Same(buf, pool.Rent());
        Assert.NotSame(buf, pool.Rent());
    }

    [Fact]
    public void PumpSummaryHasTheDocumentedShape()
    {
        var stats = new RecordingPumpStats();
        stats.Add(2.0, 1.0, 3.0);
        stats.Add(4.0, 1.0, 5.0);
        Assert.Equal("recording pump: 2 frame(s), readback avg/max 3.0/4.0 ms, convert avg/max 1.0/1.0 ms, " +
            "total avg/max 4.0/5.0 ms, 7 dropped by the channel", stats.Summary(7));
    }
}
