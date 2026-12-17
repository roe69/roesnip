using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Clipboard;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Settings;

namespace RoeSnip.App;

/// <summary>Data-only result of one overlay session - identical fields to the WPF app's
/// OverlayResult. The overlay package produces this;
/// it performs Copy (clipboard) and Save (PNG dialog + file write) itself before returning. Only
/// the cross-cutting bits (HDR export, "saved" balloon) are threaded back through AppComposition.</summary>
public sealed record OverlayResult(
    MonitorInfo Monitor,
    RectPhysical SelectionPx,      // selection rect, relative to Monitor.BoundsPx origin
    SdrImage RenderedImage,         // tone-mapped crop with annotations burned in
    CapturedFrame SourceFrame,       // original (uncropped) frame for this monitor - for HDR export
    bool CopyPerformed,              // true if Overlay already wrote the image to the clipboard
    string? SavedPngPath,            // non-null if the user used Save and it succeeded
    bool SaveHdrRequested,           // true if the user clicked "Save HDR" (independent of settings.AutoSaveHdrCopy)
    // Cross-monitor selection (item 09): non-null when RenderedImage is a byte composite stitched
    // from multiple monitors' own already-tone-mapped crops (OverlaySession.RenderSpanningSelection),
    // in which case Monitor/SelectionPx/SourceFrame above describe only the PRIMARY monitor
    // (whichever held the drag-end cursor) - they exist purely to satisfy this record's non-nullable
    // shape and must not be used for anything beyond that when this is set. Virtual-desktop physical
    // pixels. Mirrors the WPF app's OverlayResult.SpanningVirtualSelectionPx.
    RectPhysical? SpanningVirtualSelectionPx = null,
    // Cross-monitor selection HDR save: every contributing monitor's own raw-frame crop geometry
    // (RoeSnip.Core.Capture.SpanningFrameCrop - a Core type, not an App one, so both this project
    // and Platform.Windows's JxrWriter.WriteSpanning can reference it without Platform.Windows
    // taking a dependency on App), non-null exactly when SpanningVirtualSelectionPx is - populated
    // unconditionally on a spanning result (not just when SaveHdrRequested is true), mirroring how
    // SourceFrame/SelectionPx above are always populated regardless of what the user clicked, so
    // settings.AutoSaveHdrCopy works the same way for a spanning result as for a plain one.
    IReadOnlyList<SpanningFrameCrop>? SpanningFrameCrops = null,
    // Item 21: the toolbar's Record MP4/GIF menu closes the overlay exactly like Copy/Save/SaveHdr
    // (same OverlayResult, same Finish() path - see OverlayController.OverlaySession.Record's own
    // doc comment) but carries no clipboard/PNG/HDR I/O of its own; RunCaptureFlowAsync hands off to
    // AppComposition.StartRecording instead of the ordinary post-overlay follow-ups below. Mirrors
    // the WPF app's own OverlayResult.RecordingRequested.
    RecordingRequest? RecordingRequested = null
);

/// <summary>Payload of <see cref="OverlayResult.RecordingRequested"/> - just the chosen format; the
/// selection/monitor/rendered-preview fields above already carry everything else a recording needs.</summary>
public sealed record RecordingRequest(RoeSnip.Core.Recording.RecordingFormat Format);

/// <summary>Implemented by AppShell/TrayApp.cs (WP-X2). Passed into
/// <see cref="AppComposition.RunCaptureFlowAsync"/> so the interactive flow can surface
/// notifications without Program.cs referencing TrayApp directly.</summary>
public interface ITrayNotifier
{
    void ShowSavedBalloon(string filePath);
    void ShowError(string message);

    // Sharing/* subsystem: ShowShareUploadedBalloon used to live here. Removed - ShareResultWindow
    // (Sharing/ShareFlowPresenter) now owns that whole progress/success/failure lifecycle directly,
    // mirroring the WPF app's identical removal.
}

/// <summary>CliMode gains two new verbs beyond the WPF app's CliOptions:
/// TriggerCapture ("RoeSnip capture" - signal a running instance to run the interactive overlay
/// flow, or become the resident instance and do so if none is running) and TriggerSettings
/// ("RoeSnip settings" - open the settings window in the running/new instance). Diag/Capture
/// (headless, dash-prefixed) are UNCHANGED from the WPF app.</summary>
public enum CliMode { None, Diag, Capture, TriggerCapture, TriggerSettings }

public sealed record CliOptions(CliMode Mode, int? Monitor, string? Out, bool Jxr)
{
    // Grammar: --diag | --capture [--monitor N] [--out path] [--jxr] | capture | settings
    // "capture"/"settings" are bare positional verbs (no leading --) - distinct from the headless
    // "--capture" flag. Unknown/malformed args => Mode=None, Program.Main prints usage, exit 1.
    public static CliOptions Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return new CliOptions(CliMode.None, null, null, false);
        }

        if (args[0] == "--diag")
        {
            return args.Length == 1
                ? new CliOptions(CliMode.Diag, null, null, false)
                : Invalid();
        }

        if (args[0] == "capture")
        {
            return args.Length == 1
                ? new CliOptions(CliMode.TriggerCapture, null, null, false)
                : Invalid();
        }

        if (args[0] == "settings")
        {
            return args.Length == 1
                ? new CliOptions(CliMode.TriggerSettings, null, null, false)
                : Invalid();
        }

        if (args[0] == "--capture")
        {
            int? monitor = null;
            string? outPath = null;
            bool jxr = false;

            int i = 1;
            while (i < args.Length)
            {
                switch (args[i])
                {
                    case "--monitor":
                        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int m))
                        {
                            return Invalid();
                        }
                        monitor = m;
                        i += 2;
                        break;

                    case "--out":
                        if (i + 1 >= args.Length)
                        {
                            return Invalid();
                        }
                        outPath = args[i + 1];
                        i += 2;
                        break;

                    case "--jxr":
                        jxr = true;
                        i += 1;
                        break;

                    default:
                        return Invalid();
                }
            }

            return new CliOptions(CliMode.Capture, monitor, outPath, jxr);
        }

        return Invalid();

        static CliOptions Invalid() => new(CliMode.None, null, null, false);
    }
}

