using System;
using System.Collections.Generic;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>Core port of the WPF app's SpanningCanvasCompositorTests plus the parts only the port
/// has (opaque-black gaps, slide-in-place, the composited frame's stamp).</summary>
public class SpanningCanvasCompositorTests
{
    // A (0,0)-(1000,500) and B to its right (1000,0)-(2000,500); different SDR white so the same
    // scRGB input tone-maps differently on each.
    private static MonitorInfo DisplayA => new(
        Index: 0, DeviceName: "A", BackendKey: "1", BoundsPx: new RectPhysical(0, 0, 1000, 500),
        DpiX: 96, DpiY: 96, Scale: 1.0, AdvancedColorActive: true,
        SdrWhiteNits: 200.0, MaxLuminanceNits: 1000.0, IsPrimary: true);

    private static MonitorInfo DisplayB => new(
        Index: 1, DeviceName: "B", BackendKey: "2", BoundsPx: new RectPhysical(1000, 0, 2000, 500),
        DpiX: 96, DpiY: 96, Scale: 1.0, AdvancedColorActive: true,
        SdrWhiteNits: 400.0, MaxLuminanceNits: 1000.0, IsPrimary: false);

    // C sits below A only, so a selection over A, B and below them has a gap under B.
    private static MonitorInfo DisplayC => new(
        Index: 2, DeviceName: "C", BackendKey: "3", BoundsPx: new RectPhysical(0, 500, 1000, 1000),
        DpiX: 96, DpiY: 96, Scale: 1.0, AdvancedColorActive: false,
        SdrWhiteNits: 240.0, MaxLuminanceNits: 240.0, IsPrimary: false);

    private static IReadOnlyList<MonitorInfo> TwoMonitors => new[] { DisplayA, DisplayB };

    private static readonly ToneMapOptions FixedOpts = new(Knee: 0.90, PeakOverride: 2.0);

    private static CapturedFrame SolidFp16(int width, int height, MonitorInfo monitor, float v)
    {
        int stride = width * 8;
        var pixels = new byte[stride * height];
        ushort c = BitConverter.HalfToUInt16Bits((Half)v);
        ushort one = BitConverter.HalfToUInt16Bits((Half)1.0f);
        for (int o = 0; o < pixels.Length; o += 8)
        {
            BitConverter.TryWriteBytes(pixels.AsSpan(o, 2), c);
            BitConverter.TryWriteBytes(pixels.AsSpan(o + 2, 2), c);
            BitConverter.TryWriteBytes(pixels.AsSpan(o + 4, 2), c);
            BitConverter.TryWriteBytes(pixels.AsSpan(o + 6, 2), one);
        }
        return new CapturedFrame(FrameFormat.Fp16ScRgb, width, height, stride, pixels, monitor, monitor.SdrWhiteNits / 80.0);
    }

    private static CapturedFrame SolidBgra(int width, int height, MonitorInfo monitor, byte b, byte g, byte r)
    {
        var pixels = new byte[width * 4 * height];
        for (int o = 0; o < pixels.Length; o += 4)
        {
            pixels[o] = b;
            pixels[o + 1] = g;
            pixels[o + 2] = r;
            pixels[o + 3] = 255;
        }
        return new CapturedFrame(FrameFormat.Bgra8Srgb, width, height, width * 4, pixels, monitor, 1.0);
    }

    private static byte[] Pixel(byte[] canvas, int canvasWidth, int x, int y)
    {
        int o = (y * canvasWidth + x) * 4;
        return new[] { canvas[o], canvas[o + 1], canvas[o + 2], canvas[o + 3] };
    }

    [Fact]
    public void BuildSlots_TwoMonitorSpan_SplitsAtTheSeam()
    {
        var selection = RectPhysical.FromSize(700, 100, 800, 300);
        var slots = SpanningCanvasCompositor.BuildSlots(selection, TwoMonitors, _ => FixedOpts);

        Assert.Equal(2, slots.Length);
        Assert.Equal("A", slots[0].Monitor.DeviceName);
        Assert.Equal(new RectPhysical(0, 0, 300, 300), slots[0].CanvasSubRect);
        Assert.Equal(new RectPhysical(700, 100, 1000, 400), slots[0].MonitorRelativeCrop);
        Assert.Equal("B", slots[1].Monitor.DeviceName);
        Assert.Equal(new RectPhysical(300, 0, 800, 300), slots[1].CanvasSubRect);
        Assert.Equal(new RectPhysical(0, 100, 500, 400), slots[1].MonitorRelativeCrop);
    }

