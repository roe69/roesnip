namespace RoeSnip.Core.Recording;

/// <summary>Which GStreamer stack a Linux process uses: one whole stack, never a system core with
/// bundled plugins. The system's wins when it is new enough and has every plugin the recording
/// pipelines and probes name plus a software H.264 and an AAC encoder; otherwise the stack bundled
/// next to the executable (helpers/gstreamer/build.sh); with neither, the system's as it is.</summary>
public static class GstStackPolicy
{
    public enum Stack { System, Bundled }

    /// <summary>Oldest system GStreamer used (1.x minor).</summary>
    public const int MinSystemMinor = 16;

    /// <summary>What the app needs, each met by any one plugin file (libgst&lt;name&gt;.so).
    /// Hardware encoders are not enough: they exist as files on machines where they cannot run.</summary>
    public static readonly IReadOnlyList<(string Need, string[] Plugins)> SystemRequirements = new[]
    {
        ("queue/filesink", new[] { "coreelements" }),
        ("appsrc/appsink", new[] { "app" }),
        ("videoconvert", new[] { "videoconvertscale", "videoconvert" }),
        ("audioconvert", new[] { "audioconvert" }),
        ("audioresample", new[] { "audioresample" }),
        ("audiomixer", new[] { "audiomixer" }),
        ("videotestsrc", new[] { "videotestsrc" }),
        ("audiotestsrc", new[] { "audiotestsrc" }),
        ("mp4mux", new[] { "isomp4" }),
        ("pulsesrc", new[] { "pulseaudio" }),
        ("h264parse", new[] { "videoparsersbad" }),
        ("software H.264 encoder", new[] { "x264", "openh264" }),
        ("AAC encoder", new[] { "fdkaac", "libav", "voaacenc", "faac" }),
    };

    /// <summary>The needs no plugin file covers, in <see cref="SystemRequirements"/> order.</summary>
    public static IReadOnlyList<string> MissingFromSystem(Func<string, bool> pluginExists) =>
        SystemRequirements.Where(r => !r.Plugins.Any(pluginExists)).Select(r => r.Need).ToArray();

    /// <summary>The 1.x minor from libgstreamer's real file name (libgstreamer-1.0.so.0.2402.0 is
    /// 1.24.2), or null when the name carries no version.</summary>
    public static int? MinorFromFileName(string fileName)
    {
        const string prefix = "libgstreamer-1.0.so.0.";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string rest = fileName[prefix.Length..];
        int dot = rest.IndexOf('.');
        string code = dot < 0 ? rest : rest[..dot];
        return int.TryParse(code, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int v)
            ? v / 100 : null;
    }

    /// <summary>Picks the stack. <paramref name="overrideValue"/> is ROESNIP_GST_STACK
    /// ("system" or "bundled"); <paramref name="systemProblem"/> is null when the system stack is
    /// complete, else why not.</summary>
    public static Stack Choose(string? overrideValue, bool bundleLoads, string? systemProblem)
    {
        if (string.Equals(overrideValue, "system", StringComparison.OrdinalIgnoreCase)) return Stack.System;
        if (string.Equals(overrideValue, "bundled", StringComparison.OrdinalIgnoreCase) && bundleLoads) return Stack.Bundled;
        return systemProblem is not null && bundleLoads ? Stack.Bundled : Stack.System;
    }
}
