using System.Text.Json.Nodes;
using RoeSnip.Core.Recording.Gif;

namespace RoeSnip.Core.Recording;

/// <summary>Automation-pipe form of <see cref="RecordingOptions"/>: the `state` reply's "recording"
/// object and the fields of the `recopts` command (same camelCase names both ways).</summary>
public static class RecordingOptionsJson
{
    public static JsonObject ToJson(RecordingOptions o) => new()
    {
        ["rateControl"] = o.RateControl.ToString(),
        ["quality"] = o.Quality,
        ["bitrateKbps"] = o.BitrateKbps,
        ["encoder"] = o.Encoder.ToString(),
        ["keyframeSeconds"] = o.KeyframeSeconds,
        ["audioBitrateKbps"] = o.AudioBitrateKbps,
        ["scalePercent"] = o.ScalePercent,
        ["showCursor"] = o.ShowCursor,
        ["smoothMotion"] = o.SmoothMotion,
        ["countdownSeconds"] = o.CountdownSeconds,
        ["maxDurationSeconds"] = o.MaxDurationSeconds,
        ["gifColors"] = o.GifColors,
        ["gifDither"] = o.GifDither?.ToString() ?? "Auto",
        ["gifDitherStrength"] = o.GifDitherStrength,
        ["gifLoopCount"] = o.GifLoopCount,
    };

    /// <summary>Applies the fields present in <paramref name="request"/> over <paramref name="current"/>
    /// (clamped, like the Settings window's save). Returns an error text, or null on success.</summary>
    public static string? Apply(JsonObject request, RecordingOptions current, out RecordingOptions result)
    {
        result = current;
        var o = current;
        foreach (var (key, node) in request)
        {
            if (key == "cmd" || node is null) continue;
            switch (key)
            {
                case "rateControl":
                    if (!TryEnum(node, out Mp4RateControl rc)) return Bad(key, "Auto|ConstantQuality|Bitrate");
                    o = o with { RateControl = rc };
                    break;
                case "encoder":
                    if (!TryEnum(node, out Mp4EncoderChoice ec)) return Bad(key, "Auto|Hardware|Software");
                    o = o with { Encoder = ec };
                    break;
                case "gifDither":
                    if (node.ToString().Equals("Auto", StringComparison.OrdinalIgnoreCase))
                    {
                        o = o with { GifDither = null };
                    }
                    else if (TryEnum(node, out GifDitherMode dm))
                    {
                        o = o with { GifDither = dm };
                    }
                    else
                    {
                        return Bad(key, "Auto|None|Ordered|FloydSteinberg|SierraLite");
                    }
                    break;
                case "showCursor":
                    if (node is not JsonValue bv || !bv.TryGetValue(out bool show)) return Bad(key, "true|false");
                    o = o with { ShowCursor = show };
                    break;
                case "smoothMotion":
                    if (node is not JsonValue sv || !sv.TryGetValue(out bool smooth)) return Bad(key, "true|false");
                    o = o with { SmoothMotion = smooth };
                    break;
                case "keyframeSeconds":
                    if (!TryNumber(node, out double ks)) return Bad(key, "a number");
                    o = o with { KeyframeSeconds = ks };
                    break;
                case "quality": if (!TryInt(node, out int q)) return Bad(key, "a whole number"); o = o with { Quality = q }; break;
                case "bitrateKbps": if (!TryInt(node, out int br)) return Bad(key, "a whole number"); o = o with { BitrateKbps = br }; break;
                case "audioBitrateKbps": if (!TryInt(node, out int ab)) return Bad(key, "a whole number"); o = o with { AudioBitrateKbps = ab }; break;
                case "scalePercent": if (!TryInt(node, out int sp)) return Bad(key, "a whole number"); o = o with { ScalePercent = sp }; break;
                case "countdownSeconds": if (!TryInt(node, out int cd)) return Bad(key, "a whole number"); o = o with { CountdownSeconds = cd }; break;
                case "maxDurationSeconds": if (!TryInt(node, out int md)) return Bad(key, "a whole number"); o = o with { MaxDurationSeconds = md }; break;
                case "gifColors": if (!TryInt(node, out int gc)) return Bad(key, "a whole number"); o = o with { GifColors = gc }; break;
                case "gifDitherStrength": if (!TryInt(node, out int gs)) return Bad(key, "a whole number"); o = o with { GifDitherStrength = gs }; break;
                case "gifLoopCount": if (!TryInt(node, out int gl)) return Bad(key, "a whole number"); o = o with { GifLoopCount = gl }; break;
                default:
                    return $"recopts: unknown field \"{key}\"";
            }
        }
        result = o.Clamped();
        return null;
    }

    private static string Bad(string key, string expected) => $"recopts \"{key}\" must be {expected}";

    private static bool TryEnum<T>(JsonNode node, out T value) where T : struct, Enum =>
        Enum.TryParse(node.ToString(), true, out value) && Enum.IsDefined(value);

    private static bool TryNumber(JsonNode node, out double value)
    {
        value = 0;
        return node is JsonValue v && v.TryGetValue(out value);
    }

    private static bool TryInt(JsonNode node, out int value)
    {
        value = 0;
        if (!TryNumber(node, out double d) || d != Math.Floor(d) || Math.Abs(d) > int.MaxValue) return false;
        value = (int)d;
        return true;
    }
}
