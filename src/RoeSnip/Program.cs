using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using RoeSnip.Core.Clipboard;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Sharing;

namespace RoeSnip;

/// <summary>Which container the Record toolbar button/menu asked for. Set on
/// <see cref="OverlayResult.RecordingRequested"/> by Overlay/OverlayController.cs (WP-B); consumed
/// by Recording/RecordingController.cs (WP-D) via the <see cref="AppComposition.StartRecording"/>
/// hook. A plain flat enum (mirrors <see cref="CliMode"/>'s style) since it never carries a
/// payload of its own.</summary>
public enum RecordingFormat { Mp4, Gif }

/// <summary>Data-only "the user asked to record" marker packaged onto <see cref="OverlayResult"/>
/// by OverlayController.Record - see that method's doc comment for why it's a payload record
/// rather than a bare bool+enum pair (keeps OverlayResult's constructor call sites readable).</summary>
public sealed record RecordingRequest(RecordingFormat Format);

/// <summary>Cross-monitor selection HDR save: one contributing monitor's own RAW CapturedFrame
/// (untouched, no tone-mapping) plus the crop-local rect (relative to that frame's own (0,0)) and
/// the destination offset (relative to the spanning selection's own composite canvas origin) that
/// place its pixels correctly in the stitched output. A list of these - one per monitor the
/// selection actually touches - is what <see cref="OverlayResult.SpanningFrameCrops"/> carries, and
/// what AppComposition.WriteJxrSpanning (Imaging/JxrWriter.cs, WP-C) consumes: see that hook's own
/// doc comment for why stitching raw scRGB crops from different monitors is well-defined (unlike
/// stitching already-tone-mapped ones would be) - every field here uses only WP-A leaf types
/// (Capture.CapturedFrame, Capture.RectPhysical), same discipline as OverlayResult itself, so
/// Overlay (WP-B, which populates this) never has to reference WP-C's JxrWriter directly.</summary>
public sealed record SpanningFrameCrop(Capture.CapturedFrame Frame, Capture.RectPhysical LocalCropPx, int DestX, int DestY);

/// <summary>Data-only result of one overlay session. The Overlay package (WP-B) produces this;
/// it performs Copy (clipboard) and Save (PNG dialog + file write) itself before returning, using
/// only WP-A leaf APIs (PngWriter) and its own ClipboardService - so those two actions need no
/// hook. Only the cross-cutting bits (HDR export, "saved" tray balloon, recording) are threaded
/// back through AppComposition, because they need WP-C/WP-D types (JxrWriter, ITrayNotifier,
/// RecordingController) that Overlay must not reference directly.</summary>
public sealed record OverlayResult(
    Capture.MonitorInfo Monitor,
    Capture.RectPhysical SelectionPx,      // selection rect, relative to Monitor.BoundsPx origin
    Imaging.SdrImage RenderedImage,         // tone-mapped crop with annotations burned in
    Capture.CapturedFrame SourceFrame,       // original (uncropped) frame for this monitor - for HDR export
    bool CopyPerformed,                      // true if Overlay already wrote PNG+CF_DIBV5 to the clipboard
    string? SavedPngPath,                    // non-null if the user used Save and it succeeded
    bool SaveHdrRequested,                   // true if the user clicked "Save HDR" (independent of settings.AutoSaveHdrCopy)
    RecordingRequest? RecordingRequested = null, // non-null if the user clicked Record MP4/GIF - trailing optional param, non-breaking
    // Cross-monitor selection (multimon-selection): non-null when RenderedImage is a byte composite
    // stitched from multiple monitors' own already-tone-mapped crops (OverlaySession.
    // RenderSpanningSelection), in which case Monitor/SelectionPx/SourceFrame above describe only
    // the PRIMARY monitor (whichever held the drag-end cursor) - they exist purely to satisfy this
    // record's non-nullable shape and must not be used for anything beyond that when this is set.
    // This is what RunCaptureFlowAsync's HDR-export branch checks to route to WriteJxrSpanning
    // (using SpanningFrameCrops below) instead of the single-monitor WriteJxr(SourceFrame,
    // SelectionPx) call. Virtual-desktop physical pixels.
    Capture.RectPhysical? SpanningVirtualSelectionPx = null,
    // Cross-monitor selection HDR save: every contributing monitor's own raw-frame crop geometry
    // (see SpanningFrameCrop's own doc comment), non-null exactly when SpanningVirtualSelectionPx
    // is - populated unconditionally on a spanning result (not just when SaveHdrRequested is true),
    // mirroring how SourceFrame/SelectionPx above are always populated regardless of what the user
    // clicked, so settings.AutoSaveHdrCopy works the same way for a spanning result as for a plain
    // one. SaveHdrRequested (above) still reflects what the user actually asked for on THIS
    // capture; this field just makes it possible to honor that (or the settings-driven auto-copy)
    // when the answer is yes.
    IReadOnlyList<SpanningFrameCrop>? SpanningFrameCrops = null
);

/// <summary>Settings data shape (docs/architecture.md). Persistence (JSON load/save, fail-closed-on-unreadable)
/// is WP-C's job in App/Settings.cs; this record is the pure shape so WP-A's composition root and
/// WP-B's overlay can reference it without depending on WP-C's persistence file.</summary>
public sealed record RoeSnipSettings : RoeSnip.Core.Recording.IRecordingOptionSettings
{
    public int SchemaVersion { get; init; } = 1;
    public uint HotkeyModifiers { get; init; } = 0;              // MOD_* flags (0 = PrintScreen alone)
    public uint HotkeyVirtualKey { get; init; } = 0x2C;          // VK_SNAPSHOT
    public string SaveDirectory { get; init; } = DefaultSaveDirectory();
    public bool AutoSaveHdrCopy { get; init; } = false;
    public double? ToneMapKneeOverride { get; init; } = null;     // null => ToneMapper default (0.90)
    public double? ToneMapPeakOverride { get; init; } = null;     // null => derive from monitor
    public bool RunAtStartup { get; init; } = false;
    public bool RunAtStartupDefaulted { get; init; } = false;     // RunAtStartup turned on once by default for the installed copy
    public bool CopyOnSelect { get; init; } = false;              // confirming a selection also performs Copy
    public bool PrintScreenPromptAnswered { get; init; } = false; // legacy: the old startup consent dialog was answered
    public bool TakeOverSystemPrintScreen { get; init; } = true;  // Snipping Tool's PrintScreen is switched off (RoeSnip.Core.Settings.SnippingToolTakeover)
    public string? PrintScreenSnippingBackup { get; init; } = null; // PrintScreenKeyForSnippingEnabled before the takeover ("absent" or the number)
    public bool ColorPickerEnabled { get; init; } = false;        // false => no click-to-pick, no ColorPickerWindow, no loupe colour codes

