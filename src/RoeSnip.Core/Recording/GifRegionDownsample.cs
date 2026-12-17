using System;

namespace RoeSnip.Core.Recording;

/// <summary>The GIF Compact/Minimal size-tier downscale math, ported verbatim from the WPF app's
/// RecordingController (ScaledCanvasDimension ~2358, BoxDownsampleGifFrame ~2379) - extracted to Core
/// so it is unit-testable directly rather than only observable through a live encoder, matching this
/// item's other pure-math extractions (RecordingSchedule, RawFrameEquality).</summary>
public static class GifRegionDownsample
{
    /// <summary>Floors a RenderScale-scaled dimension to the nearest even number, minimum 2 -
    /// scaling an already-even selection dimension can still land on an odd number (e.g. 802 -> 401
    /// at 0.5, or 402 -> 301 at 0.75), and GifEncoder.Create has no tolerance for odd canvas
    /// dimensions any more than the unscaled path does.</summary>
    public static int ScaledCanvasDimension(int fullSize, double scale)
    {
        int scaled = (int)(fullSize * scale);
        return Math.Max(2, scaled - (scaled % 2));
    }

    /// <summary>Output canvas for a source of <paramref name="srcWidth"/> x <paramref name="srcHeight"/>:
    /// <paramref name="renderScale"/> first (even sides, at least 2, via
    /// <see cref="ScaledCanvasDimension"/>), then, when <paramref name="maxWidth"/> is above 0 and the
    /// width is still wider, shrunk to that width (floored to even) keeping the aspect ratio. Never
    /// upscales; with scale 1 and no cap the source size is returned unchanged.</summary>
    public static void ResolveCanvas(int srcWidth, int srcHeight, double renderScale, int maxWidth, out int dstWidth, out int dstHeight)
    {
        dstWidth = srcWidth;
        dstHeight = srcHeight;
        if (renderScale < 1.0)
        {
            dstWidth = ScaledCanvasDimension(srcWidth, renderScale);
            dstHeight = ScaledCanvasDimension(srcHeight, renderScale);
        }
        if (maxWidth > 0 && dstWidth > maxWidth)
        {
            // Integer math for the cap so an exact fit (1920 -> 640) never loses a pixel to a
            // floating-point scale of 0.33333.
            int cappedWidth = Math.Max(2, maxWidth - (maxWidth % 2));
            int h = (int)Math.Round((double)dstHeight * cappedWidth / dstWidth);
            dstHeight = Math.Max(2, h - (h % 2));
            dstWidth = cappedWidth;
        }
    }

    /// <summary>Area-weighted downsample to any smaller size: each destination pixel is the exact
    /// coverage-weighted average of the source pixels its footprint overlaps (fractional edge weights),
    /// so an integer factor equals a plain box filter and a non-integer one has no snapped-edge
    /// shimmer between frames. Rounds to nearest. Alloc-free (caller-owned <paramref name="dst"/>);
    /// destination must not be larger than the source on either axis.</summary>
    public static void AreaDownsample(byte[] src, int srcWidth, int srcHeight, byte[] dst, int dstWidth, int dstHeight)
    {
        double stepX = (double)srcWidth / dstWidth;
        double stepY = (double)srcHeight / dstHeight;
        for (int dy = 0; dy < dstHeight; dy++)
        {
            double y0 = dy * stepY, y1 = y0 + stepY;
            int sy0 = (int)y0;
            int sy1 = Math.Min(srcHeight, (int)Math.Ceiling(y1 - 1e-9));
            for (int dx = 0; dx < dstWidth; dx++)
            {
                double x0 = dx * stepX, x1 = x0 + stepX;
                int sx0 = (int)x0;
                int sx1 = Math.Min(srcWidth, (int)Math.Ceiling(x1 - 1e-9));

                double sumB = 0, sumG = 0, sumR = 0, sumW = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    double wy = Math.Min(sy + 1, y1) - Math.Max(sy, y0);
                    int rowOffset = sy * srcWidth * 4;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        double w = wy * (Math.Min(sx + 1, x1) - Math.Max(sx, x0));
                        int so = rowOffset + sx * 4;
                        sumB += w * src[so];
                        sumG += w * src[so + 1];
                        sumR += w * src[so + 2];
                        sumW += w;
                    }
                }

                int doff = (dy * dstWidth + dx) * 4;
                dst[doff] = (byte)(sumB / sumW + 0.5);
                dst[doff + 1] = (byte)(sumG / sumW + 0.5);
                dst[doff + 2] = (byte)(sumR / sumW + 0.5);
                dst[doff + 3] = 255;
            }
        }
    }

    /// <summary>Box-filter downsample of a tone-mapped BGRA8 buffer into a smaller, caller-owned
    /// destination buffer (GIF downscaled render, Compact 0.75 / Minimal 0.5 -
    /// <see cref="RoeSnip.Core.Recording.Gif.GifEncoderOptions.RenderScale"/>). Each destination
    /// pixel averages the axis-aligned source rect that maps to it under uniform (srcSize/dstSize)
    /// scaling - at 0.5 that rect is always a plain 2x2 block; at 0.75 (non-integer ratio) the
    /// integer-floored boundaries produce a repeating 1,1,2-pixel rect pattern per axis, i.e. an
    /// integer-snapped area average in which every source pixel contributes wholly to exactly one
    /// destination pixel (no fractional edge weights - a deliberate approximation of the exact
    /// fractional-coverage box filter, accepted because the per-pixel weight error is at most one
    /// source pixel's worth). Alloc-free: <paramref name="dst"/> is the caller's reused scratch
    /// buffer, never allocated here (LOH-avoidance - see RecordingController's own encoder-loop
    /// buffer-reuse discipline).</summary>
    public static void BoxDownsample(byte[] src, int srcWidth, int srcHeight, byte[] dst, int dstWidth, int dstHeight)
    {
        for (int dy = 0; dy < dstHeight; dy++)
        {
            int sy0 = dy * srcHeight / dstHeight;
            int sy1 = Math.Min(srcHeight, Math.Max(sy0 + 1, (dy + 1) * srcHeight / dstHeight));
            for (int dx = 0; dx < dstWidth; dx++)
            {
                int sx0 = dx * srcWidth / dstWidth;
                int sx1 = Math.Min(srcWidth, Math.Max(sx0 + 1, (dx + 1) * srcWidth / dstWidth));

                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    int rowOffset = sy * srcWidth * 4;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        int so = rowOffset + sx * 4;
                        sumB += src[so];
                        sumG += src[so + 1];
                        sumR += src[so + 2];
                        count++;
                    }
                }

                int doff = (dy * dstWidth + dx) * 4;
                dst[doff] = (byte)(sumB / count);
                dst[doff + 1] = (byte)(sumG / count);
                dst[doff + 2] = (byte)(sumR / count);
                dst[doff + 3] = 255;
            }
        }
    }
}