/// <summary>Composition root - direct analog of Phase 1's AppComposition.
/// The overlay package registers <see cref="RunOverlay"/> from Overlay/OverlayController.cs
/// via [ModuleInitializer]; the Windows HDR-export hook is wired by
/// <see cref="Program.RegisterPlatformHooks"/> (Platform.Windows cannot itself reference this
/// assembly - the plan's "set by JxrWriter" note is realized as App-side wiring on the windows
/// TFM). Settings are loaded via <see cref="SettingsStore"/> directly (the plan-sanctioned
/// simplification of the LoadSettings hook); the hook property is kept for structural parity.</summary>
public static class AppComposition
{
    // Kept for drop-in structural parity with Phase 1: the
    // direct SettingsStore.Load() route, which the shell uses; this hook stays null unless a test
    // wants to inject settings).
    public static Func<RoeSnipSettings>? LoadSettings { get; set; }

    // Set by Overlay/OverlayController.cs via [ModuleInitializer]. The trailing
    // ITrayNotifier? (Sharing/* subsystem, item 12) is what OverlaySession.ShareCurrentSelection/
    // ShareToSpecificProvider use to surface the toolbar Share button's result (URL-copied balloon /
    // honest error balloon) - it has to be in hand for the WHOLE overlay session (Share can be
    // clicked at any point while a selection exists), not just once at the very end the way the
    // "saved" balloon below only matters after the overlay already closed. Mirrors the WPF app's own
    // AppComposition.RunOverlay.
    public static Func<
        IReadOnlyList<(CapturedFrame Frame, SdrImage Preview)>,
        RoeSnipSettings,
        ITrayNotifier?,
        Task<OverlayResult?>>? RunOverlay { get; set; }

    // Wired by Program.RegisterPlatformHooks on Windows builds - null on non-Windows builds/RIDs,
    // exactly like the WPF app's WriteJxr being null before WP-C landed.
    public static Action<string, CapturedFrame, RectPhysical>? WriteHdrExport { get; set; }

    // Cross-monitor selection (item 09) HDR save: the spanning twin of WriteHdrExport, wired
    // alongside it by Program.RegisterPlatformHooks - null on non-Windows builds/RIDs (spanning HDR
    // save stays reported-unsupported there, same as the single-monitor path). Mirrors the WPF app's
    // AppComposition.WriteJxrSpanning; see RoeSnip.Platform.Windows.JxrWriter.WriteSpanning's own
    // doc comment for why stitching raw scRGB crops from different monitors is well-defined.
    public static Action<string, RectPhysical, IReadOnlyList<SpanningFrameCrop>>? WriteHdrExportSpanning { get; set; }

    // Set by Recording/RecordingOrchestrator.cs (item 21) via [ModuleInitializer]. Null when the
    // Recording package isn't present in this build (mirrors every other optional hook here) - a
    // Record request against a null hook surfaces as an ordinary error balloon rather than a crash,
    // same as RunOverlay being null.
    // Args: the selection's origin monitor, every captured monitor, the selection relative to the
    // first (it may extend onto the others: a spanning take), format, settings, notifier.
    public static Action<MonitorInfo, IReadOnlyList<MonitorInfo>, RectPhysical, RoeSnip.Core.Recording.RecordingFormat, RoeSnipSettings, ITrayNotifier?>? StartRecording { get; set; }

    // Set by AppShell/ElevationManager.cs (item 15) via [ModuleInitializer]. Hidden CLI verbs used
    // only for the UAC round-trip when SettingsWindow's "Run as administrator" checkbox is toggled
    // from a non-elevated process - see Program.Main. Both require the process to already be
    // elevated (Verb=runas got it there) and print a result instead of showing any UI. Mirrors the
    // WPF app's own AppComposition.RunEnableElevatedStartupCli/RunDisableElevatedStartupCli.
    public static Func<int>? RunEnableElevatedStartupCli { get; set; }
    public static Func<int>? RunDisableElevatedStartupCli { get; set; }

    // Windows overlay keyboard focus (Platform.Windows OverlayForeground, wired by
    // Program.RegisterPlatformHooks): the tiered foreground claim, the foreground test and the
    // session key hook (vk, MOD_* flags -> swallow). Null on Linux/macOS.
    internal static Func<IntPtr, string, bool>? ClaimForeground { get; set; }
    internal static Func<IntPtr, bool>? IsForeground { get; set; }
    internal static Func<Func<uint, uint, bool>, IDisposable?>? InstallSessionKeyHook { get; set; }

    // Set by AppShell/TrayApp.cs (WP-X2) via [ModuleInitializer].
    public static Func<string[], int>? RunTrayApp { get; set; }

    // Set by AppShell/TrayApp.cs alongside RunTrayApp: runs the resident tray app and performs
    // an initial action (capture/settings) once startup completes - the "become the resident
    // instance" half of the bare CLI verbs.
    internal static Func<AppShell.InstanceSignal, int>? RunResidentWithInitialAction { get; set; }

    internal static RoeSnipSettings LoadSettingsOrDefault()
    {
        try
        {
            return LoadSettings?.Invoke() ?? SettingsStore.Load();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: failed to load settings, using defaults: {ex.Message}");
            return RoeSnipSettings.Default;
        }
    }

    /// <summary>Implements --diag. Same output shape as the WPF app's RunDiagCli (a direct A/B
    /// check against src/RoeSnip's own --diag on the same machine), plus the
    /// active backend name on stderr.</summary>
    public static int RunDiagCli()
    {
        CaptureService captureService;
        try
        {
            captureService = new CaptureService();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: no capture backend available: {ex.Message}");
            return 1;
        }

        FileLog.Write($"RoeSnip: backend = {captureService.BackendName}");

        IReadOnlyList<MonitorInfo> monitors;
#if MACOS_BACKEND
        try
        {
            // Defensive (P4 audit fix): EnumerateMonitors's contract never throws, but macOS's
            // MacCaptureBackend.CaptureAll deliberately deviates for TCC denial (see the catch in
            // RunCaptureCli below) - guard --diag the same way rather than assuming enumeration
            // can never surface it.
            monitors = captureService.EnumerateMonitors();
        }
        catch (RoeSnip.Platform.MacOS.ScreenRecordingPermissionDeniedException ex)
        {
            return ReportScreenRecordingPermissionDenied(ex);
        }
#else
        monitors = captureService.EnumerateMonitors();
#endif
        if (monitors.Count == 0)
        {
            FileLog.Write("RoeSnip: no monitors enumerated.");
            return 1;
        }

        foreach (var m in monitors)
        {
            Console.WriteLine(
                $"[{m.Index}] {m.DeviceName}  {m.BoundsPx.Width}x{m.BoundsPx.Height}  " +
                $"primary={m.IsPrimary}  advancedColor={m.AdvancedColorActive}  " +
                $"sdrWhite={m.SdrWhiteNits:0}nits  maxLuminance={m.MaxLuminanceNits:0}nits  " +
                $"dpi={m.DpiX}x{m.DpiY}");
        }

        return 0;
    }