    /// <summary>The overlay's Copy and Upload shortcuts, same MOD_*/virtual-key shape as the
    /// capture hotkey above. See RoeSnip.Core.Settings.OverlayShortcuts for the defaults, the
    /// matching rule and the fixed keys neither may take.</summary>
    public uint CopyShortcutModifiers { get; init; } = RoeSnip.Core.Settings.OverlayShortcuts.DefaultCopyModifiers;
    public uint CopyShortcutVirtualKey { get; init; } = RoeSnip.Core.Settings.OverlayShortcuts.DefaultCopyVirtualKey;
    public uint UploadShortcutModifiers { get; init; } = RoeSnip.Core.Settings.OverlayShortcuts.DefaultUploadModifiers;
    public uint UploadShortcutVirtualKey { get; init; } = RoeSnip.Core.Settings.OverlayShortcuts.DefaultUploadVirtualKey;

    // ---------- UX round 2 (additive; see docs/architecture.md addendum / Overlay/ColorPickerWindow etc.) ----------

    /// <summary>Last 8 picked colors from the standalone ColorPickerWindow's eyedropper ("Pick"),
    /// newest first, stored as "#RRGGBB". Deduplicated (a re-pick of an existing entry moves it to
    /// the front rather than adding a second copy) via Overlay/BoundedColorList.Push.</summary>
    public List<string> RecentPickedColors { get; init; } = new();

    /// <summary>LEGACY (superseded by <see cref="ColorFormats"/>, the ordered/editable format
    /// list): the original four per-format visibility toggles plus the short-lived HSV/CMYK pair.
    /// Kept - read once as the migration seed by ColorFormatCatalog.EffectiveFormats, never
    /// written or displayed separately - so a downgrade to an older build still sees its
    /// choices, mirroring the CustomColors -> PaletteColors migration pattern below.</summary>
    public bool ColorFormatShowHex { get; init; } = true;
    public bool ColorFormatShowRgb { get; init; } = true;
    public bool ColorFormatShowHsl { get; init; } = true;
    public bool ColorFormatShowNits { get; init; } = true;
    public bool ColorFormatShowHsv { get; init; } = false;
    public bool ColorFormatShowCmyk { get; init; } = false;

    /// <summary>The ordered color-format list shown by BOTH readout surfaces (the
    /// ColorPickerWindow's rows and the magnifier loupe's value lines), managed from the picker's
    /// gear popover: toggle, reorder, and add/edit/delete custom entries. Each entry's Format is a
    /// ColorFormatTemplate string ("%Re"/"%Hu"/... parameters - see that class). Empty (the
    /// default) means "not migrated yet": consumers seed from ColorFormatCatalog.BuiltIns with the
    /// legacy ColorFormatShow* bools applied, and only persist the list once the user first edits
    /// it (same contract as <see cref="PaletteColors"/>).</summary>
    public List<ColorFormatEntry> ColorFormats { get; init; } = new();

    /// <summary>Last-used text-annotation style (toolbar's text-style group), applied to new text
    /// annotations and carried across overlay sessions.</summary>
    public string TextFontFamily { get; init; } = "Segoe UI";
    public double TextFontSize { get; init; } = 20.0;
    public bool TextBold { get; init; } = false;
    public bool TextItalic { get; init; } = false;

    /// <summary>Custom colors chosen via the toolbar's "+" swatch (System.Windows.Forms.ColorDialog),
    /// stored as "#RRGGBB", newest first, capped at 8 (LRU - see Overlay/BoundedColorList.Push),
    /// rendered as extra swatches in the toolbar after the built-in presets.
    /// LEGACY as of UX round 5: superseded by <see cref="PaletteColors"/> (the whole palette is
    /// editable now); kept - read once as migration seed, never written or displayed separately -
    /// so a downgrade to an older build still sees its custom colors.</summary>
    public List<string> CustomColors { get; init; } = new();

    // ---------- UX round 5 (additive) ----------

    /// <summary>The toolbar's entire swatch palette (UX round 5, item 3): "#RRGGBB" strings in
    /// display order, fully user-editable (right-click Replace/Remove, "+" appends), capped at
    /// Overlay/SwatchPalette.MaxColors (12). Empty (the default) means "not migrated yet": consumers
    /// seed from SwatchPalette.DefaultColors + any legacy <see cref="CustomColors"/> via
    /// SwatchPalette.EffectivePalette and only persist the list once the user first edits it.</summary>
    public List<string> PaletteColors { get; init; } = new();

    /// <summary>MP4 recording audio sources, toggled from the toolbar's Record dropdown and
    /// persisted immediately. Both default off: a screen recorder must never capture the user's
    /// microphone or system audio without an explicit opt-in. GIF recordings ignore both.</summary>
    public bool RecordMicrophone { get; init; } = false;
    public bool RecordSystemAudio { get; init; } = false;

    /// <summary>GIF recording size/quality tier, chosen from the recording chrome's Setup-only GIF
    /// row and persisted immediately (same SettingsStore.Save best-effort pattern as the audio
    /// toggles above). A plain string, not the <see cref="RoeSnip.Core.Recording.Gif.GifSizePreset"/> enum
    /// itself - this record's JSON persistence style keeps every field JSON-primitive so the file
    /// stays human-editable and forward/backward compatible across builds that add or reorder enum
    /// members. Parsed via <see cref="RoeSnip.Core.Recording.Gif.GifSizePresets.Parse"/>, which fails safe to
    /// "Quality" (this default) for any unknown or corrupt value rather than throwing.</summary>
    public string GifSizePreset { get; init; } = "Quality";

    /// <summary>MP4 recording size/quality tier - the same recording-chrome size row as
    /// <see cref="GifSizePreset"/> above, but format's own separate memory: switching between GIF
    /// and MP4 takes must not clobber the other format's last-picked tier. Same plain-string,
    /// same <see cref="RoeSnip.Core.Recording.Gif.GifSizePresets.Parse"/> fail-safe-to-"Quality" convention,
    /// and (despite the "Gif"-namespaced parser/enum - see that enum's own doc comment for why it
    /// wasn't moved) the SAME <see cref="RoeSnip.Core.Recording.Gif.GifSizePreset"/> enum, not a parallel
    /// MP4-only one.</summary>
    public string Mp4SizePreset { get; init; } = "Quality";

