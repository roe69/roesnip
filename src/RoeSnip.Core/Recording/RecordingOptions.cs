namespace RoeSnip.Core.Recording;

/// <summary>How the MP4 encoder spends bits. Auto = the size tier's bitrate (Mp4BitrateEstimator).</summary>
public enum Mp4RateControl { Auto, ConstantQuality, Bitrate }

/// <summary>Which H.264 encoder to prefer. Auto = hardware when one works, else software.</summary>
public enum Mp4EncoderChoice { Auto, Hardware, Software }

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
    /// <summary>Blend the frames of a source faster than the recording (<see cref="MotionBlendClock"/>)
    /// instead of dropping them.</summary>
    public bool SmoothMotion { get; init; } = true;
    /// <summary>Seconds of countdown after Record before the take starts, 0 = none.</summary>
    public int CountdownSeconds { get; init; } = 0;
    /// <summary>Stop the take automatically after this many seconds, 0 = no limit.</summary>
    public int MaxDurationSeconds { get; init; } = 0;

    // ---------- GIF ----------
    /// <summary>Palette size cap, 2..256; 0 = the size tier's own.</summary>
    public int GifColors { get; init; } = 0;
    /// <summary>null = Auto: the size tier's own dither.</summary>
    public Gif.GifDitherMode? GifDither { get; init; } = null;
    /// <summary>Dither strength 0..100 for the diffusion modes.</summary>
    public int GifDitherStrength { get; init; } = 80;
    /// <summary>NETSCAPE loop count, 0 = forever.</summary>
    public int GifLoopCount { get; init; } = 0;

    /// <summary>Builds the take's options from the persisted settings fields (strings parse
    /// fail-safe to the neutral value), clamped.</summary>
    public static RecordingOptions FromSettings(IRecordingOptionSettings s) => new RecordingOptions
    {
        RateControl = ParseEnum(s.RecRateControl, Mp4RateControl.Auto),
        Quality = s.RecQuality,
        BitrateKbps = s.RecBitrateKbps,
        Encoder = ParseEnum(s.RecEncoder, Mp4EncoderChoice.Auto),
        KeyframeSeconds = s.RecKeyframeSeconds,
        AudioBitrateKbps = s.RecAudioBitrateKbps,
        ScalePercent = s.RecScalePercent,
        ShowCursor = s.RecShowCursor,
        SmoothMotion = s.RecSmoothMotion,
        CountdownSeconds = s.RecCountdownSeconds,
        MaxDurationSeconds = s.RecMaxDurationSeconds,
        GifColors = s.RecGifColors,
        GifDither = Enum.TryParse(s.RecGifDither, true, out Gif.GifDitherMode d) && Enum.IsDefined(d) ? d : null,
        GifDitherStrength = s.RecGifDitherStrength,
        GifLoopCount = s.RecGifLoopCount,
    }.Clamped();

    private static T ParseEnum<T>(string? text, T fallback) where T : struct, Enum =>
        Enum.TryParse(text, true, out T v) && Enum.IsDefined(v) ? v : fallback;

    /// <summary>The take's GIF encoder options on top of a size tier's: colours, dither, strength
    /// and loop count override the tier only when the user set them (Auto / 0 keep the tier's).
    /// Scale is applied by the caller's downsample, not here.</summary>
    public Gif.GifEncoderOptions ApplyToGif(Gif.GifEncoderOptions tier)
    {
        var o = tier;
        if (GifColors > 0) o = o with { MaxPaletteColors = Math.Min(255, GifColors) };
        if (GifDither is { } mode)
        {
            o = o with { DitherMode = mode, DitherStrength = GifDitherStrength / 100.0 };
        }
        return o with { LoopCount = GifLoopCount };
    }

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

/// <summary>The persisted Recording settings, implemented by both apps' settings records so
/// <see cref="RecordingOptions.FromSettings"/> reads either. Enums are stored as their names.</summary>
public interface IRecordingOptionSettings
{
    string RecRateControl { get; }
    int RecQuality { get; }
    int RecBitrateKbps { get; }
    string RecEncoder { get; }
    double RecKeyframeSeconds { get; }
    int RecAudioBitrateKbps { get; }
    int RecScalePercent { get; }
    bool RecShowCursor { get; }
    bool RecSmoothMotion { get; }
    int RecCountdownSeconds { get; }
    int RecMaxDurationSeconds { get; }
    int RecGifColors { get; }
    string RecGifDither { get; }
    int RecGifDitherStrength { get; }
    int RecGifLoopCount { get; }
}
