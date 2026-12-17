namespace RoeSnip.Core.Recording;

/// <summary>Quality (1 best .. 51 worst, the H.264 QP scale) mappings for encoders with no
/// constant-quality mode of their own.</summary>
public static class Mp4QualityBitrate
{
    /// <summary>The take's size-tier bitrate scaled by the QP rule of thumb (+6 QP halves the
    /// bits). Quality 20 returns the tier bitrate itself. Clamped to [500 kbps, 200 Mbps].</summary>
    public static long Estimate(RecordingOptions options, long tierBitrateBps)
        => Estimate(options.Quality, tierBitrateBps);

    public static long Estimate(int quality, long tierBitrateBps)
    {
        int q = Math.Clamp(quality, 1, 51);
        double scaled = tierBitrateBps * Math.Pow(2.0, (20 - q) / 6.0);
        return Math.Clamp((long)scaled, 500_000L, 200_000_000L);
    }

    /// <summary>The bitrate an encoder without a quality mode should aim for: the explicit rate in
    /// Bitrate mode, the quality-derived one in ConstantQuality mode, else the tier's.</summary>
    public static long Effective(RecordingOptions options, long tierBitrateBps) => options.RateControl switch
    {
        Mp4RateControl.Bitrate => options.BitrateKbps * 1000L,
        Mp4RateControl.ConstantQuality => Estimate(options, tierBitrateBps),
        _ => tierBitrateBps,
    };

    /// <summary>Media Foundation CODECAPI_AVEncCommonQuality (0..100, higher is better) for a
    /// Quality of 1..51: 1 -> 100, 51 -> 0.</summary>
    public static int ToMediaFoundationQuality(int quality)
    {
        int q = Math.Clamp(quality, 1, 51);
        return (int)Math.Round((51 - q) * 100.0 / 50.0);
    }

    /// <summary>The nearest AAC bytes/second Media Foundation's encoder accepts
    /// (12000, 16000, 20000, 24000 = 96, 128, 160, 192 kbit/s) for an AAC kbit/s target.</summary>
    public static int NearestMfAacBytesPerSecond(int audioBitrateKbps)
    {
        int bytes = audioBitrateKbps * 125;
        int best = MfAacBytesPerSecond[0];
        foreach (int v in MfAacBytesPerSecond)
        {
            if (Math.Abs(v - bytes) < Math.Abs(best - bytes)) best = v;
        }
        return best;
    }

    public static readonly int[] MfAacBytesPerSecond = { 12000, 16000, 20000, 24000 };
}