    /// <summary>GIF recording framerate (quality/framerate decoupling workstream, stage 3;
    /// widened from four fixed choices to a free integer slider by the quality/fps expansion
    /// workstream - see RecordingChrome's FPS row): the chrome's FPS slider persists here,
    /// independent of <see cref="GifSizePreset"/> - the two axes are orthogonal user choices now
    /// (see RoeSnip.Core's Recording/RecordingSizeEstimator.cs own doc comment for why). A plain int, not
    /// validated at load time: an old build, a hand-edited settings file, or a future build's
    /// differently-shaped range could all leave a value here that falls outside today's
    /// <see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.GifMinFps"/>..<see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.GifMaxFps"/>
    /// range - rather than throw or silently keep an invalid capture rate, every USE site clamps
    /// this through <see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.ClampFps"/> against those live
    /// bounds (same fail-safe-at-use-time convention <see cref="GifSizePreset"/>'s own
    /// <see cref="RoeSnip.Core.Recording.Gif.GifSizePresets.Parse"/> already uses). Default matches
    /// <see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.GifDefaultFps"/>.</summary>
    public int GifFps { get; init; } = 25;

    /// <summary>MP4 recording framerate - same fail-safe-at-use-time contract as
    /// <see cref="GifFps"/> above, clamped against
    /// <see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.Mp4MinFps"/>..<see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.Mp4MaxFps"/>
    /// instead, and its own independent settings key (format-specific memory, same split as
    /// <see cref="GifSizePreset"/>/<see cref="Mp4SizePreset"/>). Default matches
    /// <see cref="RoeSnip.Core.Recording.RecordingSizeEstimator.Mp4DefaultFps"/>.</summary>
    public int Mp4Fps { get; init; } = 30;

    // ---------- Sharing/upload subsystem (Sharing/*) ----------

    /// <summary>Configured share-upload provider instances: built-in providers the user has touched
    /// (credentials/enabled state), plus every "Custom..." one they've added. Never carries a
    /// not-yet-configured built-in's row - see Sharing/ShareProviderCatalog.EffectiveConfigs, which
    /// layers a fresh disabled placeholder for every untouched built-in on top of this list at read
    /// time so this stays empty on a fresh install rather than pre-populating seven rows nobody
    /// asked for. Stored PLAINTEXT like every other RoeSnipSettings field, INCLUDING each config's
    /// API keys/tokens (Sharing/ShareProviderConfig.Values) - the settings UI says so explicitly next
    /// to any secret field.</summary>
    public List<ShareProviderConfig> ShareProviders { get; init; } = new();

    /// <summary>Which configured provider (by Sharing/ShareProviderConfig.Id) a plain Share click
    /// uploads to. Null, or a stale/disabled id, falls back to the first enabled configured provider
    /// - see Sharing/ShareManager.ResolveDefault.</summary>
    public string? DefaultShareProviderId { get; init; } = null;

    /// <summary>How often the tray resident re-checks GitHub Releases for a newer build (periodic
    /// auto-update), a plain string like <see cref="GifSizePreset"/> above rather than the
    /// <see cref="RoeSnip.Core.Updates.UpdateCheckFrequency"/> enum itself - same human-editable,
    /// forward/backward compatible JSON rationale. Parsed via
    /// <see cref="RoeSnip.Core.Updates.UpdateCheckFrequencies.Parse"/>, which fails safe to "Hourly"
    /// (this default) for any unknown or corrupt value. That fail-safe default matters beyond the
    /// usual settings-compat story: a check that only ever runs once at startup almost never
    /// actually fires anything for a tray resident that stays running for weeks between launches,
    /// so the periodic cadence this field selects is the mechanism that actually delivers updates -
    /// the startup check is just its first iteration. A settings.json from any build that predates
    /// this field is missing it entirely and deserializes straight to "Hourly"; that upgrade from
    /// effectively-never-periodic to hourly checking is the intended fix, not a migration to write
    /// code for.</summary>
    public string UpdateCheckFrequency { get; init; } = "Hourly";

    // ---------- Advanced recording options (Settings > Recording); see RecordingOptions ----------
    public string RecRateControl { get; init; } = "Auto";   // Auto | ConstantQuality | Bitrate
    public int RecQuality { get; init; } = 20;              // 1 best .. 51 worst
    public int RecBitrateKbps { get; init; } = 16000;
    public string RecEncoder { get; init; } = "Auto";       // Auto | Hardware | Software
    public double RecKeyframeSeconds { get; init; } = 2.0;
    public int RecAudioBitrateKbps { get; init; } = 160;
    public int RecScalePercent { get; init; } = 100;
    public bool RecShowCursor { get; init; } = true;
    public bool RecSmoothMotion { get; init; } = true;
    public int RecCountdownSeconds { get; init; } = 0;
    public int RecMaxDurationSeconds { get; init; } = 0;    // 0 = no limit
    public int RecGifColors { get; init; } = 0;             // 0 = the size tier's own
    public string RecGifDither { get; init; } = "Auto";     // Auto | None | Ordered | FloydSteinberg | SierraLite
    public int RecGifDitherStrength { get; init; } = 80;
    public int RecGifLoopCount { get; init; } = 0;          // NETSCAPE count, 0 = forever

    public static RoeSnipSettings Default { get; } = new();

    private static string DefaultSaveDirectory() =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "RoeSnip");
}

/// <summary>One row of <see cref="RoeSnipSettings.ColorFormats"/>. For a built-in entry Name
/// matches a ColorFormatCatalog.BuiltIns name and Format holds that built-in's template (kept in
/// the settings file so the row survives even if a future build renames/retires the built-in);
/// for a user-defined entry (<see cref="IsCustom"/>) both are free-form. Persisted PascalCase like
/// every other settings type; unknown fields are ignored on load (forward compat).</summary>
public sealed record ColorFormatEntry
{
    public string Name { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public bool IsCustom { get; init; } = false;

    /// <summary>Whether this format ALSO renders under the magnifier loupe's pixel preview (the
    /// loupe shows the subset of enabled formats with this on, so it can stay tighter than the
    /// picker window's rows). Defaults true so entries persisted before this field existed keep
    /// the old both-surfaces behavior.</summary>
    public bool InLoupe { get; init; } = true;
}

/// <summary>Implemented by App/TrayApp.cs (WP-C). Passed into AppComposition.RunCaptureFlowAsync
/// so the interactive flow can surface balloons without Program.cs referencing TrayApp directly.</summary>
public interface ITrayNotifier
{
    void ShowSavedBalloon(string filePath);
    void ShowError(string message);