    /// <summary>Implements the headless --capture verb - same shape as the WPF app's
    /// RunCaptureCli, with the HDR branch now gated on the backend's SupportsHdrExport capability
    /// flag in addition to the WriteHdrExport hook being present.</summary>
    public static int RunCaptureCli(CliOptions cli)
    {
        CaptureService captureService;
        try
        {
            captureService = new CaptureService();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: no capture backend available: {ex.Message}");
            return 1;
        }

        var captureWatch = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<CapturedFrame> frames;
#if MACOS_BACKEND
        try
        {
            frames = captureService.CaptureAll(monitors: null, onlyMonitorIndex: cli.Monitor);
        }
        catch (RoeSnip.Platform.MacOS.ScreenRecordingPermissionDeniedException ex)
        {
            // MacCaptureBackend.CaptureAll deliberately propagates this instead of omitting every
            // monitor (sec 2.3's usual "log + omit" contract) because a TCC denial is a first-class,
            // UI-surfaced error per docs/architecture.md - without this catch it reached here as an
            // unhandled exception and crashed the CLI with a raw exception dump instead of the
            // designed grant-Screen-Recording message (P4 audit fix).
            return ReportScreenRecordingPermissionDenied(ex);
        }
#else
        frames = captureService.CaptureAll(monitors: null, onlyMonitorIndex: cli.Monitor);
#endif
        captureWatch.Stop();
        // Latency instrumentation (stderr, like RunCaptureFlowAsync's capture-to-overlay line) so
        // hotkey-feel regressions are measurable from the CLI without launching the tray app.
        FileLog.Write($"RoeSnip: capture {captureWatch.ElapsedMilliseconds} ms");
        if (frames.Count == 0)
        {
            FileLog.Write("RoeSnip: capture failed on every monitor.");
            return 1;
        }

        var toneMapOpts = new Core.Color.ToneMapOptions();
        bool anyWriteFailed = false;

        foreach (var frame in frames)
        {
            var (min, max, avg) = ComputeNitsStats(frame);
            Console.WriteLine(
                $"[{frame.Monitor.Index}] {frame.Monitor.DeviceName}  {frame.Width}x{frame.Height}  " +
                $"advancedColor={frame.Monitor.AdvancedColorActive}  format={frame.Format}  " +
                $"sdrWhite={frame.Monitor.SdrWhiteNits:0}nits  min={min:0.0}nits  max={max:0.0}nits  avg={avg:0.0}nits");

            var image = SdrImage.FromCapturedFrame(frame, toneMapOpts);
            string outPath = ResolveCaptureOutPath(cli.Out, frame.Monitor.Index, frames.Count);
            try
            {
                string? outDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(outPath));
                if (!string.IsNullOrEmpty(outDir))
                {
                    System.IO.Directory.CreateDirectory(outDir);
                }

                PngWriter.WriteFile(outPath, image);
                Console.WriteLine($"  wrote {outPath}");
            }
            catch (Exception ex)
            {
                anyWriteFailed = true;
                FileLog.Write($"RoeSnip: failed to write {outPath}: {ex.Message}");
            }

            if (cli.Jxr)
            {
                if (WriteHdrExport is not null && captureService.SupportsHdrExport)
                {
                    try
                    {
                        string jxrPath = System.IO.Path.ChangeExtension(outPath, ".jxr");
                        var fullFrameRect = new RectPhysical(0, 0, frame.Width, frame.Height);
                        WriteHdrExport(jxrPath, frame, fullFrameRect);
                        Console.WriteLine($"  wrote {jxrPath}");
                    }
                    catch (Exception ex)
                    {
                        anyWriteFailed = true;
                        FileLog.Write($"RoeSnip: failed to write HDR copy: {ex.Message}");
                    }
                }
                else
                {
                    anyWriteFailed = true;
                    FileLog.Write("RoeSnip: HDR export is not available on this platform/build.");
                }
            }

            frame.Dispose();
        }

