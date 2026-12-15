using System;
using System.Collections.Generic;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;
using RoeSnip.Core.Imaging;

namespace RoeSnip.Core.Recording;

/// <summary>Canvas side of a spanning recording (a selection over several monitors, one region
/// source per monitor): each monitor's crop is tone-mapped with that monitor's own fixed options
/// into its own sub-rect of one BGRA8 canvas (tight rows). The seam between two sub-rects is not
/// blended. Pixels no monitor covers (gaps in the desktop layout) are opaque black. Portable copy
/// of the WPF app's RoeSnip.Recording.SpanningCanvasCompositor (its MonitorInfo carries an
/// HMONITOR, this one does not). Nothing here allocates per frame: the canvas and every slot's
/// scratch are sized once and reused.</summary>
public static class SpanningCanvasCompositor
{
    /// <summary>One intersected monitor's part of the take. <see cref="MonitorRelativeCrop"/> is
    /// what that monitor's region source crops; <see cref="CanvasSubRect"/> is where it lands in the
    /// canvas ((0,0) = the selection's top-left).</summary>
    public readonly record struct MonitorSlot(
        MonitorInfo Monitor,
        RectPhysical MonitorRelativeCrop,
        RectPhysical CanvasSubRect,
        ToneMapOptions ToneMap);

    /// <summary>One slot per monitor <paramref name="selectionAbs"/> overlaps, in
    /// <see cref="MultiMonitorRecording.IntersectingMonitors"/> order (Index-sorted, stable across
    /// rebuilds - <see cref="SameMonitorSet"/> compares by position).</summary>
    public static MonitorSlot[] BuildSlots(
        RectPhysical selectionAbs, IReadOnlyList<MonitorInfo> monitors, Func<MonitorInfo, ToneMapOptions> toneMapFor)
    {
        var intersecting = MultiMonitorRecording.IntersectingMonitors(selectionAbs, monitors);
        var slots = new MonitorSlot[intersecting.Count];
        for (int i = 0; i < slots.Length; i++)
        {
            var monitor = intersecting[i];
            var cropAbs = MultiMonitorRecording.Intersect(selectionAbs, monitor.BoundsPx);
            slots[i] = new MonitorSlot(monitor, MultiMonitorRecording.ToMonitorRelative(cropAbs, monitor),
                CanvasRect(cropAbs, selectionAbs), toneMapFor(monitor));
        }
        return slots;
    }

    private static RectPhysical CanvasRect(RectPhysical cropAbs, RectPhysical selectionAbs) => new(
        cropAbs.Left - selectionAbs.Left, cropAbs.Top - selectionAbs.Top,
        cropAbs.Right - selectionAbs.Left, cropAbs.Bottom - selectionAbs.Top);