    // Sharing/upload subsystem: ShowShareUploadedBalloon used to live here (a share upload's result
    // surfaced via a tray balloon). Removed - ShareResultWindow (Sharing/ShareFlowPresenter) now
    // owns that whole progress/success/failure lifecycle directly, so ITrayNotifier only ever needs
    // to know about non-share errors (ShowError) again.
}

public enum CliMode { None, Diag, Capture }

public sealed record CliOptions(CliMode Mode, int? Monitor, string? Out, bool Jxr)
{
    // Grammar: --diag | --capture [--monitor N] [--out path] [--jxr]
    // Unknown/malformed args => Mode=None and Program.Main prints usage to stderr, exit 1.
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

/// <summary>Composition root. WP-A owns this class and file. WP-B/WP-C register their
/// capability into the hooks via [ModuleInitializer] in their own files; they never call
/// anything here except by having Program.cs's own logic invoke the hooks.</summary>
public static class AppComposition
{
    // Set by App/Settings.cs (WP-C). Null => RoeSnipSettings.Default is used everywhere.
    public static Func<RoeSnipSettings>? LoadSettings { get; set; }

    // Set by App/TrayApp.cs. Opens Settings scrolled to the Recording section (recording panel "More options").
    public static Action? OpenRecordingSettings { get; set; }

    // Set by Overlay/OverlayController.cs (WP-B). The trailing ITrayNotifier? (Sharing/* subsystem
    // addition) is what OverlaySession.ShareCurrentSelection uses to surface the toolbar Share
    // button's result (URL-copied balloon / honest error balloon) - added here rather than
    // threaded through some separate hook because it has to be in hand for the WHOLE overlay
    // session (Share can be clicked at any point while a selection exists), not just once at the
    // very end the way StartRecording's own notifier only matters after the overlay already closed.
    public static Func<
        IReadOnlyList<(Capture.CapturedFrame Frame, Imaging.SdrImage Preview)>,
        RoeSnipSettings,
        ITrayNotifier?,
        Task<OverlayResult?>>? RunOverlay { get; set; }

    // Set by Imaging/JxrWriter.cs (WP-C). Writes frame (cropped to cropPx) as .jxr to path.
    public static Action<string, Capture.CapturedFrame, Capture.RectPhysical>? WriteJxr { get; set; }

    // Set by Imaging/JxrWriter.cs (WP-C). Cross-monitor selection HDR save: stitches every
    // contributing monitor's own raw-frame crop (SpanningFrameCrop) into one canvas sized to the
    // virtual selection rect and writes it as .jxr to path - see JxrWriter.WriteSpanning's own doc
    // comment for why this is well-defined (raw scRGB is one absolute linear space regardless of
    // which monitor a pixel came from) where stitching already-tone-mapped SDR crops would not be.
    public static Action<string, Capture.RectPhysical, IReadOnlyList<SpanningFrameCrop>>? WriteJxrSpanning { get; set; }

    // Set by Recording/RecordingController.cs. Starts a recording session for the given monitor/
    // selection/format. The returned Task completes once the recording has STARTED (chrome shown,
    // capture loop running) - NOT once it finishes. On success, CaptureGate ownership transfers to
    // RecordingController, which calls CaptureGate.Exit() exactly once when the recording ends
    // (Stop or Cancel). On failure (the Task throws), RecordingController must NOT have taken gate
    // ownership - RunCaptureFlowAsync's own finally still releases it.
    public static Func<Capture.MonitorInfo, Capture.RectPhysical, RecordingFormat, RoeSnipSettings, ITrayNotifier?, Task>? StartRecording { get; set; }

    // Set by App/TrayApp.cs (WP-C). Runs the tray message loop; returns process exit code on quit.
    public static Func<string[], int>? RunTrayApp { get; set; }

    // Set by Overlay/OverlayController.cs (WP-B). Review fix (r5-latency S2): TrayApp's
    // MarkTriggerTimestamp call stamps a pending trigger BEFORE RunCaptureFlowAsync is invoked, so
    // every dead-end exit path below that never reaches RunOverlay must discard it here - otherwise
    // it sits stale until whatever OverlaySession runs next (which may be an entirely unrelated
    // pick-mode session, or a much-later hotkey press) silently inherits it. Routed through this hook
    // rather than a direct RoeSnip.Overlay.OverlayController reference so Program.cs (WP-A) stays
    // free of a WP-B dependency, matching RunOverlay's own hook pattern above.
    public static Action? ClearPendingOverlayTrigger { get; set; }

    // Set by App/ElevationManager.cs (WP-C). Hidden CLI verbs used only for the UAC round-trip when
    // SettingsWindow's "Run as administrator" checkbox is toggled from a non-elevated process - see
    // Program.Main. Both require the process to already be elevated (Verb=runas got it there) and
    // print a result instead of showing any UI.
    public static Func<int>? RunEnableElevatedStartupCli { get; set; }
    public static Func<int>? RunDisableElevatedStartupCli { get; set; }