        return anyWriteFailed ? 1 : 0;
    }

    // Hidden flags (deliberately undocumented - not in CliOptions/PrintUsage): --automation
    // gates the dev-only automation pipe (AppShell/AutomationServer.cs). --self-update-now (item
    // 13b) forces a synchronous check-and-apply against the installed copy and exits - mirrors
    // the WPF app's TrayApp.Run, which never routes either flag through its own "unknown argument"
    // rejection - allowlisted here so a resident launched with one isn't rejected as a bad CLI arg
    // before AppShell/TrayApp.cs ever gets a chance to check for it. --signal-capture (as in the
    // WPF app) asks a running resident to snip and exits; it never starts one.
    private static readonly string[] HiddenFlags = { "--automation", "--self-update-now", "--signal-capture" };

    /// <summary>Entry point for launching the tray app (no CLI args, or exactly one hidden flag
    /// from <see cref="HiddenFlags"/>). If RunTrayApp is null (AppShell not present in this
    /// build), prints an error and returns 1.</summary>
    public static int RunTray(string[] args)
    {
        bool isHiddenFlagOnly = args.Length == 1 && Array.IndexOf(HiddenFlags, args[0]) >= 0;
        if (args.Length > 0 && !isHiddenFlagOnly)
        {
            PrintUsage();
            return 1;
        }

        if (RunTrayApp is null)
        {
            FileLog.Write("RoeSnip: the tray app is unavailable in this build (AppShell not present).");
            return 1;
        }

        return RunTrayApp(args);
    }

    /// <summary>Implements the bare "capture" verb: signal an already-running instance over
    /// AppShell/SingleInstance.cs (the resident instance does the work and this process exits 0),
    /// or - if none is running - become the resident instance, complete normal tray startup, and
    /// then immediately trigger the capture flow (the process
    /// stays resident afterwards; it does NOT exit after one shot).</summary>
    public static int RunTriggerCapture() => RunTrigger(AppShell.InstanceSignal.TriggerCapture);

    /// <summary>Implements the bare "settings" verb - same signal-or-become-resident semantics as
    /// <see cref="RunTriggerCapture"/>, opening the settings window instead.</summary>
    public static int RunTriggerSettings() => RunTrigger(AppShell.InstanceSignal.TriggerSettings);

    private static int RunTrigger(AppShell.InstanceSignal signal)
    {
        if (RunResidentWithInitialAction is null)
        {
            FileLog.Write("RoeSnip: the tray app is unavailable in this build (AppShell not present).");
            return 1;
        }

        return RunResidentWithInitialAction(signal);
    }

    // Reentrancy guard (audit finding B, ported from the WPF app): TriggerCapture can be invoked
    // from the hotkey, the tray menu, icon click, and the second-instance pipe. All funnel into
    // this one method, which now shares AppShell.CaptureGate (item 17) rather than owning a private
    // Interlocked flag - the same gate the startup warmup thread holds for its own throwaway
    // capture, so a trigger landing mid-warmup waits it out instead of racing it (see the
    // WarmupPending/HeldByWarmup handling in RunCaptureFlowAsync below). While a capture is in
    // progress, a new trigger is ignored (logged to stderr) rather than stacking a second overlay
    // set on top of the first (which would screenshot the first overlay's own UI).

    /// <summary>True while <see cref="RunCaptureFlowAsync"/> is actively running (from trigger to
    /// overlay close/export) - the self-updater's beforeLaunch idle gate
    /// (AppShell/UpdateManager.cs, item 13b) polls this so a silent auto-update can never yank the
    /// app out from under a live capture. Once a Recording subsystem lands (item 20) that gate
    /// must also poll its own "active" flag, mirroring the WPF reference's
    /// RecordingController.IsActive check.</summary>
    internal static bool IsCaptureBusy => AppShell.CaptureGate.IsBusy;

    /// <summary>Upper bound on how long a trigger waits for CaptureAll before abandoning it (see
    /// the deadline block inside RunCaptureFlowAsync). Chosen well above the worst LEGITIMATE case
    /// (every capture-internal timeout on every monitor, serialized on a cold threadpool, is still
    /// single-digit seconds) so it only ever fires on a genuinely wedged driver call - which has no
    /// native timeout of its own and would otherwise hold the flash dim and CaptureGate forever.
    /// Ported from the WPF app's identical AppComposition.CaptureDeadline.</summary>
    internal static readonly TimeSpan CaptureDeadline = TimeSpan.FromSeconds(15);

    // Rate limit for the "capture already in progress" balloon (UI thread only - every caller of
    // RunCaptureFlowAsync starts it on the Avalonia UI thread, and the awaits before the drop
    // branch resume on that same captured context).
    private static long s_lastBusyNoticeTick;

    // Diagnosability (2026-08 idle-latency investigation, ported from the WPF app's identical
    // field): Environment.TickCount64 timestamp of the last trigger that actually won CaptureGate
    // (0 = none yet this process). See RoeSnip.Core.Diagnostics.IdleGapLog's doc comment for why
    // this exists and why the gap is logged. TickCount64 (not DateTime/UtcNow) deliberately -
    // monotonic and immune to wall-clock jumps a system RTC can exhibit around sleep/resume
    // (observed once in the WPF app's field log).
    private static long s_lastTriggerStartTicks;

    /// <summary>The interactive capture flow: capture all monitors, run the overlay, then handle
    /// the cross-cutting follow-ups (HDR auto-save / Save-HDR button, "saved" balloon). Called by
    /// WP-X2's HotkeyManager (on hotkey) and TrayApp's "Capture" menu item, passing itself as
    /// notifier. If RunOverlay is null (WP-X3 not landed), calls notifier.ShowError and returns.</summary>
    public static async Task RunCaptureFlowAsync(RoeSnipSettings settings, ITrayNotifier? notifier)
    {
        if (RunOverlay is null)
        {
            notifier?.ShowError("Overlay unavailable in this build (Overlay package not present).");
            return;
        }

        // Cold-start CaptureGate race fix (item 17, ported from the WPF app's Program.cs:526-542):
        // if the startup warmup thread is still running its Warmup* steps but hasn't reached
        // WarmupCaptureSessions' TryEnter yet, the gate itself is still free - a trigger landing in
        // exactly that window would WIN CaptureGate against the warmup and then pay first-time
        // capture-backend init itself instead of riding the warmup's own init. Waiting here is
        // strictly better: a wedged/slow warmup still can't brick the hotkey - the poll gives up
        // after 5 seconds and proceeds regardless.
        if (AppShell.CaptureGate.WarmupPending)
        {
            var warmupWait = System.Diagnostics.Stopwatch.StartNew();
            while (AppShell.CaptureGate.WarmupPending && warmupWait.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(25);
            }
        }

        // Item 21: a recording hand-off keeps CaptureGate held for the whole Setup-through-Reviewing
        // lifetime instead of releasing it in this method's own finally below (mirrors the WPF
        // reference's own RecordingController-holds-the-gate design, referenced in this method's own
        // IsCaptureBusy doc comment above) - RecordingOrchestrator.OnEnded is what eventually calls
        // CaptureGate.Exit()/IdleMemoryTrimmer.Schedule() once the whole recording is truly over.
        bool handedOffToRecording = false;
        bool dimShown = false; // Linux/macOS dim after the capture read (OverlayController.TryShowDimAfterCapture)

        bool entered = AppShell.CaptureGate.TryEnter();
        if (!entered && AppShell.CaptureGate.HeldByWarmup)
        {
            // The gate is held by the sub-second startup warmup capture, not a real session. A
            // trigger landing in that window is a deliberate user action - wait the warmup out
            // (bounded) instead of silently dropping it, which would make an early trigger right
            // after launch do nothing at all.
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!entered && wait.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(25);
                entered = AppShell.CaptureGate.TryEnter();
            }
        }
        if (!entered)
        {
            FileLog.Write("RoeSnip: capture already in progress; ignoring trigger.");
            // Diagnosability (post-sleep stall fix, ported from the WPF app): a silently swallowed
            // trigger reads as "the hotkey does nothing" - say why, rate-limited so hotkey
            // auto-repeat can't spam balloons. (A trigger during a RECORDING never reaches here -
            // TrayApp.TriggerCapture routes that to stop-and-save before this method is called.)
            long now = Environment.TickCount64;
            if (now - s_lastBusyNoticeTick >= 5_000)
            {
                s_lastBusyNoticeTick = now;
                notifier?.ShowError("A capture is already in progress. Finish or cancel it (Esc) first.");
            }
            return;
        }

        try
        {
            // Idle-gap diagnosability (see s_lastTriggerStartTicks doc comment): -1 means this is
            // the first trigger to win the gate since the process started, otherwise the ms since
            // the previous trigger started - logged alongside this trigger's own timings below.
            long nowTicks = Environment.TickCount64;
            long idleMs = s_lastTriggerStartTicks == 0 ? -1 : nowTicks - s_lastTriggerStartTicks;
            s_lastTriggerStartTicks = nowTicks;

            // Hotkey-to-overlay latency instrumentation: this whole stretch (capture + tone-map)
            // is what the user perceives as "the overlay appearing", so it is timed and logged to
            // stderr just before the overlay is shown.
            var totalWatch = System.Diagnostics.Stopwatch.StartNew();

            // Off the UI thread (post-sleep stall fix, ported from the WPF app): this used to run
            // CaptureAll() inline on the Avalonia UI thread, so a slow capture (stale post-resume
            // D3D/WGC state can burn multiple 1200 ms frame-wait timeouts per monitor; a wedged
            // driver call has no timeout at all) froze the whole dispatcher - flash stuck on screen
            // with every hide path queued behind the block, Esc undeliverable, tray menu stuck
            // open. The capture stack is thread-agnostic (warmup has always run this exact
            // CaptureAll on its own background thread), so hop it to the pool and keep the UI
            // thread pumping; the await resumes on the captured UI context for RunOverlay below.
            var captureService = new CaptureService();
            // Linux has no per-window capture exclusion: our own windows leave the screen first.
            var hidden = AppShell.CaptureWindowHider.HideVisible();
            // The overlay image's tone-map options go with the capture: Linux HDR tone-maps on the GPU
            // and defers the half-float readback.
            var toneMapOpts = new Core.Color.ToneMapOptions(
                Knee: settings.ToneMapKneeOverride ?? 0.90,
                PeakOverride: settings.ToneMapPeakOverride);
            var captureTask = Task.Run(() =>
            {
                hidden?.WaitUntilOffScreen();
                using var snapshotScope = Core.Capture.CaptureContext.BeginSnapshotToneMap(toneMapOpts);
                return captureService.CaptureAll();
            });
            if (hidden is not null) _ = captureTask.ContinueWith(_ => hidden.Reshow(), TaskScheduler.Default);

            // Deadline, not a cancel (native driver calls aren't cancellable): a capture still
            // running after this long is wedged (post-resume worst case of every real timeout in
            // the stack is well under it). Give the user their screen back - the flash hides via
            // ObserveCaptureTask's ReleaseFlash the moment this method returns - and let the
            // abandoned task's continuation below dispose whatever frames eventually arrive. The
            // gate is released by the finally on this same early return; the abandoned task never
            // touches the gate, so a later trigger can't have its gate freed out from under it.
            if (await Task.WhenAny(captureTask, Task.Delay(CaptureDeadline)) != captureTask)
            {
                FileLog.Write(
                    $"RoeSnip: capture did not complete within {CaptureDeadline.TotalSeconds:0} s; " +
                    "abandoning this trigger (the GPU/driver may still be waking after sleep)." +
                    IdleGapLog.FormatSuffix(idleMs));
                notifier?.ShowError("Capture is taking too long (graphics driver may be waking up). Press the hotkey to try again.");
                _ = captureTask.ContinueWith(static t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion)
                    {
                        foreach (var frame in t.Result)
                        {
                            frame.Dispose();
                        }
                    }
                    else
                    {
                        _ = t.Exception; // observe so the late fault can't crash the finalizer thread
                    }
                }, TaskScheduler.Default);
                return;
            }

            var frames = await captureTask;
            long captureMs = totalWatch.ElapsedMilliseconds;
            if (frames.Count == 0)
            {
                FileLog.Write($"RoeSnip: capture failed on every monitor.{IdleGapLog.FormatSuffix(idleMs)}");
                notifier?.ShowError(BuildCaptureFailedMessage(captureService));
                return;
            }

            // Frames must stay alive (undisposed) through the HDR-export branch below, which reads
            // result.SourceFrame - only dispose them once every post-overlay action (HDR export,
            // "saved" balloon) has completed, on every path (cancel, exception).
            try
            {
                // Tone-map the per-monitor previews in parallel - each frame is independent, and
                // even though ToneMapper already parallelizes over rows internally, overlapping
                // the frames still shaves the per-frame scan/setup serialization on a
                // multi-monitor machine. Fixed slots keep preview order == frame order. Same
                // off-the-UI-thread hop as the capture above: the tonemap of several full-res
                // HDR monitors is tens of milliseconds of pure compute the dispatcher doesn't
                // need to eat.
                var previews = new SdrImage[frames.Count];
                var toneMapTask = Task.Run(() => Parallel.For(0, frames.Count, i =>
                {
                    previews[i] = SdrImage.FromCapturedFrame(frames[i], toneMapOpts);
                    Overlay.DisplayBitmapCache.Prepare(previews[i]); // the window's bitmap, built off the UI thread
                }));
                // Linux/macOS: the dim goes up now that the pixels are read, while the tone map
                // runs (Windows showed its flash at the trigger). Released in the finally below.
                var capturedMonitors = new List<MonitorInfo>(frames.Count);
                foreach (var captured in frames)
                {
                    capturedMonitors.Add(captured.Monitor);
                }
                dimShown = Overlay.OverlayController.TryShowDimAfterCapture(capturedMonitors);
                await toneMapTask;

                var monitorsWithPreview = new List<(CapturedFrame Frame, SdrImage Preview)>(frames.Count);
                for (int i = 0; i < frames.Count; i++)
                {
                    monitorsWithPreview.Add((frames[i], previews[i]));
                }

                totalWatch.Stop();
                FileLog.Write(
                    $"RoeSnip: capture-to-overlay {totalWatch.ElapsedMilliseconds} ms " +
                    $"(capture {captureMs} ms, tonemap {totalWatch.ElapsedMilliseconds - captureMs} ms)" +
                    IdleGapLog.FormatSuffix(idleMs));

                OverlayResult? result = await RunOverlay(monitorsWithPreview, settings, notifier);

                if (result is null)
                {
                    return; // user cancelled
                }

                if (result.RecordingRequested is { } rec)
                {
                    if (StartRecording is not null)
                    {
                        // A spanning selection travels as virtual-desktop pixels; the session keeps
                        // it relative to the primary window's monitor.
                        var selectionPx = result.SpanningVirtualSelectionPx is { } spanAbs
                            ? RoeSnip.Core.Recording.MultiMonitorRecording.ToMonitorRelative(spanAbs, result.Monitor)
                            : result.SelectionPx;
                        RoeSnip.Core.Recording.RecordLatency.Mark("overlay close");
                        StartRecording(result.Monitor, capturedMonitors, selectionPx, rec.Format, settings, notifier);
                        handedOffToRecording = true;
                    }
                    else
                    {
                        notifier?.ShowError("Recording is unavailable in this build.");
                    }
                    return;
                }

                // The overlay is gone by now, and the rendered crop would go with it. The resident
                // holds on to it instead: the clipboard is shared state, and anything that copied
                // between this capture and the paste it was meant for used to leave the user with
                // nothing but "take it again". The tray menu's Copy again / Save last capture act
                // on exactly this image (RoeSnip.Core/Clipboard/LastCapture.cs). A recording
                // returns above - a finished take has its own prompt for the same job.
                LastCapture.Keep(
                    result.RenderedImage.Width, result.RenderedImage.Height,
                    result.RenderedImage.Pixels, DateTime.Now);

                if (result.SpanningVirtualSelectionPx is { } spanningVirtualPx)
                {
                    // Cross-monitor selection (item 09) HDR save: stitching raw scRGB crops from
                    // multiple monitors IS well-defined (see JxrWriter.WriteSpanning's own doc
                    // comment) - the "no defined operation" reasoning that used to gate this only
                    // ever applied to combining already-TONE-MAPPED crops, an unrelated code path
                    // (RenderSpanningSelection, used for Copy/Save-PNG) that this never touches.
                    if (result.SaveHdrRequested || settings.AutoSaveHdrCopy)
                    {
                        if (WriteHdrExportSpanning is not null && captureService.SupportsHdrExport
                            && result.SpanningFrameCrops is { Count: > 0 } crops)
                        {
                            try
                            {
                                string hdrPath = BuildHdrPath(settings, result.SavedPngPath);
                                WriteHdrExportSpanning(hdrPath, spanningVirtualPx, crops);
                            }
                            catch (Exception ex)
                            {
                                notifier?.ShowError($"Failed to save HDR copy: {ex.Message}");
                            }
                        }
                        else if (result.SaveHdrRequested)
                        {
                            // Only surface this when the user explicitly asked for it; a silent
                            // auto-save setting shouldn't nag on every capture on a platform whose
                            // backend has no HDR export path, or on the (should-never-happen) case
                            // of a spanning result with an empty crop list.
                            notifier?.ShowError("HDR export is not available on this platform/build.");
                        }
                    }
                }
                else if (result.SaveHdrRequested || settings.AutoSaveHdrCopy)
                {
                    if (WriteHdrExport is not null && captureService.SupportsHdrExport)
                    {
                        try
                        {
                            string hdrPath = BuildHdrPath(settings, result.SavedPngPath);
                            WriteHdrExport(hdrPath, result.SourceFrame, result.SelectionPx);
                        }
                        catch (Exception ex)
                        {
                            notifier?.ShowError($"Failed to save HDR copy: {ex.Message}");
                        }
                    }
                    else if (result.SaveHdrRequested)
                    {
                        // Only surface this when the user explicitly asked for it; a silent
                        // auto-save setting shouldn't nag on every capture on a platform whose
                        // backend has no HDR export path (SupportsHdrExport == false, v1
                        // non-Windows - docs/architecture.md).
                        notifier?.ShowError("HDR export is not available on this platform/build.");
                    }
                }

                if (result.SavedPngPath is not null)
                {
                    notifier?.ShowSavedBalloon(result.SavedPngPath);
                }
            }
            finally
            {
                foreach (var frame in frames)
                {
                    frame.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            // Guards the overlay/export flow: an unhandled exception here would otherwise strand
            // topmost overlay windows and silently drop the failure (audit finding C).
            notifier?.ShowError($"Capture failed: {ex.Message}");
        }
        finally
        {
            if (dimShown)
            {
                // Backstop: the session closes the dim once its overlay is up; this covers a flow
                // that failed between the read and the overlay. ReleaseFlash is UI-thread only.
                if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                {
                    Overlay.OverlayController.ReleaseFlash();
                }
                else
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(Overlay.OverlayController.ReleaseFlash);
                }
            }
            if (!handedOffToRecording)
            {
                AppShell.CaptureGate.Exit();
                // Idle-memory trim (item 17): every capture flow, successful or not, is a full-scale
                // allocation burst (per-monitor FP16 frame buffers + SDR previews). Schedule() itself
                // defers the actual collect to ApplicationIdle via Dispatcher.UIThread.Post, which is
                // safe to call from any thread (this finally can run on a background/threadpool
                // continuation, not necessarily the UI thread) - see IdleMemoryTrimmer's own doc
                // comment for the full rationale.
                IdleMemoryTrimmer.Schedule();
            }
        }
    }

    /// <summary>Turns CaptureService.LastCaptureFailureMessages (populated by FallbackCaptureBackend
    /// - see its doc comment) into toast text when every monitor failed. Falls back to the old
    /// generic string when nothing was collected (macOS's MacCaptureBackend, or a genuinely empty
    /// monitor list). Truncated to fit the toast's 3-line wrap (ShowToast, TrayApp.cs).</summary>
    private static string BuildCaptureFailedMessage(CaptureService captureService)
    {
        const string Generic = "Capture failed on every monitor.";
        const int MaxLength = 200;

        var reasons = captureService.LastCaptureFailureMessages;
        if (reasons.Count == 0) return Generic;

        string message = $"Capture failed: {reasons[0]}";
        return message.Length > MaxLength ? message[..MaxLength] : message;
    }

    private static string ResolveCaptureOutPath(string? explicitOut, int monitorIndex, int frameCount)
    {
        if (explicitOut is null)
        {
            return $"roesnip_capture_monitor{monitorIndex}.png";
        }

        if (frameCount == 1)
        {
            return explicitOut;
        }

        // Multiple monitors captured with an explicit --out: avoid every monitor overwriting the
        // same file by inserting a per-monitor suffix (matches the WPF app).
        string dir = System.IO.Path.GetDirectoryName(explicitOut) ?? string.Empty;
        string name = System.IO.Path.GetFileNameWithoutExtension(explicitOut);
        string ext = System.IO.Path.GetExtension(explicitOut);
        string fileName = $"{name}_monitor{monitorIndex}{ext}";
        return dir.Length == 0 ? fileName : System.IO.Path.Combine(dir, fileName);
    }

    private static string BuildHdrPath(RoeSnipSettings settings, string? savedPngPath)
    {
        if (savedPngPath is not null)
        {
            return System.IO.Path.ChangeExtension(savedPngPath, ".jxr");
        }

        System.IO.Directory.CreateDirectory(settings.SaveDirectory);
        string fileName = $"roesnip_{DateTime.Now:yyyyMMdd_HHmmss}.jxr";
        return System.IO.Path.Combine(settings.SaveDirectory, fileName);
    }

    private static (double Min, double Max, double Avg) ComputeNitsStats(CapturedFrame frame)
    {
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        long count = 0;
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                double nits = frame.ReadPixelNits(x, y);
                if (nits < min) min = nits;
                if (nits > max) max = nits;
                sum += nits;
                count++;
            }
        }
        return count == 0 ? (0, 0, 0) : (min, max, sum / count);
    }