    /// <summary>True when <paramref name="intersecting"/> names the same monitors, in the same order,
    /// as <paramref name="slots"/>.</summary>
    public static bool SameMonitorSet(IReadOnlyList<MonitorInfo> intersecting, IReadOnlyList<MonitorSlot> slots)
    {
        if (intersecting.Count != slots.Count)
        {
            return false;
        }
        for (int i = 0; i < slots.Count; i++)
        {
            if (intersecting[i].DeviceName != slots[i].Monitor.DeviceName)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>A move that keeps every slot's crop size: the slots with their crops slid (the
    /// sources only need SetOrigin). Null when any crop would change size (a move along the axis a
    /// seam crosses) - that needs new sources.</summary>
    public static MonitorSlot[]? TrySlide(RectPhysical selectionAbs, IReadOnlyList<MonitorSlot> slots)
    {
        var slid = new MonitorSlot[slots.Count];
        for (int i = 0; i < slots.Count; i++)
        {
            var monitor = slots[i].Monitor;
            var cropAbs = MultiMonitorRecording.Intersect(selectionAbs, monitor.BoundsPx);
            if (cropAbs.Width != slots[i].MonitorRelativeCrop.Width || cropAbs.Height != slots[i].MonitorRelativeCrop.Height)
            {
                return null;
            }
            slid[i] = slots[i] with
            {
                MonitorRelativeCrop = MultiMonitorRecording.ToMonitorRelative(cropAbs, monitor),
                CanvasSubRect = CanvasRect(cropAbs, selectionAbs),
            };
        }
        return slid;
    }

    /// <summary>A canvas of opaque black (B=G=R=0, A=255).</summary>
    public static byte[] CreateCanvas(int width, int height)
    {
        var canvas = new byte[width * 4 * height];
        FillOpaqueBlack(canvas, 0, canvas.Length);
        return canvas;
    }

    /// <summary>Paints every canvas pixel no slot covers opaque black - after the slots moved, so
    /// a gap never keeps an old monitor's pixels. No allocation.</summary>
    public static void FillGaps(byte[] canvas, int canvasWidth, int canvasHeight, IReadOnlyList<MonitorSlot> slots)
    {
        int stride = canvasWidth * 4;
        for (int y = 0; y < canvasHeight; y++)
        {
            int x = 0;
            while (x < canvasWidth)
            {
                // Skip covered runs; fill up to the next slot that starts on this row.
                int coveredTo = CoveredUntil(slots, x, y);
                if (coveredTo > x)
                {
                    x = coveredTo;
                    continue;
                }
                int next = canvasWidth;
                for (int i = 0; i < slots.Count; i++)
                {
                    var r = slots[i].CanvasSubRect;
                    if (y >= r.Top && y < r.Bottom && r.Left > x && r.Left < next)
                    {
                        next = r.Left;
                    }
                }
                FillOpaqueBlack(canvas, y * stride + x * 4, (next - x) * 4);
                x = next;
            }
        }
    }

    private static int CoveredUntil(IReadOnlyList<MonitorSlot> slots, int x, int y)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            var r = slots[i].CanvasSubRect;
            if (y >= r.Top && y < r.Bottom && x >= r.Left && x < r.Right)
            {
                return r.Right;
            }
        }
        return x;
    }

    private static void FillOpaqueBlack(byte[] canvas, int offset, int length)
    {
        var span = canvas.AsSpan(offset, length);
        span.Clear();
        for (int i = 3; i < span.Length; i += 4)
        {
            span[i] = 255;
        }
    }

    /// <summary>Tone-maps <paramref name="frame"/> into <paramref name="slot"/>'s sub-rect of the
    /// canvas. A null frame changes nothing (that monitor had nothing new; its sub-rect keeps its last
    /// pixels). <paramref name="scratch"/> is the slot's own reused buffer; it stays unused when the
    /// slot is the whole canvas (one monitor), which tone-maps straight into the canvas.</summary>
    public static void CompositeSlot(
        byte[] canvas, int canvasWidth, int canvasHeight,
        in MonitorSlot slot, CapturedFrame? frame, ref byte[]? scratch)
    {
        if (frame is null)
        {
            return;
        }

        var sub = slot.CanvasSubRect;
        if (sub.Left == 0 && sub.Top == 0 && sub.Width == canvasWidth && sub.Height == canvasHeight)
        {
            SdrImage.FromCapturedFrame(frame, slot.ToneMap, canvas);
            return;
        }

        int w = sub.Width, h = sub.Height;
        if (scratch is null || scratch.Length != w * 4 * h)
        {
            scratch = new byte[w * 4 * h];
        }
        var sdr = SdrImage.FromCapturedFrame(frame, slot.ToneMap, scratch);
        int rowBytes = sdr.Width * 4;
        int canvasStride = canvasWidth * 4;
        for (int y = 0; y < sdr.Height; y++)
        {
            Buffer.BlockCopy(sdr.Pixels, y * sdr.Stride, canvas, (sub.Top + y) * canvasStride + sub.Left * 4, rowBytes);
        }
    }

    /// <summary>The composited frame's pause-adjusted time: the newest contributing crop's presented
    /// time (each monitor has its own presentation clock), never past <paramref name="now"/>, minus
    /// <paramref name="pausedTicks"/>, and strictly after <paramref name="lastStamp"/> (long.MinValue
    /// = none yet). 0 for <paramref name="newestCropTicks"/> means no crop reported a time: stamped
    /// now.</summary>
    public static long StampFor(long newestCropTicks, long now, long pausedTicks, long lastStamp)
    {
        long stamp = (newestCropTicks > 0 && newestCropTicks <= now ? newestCropTicks : now) - pausedTicks;
        return lastStamp != long.MinValue && stamp <= lastStamp ? lastStamp + 1 : stamp;
    }
}
