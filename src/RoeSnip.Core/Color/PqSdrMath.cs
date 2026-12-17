using System;

namespace RoeSnip.Core.Color;

/// <summary>Float reference of the Linux recording shader (DmaBufGl tone-map pass): PQ BT.2020 half
/// RGBA -> linear BT.709 with 1.0 = SDR white (203 nits) -> the <see cref="ToneMapper"/> shoulder ->
/// sRGB -> 8 bit. Same operations in the same order as the GLSL, so a test can pin the shader's math
/// to <see cref="ToneMapper.MapToSdr"/> (within 1 LSB: the CPU path rounds scRGB to half first).
/// The whole-frame pass-through decision needs the frame max, which the GPU gets from a reduction
/// pass; <see cref="ToneMapper.ComputeCurveParams"/> then yields the same knee/peak/pass-through.</summary>
public static class PqSdrMath
{
    /// <summary>PQ EOTF of one channel, in SDR-white units (nits / 203). NaN and negatives read 0.</summary>
    public static float PqToSdrUnits(float e)
    {
        if (!(e > 0f)) return 0f;
        if (e > 1f) e = 1f;
        float p = MathF.Pow(e, (float)(1.0 / PqBt2020.M2));
        float num = MathF.Max(p - (float)PqBt2020.C1, 0f);
        float den = (float)PqBt2020.C2 - (float)PqBt2020.C3 * p;
        return 10000f * MathF.Pow(num / den, (float)(1.0 / PqBt2020.M1)) / (float)PqBt2020.ReferenceWhiteNits;
    }

    /// <summary>Encoded PQ BT.2020 channels to linear BT.709, 1.0 = SDR white, negatives clamped to 0.</summary>
    public static void ToLinear(float er, float eg, float eb, out float r, out float g, out float b)
    {
        float lr = PqToSdrUnits(er), lg = PqToSdrUnits(eg), lb = PqToSdrUnits(eb);
        r = MathF.Max(PqBt2020.M00 * lr + PqBt2020.M01 * lg + PqBt2020.M02 * lb, 0f);
        g = MathF.Max(PqBt2020.M10 * lr + PqBt2020.M11 * lg + PqBt2020.M12 * lb, 0f);
        b = MathF.Max(PqBt2020.M20 * lr + PqBt2020.M21 * lg + PqBt2020.M22 * lb, 0f);
    }

    /// <summary>The tone-map step for one pixel at (x, y) of the output region.</summary>
    public static void ToBytes(float r, float g, float b, int x, int y, float knee, float peak, bool passThrough,
        out byte outR, out byte outG, out byte outB)
    {
        float pixelMax = MathF.Max(r, MathF.Max(g, b));
        float dither = 0f;
        if (!passThrough && pixelMax > knee)
        {
            float t = (MathF.Min(pixelMax, peak) - knee) / (peak - knee);
            float h00 = 2 * t * t * t - 3 * t * t + 1;
            float h10 = t * t * t - 2 * t * t + t;
            float h01 = -2 * t * t * t + 3 * t * t;
            float factor = (h00 * knee + h10 * (peak - knee) + h01) / pixelMax;
            r *= factor;
            g *= factor;
            b *= factor;
            dither = Dither.Offset01(x, y);
        }
        outR = Quantize(r, dither);
        outG = Quantize(g, dither);
        outB = Quantize(b, dither);
    }

    private static byte Quantize(float linear, float dither) =>
        ColorMath.QuantizeRoundNearest(ColorMath.SrgbEncode(Math.Clamp(linear, 0f, 1f)) + dither);
}