#if MACOS_BACKEND
    /// <summary>Friendly, UI-surfaced (well, stderr-surfaced - the CLI has no UI) message for a
    /// macOS TCC Screen Recording denial, plus the distinct exit code the helper contract uses for
    /// it (P4 audit fix - ScksnapHelperClient.TccDeniedExitCode, kept as one source of truth rather
    /// than a duplicated magic number). Only compiled when RoeSnip.Platform.MacOS is actually
    /// referenced (no-RID design-time builds and osx-targeted publishes - see the MACOS_BACKEND
    /// constant in RoeSnip.App.csproj): a real win-x64/linux-x64 RID publish never links that
    /// project in, so this exception type can never be thrown there either.</summary>
    private static int ReportScreenRecordingPermissionDenied(
        RoeSnip.Platform.MacOS.ScreenRecordingPermissionDeniedException ex)
    {
        FileLog.Write("RoeSnip: Screen Recording permission is required to capture the screen.");
        FileLog.Write($"  {ex.Message}");
        FileLog.Write(
            "  Grant it to 'scksnap' in System Settings > Privacy & Security > Screen Recording, then retry.");
        return RoeSnip.Platform.MacOS.ScksnapHelperClient.TccDeniedExitCode;
    }
#endif

    // Pure CLI help text, not a diagnostic - only ever printed to a terminal the user is actively
    // looking at, so it stays plain Console.Error (no point cluttering roesnip.log with it).
    internal static void PrintUsage()
    {
        Console.Error.WriteLine("Usage: RoeSnip [--diag | --capture [--monitor N] [--out path] [--jxr] | capture | settings]");
        Console.Error.WriteLine("  --diag           Print per-monitor diagnostics and exit.");
        Console.Error.WriteLine("  --capture        Capture and save a screenshot without showing any UI.");
        Console.Error.WriteLine("    --monitor N    Capture only monitor N (0-based).");
        Console.Error.WriteLine("    --out path     Output PNG path (default: roesnip_capture_monitorN.png).");
        Console.Error.WriteLine("    --jxr          Also save the untouched HDR original as .jxr.");
        Console.Error.WriteLine("  capture          Trigger the interactive capture flow in the running instance");
        Console.Error.WriteLine("                   (or start a resident instance and capture). On Wayland this is");
        Console.Error.WriteLine("                   the primary activation path - global hotkeys aren't available,");
        Console.Error.WriteLine("                   so bind a desktop-environment keyboard shortcut to it.");
        Console.Error.WriteLine("  settings         Open the settings window in the running/new instance.");
        Console.Error.WriteLine("  (no arguments)   Launch the tray app.");
    }
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // OutputType is WinExe on Windows (overridden from the
        // library default) - reattach to the invoking terminal's console so CLI verbs still print.
        TryAttachParentConsole();

        // Field-visible diagnostics (filelog-sink): as early as possible, before anything else in
        // this method could log. ConfigPaths.ConfigDirectory is the settings/config directory
        // (Settings/ConfigPaths.cs), never the install dir - the install dir gets replaced
        // wholesale by the self-updater.
        FileLog.Initialize(ConfigPaths.ConfigDirectory);

        // Top-level unhandled-exception handlers (hardening item 6, ported from the WPF app's own
        // Program.cs): registered before BuildAvaloniaApp/the dispatcher ever starts and before
        // anything else in Main could fault, so no crash path in this process can die silently.
        RegisterUnhandledExceptionHandlers();

        // `--auto` (dev-gated automation client - AppShell/AutomationServer.cs): handled here,
        // before ANY of the single-instance machinery below (CliOptions.Parse/AppComposition.
        // RunTray/RunTriggerCapture etc.), so a client invocation can never trigger the "normal
        // launch replaces/signals the running instance" takeover a bare `RoeSnip.exe` does - it
        // only ever talks to the automation pipe of whatever instance is already running. Mirrors
        // the WPF app's Program.cs:849-862.
        if (args.Length > 0 && args[0] == "--auto")
        {
            if (args.Length != 2)
            {
                // Pure CLI usage text, not a diagnostic - see PrintUsage's own doc comment.
                Console.Error.WriteLine(
                    "Usage: RoeSnip --auto '<json>'   (or --auto <command> for a zero-arg command, e.g. --auto state)");
                return 1;
            }
            return AppShell.AutomationClient.Run(args[1]);
        }

        // Hidden verbs (deliberately undocumented - not in CliOptions/PrintUsage): the target of
        // the single UAC round-trip SettingsWindow performs when the "Run as administrator"
        // checkbox is toggled from a non-elevated process (item 15). Never invoked unattended.
        // Handled here, before any single-instance machinery, mirroring the WPF app's Program.cs
        // (which intercepts these two verbs in exactly the same spot, right after --auto).
        if (args.Length == 1 && args[0] == "--enable-elevated-startup")
        {
            return AppComposition.RunEnableElevatedStartupCli?.Invoke() ?? 1;
        }
        if (args.Length == 1 && args[0] == "--disable-elevated-startup")
        {
            return AppComposition.RunDisableElevatedStartupCli?.Invoke() ?? 1;
        }

        // Bare `capture` with a resident running (the GNOME gsd keybinding spawns this on every key
        // press): poke it and exit before anything below loads - no platform assemblies (their module
        // initializers include the GStreamer stack selection, setenv + dlopen), no settings, no Avalonia.
        if (args.Length == 1 && args[0] == "capture"
            && AppShell.SingleInstance.IsResidentRunning()
            && AppShell.SingleInstance.SignalExistingInstance(AppShell.InstanceSignal.TriggerCapture))
        {
            return 0;
        }

        // Platform assemblies self-register their ICaptureBackend via [ModuleInitializer], which
        // only runs when the assembly is LOADED - and .NET loads assemblies lazily on first type
        // reference. Force-load every referenced Platform.* assembly up front so
        // CaptureBackendRegistry selection sees all candidates (ModuleInitializer
        // ordering across assemblies is unspecified, so it is resolved deterministically here).
        EnsurePlatformAssembliesLoaded();
        RegisterPlatformHooks();

        // TEMPORARY (item 20's own "internal start/stop hook for testing" - see
        // Recording/RecordingSmokeTest.cs's class doc comment for removal plan): deliberately
        // undocumented, not in CliOptions/PrintUsage, needs platform hooks/capture backends already
        // registered above so it must be dispatched here rather than alongside the elevated-startup
        // verbs further up.
        if (args.Length > 0 && args[0] == "--record-smoketest")
        {
            return Recording.RecordingSmokeTest.Run(args);
        }

        var cli = CliOptions.Parse(args);
        return cli.Mode switch
        {
            CliMode.Diag => AppComposition.RunDiagCli(),
            CliMode.Capture => AppComposition.RunCaptureCli(cli),
            CliMode.TriggerCapture => AppComposition.RunTriggerCapture(),
            CliMode.TriggerSettings => AppComposition.RunTriggerSettings(),
            _ => AppComposition.RunTray(args),
        };
    }

    /// <summary>Avalonia entry point used by AppShell/TrayApp.cs when this process becomes the
    /// resident tray instance (and by the Avalonia designer/previewer, which looks for exactly
    /// this method by convention).</summary>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            // Avalonia's default GPU cache (~28 MB) is smaller than the frozen screenshots of a
            // multi-monitor overlay (14.7 MB per 2560x1440 monitor), so Skia evicted and
            // re-uploaded them on every frame of a drag.
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 512L * 1024 * 1024 })
            // macOS: tray-only like the Windows app (accessory activation policy, no Dock icon);
            // Info.plist's LSUIElement keeps the Dock icon from flashing at launch.
            .With(new MacOSPlatformOptions { ShowInDock = false })
            .AfterPlatformServicesSetup(_ =>
            {
#if LINUX_BACKEND
                // One render loop serves every window: run it at the fastest monitor's rate
                // (slower monitors just present fewer of the frames). 60 Hz keeps Avalonia's own.
                if (OperatingSystem.IsLinux())
                {
                    double? hz = RoeSnip.Platform.Linux.X11RefreshRate.MaxHz();
                    int fps = hz is { } rate ? Math.Clamp((int)Math.Round(rate), 30, 360) : 60;
                    FileLog.Write($"RoeSnip: fastest monitor refresh {(hz is { } r ? r.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + " Hz" : "unknown")}");
                    if (fps > 60)
                    {
                        RoeSnip.App.AppShell.RenderRate.ApplyX11(fps);
                    }
                }
#endif
            })
            .LogToTrace();

    private static void EnsurePlatformAssembliesLoaded()
    {
        foreach (var name in new[] { "RoeSnip.Platform.Windows", "RoeSnip.Platform.MacOS", "RoeSnip.Platform.Linux" })
        {
            try
            {
                var asm = System.Reflection.Assembly.Load(name);
                // Assembly.Load alone does NOT run [ModuleInitializer] - initializers fire on
                // first code access, which never happens for backends reached only through
                // CaptureBackendRegistry. Run the module constructor explicitly. (Windows worked
                // without this only because RegisterPlatformHooks touches a Platform.Windows type.)
                System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
                    asm.ManifestModule.ModuleHandle);
            }
            catch
            {
                // Not part of this TFM/RID's build - expected (sec 1.7's conditional references).
            }
        }
    }

    private static void RegisterPlatformHooks()
    {
#if WINDOWS
        // Wires the "WriteHdrExport set by RoeSnip.Platform.Windows's
        // JxrWriter" hook: Platform.Windows cannot reference this assembly (App references it, not
        // vice versa), so the App wires the hook on the windows TFM instead. Compiled only when
        // Platform.Windows is referenced (windows TFM, win/empty RID).
        AppComposition.WriteHdrExport = RoeSnip.Platform.Windows.JxrWriter.Write;
        // Cross-monitor selection (item 09) HDR save - see WriteHdrExportSpanning's own doc comment.
        AppComposition.WriteHdrExportSpanning = RoeSnip.Platform.Windows.JxrWriter.WriteSpanning;
        // Overlay keyboard focus (WPF ForegroundActivator + SessionKeyboardHook).
        AppComposition.ClaimForeground = RoeSnip.Platform.Windows.OverlayForeground.Claim;
        AppComposition.IsForeground = RoeSnip.Platform.Windows.OverlayForeground.IsForeground;
        AppComposition.InstallSessionKeyHook = RoeSnip.Platform.Windows.OverlayForeground.InstallSessionKeyHook;
#else
        // Linux and macOS write the same 128bppRGBAFloat scRGB .jxr through the bundled JxrEncApp;
        // without it (a dev build) the Save HDR button and the auto copy stay off.
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && JxrExport.IsAvailable)
        {
            AppComposition.WriteHdrExport = JxrExport.Write;
            AppComposition.WriteHdrExportSpanning = JxrExport.WriteSpanning;
        }
