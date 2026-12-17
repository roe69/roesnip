namespace RoeSnip.Core.Recording;

/// <summary>How the MP4 encoder spends bits. Auto = the size tier's bitrate (Mp4BitrateEstimator).</summary>
public enum Mp4RateControl { Auto, ConstantQuality, Bitrate }

/// <summary>Which H.264 encoder to prefer. Auto = hardware when one works, else software.</summary>
public enum Mp4EncoderChoice { Auto, Hardware, Software }

/// <summary>GIF dithering. Ordered = 4x4 Bayer; the diffusion modes spread the error to neighbours.</summary>
public enum GifDitherMode { Auto, None, Ordered, FloydSteinberg, SierraLite }

/// <summary>Advanced recording options from Settings, resolved once per take and handed to the
/// encoders. Every field has a neutral value that keeps today's behaviour, so an encoder that does
/// not support a knob ignores it. Callers pass <see cref="Clamped"/> values.</summary>
public sealed record RecordingOptions
{
    public static readonly RecordingOptions Default = new();

    // ---------- MP4 ----------
    public Mp4RateControl RateControl { get; init; } = Mp4RateControl.Auto;
    /// <summary>ConstantQuality target, 1 (best) .. 51 (worst), H.264 QP/CRF scale.</summary>
    public int Quality { get; init; } = 20;
    /// <summary>Bitrate target in kbit/s when <see cref="RateControl"/> is Bitrate.</summary>
    public int BitrateKbps { get; init; } = 16000;
    public Mp4EncoderChoice Encoder { get; init; } = Mp4EncoderChoice.Auto;
    /// <summary>Seconds between keyframes (GOP length = fps * this).</summary>
    public double KeyframeSeconds { get; init; } = 2.0;
    /// <summary>AAC bitrate in kbit/s.</summary>
    public int AudioBitrateKbps { get; init; } = 160;

    // ---------- Both formats ----------
    /// <summary>Output size as a percentage of the region, 10..100 (even dimensions enforced by the caller).</summary>
    public int ScalePercent { get; init; } = 100;
    /// <summary>Draw the mouse pointer into the recording.</summary>
    public bool ShowCursor { get; init; } = true;
    /// <summary>Seconds of countdown after Record before the take starts, 0 = none.</summary>
    public int CountdownSeconds { get; init; } = 0;
    /// <summary>Stop the take automatically after this many seconds, 0 = no limit.</summary>
    public int MaxDurationSeconds { get; init; } = 0;

    // ---------- GIF ----------
    /// <summary>Palette size cap, 2..256; 0 = the size tier's own.</summary>
    public int GifColors { get; init; } = 0;
    public GifDitherMode GifDither { get; init; } = GifDitherMode.Auto;
    /// <summary>Dither strength 0..100 for the diffusion modes.</summary>
    public int GifDitherStrength { get; init; } = 80;
    /// <summary>NETSCAPE loop count, 0 = forever.</summary>
    public int GifLoopCount { get; init; } = 0;

    public int GopFrames(int fps) => Math.Max(1, (int)Math.Round(fps * KeyframeSeconds));

    /// <summary>Output dimensions for a region, scaled and rounded down to even numbers (H.264 and
    /// the GIF encoder both need even sizes), never below 2x2.</summary>
    public (int Width, int Height) ScaledSize(int width, int height)
    {
        if (ScalePercent >= 100)
        {
            return (width & ~1, height & ~1);
        }
        int w = Math.Max(2, (int)(width * (long)ScalePercent / 100) & ~1);
        int h = Math.Max(2, (int)(height * (long)ScalePercent / 100) & ~1);
        return (w, h);
    }

    /// <summary>Clamps every field into its valid range.</summary>
    public RecordingOptions Clamped() => this with
    {
        Quality = Math.Clamp(Quality, 1, 51),
        BitrateKbps = Math.Clamp(BitrateKbps, 250, 200_000),
        KeyframeSeconds = double.IsFinite(KeyframeSeconds) ? Math.Clamp(KeyframeSeconds, 0.1, 30) : 2.0,
        AudioBitrateKbps = Math.Clamp(AudioBitrateKbps, 64, 320),
        ScalePercent = Math.Clamp(ScalePercent, 10, 100),
        CountdownSeconds = Math.Clamp(CountdownSeconds, 0, 30),
        MaxDurationSeconds = Math.Clamp(MaxDurationSeconds, 0, 24 * 3600),
        GifColors = GifColors == 0 ? 0 : Math.Clamp(GifColors, 2, 256),
        GifDitherStrength = Math.Clamp(GifDitherStrength, 0, 100),
        GifLoopCount = Math.Clamp(GifLoopCount, 0, 65535),
    };
}
