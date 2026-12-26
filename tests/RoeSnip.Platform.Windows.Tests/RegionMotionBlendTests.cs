using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using RoeSnip.Core.Recording;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace RoeSnip.Platform.Windows.Tests;

/// <summary>The Direct3D motion blend on the software device: a source with one bright column that
/// moves a pixel per frame, next to still colours.</summary>
public class RegionMotionBlendTests
{
    private const int W = 256, H = 8, Pad = 3;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_150_fps_source_recorded_at_50_moves_evenly_and_keeps_still_colours(bool hdr)
    {
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, new[] { FeatureLevel.Level_11_0 },
            out ID3D11Device? device).CheckError();
        using var d = device!;
        var context = d.ImmediateContext;
        Format format = hdr ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;
        int bpp = hdr ? 8 : 4;
        using var source = d.CreateTexture2D(Desc(format, W + Pad, H + Pad, ResourceUsage.Default, BindFlags.ShaderResource, CpuAccessFlags.None));
        using var staging = d.CreateTexture2D(Desc(format, W, H, ResourceUsage.Staging, BindFlags.None, CpuAccessFlags.Read));
        var outputs = new List<(long Stamp, double Centre, byte[] Still)>();

        unsafe double[] Row(int y)
        {
            var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            var row = new double[W];
            byte* p = (byte*)mapped.DataPointer + y * mapped.RowPitch;
            for (int x = 0; x < W; x++) row[x] = hdr ? (double)((Half*)p)[x * 4 + 1] : Decode(p[x * 4 + 1]);
            context.Unmap(staging, 0);
            return row;
        }

        unsafe byte[] Still()
        {
            var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            var bytes = new byte[W * bpp];
            Marshal.Copy(mapped.DataPointer + (int)(7 * mapped.RowPitch), bytes, 0, bytes.Length);
            context.Unmap(staging, 0);
            return bytes;
        }

        using var blend = new RegionMotionBlend(d, W, H, 50, (texture, stamp) =>
        {
            context.CopyResource(staging, texture);
            double[] row = Row(1);
            double sum = row.Sum();
            outputs.Add((stamp, row.Select((v, x) => v * x).Sum() / sum, Still()));
        });
        var schedule = new PresentedFrameSchedule(50, Stopwatch.Frequency);
        var box = new Box(Pad, Pad, 0, Pad + W, Pad + H, 1);
        byte[] picture = new byte[(W + Pad) * (H + Pad) * bpp];
        long now = 0;
        for (int i = 0; i < 200; i++)
        {
            now = 1_000_000 + i * Stopwatch.Frequency / 150;
            Paint(picture, 20 + i, bpp, hdr);
            context.UpdateSubresource(picture, source, 0, (uint)((W + Pad) * bpp), 0);
            schedule.Observe(now, now);
            if (!blend.Frame(source, box, now, now, ref schedule) && schedule.IsDue(now, now)) schedule.Accept(now, now);
        }
        Assert.True(blend.Running);
        for (int i = 0; i < 40; i++) blend.Tick(now += Stopwatch.Frequency / 50, ref schedule);
        Assert.False(blend.Running);

        Assert.InRange(outputs.Count, 60, 68);
        Assert.Equal(219, outputs[^1].Centre, 1); // the last picture is written, unblended
        for (int i = 1; i < outputs.Count - 4; i++)
        {
            Assert.InRange(outputs[i].Stamp - outputs[i - 1].Stamp, Stopwatch.Frequency / 50 - 1, Stopwatch.Frequency / 50 + 1);
            Assert.InRange(outputs[i].Centre - outputs[i - 1].Centre, 2.9, 3.1);
        }
        byte[] still = picture.AsSpan(((7 + Pad) * (W + Pad) + Pad) * bpp, W * bpp).ToArray();
        foreach (var o in outputs)
        {
            if (!hdr)
            {
                Assert.Equal(still, o.Still);
                continue;
            }
            var a = MemoryMarshal.Cast<byte, Half>(still);
            var b = MemoryMarshal.Cast<byte, Half>(o.Still);
            for (int i = 0; i < a.Length; i++) Assert.InRange((double)b[i], (double)a[i] * 0.99 - 1e-4, (double)a[i] * 1.01 + 1e-4);
        }
    }

    private static double Decode(byte v)
    {
        double e = v / 255.0;
        return e <= 0.04045 ? e / 12.92 : Math.Pow((e + 0.055) / 1.055, 2.4);
    }

    /// <summary>Rows 0-3: the moving column on black. Rows 4-7: still colours (HDR: up to 12x white).</summary>
    private static void Paint(byte[] picture, int column, int bpp, bool hdr)
    {
        for (int y = 0; y < H + Pad; y++)
        {
            for (int x = 0; x < W + Pad; x++)
            {
                int at = (y * (W + Pad) + x) * bpp;
                for (int c = 0; c < 4; c++)
                {
                    int level = c == 3 ? 255 : y - Pad < 4 ? (x - Pad == column ? 255 : 0) : (x * (c + 1)) & 255;
                    if (!hdr) picture[at + c] = (byte)level;
                    else MemoryMarshal.Write(picture.AsSpan(at + c * 2), (Half)(c == 3 ? 1 : level / 255.0 * 12));
                }
            }
        }
    }

    private static Texture2DDescription Desc(Format format, int w, int h, ResourceUsage usage, BindFlags bind, CpuAccessFlags cpu) => new()
    {
        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = format,
        SampleDescription = new SampleDescription(1, 0), Usage = usage, BindFlags = bind, CPUAccessFlags = cpu,
    };
}
