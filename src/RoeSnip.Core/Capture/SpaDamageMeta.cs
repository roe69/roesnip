using System;
using System.Buffers.Binary;
using RoeSnip.Core.Recording;

namespace RoeSnip.Core.Capture;

/// <summary>SPA_META_VideoDamage (spa/buffer/meta.h): an array of spa_meta_region
/// {i32 x, i32 y, u32 width, u32 height}, 16 bytes each, ended by an entry with a zero size or by the
/// meta's end. Mutter fills it with the damage accumulated since the previous buffer it queued (its
/// extents when there are more rectangles than entries), in stream buffer pixels; no entries = no
/// damage.</summary>
public static class SpaDamageMeta
{
    public const uint MetaType = 3;
    public const int RegionSize = 16;
    /// <summary>Entries asked for: mutter's own maximum (NUM_DAMAGED_RECTS).</summary>
    public const int MaxRegions = 32;

    /// <summary>Changed when any damage rectangle (scaled by <paramref name="sx"/>/<paramref name="sy"/>
    /// into the watched rect's pixels) overlaps the watched rect, else Unchanged.</summary>
    public static RegionChange Classify(ReadOnlySpan<byte> regions, int left, int top, int width, int height,
        double sx = 1.0, double sy = 1.0)
    {
        long right = (long)left + width, bottom = (long)top + height;
        for (int at = 0; at + RegionSize <= regions.Length; at += RegionSize)
        {
            int x = BinaryPrimitives.ReadInt32LittleEndian(regions[at..]);
            int y = BinaryPrimitives.ReadInt32LittleEndian(regions[(at + 4)..]);
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(regions[(at + 8)..]);
            uint h = BinaryPrimitives.ReadUInt32LittleEndian(regions[(at + 12)..]);
            if (w == 0 || h == 0) break;
            double x0 = x * sx, y0 = y * sy, x1 = (x + (double)w) * sx, y1 = (y + (double)h) * sy;
            if (x0 < right && x1 > left && y0 < bottom && y1 > top) return RegionChange.Changed;
        }
        return RegionChange.Unchanged;
    }
}