    /// <summary>WP-A only. Implements --diag.</summary>
    public static int RunDiagCli()
    {
        var monitors = Capture.MonitorEnumerator.Enumerate();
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

    /// <summary>WP-A only for the PNG path. If cli.Jxr and WriteJxr is null, prints a warning to
    /// stderr but still writes the PNG and returns 0 (graceful degrade, so this method is fully
    /// testable before WP-C exists) - a bare `--capture --jxr` with WriteJxr unavailable is NOT
    /// treated as a hard failure.</summary>
    public static int RunCaptureCli(CliOptions cli)
    {
        var captureService = new Capture.CaptureService();
        var captureWatch = System.Diagnostics.Stopwatch.StartNew();
        var frames = captureService.CaptureAll(monitors: null, onlyMonitorIndex: cli.Monitor);
        captureWatch.Stop();
        // Latency instrumentation (stderr, like RunCaptureFlowAsync's capture-to-overlay line) so
        // hotkey-feel regressions are measurable from the CLI without launching the tray app.
        FileLog.Write($"RoeSnip: capture {captureWatch.ElapsedMilliseconds} ms");
        if (frames.Count == 0)
        {
            FileLog.Write("RoeSnip: capture failed on every monitor.");
            return 1;
        }

        var toneMapOpts = new Color.ToneMapOptions();
        bool anyWriteFailed = false;

        foreach (var frame in frames)
        {
            var (min, max, avg) = ComputeNitsStats(frame);
            Console.WriteLine(
                $"[{frame.Monitor.Index}] {frame.Monitor.DeviceName}  {frame.Width}x{frame.Height}  " +
                $"advancedColor={frame.Monitor.AdvancedColorActive}  format={frame.Format}  " +
                $"sdrWhite={frame.Monitor.SdrWhiteNits:0}nits  min={min:0.0}nits  max={max:0.0}nits  avg={avg:0.0}nits");

            var image = Imaging.SdrImage.FromCapturedFrame(frame, toneMapOpts);
            string outPath = ResolveCaptureOutPath(cli.Out, frame.Monitor.Index, frames.Count);
            try
            {
                string? outDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(outPath));
                if (!string.IsNullOrEmpty(outDir))
                {
                    System.IO.Directory.CreateDirectory(outDir);
                }

                Imaging.PngWriter.WriteFile(outPath, image);
                Console.WriteLine($"  wrote {outPath}");
            }
            catch (Exception ex)
            {
                anyWriteFailed = true;
                FileLog.Write($"RoeSnip: failed to write {outPath}: {ex.Message}");
            }

            if (cli.Jxr)
            {
                if (WriteJxr is not null)
                {
                    try
                    {
                        string jxrPath = System.IO.Path.ChangeExtension(outPath, ".jxr");
                        var fullFrameRect = new Capture.RectPhysical(0, 0, frame.Width, frame.Height);
                        WriteJxr(jxrPath, frame, fullFrameRect);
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
                    FileLog.Write("RoeSnip: HDR export unavailable, the App package is not present in this build.");
                }
            }

            frame.Dispose();
        }

        return anyWriteFailed ? 1 : 0;
    }

    /// <summary>Entry point for launching the tray app (no CLI args). If RunTrayApp is null
    /// (App/* not built yet), prints an error and returns 1.</summary>
    public static int RunTray(string[] args)
    {
        // Hidden tray-level flags handled inside TrayApp.Run itself (not part of the --diag/--capture
        // CLI grammar in CliOptions, so they land here as Mode=None): --signal-capture pokes a running
        // instance to snip, --self-update-now force-updates the installed copy, --automation starts
        // the dev-gated automation pipe (App/AutomationServer.cs) alongside the normal tray/hotkey/
        // pipe flow. Pass those through; only a genuinely unrecognized argument is a usage error.
        bool allTrayFlags = args.Length > 0 && args.All(a => a is "--signal-capture" or "--self-update-now" or "--automation");
        // The bare verbs, as in the Avalonia app: ask the resident to capture / open Settings, or
        // become the resident and do it.
        bool verb = args.Length == 1 && args[0] is "capture" or "settings";
        if (args.Length > 0 && !allTrayFlags && !verb)
        {
            PrintUsage();
            return 1;
        }

        if (RunTrayApp is null)
        {
            FileLog.Write("RoeSnip: the tray app is unavailable in this build (App package not present).");
            return 1;
        }

        return RunTrayApp(args);
    }

    // Reentrancy guard (audit finding B): TriggerCapture can be invoked from the hotkey, the tray
    // menu, icon double-click, and the second-instance pipe. All four funnel into this one method.
    // The gate is shared with OverlayController's pick-mode capture (CaptureGate) so a hotkey press
    // can't stack an overlay set over a pick-mode session or vice versa - two overlay stacks must
    // never coexist (one would screenshot the other's UI).

    /// <summary>Upper bound on how long a trigger waits for CaptureAll before abandoning it (see
    /// the deadline block inside RunCaptureFlowAsync). Chosen well above the worst LEGITIMATE case
    /// (every capture-internal timeout on every monitor, serialized on a cold threadpool, is still
    /// single-digit seconds) so it only ever fires on a genuinely wedged driver call - which has no
    /// native timeout of its own and would otherwise hold the flash dim and CaptureGate forever.</summary>
    internal static readonly TimeSpan CaptureDeadline = TimeSpan.FromSeconds(15);

    // Rate limit for the "capture already in progress" balloon (UI thread only - every caller of
    // RunCaptureFlowAsync starts it there and the drop branch runs before any await).
    private static long s_lastBusyNoticeTick;

    // Diagnosability (2026-08 idle-latency investigation): Environment.TickCount64 timestamp of the
    // last trigger that actually won CaptureGate (0 = none yet this process). See
    // RoeSnip.Core.Diagnostics.IdleGapLog's doc comment for why this exists and why the gap is
    // logged. TickCount64 (not DateTime/UtcNow) deliberately - monotonic and immune to the
    // wall-clock jumps a system RTC can exhibit around sleep/resume (observed once in the field log).
    private static long s_lastTriggerStartTicks;

    /// <summary>The interactive capture flow: capture all monitors, run the overlay, then handle
    /// the cross-cutting follow-ups (HDR auto-save / Save-HDR button, "saved" balloon). Called by
    /// WP-C's HotkeyManager (on hotkey) and TrayApp's "Capture" menu item, passing itself as
    /// notifier. If RunOverlay is null, calls notifier.ShowError and returns.</summary>
    public static async Task RunCaptureFlowAsync(RoeSnipSettings settings, ITrayNotifier? notifier)
    {
        if (RunOverlay is null)
        {
            notifier?.ShowError("Overlay unavailable in this build (Overlay package not present).");
            // Review fix: this trigger will never reach RunOverlay/OverlaySession - discard its
            // timestamp rather than leaving it for some later, unrelated session to inherit.
            ClearPendingOverlayTrigger?.Invoke();
            return;
        }

        // Cold-start CaptureGate race fix (r5-latency, S5): if the startup warmup thread is still
        // running its Warmup* steps but hasn't reached WarmupCaptureSessions' TryEnter yet, the gate
        // itself is still free - a trigger landing in exactly that window would WIN CaptureGate
        // against the warmup and then pay first-time D3D/WGC device init itself (measured: 292-1003
        // ms for the real capture) instead of riding the warmup's own init (measured: ~20 ms once the
        // warmup has actually provisioned everything). Waiting here is strictly better: the flash
        // (S1, now on by default) has already dimmed the screen by this point, so the wait is
        // invisible, and a wedged/slow warmup still can't brick the hotkey - the poll gives up after
        // 5 seconds and proceeds regardless.
        if (CaptureGate.WarmupPending)
        {
            var warmupWait = System.Diagnostics.Stopwatch.StartNew();
            while (CaptureGate.WarmupPending && warmupWait.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(25);
            }
        }

        bool entered = CaptureGate.TryEnter();
        if (!entered && CaptureGate.HeldByWarmup)
        {
            // The gate is held by the sub-second startup warmup capture, not a real session. A
            // PrtScr press landing in that window is a deliberate user action - wait the warmup
            // out (bounded) instead of silently dropping the press, which made an early press
            // right after app launch do nothing at all.
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!entered && wait.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(25);
                entered = CaptureGate.TryEnter();
            }
        }
        if (!entered)
        {
            FileLog.Write("RoeSnip: capture already in progress; ignoring trigger.");
            // Review fix: same reasoning as the RunOverlay-null branch above - this trigger is being
            // dropped and will never construct an OverlaySession.
            ClearPendingOverlayTrigger?.Invoke();
            // Diagnosability (post-sleep stall fix): a silently swallowed trigger reads as "the
            // hotkey does nothing" - say why, rate-limited so hotkey auto-repeat can't spam
            // balloons. (A trigger during a RECORDING never reaches here - TrayApp routes that to
            // stop-and-save before this method is called.)
            long now = Environment.TickCount64;
            if (now - s_lastBusyNoticeTick >= 5_000)
            {
                s_lastBusyNoticeTick = now;
                notifier?.ShowError("A capture is already in progress. Finish or cancel it (Esc) first.");
            }
            return;
        }

        // Recording hand-off (Recording/RecordingController.cs): set to true the moment
        // StartRecording's Task completes successfully, meaning RecordingController now owns
        // CaptureGate and will call CaptureGate.Exit() itself when the recording ends. Left false
        // on every other path (including a StartRecording failure) so the finally below releases
        // the gate exactly once, on exactly one owner.
        bool gateTransferred = false;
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

            // Off the UI thread (post-sleep stall fix): this used to run CaptureAll() inline on the
            // dispatcher thread, so a slow capture (stale post-resume D3D/WGC state can burn multiple
            // 1200 ms frame-wait timeouts per monitor; a wedged driver call has no timeout at all)
            // froze the whole pump - flash stuck on screen with every hide path queued behind the
            // block, Esc undeliverable, tray menu stuck open. The capture stack is thread-agnostic
            // (warmup has always run this exact CaptureAll on its own background thread; the WGC
            // frame pool is CreateFreeThreaded), so hop it to the pool and keep the UI thread
            // pumping; the await resumes on the captured UI context for RunOverlay below.
            var captureService = new Capture.CaptureService();
            var captureTask = Task.Run(() => captureService.CaptureAll());

            // Deadline, not a cancel (native driver calls aren't cancellable): a capture still
            // running after this long is wedged (post-resume worst case of every real timeout in the
            // stack is well under it). Give the user their screen back - the flash hides via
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
                ClearPendingOverlayTrigger?.Invoke();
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
                notifier?.ShowError("Capture failed on every monitor.");
                // Review fix: same reasoning as above - no OverlaySession will ever be constructed
                // for this trigger.
                ClearPendingOverlayTrigger?.Invoke();
                return;
            }