#endif
    }

    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private static void TryAttachParentConsole()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            // Fails harmlessly when double-clicked (no parent console) or when std handles are
            // already redirected; must run before any Console output so .NET binds the attached
            // console's handles.
            AttachConsole(AttachParentProcess);
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>Wires the two process-wide exception funnels an Avalonia app needs so no crash path
    /// can escape both FileLog and CrashMarker (unhandled-exception-handlers hardening item, ported
    /// from the WPF app's own Program.cs). Avalonia has no separate dispatcher exception event the
    /// way WinForms' Application.ThreadException is - UI-thread (Dispatcher) exceptions that aren't
    /// caught locally surface through AppDomain.UnhandledException just like any other thread's, so
    /// a single handler there covers both.
    ///
    /// - AppDomain.CurrentDomain.UnhandledException covers every thread, including the Avalonia
    ///   Dispatcher/UI thread. The CLR terminates the process right after this handler returns
    ///   (IsTerminating is always true for this event on .NET 8) - nothing more to do than log.
    /// - TaskScheduler.UnobservedTaskException does NOT crash the process on .NET 8 (unlike .NET
    ///   Framework's default); a faulted Task nobody awaited would otherwise vanish without a trace
    ///   the next time it's finalized. Log only.</summary>
    private static void RegisterUnhandledExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            string details = e.ExceptionObject is Exception ex ? ex.ToString() : e.ExceptionObject?.ToString() ?? "(null)";
            FileLog.Write("RoeSnip: unhandled exception:\n" + details);
            CrashMarker.Write(ConfigPaths.ConfigDirectory, AppShell.UpdateManager.CurrentVersionText);
            // No explicit Environment.Exit: the CLR terminates the process right after this handler
            // returns for a genuinely unhandled exception (e.IsTerminating is true on .NET 8).
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            FileLog.Write("RoeSnip: unobserved task exception:\n" + e.Exception);
        };
    }
}
