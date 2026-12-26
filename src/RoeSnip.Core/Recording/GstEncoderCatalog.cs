namespace RoeSnip.Core.Recording;

/// <summary>What the installed GStreamer element supports, queried at run time (the old nvcodec and
/// the new nvcuda encoders name their rate-control values differently).</summary>
public interface IGstElementInfo
{
    bool HasProperty(string name);
    bool HasEnumNick(string property, string nick);
}

/// <summary>One GStreamer encoder element candidate and how to configure it. Hardware marks the
/// GPU encoders; HighProfile marks the elements whose output can be forced to H.264 High with a
/// capsfilter after them.</summary>
public sealed record GstEncoderCandidate(
    string Element,
    Func<long, string> PropertiesForBitrateBps,
    bool Hardware = false,
    bool HighProfile = false,
    bool Hevc = false,
    Func<RecordingOptions, long, int, IGstElementInfo?, string>? OptionProperties = null)
{
    /// <summary>The element plus its properties, ready to drop into a gst_parse_launch string.</summary>
    public string Describe(long bitrateBps) => (Element + " " + PropertiesForBitrateBps(bitrateBps)).TrimEnd();

    /// <summary>The element configured for a take: rate control, quality, keyframe interval.
    /// <paramref name="tierBitrateBps"/> is the size tier's bitrate, used for RateControl.Auto.
    /// A null <paramref name="info"/> assumes every property exists (tests).</summary>
    public string Describe(RecordingOptions options, long tierBitrateBps, int fps, IGstElementInfo? info)
        => OptionProperties is null
            ? Describe(tierBitrateBps)
            : (Element + " " + OptionProperties(options, tierBitrateBps, fps, info)).TrimEnd();

    /// <summary>Capsfilter placed after the encoder (also in the probe), or empty.</summary>
    public string Parser => Hevc ? "h265parse" : "h264parse";

    /// <summary>Raw caps in front of the encoder. HEVC is pinned to 8 bits: left alone the converter picks
    /// 10, which many players refuse.</summary>
    public string InputCaps => GstEncoderCatalog.OutputColorimetryCaps + (Hevc ? ",format=NV12" : "");

    public string ProfileCaps => HighProfile ? GstEncoderCatalog.HighProfileCaps : "";
}

/// <summary>Probe orders for the Linux GStreamer MP4 path. Hardware first (NVENC, then VA-API in its
/// new and legacy plugins), then software. Bitrate units differ per element: nvh264enc, vah264enc,
/// vaapih264enc and x264enc take kbit/s, openh264enc and every audio encoder here take bit/s.</summary>
public static class GstEncoderCatalog
{
    public const string HighProfileCaps = "video/x-h264,profile=high";

    /// <summary>Tags the stream BT.709 (what players assume for HD; the input is sRGB full range
    /// and videoconvert applies the BT.709 matrix).</summary>
    public const string InputColorimetry = "sRGB";
    public const string OutputColorimetryCaps = "video/x-raw,colorimetry=bt709";

    public static readonly IReadOnlyList<GstEncoderCandidate> H264 = new[]
    {
        new GstEncoderCandidate("nvh264enc", bps => $"bitrate={Kbps(bps)}", true, true, false, Nvenc),
        new GstEncoderCandidate("vah264enc", bps => $"bitrate={Kbps(bps)}", true, true, false, VaEnc),
        new GstEncoderCandidate("vaapih264enc", bps => $"bitrate={Kbps(bps)}", true, true, false, VaapiEnc),
        new GstEncoderCandidate("x264enc", bps => $"bitrate={Kbps(bps)} speed-preset=veryfast", false, true, false, X264),
        new GstEncoderCandidate("openh264enc", bps => $"rate-control=bitrate bitrate={bps}", false, false, false, OpenH264),
    };

    /// <summary>GPU HEVC encoders, only for a region no H.264 encoder on the GPU takes (over 4096 px).</summary>
    public static readonly IReadOnlyList<GstEncoderCandidate> Hevc = new[]
    {
        new GstEncoderCandidate("nvh265enc", bps => $"bitrate={Kbps(bps)}", true, false, true, Nvenc),
        new GstEncoderCandidate("vah265enc", bps => $"bitrate={Kbps(bps)}", true, false, true, VaEnc),
    };

    /// <summary>AAC first (what the Windows MP4s carry); Opus in MP4 is the last resort when no AAC
    /// encoder is installed (stock Ubuntu ships none without the ffmpeg/fdk packages).</summary>
    public static readonly IReadOnlyList<GstEncoderCandidate> Audio = new[]
    {
        new GstEncoderCandidate("fdkaacenc", bps => $"bitrate={bps}"),
        new GstEncoderCandidate("avenc_aac", bps => $"bitrate={bps}"),
        new GstEncoderCandidate("voaacenc", bps => $"bitrate={bps}"),
        new GstEncoderCandidate("faac", bps => $"bitrate={bps}"),
        new GstEncoderCandidate("opusenc", bps => $"bitrate={bps}"),
    };

