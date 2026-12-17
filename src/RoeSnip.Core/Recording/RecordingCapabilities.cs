namespace RoeSnip.Core.Recording;

/// <summary>What this OS's recording backend can actually do - mirrors the capability-flag pattern
/// <c>ICaptureBackend.SupportsHdrExport</c> already established (RoeSnip.Core.Capture). Item 21's
/// recording chrome uses these three flags to DISABLE (never hide) an MP4/microphone/loopback toggle
/// it can't honor, with a caption explaining why, the same "considered, not absent" treatment
/// SupportsHdrExport already gets. GIF recording itself needs no flag here -
/// <see cref="GifVideoEncoder"/> has zero platform dependency, so it is unconditionally available on
/// every OS.</summary>
/// <param name="Mp4AcrossMonitors">False where the MP4 encoder records one display natively (macOS:
/// the scksnap helper's single SCK stream) - an MP4 take then can neither span monitors nor move to
/// another one mid-take. GIF takes always can.</param>
public sealed record RecordingCapabilities(bool SupportsMp4, bool SupportsMicrophone, bool SupportsLoopback,
    bool Mp4AcrossMonitors = true)
{
    /// <summary>The macOS answer when the scksnap serve helper cannot run, and the Linux answer
    /// when GStreamer or an H.264 encoder is missing: recording degrades to GIF-only, silent takes; this is that degrade's own
    /// descriptor, not an error.</summary>
    public static readonly RecordingCapabilities None = new(SupportsMp4: false, SupportsMicrophone: false, SupportsLoopback: false);
}

/// <summary>Selects the one <see cref="RecordingCapabilities"/> descriptor for the OS actually
/// running - same registration/selection shape as <c>RoeSnip.Core.Capture.CaptureBackendRegistry</c>
/// (see that class's own doc comment for why a design-time no-RID build can have every Platform.*
/// assembly loaded yet only one candidate ever report IsSupported() == true). Unlike
/// CaptureBackendRegistry, <see cref="ForCurrentPlatform"/> never throws when nothing matches:
/// <see cref="RecordingCapabilities.None"/> IS the correct answer for an OS with no registrant yet
/// (the documented GIF-only degrade), not an error condition.</summary>
public static class RecordingCapabilitiesRegistry
{
    private static readonly List<(Func<bool> IsSupported, Func<RecordingCapabilities> Factory)> _candidates = new();

    /// <summary>Called by each Platform.* project's own [ModuleInitializer]. Order of registration
    /// across assemblies is unspecified (same caveat as CaptureBackendRegistry.Register's own doc) -
    /// safe here because selection filters by IsSupported(), not by registration order.</summary>
    public static void Register(Func<bool> isSupported, Func<RecordingCapabilities> factory)
        => _candidates.Add((isSupported, factory));

    private static readonly object s_gate = new();
    private static readonly List<Action> s_warmups = new();
    private static RecordingCapabilities? s_cached;

    /// <summary>Work a backend wants done off the Record click (encoder probes); run by
    /// <see cref="WarmInBackground"/> after the capabilities are known.</summary>
    public static void RegisterWarmup(Action warmup) => s_warmups.Add(warmup);

    /// <summary>Resolves the capabilities (GStreamer init, element lookups) and runs the backend
    /// warmups on a background thread, so the Record click does not pay for them. A click that
    /// arrives while this runs waits on the same lock.</summary>
    public static void WarmInBackground()
    {
        var thread = new Thread(() =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var caps = ForCurrentPlatform();
                long capsMs = watch.ElapsedMilliseconds;
                foreach (var warmup in s_warmups.ToArray())
                {
                    try { warmup(); }
                    catch (Exception ex) { Diagnostics.FileLog.Write($"RoeSnip: recording warmup failed: {ex.Message}"); }
                }
                Diagnostics.FileLog.Write(
                    $"RoeSnip: recording warmup done in {watch.ElapsedMilliseconds} ms (capabilities {capsMs} ms, mp4 {caps.SupportsMp4})");
            }
            catch (Exception ex)
            {
                Diagnostics.FileLog.Write($"RoeSnip: recording warmup failed: {ex.Message}");
            }
        }) { IsBackground = true, Name = "RoeSnip-RecordingWarmup", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    /// <summary>Cached after the first MP4-capable answer (a backend that is down, e.g. the macOS
    /// helper, is asked again next time).</summary>
    public static RecordingCapabilities ForCurrentPlatform()
    {
        lock (s_gate)
        {
            if (s_cached is { } cached) return cached;
            foreach (var (isSupported, factory) in _candidates)
            {
                if (isSupported())
                {
                    var caps = factory();
                    if (caps.SupportsMp4) s_cached = caps;
                    return caps;
                }
            }
            return RecordingCapabilities.None;
        }
    }
}