            // Frames must stay alive (undisposed) through the HDR-export branch below, which reads
            // result.SourceFrame - only dispose them once every post-overlay action (HDR export,
            // "saved" balloon) has completed, on every path (cancel, exception).
            try
            {
                var toneMapOpts = new Color.ToneMapOptions(
                    Knee: settings.ToneMapKneeOverride ?? 0.90,
                    PeakOverride: settings.ToneMapPeakOverride);

                // Tone-map the per-monitor previews in parallel - each frame is independent, and
                // even though ToneMapper already parallelizes over rows internally, overlapping
                // the frames still shaves the per-frame scan/setup serialization on a
                // multi-monitor machine. Fixed slots keep preview order == frame order. Same
                // off-the-UI-thread hop as the capture above: the AVX2 tonemap of three full-res
                // HDR monitors is tens of milliseconds of pure compute the pump doesn't need to eat.
                var previews = new Imaging.SdrImage[frames.Count];
                await Task.Run(() => Parallel.For(0, frames.Count, i =>
                {
                    previews[i] = Imaging.SdrImage.FromCapturedFrame(frames[i], toneMapOpts);
                }));

                var monitorsWithPreview = new List<(Capture.CapturedFrame Frame, Imaging.SdrImage Preview)>(frames.Count);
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

                if (result.RecordingRequested is { } recordingRequest)
                {
                    FileLog.Write($"RoeSnip: recording requested ({recordingRequest.Format})");
                    // Recording has its own save/balloon path (RecordingController.Stop) - skip the
                    // SaveHdr/SavedPngPath handling below entirely; this branch is the terminal one
                    // for a Record command.
                    if (StartRecording is null)
                    {
                        notifier?.ShowError("Recording unavailable: the Recording package is not present in this build.");
                    }
                    else
                    {
                        try
                        {
                            // Fresh settings, not this flow's trigger-time snapshot: the audio
                            // toggles live in the record menu the user may have JUST flipped in
                            // this very session, and those edits persist through SettingsStore.
                            var recordingSettings = LoadSettings?.Invoke() ?? settings;
                            RoeSnip.Core.Recording.RecordLatency.Mark("overlay close");
                            await StartRecording(result.Monitor, result.SelectionPx, recordingRequest.Format, recordingSettings, notifier);
                            gateTransferred = true; // RecordingController now owns CaptureGate - see hook doc comment
                        }
                        catch (Exception ex)
                        {
                            notifier?.ShowError($"Failed to start recording: {ex.Message}");
                            // gateTransferred stays false - outer finally releases the gate normally.
                        }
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
                    // Cross-monitor selection HDR save: stitching raw scRGB crops from multiple
                    // monitors IS well-defined (see JxrWriter.WriteSpanning's own doc comment) - the
                    // original "no defined operation" reasoning only ever applied to combining
                    // already-TONE-MAPPED crops, which is a different, unrelated code path
                    // (RenderSpanningSelection, used for Copy/Save-PNG) that this never touches.
                    if (result.SaveHdrRequested || settings.AutoSaveHdrCopy)
                    {
                        if (WriteJxrSpanning is not null && result.SpanningFrameCrops is { Count: > 0 } crops)
                        {
                            try
                            {
                                string hdrPath = BuildHdrPath(settings, result.SavedPngPath);
                                WriteJxrSpanning(hdrPath, spanningVirtualPx, crops);
                            }
                            catch (Exception ex)
                            {
                                notifier?.ShowError($"Failed to save HDR copy: {ex.Message}");
                            }
                        }
                        else if (result.SaveHdrRequested)
                        {
                            // Only surface this when the user explicitly asked for it; a silent
                            // auto-save setting shouldn't nag on every capture in a WP-A-only build
                            // (WriteJxrSpanning missing) or on the (should-never-happen) case of a
                            // spanning result with an empty crop list.
                            notifier?.ShowError("HDR export unavailable: the App package is not present in this build.");
                        }
                    }
                }
                else if (result.SaveHdrRequested || settings.AutoSaveHdrCopy)
                {
                    if (WriteJxr is not null)
                    {
                        try
                        {
                            string hdrPath = BuildHdrPath(settings, result.SavedPngPath);
                            WriteJxr(hdrPath, result.SourceFrame, result.SelectionPx);
                        }
                        catch (Exception ex)
                        {
                            notifier?.ShowError($"Failed to save HDR copy: {ex.Message}");
                        }
                    }
                    else if (result.SaveHdrRequested)
                    {
                        // Only surface this when the user explicitly asked for it; a silent auto-save
                        // setting shouldn't nag on every capture in a WP-A-only build.
                        notifier?.ShowError("HDR export unavailable: the App package is not present in this build.");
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
            // Review fix: covers an exception thrown before RunOverlay was ever reached (e.g. inside
            // CaptureAll/tonemap) - idempotent no-op if a session already consumed the timestamp.
            ClearPendingOverlayTrigger?.Invoke();
        }
        finally
        {
            // Correctness-critical seam: exactly one of {this finally, RecordingController.Stop/
            // Cancel} must call CaptureGate.Exit() for a given trigger. CaptureGate.Exit() itself
            // is idempotent, but calling it EARLY while a recording is still running would free the
            // gate for an unrelated concurrent trigger to start a second overlay/capture stack
            // while the recording's own WGC session is still live on that monitor - exactly the
            // two-stacks-screenshot-each-other bug CaptureGate's own doc comment exists to prevent.
            if (!gateTransferred)
            {
                CaptureGate.Exit();
            }
        }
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
        // same file by inserting a per-monitor suffix (a design choice).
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

    private static (double Min, double Max, double Avg) ComputeNitsStats(Capture.CapturedFrame frame)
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

    // Pure CLI help text, not a diagnostic - only ever printed to a terminal the user is actively
    // looking at, so it stays plain Console.Error (no point cluttering roesnip.log with it).
    private static void PrintUsage()
    {
        Console.Error.WriteLine("Usage: RoeSnip.exe [--diag | --capture [--monitor N] [--out path] [--jxr] | capture | settings]");
        Console.Error.WriteLine("  --diag           Print per-monitor diagnostics and exit.");
        Console.Error.WriteLine("  --capture        Capture and save a screenshot without showing any UI.");
        Console.Error.WriteLine("    --monitor N    Capture only monitor N (0-based).");
        Console.Error.WriteLine("    --out path     Output PNG path (default: roesnip_capture_monitorN.png).");
        Console.Error.WriteLine("    --jxr          Also save the untouched HDR original as .jxr.");
        Console.Error.WriteLine("  capture          Trigger the interactive capture flow in the running instance");
        Console.Error.WriteLine("                   (or start a resident instance and capture).");
        Console.Error.WriteLine("  settings         Open the settings window in the running/new instance.");
        Console.Error.WriteLine("  (no arguments)   Launch the tray app.");
    }
}

/// <summary>Single process-wide capture gate shared by the hotkey/tray/pipe flow
/// (AppComposition.RunCaptureFlowAsync) AND the color picker's pick-mode capture
/// (OverlayController.TriggerPickModeCapture) - any overlay session in progress blocks every
/// other trigger, so two overlay stacks can never coexist.</summary>
internal static class CaptureGate
{
    private static int s_busy; // 0 = idle, 1 = busy; only touched via Interlocked

    /// <summary>True from just before TrayApp.StartWarmup launches the warmup thread until
    /// RunWarmup's finally clears it on every exit path (success, exception, or a benign
    /// zero-monitors return) - a wider window than <see cref="HeldByWarmup"/>, which only covers
    /// the sub-second stretch WarmupCaptureSessions actually holds the gate for. RunCaptureFlowAsync
    /// polls this BEFORE its TryEnter to close the race where a trigger lands after StartWarmup but
    /// before WarmupCaptureSessions has entered the gate (see the poll loop below for the
    /// measurements that make waiting worth it). Defaults to false, so CLI/test callers of
    /// RunCaptureFlowAsync that never touch TrayApp are unaffected.</summary>
    public static volatile bool WarmupPending;

    /// <summary>True while the STARTUP WARMUP capture holds the gate (set/cleared by TrayApp's
    /// WarmupCaptureSessions, strictly inside its TryEnter/Exit pair). Lets RunCaptureFlowAsync
    /// tell "busy because the sub-second warmup is running" (a real hotkey press should wait that
    /// out) apart from "busy because another overlay session is live" (drop the trigger).</summary>
    public static volatile bool HeldByWarmup;

    public static bool TryEnter() => Interlocked.CompareExchange(ref s_busy, 1, 0) == 0;
    public static void Exit() => Interlocked.Exchange(ref s_busy, 0);

    /// <summary>Peek for IdleMemoryTrimmer's am-I-actually-idle check - never used for entry
    /// decisions (that's TryEnter's compare-exchange), so a stale read is harmless: the trimmer
    /// skipping or running against a just-changed gate is safe either way.</summary>
    public static bool IsBusy => Volatile.Read(ref s_busy) != 0;
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // RoeSnip.csproj is WinExe, so CLI verbs (--diag/--capture) print into a void unless a
        // console is explicitly reattached - mirrors the Avalonia app's own TryAttachParentConsole
        // (App/Program.cs there), which this is a direct port of. Must run before any Console
        // output, including FileLog.Write below (it also writes to Console.Error).
        TryAttachParentConsole();

        // Field-visible diagnostics (filelog-sink): as early as possible, before anything else in
        // this method could log. %APPDATA%\RoeSnip is the settings directory (App/Settings.cs),
        // never the install dir - the install dir gets replaced wholesale by the self-updater.
        FileLog.Initialize(App.SettingsStore.SettingsDirectory);

        // Top-level unhandled-exception handlers (hardening item 6): registered before the WinForms
        // pump (Application.Run, App/TrayApp.cs) ever starts and before anything else in Main could
        // fault, so no code path in this process can die silently. A bad release that crashes on
        // thousands of resident machines must at minimum leave a stack trace and a crash marker
        // behind instead of the tray icon just vanishing with zero trace.
        RegisterUnhandledExceptionHandlers();

        // `--auto` (dev-gated automation client - App/AutomationServer.cs): handled here, before
        // ANY of the mutex/single-instance machinery below, so a client invocation can never trigger
        // the "normal launch replaces the running instance" takeover the way a bare `RoeSnip.exe`
        // does - it only ever talks to the automation pipe of whatever instance is already running.
        if (args.Length > 0 && args[0] == "--auto")
        {
            if (args.Length != 2)
            {
                // Pure CLI usage text, not a diagnostic - see PrintUsage's own doc comment.
                Console.Error.WriteLine(
                    "Usage: RoeSnip.exe --auto '<json>'   (or --auto <command> for a zero-arg command, e.g. --auto state)");
                return 1;
            }
            return App.AutomationClient.Run(args[1]);
        }

        // Hidden verbs (deliberately undocumented - not in CliOptions/PrintUsage): the target of the
        // single UAC round-trip SettingsWindow performs when the "Run as administrator" checkbox is
        // toggled from a non-elevated process. Never invoked unattended.
        if (args.Length == 1 && args[0] == "--enable-elevated-startup")
        {
            return AppComposition.RunEnableElevatedStartupCli?.Invoke() ?? 1;
        }
        if (args.Length == 1 && args[0] == "--disable-elevated-startup")
        {
            return AppComposition.RunDisableElevatedStartupCli?.Invoke() ?? 1;
        }

        var cli = CliOptions.Parse(args);
        return cli.Mode switch
        {
            CliMode.Diag => AppComposition.RunDiagCli(),
            CliMode.Capture => AppComposition.RunCaptureCli(cli),
            _ => AppComposition.RunTray(args), // includes single-instance signalling, see sec 3.3
        };
    }

    private const int AttachParentProcess = -1;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private static void TryAttachParentConsole()
    {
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

    /// <summary>Wires the three process-wide exception funnels a WinForms app needs so no crash
    /// path can escape both FileLog and CrashMarker (unhandled-exception-handlers hardening item).
    /// Must run before <see cref="System.Windows.Forms.Application.Run()"/> (App/TrayApp.cs) so
    /// SetUnhandledExceptionMode/ThreadException are in effect for the whole message-loop lifetime.
    ///
    /// - Application.ThreadException fires for exceptions the WinForms message loop itself catches
    ///   (SetUnhandledExceptionMode(CatchException) routes them here instead of a blocking WinForms
    ///   "Continue/Quit" dialog or an immediate process-level crash). WinForms would otherwise just
    ///   swallow the exception and keep pumping messages once this event returns - that risks
    ///   continuing on corrupt capture/UI state, so the handler force-terminates itself rather than
    ///   letting the loop carry on (never-destabilize rule: die cleanly, don't limp on). Dying is not
    ///   the same as disappearing, though: on the installed copy, <see cref="TryRelaunchInstalledCopy"/>
    ///   starts a fresh process before exiting, so a one-off COM/GDI hiccup in a menu or balloon
    ///   handler (this codebase's own experience with the clipboard/notify-icon APIs) loses the tray
    ///   for a couple of seconds instead of until the next login.
    /// - AppDomain.CurrentDomain.UnhandledException covers every other thread (background Tasks
    ///   awaited without try/catch, ThreadPool work, the pipe-listener loop, etc.). The CLR
    ///   terminates the process right after this handler returns (IsTerminating is always true for
    ///   this event on .NET 8) - nothing more to do than log.
    /// - TaskScheduler.UnobservedTaskException does NOT crash the process on .NET 8 (unlike .NET
    ///   Framework's default); a faulted Task nobody awaited would otherwise vanish without a trace
    ///   the next time it's finalized. Log only.</summary>
    private static void RegisterUnhandledExceptionHandlers()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        Application.ThreadException += (_, e) =>
        {
            FileLog.Write("RoeSnip: unhandled UI-thread exception:\n" + e.Exception);
            CrashMarker.Write(App.SettingsStore.SettingsDirectory, App.UpdateManager.CurrentVersionText);
            TryRelaunchInstalledCopy();
            Environment.Exit(1);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            string details = e.ExceptionObject is Exception ex ? ex.ToString() : e.ExceptionObject?.ToString() ?? "(null)";
            FileLog.Write("RoeSnip: unhandled exception:\n" + details);
            CrashMarker.Write(App.SettingsStore.SettingsDirectory, App.UpdateManager.CurrentVersionText);
            // No explicit Environment.Exit: the CLR terminates the process right after this handler
            // returns for a genuinely unhandled exception (e.IsTerminating is true on .NET 8).
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            FileLog.Write("RoeSnip: unobserved task exception:\n" + e.Exception);
        };
    }

    // Set the moment Main starts running, before any UI-thread work exists to fault - the baseline
    // TryRelaunchInstalledCopy compares against to tell "this build ran fine for a while and hit a
    // one-off glitch" apart from "this build (or this machine's state) faults almost immediately".
    private static readonly DateTime ProcessStartUtc = DateTime.UtcNow;

    // A relaunch that itself faults within this window and relaunches again would spin the tray in
    // a tight crash loop instead of the slow, at-least-usable-in-between loop a startup-time fault
    // degrades to without this guard (see TryRelaunchInstalledCopy). 15s matches
    // UpdateHealthMarker's own post-update health-milestone window (item 7) - both exist to tell
    // "ran long enough to be healthy" apart from "faulted right away".
    private static readonly TimeSpan MinUptimeForRelaunch = TimeSpan.FromSeconds(15);

    /// <summary>Starts a fresh installed-copy process before <see cref="Application.ThreadException"/>'s
    /// handler exits this one, so a recoverable UI-thread exception (a transient clipboard/GDI
    /// failure, say) loses the user their tray icon for a couple of seconds rather than until the
    /// next login - see this class's RegisterUnhandledExceptionHandlers doc comment for the full
    /// rationale. Never runs for a portable/dev copy (<see cref="App.UpdateManager.IsInstalled"/>
    /// false) - there is no well-known path to relaunch, and a dev crash should stay visibly dead,
    /// not quietly reappear. Skips the relaunch when this process crashed within
    /// <see cref="MinUptimeForRelaunch"/> of starting, so a build that faults on startup (or a
    /// machine-state fault that reproduces instantly) degrades to a single clean exit instead of a
    /// tight, CPU-spinning crash loop. Best-effort: a failure to relaunch must never throw back into
    /// an exception handler that is already on its way to Environment.Exit.</summary>
    private static void TryRelaunchInstalledCopy()
    {
        try
        {
            if (!App.UpdateManager.IsInstalled)
            {
                return;
            }

            if (DateTime.UtcNow - ProcessStartUtc < MinUptimeForRelaunch)
            {
                FileLog.Write("RoeSnip: not relaunching after UI-thread exception - crashed within " +
                    $"{MinUptimeForRelaunch.TotalSeconds:0}s of starting (avoiding a crash loop).");
                return;
            }

            System.Diagnostics.Process.Start(App.UpdateManager.InstalledExePath);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: relaunch after UI-thread exception failed: {ex.Message}");
        }
    }
}