    [Fact]
    public void BuildSlots_OneMonitor_IsOneWholeCanvasSlot()
    {
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(100, 100, 400, 300), TwoMonitors, _ => FixedOpts);
        Assert.Single(slots);
        Assert.Equal(new RectPhysical(0, 0, 400, 300), slots[0].CanvasSubRect);
    }

    [Fact]
    public void BuildSlots_UsesEachMonitorsOwnToneMap()
    {
        var a = new ToneMapOptions(Knee: 0.80, PeakOverride: 3.0);
        var b = new ToneMapOptions(Knee: 0.95, PeakOverride: 6.0);
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(700, 100, 800, 300), TwoMonitors,
            m => m.DeviceName == "A" ? a : b);
        Assert.Equal(a, slots[0].ToneMap);
        Assert.Equal(b, slots[1].ToneMap);
    }

    [Fact]
    public void CompositeSlot_TheSeamIsReproducedNotBlended()
    {
        var selection = RectPhysical.FromSize(700, 0, 800, 300);
        var slots = SpanningCanvasCompositor.BuildSlots(selection, TwoMonitors, _ => FixedOpts);
        var frameA = SolidFp16(300, 300, DisplayA, 0.5f);
        var frameB = SolidFp16(500, 300, DisplayB, 0.5f);
        var expectedA = SdrImage.FromCapturedFrame(frameA, FixedOpts);
        var expectedB = SdrImage.FromCapturedFrame(frameB, FixedOpts);
        Assert.NotEqual(expectedA.Pixels[0], expectedB.Pixels[0]);

        var canvas = SpanningCanvasCompositor.CreateCanvas(selection.Width, selection.Height);
        byte[]? scratchA = null, scratchB = null;
        SpanningCanvasCompositor.CompositeSlot(canvas, selection.Width, selection.Height, slots[0], frameA, ref scratchA);
        SpanningCanvasCompositor.CompositeSlot(canvas, selection.Width, selection.Height, slots[1], frameB, ref scratchB);

        Assert.Equal(Pixel(expectedA.Pixels, 300, 299, 0), Pixel(canvas, selection.Width, 299, 0));
        Assert.Equal(Pixel(expectedB.Pixels, 500, 0, 0), Pixel(canvas, selection.Width, 300, 0));
    }

    [Fact]
    public void CompositeSlot_NullFrame_LeavesTheSubRectAndAllocatesNothing()
    {
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(0, 0, 400, 300), new[] { DisplayA }, _ => FixedOpts);
        var canvas = SpanningCanvasCompositor.CreateCanvas(400, 300);
        canvas[0] = 0x42;
        byte[]? scratch = null;
        SpanningCanvasCompositor.CompositeSlot(canvas, 400, 300, slots[0], frame: null, ref scratch);
        Assert.Equal(0x42, canvas[0]);
        Assert.Null(scratch);
    }

    [Fact]
    public void CompositeSlot_WholeCanvasSlot_WritesStraightIntoTheCanvas()
    {
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(0, 0, 200, 150), new[] { DisplayA }, _ => FixedOpts);
        var frame = SolidFp16(200, 150, DisplayA, 0.25f);
        var expected = SdrImage.FromCapturedFrame(frame, FixedOpts);
        var canvas = SpanningCanvasCompositor.CreateCanvas(200, 150);
        byte[]? scratch = null;
        SpanningCanvasCompositor.CompositeSlot(canvas, 200, 150, slots[0], frame, ref scratch);
        Assert.Null(scratch);
        Assert.Equal(expected.Pixels, canvas);
    }

    [Fact]
    public void CompositeSlot_ReusesTheSlotScratchAcrossFrames()
    {
        var selection = RectPhysical.FromSize(700, 0, 800, 300);
        var slots = SpanningCanvasCompositor.BuildSlots(selection, TwoMonitors, _ => FixedOpts);
        var canvas = SpanningCanvasCompositor.CreateCanvas(800, 300);
        byte[]? scratch = null;
        SpanningCanvasCompositor.CompositeSlot(canvas, 800, 300, slots[0], SolidBgra(300, 300, DisplayA, 1, 2, 3), ref scratch);
        var first = scratch;
        SpanningCanvasCompositor.CompositeSlot(canvas, 800, 300, slots[0], SolidBgra(300, 300, DisplayA, 4, 5, 6), ref scratch);
        Assert.Same(first, scratch);
        Assert.Equal(new byte[] { 4, 5, 6, 255 }, Pixel(canvas, 800, 10, 10));
    }

    [Fact]
    public void CreateCanvas_IsOpaqueBlack()
    {
        var canvas = SpanningCanvasCompositor.CreateCanvas(3, 2);
        for (int i = 0; i < canvas.Length; i += 4)
        {
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, canvas[i..(i + 4)]);
        }
    }

    [Fact]
    public void FillGaps_PaintsOnlyUncoveredPixelsOpaqueBlack()
    {
        // 1200x600 from (400,200): A covers canvas (0,0)-(600,300), B (600,0)-(1200,300),
        // C (0,300)-(600,600); (600,300)-(1200,600) is in no monitor.
        var monitors = new[] { DisplayA, DisplayB, DisplayC };
        var selection = RectPhysical.FromSize(400, 200, 1200, 600);
        var slots = SpanningCanvasCompositor.BuildSlots(selection, monitors, _ => FixedOpts);
        Assert.Equal(3, slots.Length);

        var canvas = new byte[1200 * 4 * 600];
        Array.Fill(canvas, (byte)7);
        SpanningCanvasCompositor.FillGaps(canvas, 1200, 600, slots);

        Assert.Equal(new byte[] { 7, 7, 7, 7 }, Pixel(canvas, 1200, 0, 0));
        Assert.Equal(new byte[] { 7, 7, 7, 7 }, Pixel(canvas, 1200, 1199, 299));
        Assert.Equal(new byte[] { 7, 7, 7, 7 }, Pixel(canvas, 1200, 599, 599));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(canvas, 1200, 600, 300));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(canvas, 1200, 1199, 599));
    }

    [Fact]
    public void TrySlide_SameCropSizes_SlidesTheCrops()
    {
        // Vertical move while straddling a vertical seam keeps both crop sizes.
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(700, 100, 800, 300), TwoMonitors, _ => FixedOpts);
        var slid = SpanningCanvasCompositor.TrySlide(RectPhysical.FromSize(700, 150, 800, 300), slots);
        Assert.NotNull(slid);
        Assert.Equal(new RectPhysical(700, 150, 1000, 450), slid![0].MonitorRelativeCrop);
        Assert.Equal(new RectPhysical(0, 150, 500, 450), slid[1].MonitorRelativeCrop);
        Assert.Equal(slots[1].CanvasSubRect, slid[1].CanvasSubRect);
    }

    [Fact]
    public void TrySlide_MoveAcrossTheSeam_NeedsNewSources()
    {
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(700, 100, 800, 300), TwoMonitors, _ => FixedOpts);
        Assert.Null(SpanningCanvasCompositor.TrySlide(RectPhysical.FromSize(750, 100, 800, 300), slots));
    }

    [Fact]
    public void SameMonitorSet_ComparesByPosition()
    {
        var slots = SpanningCanvasCompositor.BuildSlots(RectPhysical.FromSize(700, 100, 800, 300), TwoMonitors, _ => FixedOpts);
        Assert.True(SpanningCanvasCompositor.SameMonitorSet(new[] { DisplayA, DisplayB }, slots));
        Assert.False(SpanningCanvasCompositor.SameMonitorSet(new[] { DisplayA }, slots));
        Assert.False(SpanningCanvasCompositor.SameMonitorSet(new[] { DisplayB, DisplayA }, slots));
    }

    [Fact]
    public void StampFor_UsesTheNewestCropTime_NotTheTick()
    {
        Assert.Equal(900 - 100, SpanningCanvasCompositor.StampFor(900, 1000, 100, long.MinValue));
    }

    [Fact]
    public void StampFor_NoCropTimeOrOneFromTheFuture_IsNow()
    {
        Assert.Equal(1000, SpanningCanvasCompositor.StampFor(0, 1000, 0, long.MinValue));
        Assert.Equal(1000, SpanningCanvasCompositor.StampFor(1200, 1000, 0, long.MinValue));
    }

    [Fact]
    public void StampFor_StaysStrictlyIncreasing()
    {
        // Monitor B's newest crop is older than A's previous one: still after the last frame.
        Assert.Equal(951, SpanningCanvasCompositor.StampFor(940, 1000, 0, 950));
    }
}