    /// <summary>The candidates whose element exists, in probe order.</summary>
    public static IReadOnlyList<GstEncoderCandidate> Available(
        IReadOnlyList<GstEncoderCandidate> order, Func<string, bool> elementExists)
        => order.Where(c => elementExists(c.Element)).ToArray();

    /// <summary>The candidates the encoder choice allows. Hardware = GPU encoders only (the caller
    /// falls back to software when none works); Software = x264enc / openh264enc only.</summary>
    public static IReadOnlyList<GstEncoderCandidate> ForChoice(
        IReadOnlyList<GstEncoderCandidate> available, Mp4EncoderChoice choice)
        => choice switch
        {
            Mp4EncoderChoice.Hardware => available.Where(c => c.Hardware).ToArray(),
            Mp4EncoderChoice.Software => available.Where(c => !c.Hardware).ToArray(),
            _ => available,
        };

    /// <summary>Target bitrate for the options: the explicit rate in Bitrate mode, else the tier's.</summary>
    public static long TargetBitrateBps(RecordingOptions o, long tierBitrateBps)
        => o.RateControl == Mp4RateControl.Bitrate ? o.BitrateKbps * 1000L : tierBitrateBps;

    private static long Kbps(long bps) => Math.Max(1, (bps + 500) / 1000);

    private static bool Has(IGstElementInfo? info, string prop) => info is null || info.HasProperty(prop);

    private static string? Nick(IGstElementInfo? info, string prop, params string[] nicks)
    {
        if (info is null) return nicks[0];
        if (!info.HasProperty(prop)) return null;
        foreach (var n in nicks)
        {
            if (info.HasEnumNick(prop, n)) return n;
        }
        return null;
    }

    private static string Join(params string?[] parts) => string.Join(' ', parts.Where(p => !string.IsNullOrEmpty(p)));

    private static string If(IGstElementInfo? info, string prop, object value)
        => Has(info, prop) ? $"{prop}={value}" : "";

    private static bool Cq(RecordingOptions o) => o.RateControl == Mp4RateControl.ConstantQuality;

    private static string Nvenc(RecordingOptions o, long tier, int fps, IGstElementInfo? info)
    {
        string gop = If(info, "gop-size", o.GopFrames(fps));
        string? rc = Cq(o) ? Nick(info, "rc-mode", "constqp", "cqp") : null;
        if (rc is not null && Has(info, "qp-const"))
        {
            return Join($"rc-mode={rc}", $"qp-const={o.Quality}", gop);
        }
        return Join($"bitrate={Kbps(TargetBitrateBps(o, Cq(o) ? Mp4QualityBitrate.Estimate(o, tier) : tier))}", gop);
    }

    private static string VaEnc(RecordingOptions o, long tier, int fps, IGstElementInfo? info)
    {
        string gop = If(info, "key-int-max", o.GopFrames(fps));
        string? rc = Cq(o) ? Nick(info, "rate-control", "cqp") : null;
        if (rc is not null && Has(info, "qpi") && Has(info, "qpp"))
        {
            return Join($"rate-control={rc}", $"qpi={o.Quality}", $"qpp={o.Quality}", gop);
        }
        return Join($"bitrate={Kbps(TargetBitrateBps(o, Cq(o) ? Mp4QualityBitrate.Estimate(o, tier) : tier))}", gop);
    }

    private static string VaapiEnc(RecordingOptions o, long tier, int fps, IGstElementInfo? info)
    {
        string gop = If(info, "keyframe-period", o.GopFrames(fps));
        string? rc = Cq(o) ? Nick(info, "rate-control", "cqp") : null;
        if (rc is not null && Has(info, "init-qp"))
        {
            return Join($"rate-control={rc}", $"init-qp={o.Quality}", gop);
        }
        return Join($"bitrate={Kbps(TargetBitrateBps(o, Cq(o) ? Mp4QualityBitrate.Estimate(o, tier) : tier))}", gop);
    }

    private static string X264(RecordingOptions o, long tier, int fps, IGstElementInfo? info)
    {
        string gop = If(info, "key-int-max", o.GopFrames(fps));
        if (Cq(o) && Has(info, "quantizer") && Nick(info, "pass", "quant") is string pass)
        {
            // x264enc caps the quantizer at 50.
            return Join($"pass={pass}", $"quantizer={Math.Min(o.Quality, 50)}", "speed-preset=veryfast", gop);
        }
        return Join($"bitrate={Kbps(TargetBitrateBps(o, Cq(o) ? Mp4QualityBitrate.Estimate(o, tier) : tier))}", "speed-preset=veryfast", gop);
    }

    private static string OpenH264(RecordingOptions o, long tier, int fps, IGstElementInfo? info)
    {
        // openh264enc has no constant-quality mode that is safe across versions: Quality maps to a bitrate.
        long bps = TargetBitrateBps(o, Cq(o) ? Mp4QualityBitrate.Estimate(o, tier) : tier);
        return Join("rate-control=bitrate", $"bitrate={bps}", If(info, "gop-size", o.GopFrames(fps)));
    }
}
