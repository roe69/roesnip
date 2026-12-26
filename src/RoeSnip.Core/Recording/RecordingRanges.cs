using System;
using System.Collections.Generic;
using System.Linq;

namespace RoeSnip.Core.Recording;

/// <summary>The stops of the recording panel's frame-rate slider: every rate up to 60, then the common
/// monitor and video rates, so 1-360 fits a short slider. Settings and the automation pipe take any
/// whole number in between.</summary>
public static class FpsSteps
{
    private static readonly int[] s_above60 =
    {
        65, 70, 72, 75, 80, 85, 90, 95, 100, 110, 120, 130, 144, 150, 160, 165, 170, 180, 200, 220, 240, 260, 280, 300, 330, 360,
    };

    public static IReadOnlyList<int> Between(int min, int max)
        => Enumerable.Range(min, Math.Max(1, Math.Min(max, 60) - min + 1)).Concat(s_above60.Where(f => f <= max)).ToArray();

    /// <summary>Index of the stop nearest <paramref name="fps"/>.</summary>
    public static int IndexOf(IReadOnlyList<int> steps, int fps)
    {
        int best = 0;
        for (int i = 1; i < steps.Count; i++)
        {
            if (Math.Abs(steps[i] - fps) < Math.Abs(steps[best] - fps)) best = i;
        }
        return best;
    }
}

/// <summary>What fits every H.264 encoder (level 5.2). A larger region is recorded with HEVC or in
/// software where that works, else scaled down to this instead of failing.</summary>
public static class H264Limits
{
    public const int MaxWidth = 4096, MaxHeight = 2304;

    /// <summary>The largest even size of the same shape that fits; false when it fits already.</summary>
    public static bool NeedsFit(int width, int height, out int fitWidth, out int fitHeight)
    {
        double scale = Math.Min(1.0, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
        fitWidth = Math.Max(2, (int)(width * scale) & ~1);
        fitHeight = Math.Max(2, (int)(height * scale) & ~1);
        return scale < 1.0;
    }
}
