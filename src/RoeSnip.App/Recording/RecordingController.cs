using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Avalonia.Threading;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Clipboard;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Recording;
using RoeSnip.Core.Recording.Gif;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.Recording;

/// <summary>Owns the single active recording (if any) for the whole process - mirrors
/// RoeSnip.App's own OverlayController.IsSessionActive/s_activeSession shape, and the WPF app's
/// RoeSnip.Recording.RecordingController static class (same name, same role). A selection over
/// several monitors records as a spanning take (one region source per monitor composited by Core
/// SpanningCanvasCompositor), and a single-monitor take dragged onto another monitor moves there,
/// as in the WPF app.</summary>
public static class RecordingController
{
    private static RecordingSession? s_active; // set/cleared on the UI thread only

    public static bool IsActive => s_active is not null;

    public static RecordingSession? Active => s_active;

    /// <summary>Opens a new Setup-phase session for <paramref name="selectionPx"/> (physical pixels
    /// relative to <paramref name="monitor"/>'s origin; it may extend onto any of
    /// <paramref name="monitors"/>, null = that monitor alone) and marks it active. The selection is
    /// rounded down to even dimensions here
    /// (H.264 4:2:0 chroma subsampling requires it) - upstream of both encoders and RegionRecorder's
    /// own crop box, so nobody downstream ever sees an odd dimension. Throws if a recording is
    /// already active (mirrors the WPF app's own StartAsync contract) - the caller is expected to
    /// have already prevented that via whatever gate (CaptureGate on Windows, item 21's job) guards
    /// concurrent capture/recording.</summary>
    public static RecordingSession StartNew(
        MonitorInfo monitor, RectPhysical selectionPx, RecordingFormat format,
        RoeSnipSettings settings, ITrayNotifier? notifier = null, IReadOnlyList<MonitorInfo>? monitors = null)
    {
        if (s_active is not null)
        {
            throw new InvalidOperationException("A recording is already active.");
        }

        var evenSelection = RoundDownToEven(selectionPx);
        var session = new RecordingSession(monitor, monitors ?? new[] { monitor }, evenSelection, format, settings, notifier);
        session.Start(); // Setup-phase bookkeeping only - throws on failure, nothing to clean up yet
        s_active = session;
        return session;
    }

    internal static void OnSessionEnded(RecordingSession session)
    {
        if (ReferenceEquals(s_active, session))
        {
            s_active = null;
        }
    }

    /// <summary>Public (this codebase's own "testable slice becomes a public member instead of an
    /// InternalsVisibleTo edit" convention) so it is directly unit-testable from RoeSnip.App.Tests.</summary>
    public static RectPhysical RoundDownToEven(RectPhysical selectionPx)
    {
        var n = selectionPx.Normalized();
        int width = Math.Max(2, n.Width - (n.Width % 2));
        int height = Math.Max(2, n.Height - (n.Height % 2));
        return RectPhysical.FromSize(n.Left, n.Top, width, height);
    }
}

/// <summary>Result of <see cref="RecordingSession.BeginShareHandoff"/> - the finished take's temp
/// file plus everything the orchestration layer's own upload needs (Sharing/ShareManager.UploadAsync
/// takes a stream, a file name and a content type, none of which this class needs to know about).</summary>
public sealed record RecordingShareHandoff(string TempPath, RecordingFormat Format, string FileName, string ContentType, MonitorInfo Monitor);

/// <summary>One in-progress recording flow - a three-phase state machine mirroring the WPF app's own
/// RecordingSession (Recording/RecordingController.cs):
///   Setup     - nothing is being captured yet. BeginCapture() (chrome's Start button, item 21) moves
///               to Capturing.
///   Capturing - <see cref="RegionRecorder"/> (capture) plus the chosen <see cref="IVideoEncoder"/>
///               (GIF everywhere, MP4 where RoeSnip.Core.Recording.RecordingCapabilitiesRegistry
///               reports support) are live, drained by a dedicated encoder thread. StopCaptureToReview
///               or Restart end this phase.
///   Reviewing - the take is fully encoded to its temp file. Save(path) finalizes it (File.Move to the
///               path RecordingOrchestrator's save dialog picked, automation's explicit path, or the
///               ROESNIP_RECORD_AUTOSAVE test hook); CancelAndDiscard() discards it and closes the whole session.
/// No chrome/outline UI exists in this item - <see cref="RecordingController.StartNew"/> plus this
/// class's own public methods ARE the "temporary internal start/stop hook for testing" item 20's
/// brief calls for; item 21 wires real UI buttons onto these same methods with no shape change.</summary>
public sealed class RecordingSession
{
    private enum Phase { Setup, Capturing, Reviewing }

    /// <summary>Public mirror of the private <see cref="Phase"/> enum (item 21) - the chrome/outline
    /// orchestration layer (RoeSnip.App.Recording.RecordingOrchestrator) lives outside this class and
    /// needs a phase it can react to without this class exposing its own private enum.</summary>
    public enum RecordingSessionPhase { Setup, Capturing, Reviewing }

    /// <summary>Fires every time <see cref="_phase"/> actually changes (never on a stray re-entry
    /// into the same phase) - item 21's RecordingOrchestrator drives RecordingChrome's
    /// EnterSetup/EnterRecording/EnterReviewing off this instead of polling, so it can never miss a
    /// transition that originates from inside this class itself (e.g. OnRecorderFaulted's own
    /// StopCaptureToReview call, not just an explicit chrome-button-driven one).</summary>
    public event Action<RecordingSessionPhase>? PhaseChanged;

    /// <summary>Fires from Pause()/Resume() after <see cref="_paused"/> is updated.</summary>
    public event Action<bool>? PausedChanged;

    /// <summary>Fires exactly once, from <see cref="TeardownSession"/> - the orchestrator's own
    /// signal to close the chrome/outline windows and release CaptureGate (item 21;
    /// AppComposition.RunCaptureFlowAsync hands the gate to a recording instead of exiting it itself
    /// once <see cref="Program.OverlayResult.RecordingRequested"/> is set - see that call site's own
    /// comment).</summary>
    public event Action? Ended;

    // _selectionPx is physical pixels relative to _anchor's origin (the monitor the take was drawn
    // on; it never changes, so the outline/chrome/automation keep one convention) and may extend onto
    // other monitors. _captureMonitor is the monitor a single-recorder take reads (a drag hands it
    // over); a spanning take reads every monitor in _span instead.
    private readonly MonitorInfo _anchor;
    private readonly IReadOnlyList<MonitorInfo> _allMonitors;
    private MonitorInfo _captureMonitor;
    private RectPhysical _selectionPx; // fixed size once capturing, position can slide
    private readonly RecordingFormat _format;
    private readonly RoeSnipSettings _settings;
    private readonly ITrayNotifier? _notifier;
    private bool _mp4AcrossMonitors = true; // RecordingCapabilities.Mp4AcrossMonitors, read at Start

    private RegionRecorder? _recorder; // single-recorder take; null while _span is set

    /// <summary>A spanning take's slots and their recorders, index-aligned, published as ONE
    /// reference (Volatile) so the encoder thread never pairs new slots with old recorders.</summary>
    private sealed record SpanningTopology(SpanningCanvasCompositor.MonitorSlot[] Slots, RegionRecorder[] Recorders);
    private SpanningTopology? _span;
    private DispatcherTimer? _spanRebuildDebounce;
    private RectPhysical _pendingSpanSelectionAbs;
    private IReadOnlyList<MonitorInfo>? _pendingSpanMonitors;

    /// <summary>Fires when the session itself moved the selection (a handoff clamps it onto the new
    /// monitor; BeginCapture snaps a region left in a gap) - anchor-relative, like
    /// <see cref="SelectionPx"/>. The outline and chrome follow it.</summary>
    public event Action<RectPhysical>? SelectionAdjusted;
    private IVideoEncoder? _encoder;
    private IAudioCaptureDevice? _audio;
    private Thread? _encoderThread;

    private RoeSnip.Core.Color.ToneMapOptions _fixedToneMapOpts;
    private int _targetFps;
    private string? _tempPath;

    // Output canvas the encoder was opened with (both formats): the selection scaled by the GIF
    // tier's RenderScale and Settings' output scale. _scaled = frames are area-downsampled to it
    // before encoding (not on macOS MP4, where the helper scales).
    private int _outWidth;
    private int _outHeight;
    private bool _scaled;
    // This take's Settings > Recording options, loaded fresh at BeginCapture (never mid-take).
    private RecordingOptions _recOptions = RecordingOptions.Default;
    private DispatcherTimer? _countdownTimer;
    private int _countdownLeft;

    /// <summary>Seconds left in the pre-take countdown (null = none running).</summary>
    public event Action<int?>? CountdownChanged;

    /// <summary>Settings' "Stop after" for the current take (null = no limit); read by the HUD tick.</summary>
    public TimeSpan? MaxDuration =>
        _recOptions.MaxDurationSeconds > 0 ? TimeSpan.FromSeconds(_recOptions.MaxDurationSeconds) : null;

    private static RecordingOptions LoadRecordingOptions(RoeSnipSettings fallback)
    {
        try { return RecordingOptions.FromSettings(SettingsStore.Load()); }
        catch { return RecordingOptions.FromSettings(fallback); }
    }

    /// <summary>Start button / key: when Settings has a countdown, shows N..1 (CountdownChanged) and
    /// then calls <paramref name="start"/>; returns true. False = no countdown, start now.</summary>
    public bool BeginCountdownIfNeeded(Action start)
    {
        if (_phase != Phase.Setup || _countdownTimer is not null)
        {
            return _countdownTimer is not null; // a second press while counting down is swallowed
        }
        _recOptions = LoadRecordingOptions(_settings);
        if (_recOptions.CountdownSeconds <= 0)
        {
            return false;
        }
        _countdownLeft = _recOptions.CountdownSeconds;
        CountdownChanged?.Invoke(_countdownLeft);
        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) =>
        {
            if (--_countdownLeft > 0)
            {
                CountdownChanged?.Invoke(_countdownLeft);
                return;
            }
            AbortCountdown();
            start();
        };
        _countdownTimer.Start();
        return true;
    }

    /// <summary>Stops a running countdown (Cancel / Escape); false when none was running.</summary>
    public bool AbortCountdown()
    {
        if (_countdownTimer is null)
        {
            return false;
        }
        _countdownTimer.Stop();
        _countdownTimer = null;
        CountdownChanged?.Invoke(null);
        return true;
    }

    private int _ended; // Interlocked guard - TeardownSession must run its body exactly once
    private Phase _phase = Phase.Setup;
    private bool _mic;
    private bool _systemAudio;
    private GifSizePreset _gifSizePreset; // GIF takes; read fresh into the encoder at the NEXT BeginCapture after a Setup-phase change
    private GifSizePreset _mp4SizePreset; // MP4 takes; own field, own settings key
    private RoeSnipSettings _liveSettings = null!; // set in Start(); tracks audio-toggle/preset edits for persistence

    // Pause/resume of a live take: a SINGLE accumulator drives both the excluded-time media clock
    // (EncoderLoop/DrainAudio) and any pause-aware elapsed readout a future chrome might show.
    // _paused/_pausedTicks are read from the encoder thread (Volatile.Read for the latter) and
    // written only from the UI thread (Pause/Resume) - never written from the encoder thread, so no
    // lock is needed for the read side. Ported verbatim from the WPF app's RecordingController
    // (~1344): frames captured DURING a pause never reach RegionRecorder's own queue at all (dropped
    // pre-readback, see IRegionCaptureSource.Paused's own doc comment), so the only thing left to
    // correct for at encode time is the GAP the pause left behind in the raw capture timestamps -
    // the review span (Reviewing phase, soft-stopped but still Resumable) accumulates into this same
    // clock exactly like an ordinary Pause does.
    private volatile bool _paused;
    private long _pausedTicks;      // total paused Stopwatch ticks accumulated across all pauses this take
    private long _pauseStartTicks;  // Stopwatch.GetTimestamp() when the current pause began (valid only while _paused)
    private bool _audioTrackEnabled; // this take's MP4 has an AAC track (fixed at BeginCapture)
    private bool _saving; // reentrancy guard against a double Save()/CancelAndDiscard() race
    private long _captureStartTicks; // Stopwatch.GetTimestamp() at the first BeginCapture of this take - RecordingOrchestrator's elapsed-time HUD reads Elapsed off this

    public RecordingSession(
        MonitorInfo monitor, IReadOnlyList<MonitorInfo> monitors, RectPhysical selectionPx, RecordingFormat format,
        RoeSnipSettings settings, ITrayNotifier? notifier)
    {
        _anchor = monitor;
        _captureMonitor = monitor;
        _allMonitors = monitors.Count > 0 ? monitors : new[] { monitor };
        _selectionPx = selectionPx;
        _format = format;
        _settings = settings;
        _notifier = notifier;
    }

    public bool IsSetup => _phase == Phase.Setup;
    public bool IsCapturing => _phase == Phase.Capturing;
    public bool IsReviewing => _phase == Phase.Reviewing;
    public bool IsPaused => _paused;

    /// <summary>The coordinate origin of <see cref="SelectionPx"/> (the monitor the take was drawn
    /// on) - for RecordingChrome/RegionOutline placement and automation; never changes.</summary>
    public MonitorInfo Monitor => _anchor;
    public IReadOnlyList<MonitorInfo> Monitors => _allMonitors;
    public RectPhysical SelectionPx => _selectionPx;
    public RecordingFormat Format => _format;

    /// <summary>False for an MP4 take whose encoder records one display natively (macOS): the
    /// region then stays on <see cref="Monitor"/>.</summary>
    public bool CanLeaveMonitor => _format == RecordingFormat.Gif || _mp4AcrossMonitors;

    /// <summary>The monitor a single-recorder take reads now, or a spanning take's first.</summary>
    public MonitorInfo CaptureMonitor => Volatile.Read(ref _span) is { } span ? span.Slots[0].Monitor : _captureMonitor;

    private RectPhysical ToAbsolute(RectPhysical anchorRelative) => RectPhysical.FromSize(
        anchorRelative.Left + _anchor.BoundsPx.Left, anchorRelative.Top + _anchor.BoundsPx.Top,
        anchorRelative.Width, anchorRelative.Height);

    private RectPhysical ToAnchorRelative(RectPhysical absolute) => MultiMonitorRecording.ToMonitorRelative(absolute, _anchor);

    /// <summary>Wall-clock time actually recorded so far (pause/review spans excluded, same
    /// accumulator EncoderLoop's own timestamps use) - RecordingOrchestrator's HUD timer reads this
    /// on a UI-thread poll rather than this class raising a tick event itself, mirroring the WPF
    /// reference's own System.Threading.Timer + RecordingChrome.SetElapsed poll shape.</summary>
    public TimeSpan Elapsed
    {
        get
        {
            if (_phase == Phase.Setup)
            {
                return TimeSpan.Zero;
            }
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long paused = Volatile.Read(ref _pausedTicks) + (_paused ? now - _pauseStartTicks : 0);
            long elapsedTicks = now - _captureStartTicks - paused;
            return TimeSpan.FromSeconds(Math.Max(0, elapsedTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
        }
    }

    private void SetPhase(Phase phase)
    {
        if (_phase == phase)
        {
            return;
        }
        _phase = phase;
        PhaseChanged?.Invoke(phase switch
        {
            Phase.Capturing => RecordingSessionPhase.Capturing,
            Phase.Reviewing => RecordingSessionPhase.Reviewing,
            _ => RecordingSessionPhase.Setup,
        });
    }

    /// <summary>UI thread only. Opens the Setup phase: seeds live audio-toggle/preset state and
    /// computes the fixed tone-map options (used by whichever take eventually gets captured). No
    /// capture pipeline exists yet - that is <see cref="BeginCapture"/>'s job.</summary>
    public void Start()
    {
        _liveSettings = _settings;
        _mic = _settings.RecordMicrophone;
        _systemAudio = _settings.RecordSystemAudio;
        _gifSizePreset = GifSizePresets.Parse(_settings.GifSizePreset);
        _mp4SizePreset = GifSizePresets.Parse(_settings.Mp4SizePreset);

        int requestedFps = _format == RecordingFormat.Gif ? _settings.GifFps : _settings.Mp4Fps;
        _targetFps = _format == RecordingFormat.Gif
            ? RecordingSizeEstimator.ClampFps(requestedFps, RecordingSizeEstimator.GifMinFps, RecordingSizeEstimator.GifMaxFps)
            : RecordingSizeEstimator.ClampFps(requestedFps, RecordingSizeEstimator.Mp4MinFps, RecordingSizeEstimator.Mp4MaxFps);

        // Fixed tone-map options, computed ONCE here from monitor metadata - never re-derived per
        // frame (a per-frame auto-derived peak would visibly pump exposure on fluctuating HDR
        // content, an auto-exposure-style flicker).
        _fixedToneMapOpts = ComputeFixedToneMapOpts(_anchor);
        _mp4AcrossMonitors = _format == RecordingFormat.Gif || RecordingCapabilitiesRegistry.ForCurrentPlatform().Mp4AcrossMonitors;

        FileLog.Write($"RoeSnip: recording setup opened ({_format}, {_selectionPx.Width}x{_selectionPx.Height})");
    }

    private RoeSnip.Core.Color.ToneMapOptions ComputeFixedToneMapOpts(MonitorInfo monitor)
    {
        double peak = _settings.ToneMapPeakOverride
            ?? Math.Clamp(monitor.MaxLuminanceNits / monitor.SdrWhiteNits, 2.0, double.MaxValue);
        double knee = _settings.ToneMapKneeOverride ?? 0.90;
        return new RoeSnip.Core.Color.ToneMapOptions(Knee: knee, PeakOverride: peak);
    }

    /// <summary>Setup-panel audio toggles changed. Persists immediately via SettingsStore
    /// (best-effort; a disk hiccup here must not interrupt the recording).</summary>
    public void SetAudioToggle(bool? mic, bool? systemAudio)
    {
        if (mic is { } m) _mic = m;
        if (systemAudio is { } s) _systemAudio = s;

        _liveSettings = _liveSettings with { RecordMicrophone = _mic, RecordSystemAudio = _systemAudio };
        TrySavePersistedSettings();
    }

    /// <summary>Setup-panel size row changed - persists to whichever settings key matches THIS
    /// session's own format (GifSizePreset for a GIF take, Mp4SizePreset for an MP4 take - the two
    /// stay independent) AND updates the matching field so it's exactly what
    /// <see cref="BeginCapture"/> reads from at the NEXT Start.</summary>
    public void SetSizePreset(GifSizePreset preset)
    {
        if (_format == RecordingFormat.Gif)
        {
            _gifSizePreset = preset;
            _liveSettings = _liveSettings with { GifSizePreset = preset.ToString() };
        }
        else
        {
            _mp4SizePreset = preset;
            _liveSettings = _liveSettings with { Mp4SizePreset = preset.ToString() };
        }
        TrySavePersistedSettings();
    }

    /// <summary>Setup-panel FPS row changed - mirrors <see cref="SetSizePreset"/> exactly: persists
    /// to whichever settings key matches THIS session's own format (GifFps/Mp4Fps).</summary>
    public void SetFps(int fps)
    {
        _targetFps = fps;
        _liveSettings = _format == RecordingFormat.Gif
            ? _liveSettings with { GifFps = fps }
            : _liveSettings with { Mp4Fps = fps };
        TrySavePersistedSettings();
    }

    private void TrySavePersistedSettings()
    {
        try
        {
            // Settings > Recording may have been edited while this session is open ("More options"):
            // take those fields from disk so this save never writes the old values back.
            var f = SettingsStore.Load();
            _liveSettings = _liveSettings with
            {
                RecRateControl = f.RecRateControl, RecQuality = f.RecQuality, RecBitrateKbps = f.RecBitrateKbps,
                RecEncoder = f.RecEncoder, RecKeyframeSeconds = f.RecKeyframeSeconds,
                RecAudioBitrateKbps = f.RecAudioBitrateKbps, RecScalePercent = f.RecScalePercent,
                RecShowCursor = f.RecShowCursor, RecSmoothMotion = f.RecSmoothMotion, RecCountdownSeconds = f.RecCountdownSeconds,
                RecMaxDurationSeconds = f.RecMaxDurationSeconds, RecGifColors = f.RecGifColors,
                RecGifDither = f.RecGifDither, RecGifDitherStrength = f.RecGifDitherStrength,
                RecGifLoopCount = f.RecGifLoopCount,
            };
            SettingsStore.Save(_liveSettings);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: failed to persist recording setting: {ex.Message}");
        }
    }

    /// <summary>UI thread only (chrome's Start button, or the smoke-test hook). Builds the actual
    /// capture + encoder pipeline and starts it. On failure, tears the whole session down - nothing
    /// was capturing yet, so there is nothing to save.</summary>
    public void BeginCapture()
    {
        if (_phase != Phase.Setup)
        {
            return; // stray double-invoke
        }

        _recOptions = LoadRecordingOptions(_settings); // fresh: Settings may have changed since Start
        // Setup may have moved the region onto or across other monitors: 2+ intersected monitors is
        // a spanning take, 1 a single-recorder take on that monitor, 0 (left in a gap between
        // monitors) snaps onto the nearest one, as in the WPF app.
        var selectionAbs = ToAbsolute(_selectionPx);
        var intersecting = MultiMonitorRecording.IntersectingMonitors(selectionAbs, _allMonitors);
        if (intersecting.Count == 0)
        {
            var owner = MultiMonitorRecording.FindOwningMonitor(selectionAbs, _allMonitors) ?? _captureMonitor;
            selectionAbs = MultiMonitorRecording.ClampToMonitor(selectionAbs, owner);
            _selectionPx = ToAnchorRelative(selectionAbs);
            SelectionAdjusted?.Invoke(_selectionPx);
            intersecting = new[] { owner };
        }
        bool spanning = intersecting.Count > 1;
        if (spanning && !CanLeaveMonitor)
        {
            // Belt: the overlay and the outline already keep such a take on one display.
            _notifier?.ShowError("MP4 across displays is not available on macOS yet. Record a GIF, or keep the region on one display.");
            return;
        }

        try
        {
            if (!spanning)
            {
                _captureMonitor = intersecting[0];
                _fixedToneMapOpts = ComputeFixedToneMapOpts(_captureMonitor);
                _recorder = new RegionRecorder(_captureMonitor, MultiMonitorRecording.ToMonitorRelative(selectionAbs, _captureMonitor), _targetFps, _fixedToneMapOpts);
                _recorder.Faulted += OnRecorderFaulted;
                _recorder.SetShowCursor(_recOptions.ShowCursor);
                _recorder.SetSmoothMotion(_recOptions.SmoothMotion, _format == RecordingFormat.Gif);
            }
            // A spanning take's recorders start below, once the encoder can take frames.

            if (_format == RecordingFormat.Mp4)
            {
                // Audio first: the encoder only gets an AAC track if a capture source genuinely came
                // up, so a device failure can never leave a sample-less audio stream for FinishAsync
                // to choke on. Engine failure is non-fatal (video-only recording).
                if (_mic || _systemAudio)
                {
                    _audio = AudioCaptureDeviceRegistry.TryStart(_mic, _systemAudio);
                    if (_audio is null)
                    {
                        _notifier?.ShowError("Audio capture unavailable; recording video only.");
                    }
                }
                _tempPath = Path.Combine(Path.GetTempPath(), $"roesnip_rec_{Guid.NewGuid():N}.mp4");
                // macOS: the Swift helper scales the recording itself, so the encoder keeps the region size.
                (_outWidth, _outHeight) = OperatingSystem.IsMacOS()
                    ? (_selectionPx.Width, _selectionPx.Height)
                    : _recOptions.ScaledSize(_selectionPx.Width, _selectionPx.Height);
                _scaled = !OperatingSystem.IsMacOS()
                    && (_outWidth != _selectionPx.Width || _outHeight != _selectionPx.Height);
                IVideoEncoder CreateMp4() => Mp4VideoEncoderRegistry.Create(
                    _tempPath, _outWidth, _outHeight, _targetFps,
                    withAudio: _audio is not null, preset: _mp4SizePreset, options: _recOptions);
                try
                {
                    _encoder = CreateMp4();
                }
                catch (Exception ex) when (!OperatingSystem.IsMacOS()
                    && H264Limits.NeedsFit(_outWidth, _outHeight, out int fitWidth, out int fitHeight))
                {
                    FileLog.Write($"RoeSnip: no encoder takes {_outWidth}x{_outHeight} ({ex.Message}); recording at {fitWidth}x{fitHeight}");
                    (_outWidth, _outHeight, _scaled) = (fitWidth, fitHeight, true);
                    _encoder = CreateMp4();
                }
                _audioTrackEnabled = _encoder.HasAudio;
            }
            else
            {
                _tempPath = Path.Combine(Path.GetTempPath(), $"roesnip_rec_{Guid.NewGuid():N}.gif");
                var tier = GifSizePresets.ForPreset(_gifSizePreset);
                var gifOptions = _recOptions.ApplyToGif(tier);
                // The tier's RenderScale (Compact 0.75, Minimal 0.5) times Settings' output scale.
                GifRegionDownsample.ResolveCanvas(_selectionPx.Width, _selectionPx.Height,
                    tier.RenderScale * _recOptions.ScalePercent / 100.0, gifOptions.MaxWidth, out _outWidth, out _outHeight);
                _scaled = _outWidth != _selectionPx.Width || _outHeight != _selectionPx.Height;
                _encoder = GifVideoEncoder.Create(_tempPath, _outWidth, _outHeight, gifOptions);
            }

            // Started last (after the encoder is ready to receive frames) so no captured frame is
            // ever silently dropped for lack of a sink.
            if (spanning)
            {
                StartSpanningRecorders(selectionAbs, intersecting);
            }
            else
            {
                _recorder!.Start();
            }

            _paused = false;
            _pausedTicks = 0;

            // BelowNormal, not Normal: RegionRecorder's own queue is bounded DropOldest, so falling
            // behind under contention sheds load gracefully - a dropped stale frame, not a stall.
            // There is no such graceful degradation for whatever the user is doing in the foreground
            // while a recording runs; giving this thread lower scheduling priority means the OS
            // favors those over the encoder on a contended CPU instead of the other way around.
            // A take keeps its loop for its whole life (a Thread cannot switch bodies): a spanning
            // take dragged onto one monitor stays spanning with one slot.
            _encoderThread = new Thread(spanning ? new ThreadStart(EncoderLoopSpanning) : EncoderLoop)
            {
                IsBackground = true,
                Name = "RoeSnip-Recording-Encoder",
                Priority = ThreadPriority.BelowNormal,
            };
            _encoderThread.Start();

            _captureStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            SetPhase(Phase.Capturing);
            FileLog.Write($"RoeSnip: recording capture started ({_format}, {_selectionPx.Width}x{_selectionPx.Height}, {_targetFps}fps, " +
                $"{intersecting.Count} monitor(s){(spanning ? " [spanning]" : "")})");
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: failed to start recording capture: {ex.Message}");
            _notifier?.ShowError($"Failed to start recording: {ex.Message}");

            try { _recorder?.Dispose(); } catch { /* best-effort */ }
            if (_span is { } failed)
            {
                foreach (var r in failed.Recorders)
                {
                    try { r.Stop(); r.Dispose(); } catch { /* best-effort */ }
                }
                _span = null;
            }
            try { _audio?.Dispose(); } catch { /* best-effort */ }
            try { _encoder?.Dispose(); } catch { /* best-effort */ }
            try { if (_tempPath is not null && File.Exists(_tempPath)) File.Delete(_tempPath); } catch { /* best-effort */ }
            _recorder = null;
            _audio = null;
            _encoder = null;

            TeardownSession(finalPath: null, encoderAbandoned: false);
        }
    }

    /// <summary>The user moved the recorded region - only meaningful while <see cref="_recorder"/>
    /// is alive (Capturing or Reviewing; a soft-stopped take is a paused take, its recorder stays
    /// alive so Resume can continue it). Size never changes mid-take.</summary>
    public void UpdateSelection(RectPhysical newSelectionPx)
    {
        if (_phase == Phase.Setup && _recorder is null && _span is null)
        {
            _selectionPx = newSelectionPx; // Setup resizes too; the take is sized at Start
            return;
        }
        _selectionPx = RectPhysical.FromSize(newSelectionPx.Left, newSelectionPx.Top, _selectionPx.Width, _selectionPx.Height);
        var selectionAbs = ToAbsolute(_selectionPx);

        if (_span is { } span)
        {
            OnSpanningRegionMoved(selectionAbs, span);
            return;
        }
        var recorder = _recorder;
        if (recorder is null)
        {
            return;
        }

        // Still on its monitor: slide. Mostly on another one: hand the take over to it (snap, not
        // split - a take only spans when it starts spanning). Otherwise (a gap, or a sliver over a
        // seam) the source's own clamp keeps the crop on its monitor.
        var dest = MultiMonitorRecording.Contains(_captureMonitor.BoundsPx, selectionAbs) || !CanLeaveMonitor
            ? null
            : MultiMonitorRecording.FindOwningMonitor(selectionAbs, _allMonitors);
        if (dest is null || dest.DeviceName == _captureMonitor.DeviceName)
        {
            var rel = MultiMonitorRecording.ToMonitorRelative(selectionAbs, _captureMonitor);
            recorder.SetOrigin(rel.Left, rel.Top);
            return;
        }
        HandoffToMonitor(dest, selectionAbs);
    }

    /// <summary>Moves a single-recorder take onto <paramref name="dest"/>: the region is clamped onto
    /// it, a new recorder starts there and is published BEFORE the old one stops, so the encoder
    /// loop reads the old channel's completion as a swap, not the end of the take. A failed start
    /// keeps the old recorder. UI thread.</summary>
    private void HandoffToMonitor(MonitorInfo dest, RectPhysical desiredAbs)
    {
        var clamped = MultiMonitorRecording.ClampToMonitor(desiredAbs, dest);
        RegionRecorder next;
        try
        {
            next = new RegionRecorder(dest, MultiMonitorRecording.ToMonitorRelative(clamped, dest), _targetFps,
                ComputeFixedToneMapOpts(dest));
            next.Faulted += OnRecorderFaulted;
            next.SetShowCursor(_recOptions.ShowCursor);
            next.SetSmoothMotion(_recOptions.SmoothMotion, _format == RecordingFormat.Gif);
            next.Paused = _paused; // a handoff while reviewing must not start capturing
            next.Start();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: cross-monitor recording handoff to {dest.DeviceName} failed, staying on {_captureMonitor.DeviceName}: {ex.Message}");
            return;
        }

        // Per-monitor tone map for the new monitor, never blended with the old one's.
        _fixedToneMapOpts = ComputeFixedToneMapOpts(dest);
        string from = _captureMonitor.DeviceName;
        var old = _recorder;
        _captureMonitor = dest;
        Volatile.Write(ref _recorder, next);
        _selectionPx = ToAnchorRelative(clamped);
        old?.Stop();
        old?.Dispose();
        SelectionAdjusted?.Invoke(_selectionPx);
        FileLog.Write($"RoeSnip: recording handed off {from} -> {dest.DeviceName} at ({clamped.Left},{clamped.Top}), size {clamped.Width}x{clamped.Height}");
    }

    private void StartSpanningRecorders(RectPhysical selectionAbs, IReadOnlyList<MonitorInfo> intersecting)
    {
        var slots = SpanningCanvasCompositor.BuildSlots(selectionAbs, intersecting, ComputeFixedToneMapOpts);
        var recorders = StartRecorders(slots); // throws after stopping whatever started
        Volatile.Write(ref _span, new SpanningTopology(slots, recorders));
    }

    /// <summary>One started recorder per slot, carrying the session's pause state; on any failure
    /// stops the ones already started and rethrows - never a half-built set.</summary>
    private RegionRecorder[] StartRecorders(SpanningCanvasCompositor.MonitorSlot[] slots)
    {
        var recorders = new RegionRecorder[slots.Length];
        try
        {
            for (int i = 0; i < slots.Length; i++)
            {
                recorders[i] = new RegionRecorder(slots[i].Monitor, slots[i].MonitorRelativeCrop, _targetFps, slots[i].ToneMap);
                recorders[i].Faulted += OnRecorderFaulted;
                recorders[i].SetShowCursor(_recOptions.ShowCursor);
                recorders[i].SetSmoothMotion(_recOptions.SmoothMotion, _format == RecordingFormat.Gif);
                recorders[i].Paused = _paused;
            }
            foreach (var r in recorders)
            {
                r.Start();
            }
            return recorders;
        }
        catch
        {
            foreach (var r in recorders)
            {
                if (r is null) continue;
                try { r.Stop(); r.Dispose(); } catch { /* best-effort */ }
            }
            throw;
        }
    }

    /// <summary>A spanning take moved: same monitors and crop sizes slide the sources in place;
    /// anything else rebuilds them once the drag settles (150 ms debounce - new sources per monitor
    /// are the costliest step, and a drag reports many moves a second). A region in a gap stays put.</summary>
    private void OnSpanningRegionMoved(RectPhysical selectionAbs, SpanningTopology span)
    {
        var intersecting = MultiMonitorRecording.IntersectingMonitors(selectionAbs, _allMonitors);
        if (intersecting.Count == 0)
        {
            return;
        }
        if (SpanningCanvasCompositor.SameMonitorSet(intersecting, span.Slots)
            && SpanningCanvasCompositor.TrySlide(selectionAbs, span.Slots) is { } slid)
        {
            for (int i = 0; i < slid.Length; i++)
            {
                span.Recorders[i].SetOrigin(slid[i].MonitorRelativeCrop.Left, slid[i].MonitorRelativeCrop.Top);
            }
            Volatile.Write(ref _span, span with { Slots = slid });
            return;
        }
        _pendingSpanSelectionAbs = selectionAbs;
        _pendingSpanMonitors = intersecting;
        if (_spanRebuildDebounce is null)
        {
            _spanRebuildDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _spanRebuildDebounce.Tick += (_, _) => RebuildSpanningRecorders();
        }
        _spanRebuildDebounce.Stop();
        _spanRebuildDebounce.Start();
    }

    /// <summary>New recorders for the settled geometry, published before the old set stops (the
    /// encoder loop resyncs by reference). A failure keeps the old set. UI thread.</summary>
    private void RebuildSpanningRecorders()
    {
        _spanRebuildDebounce?.Stop();
        if (_pendingSpanMonitors is not { } intersecting || _span is not { } old)
        {
            return; // the take ended, or nothing pending
        }
        _pendingSpanMonitors = null;
        var selectionAbs = _pendingSpanSelectionAbs;
        SpanningCanvasCompositor.MonitorSlot[] slots;
        RegionRecorder[] recorders;
        try
        {
            slots = SpanningCanvasCompositor.BuildSlots(selectionAbs, intersecting, ComputeFixedToneMapOpts);
            recorders = StartRecorders(slots);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: spanning recording topology rebuild failed, staying on the previous monitor set: {ex.Message}");
            return;
        }
        Volatile.Write(ref _span, new SpanningTopology(slots, recorders));
        foreach (var r in old.Recorders)
        {
            r.Stop();
            r.Dispose();
        }
        FileLog.Write($"RoeSnip: spanning recording topology rebuilt at ({selectionAbs.Left},{selectionAbs.Top}) " +
            $"{selectionAbs.Width}x{selectionAbs.Height}, {recorders.Length} monitor(s)");
    }

    private void SetRecordersPaused(bool paused)
    {
        if (_recorder is { } recorder)
        {
            recorder.Paused = paused;
        }
        if (_span is { } span)
        {
            foreach (var r in span.Recorders)
            {
                r.Paused = paused;
            }
        }
    }

    public void Pause()
    {
        if (_phase != Phase.Capturing || _paused)
        {
            return;
        }
        _pauseStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _paused = true;
        SetRecordersPaused(true);
        PausedChanged?.Invoke(true);
    }

    /// <summary>Folds the just-ended pause into the running total BEFORE flipping _paused/
    /// _recorder.Paused back off, so the very next frame the encoder thread sees already has the
    /// enlarged _pausedTicks available. Also reachable from Reviewing (a soft-stopped take is just a
    /// paused take with its recorder/encoder still alive) - resuming there steps back into
    /// Capturing and the same take keeps recording, with the whole review span excluded from the
    /// media timeline like any other pause.</summary>
    public void Resume()
    {
        if (!_paused || (_phase != Phase.Capturing && _phase != Phase.Reviewing))
        {
            return;
        }
        _pausedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - _pauseStartTicks;
        _paused = false;
        SetRecordersPaused(false);
        PausedChanged?.Invoke(false);

        if (_phase == Phase.Reviewing)
        {
            if (_audioTrackEnabled)
            {
                _audio = AudioCaptureDeviceRegistry.TryStart(_mic, _systemAudio); // replaces the disposed engine
                if (_audio is null)
                {
                    _notifier?.ShowError("Audio capture unavailable; resuming video only.");
                }
            }
            SetPhase(Phase.Capturing);
        }
    }

    private void OnRecorderFaulted(Exception ex)
    {
        FileLog.Write($"RoeSnip: recording capture failed mid-session (non-fatal, stopping with what was captured): {ex.Message}");
        if (_phase == Phase.Capturing)
        {
            StopCaptureToReview();
        }
    }

    /// <summary>Ends the active capture pass if one is running: stops the recorder and joins the
    /// encoder thread. Audio shuts down fully before the video channel completes: the encoder
    /// thread's terminal DrainAudio runs almost immediately after Stop(), so a fire-and-forget audio
    /// stop would race the capture thread's final flush. Bounded join: a wedged encoder must never
    /// hang the caller forever - if it doesn't finish in time this deliberately leaks the temp file/
    /// writer rather than race it (the abandoned thread may still be mid-write). Returns false only
    /// when the encoder thread had to be abandoned.</summary>
    private bool HardStopCaptureIfNeeded()
    {
        if (_recorder is null && _span is null)
        {
            return true; // nothing capturing
        }

        _spanRebuildDebounce?.Stop(); // no rebuild against a set being torn down
        _pendingSpanMonitors = null;

        _audio?.Dispose();
        _audio = null;

        // Stopping completes the channels; the encoder loop ends once the set it reads is complete
        // and still the published one.
        if (_span is { } span)
        {
            foreach (var r in span.Recorders)
            {
                r.Stop();
            }
        }
        else
        {
            _recorder!.Stop();
        }

        bool joined = _encoderThread!.Join(TimeSpan.FromSeconds(5));
        if (!joined)
        {
            FileLog.Write("RoeSnip: recording encoder thread did not finish within 5s; abandoning it without touching its output.");
            return false;
        }

        _encoder?.Dispose();
        _encoder = null;
        if (_span is { } stopped)
        {
            foreach (var r in stopped.Recorders)
            {
                r.Dispose();
            }
            _span = null;
        }
        _recorder?.Dispose();
        _recorder = null;
        return true;
    }

    /// <summary>Chrome's Stop button (or the smoke-test hook). SOFT stop: pauses the pipeline
    /// (identical bookkeeping to Pause - frames drop pre-readback, the review span accumulates as
    /// paused time) and moves to Reviewing with the recorder and encoder still alive, so Resume can
    /// step back into Capturing with a seamless cut. The hard stop (encoder join + finalize) happens
    /// on the way out of Reviewing - Save/CancelAndDiscard each call
    /// <see cref="HardStopCaptureIfNeeded"/> themselves.</summary>
    public void StopCaptureToReview()
    {
        if (_phase != Phase.Capturing)
        {
            return;
        }
        FileLog.Write("RoeSnip: recording capture soft-stopping for review");

        if (!_paused)
        {
            _pauseStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _paused = true;
            SetRecordersPaused(true);
        }

        // Release the microphone/loopback for the review span (a review can last minutes and must
        // not keep the OS "microphone in use" indicator lit). The reference is deliberately KEPT
        // alive on the object graph via _audioTrackEnabled - Dispose's final flush enqueues the last
        // pre-stop chunks, and the encoder thread's periodic DrainAudio still drains that queue.
        // Resume re-creates the engine; the hard stop disposes again (idempotent).
        _audio?.Dispose();

        SetPhase(Phase.Reviewing);
    }

    /// <summary>Chrome's Save (after RecordingOrchestrator's save dialog), automation's explicit
    /// path, or the smoke test's ROESNIP_RECORD_AUTOSAVE. Only valid in Reviewing. With no path at
    /// all this returns null BEFORE the hard stop, so the take stays soft-stopped and Resumable.
    /// Otherwise hard-stops, moves the temp take to the target and parks on the "Record another?"
    /// prompt. A failed move keeps the temp take (never deleted here) and parks on the prompt with
    /// it, so Save / Show in folder can still reach it.</summary>
    public string? Save(string? explicitTargetPath = null, bool rearmAfterSave = true)
    {
        if (_phase != Phase.Reviewing || _saving)
        {
            return null; // same reentrancy reasoning as the WPF app's own SaveAndFinish guard
        }
        string? target = explicitTargetPath ?? RecordingSaveNames.AutosavePath(_format, DateTime.Now);
        if (target is null)
        {
            FileLog.Write("RoeSnip: recording save requested with no path and no ROESNIP_RECORD_AUTOSAVE set; the take stays in review.");
            return null;
        }
        _saving = true;

        bool joined = HardStopCaptureIfNeeded();
        if (!joined)
        {
            _saving = false;
            _notifier?.ShowError("Recording could not be saved: the encoder did not stop in time.");
            TeardownSession(finalPath: null, encoderAbandoned: true);
            return null;
        }

        string tempPath = _tempPath!;
        string finalPath;
        try
        {
            finalPath = Path.GetFullPath(target);
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _saving = false;
            FileLog.Write($"RoeSnip: saving the recording to {target} failed, the take is kept at {tempPath}: {ex}");
            _notifier?.ShowError($"Failed to save recording: {ex.Message} It is kept at {tempPath}");
            AwaitAnotherTakeChoice($"Save failed: {ex.Message} The take is kept.", File.Exists(tempPath) ? tempPath : null);
            return null;
        }
        _saving = false;
        FileLog.Write($"RoeSnip: recording saved to {finalPath}");

        if (rearmAfterSave)
        {
            _notifier?.ShowSavedBalloon(finalPath);
            AwaitAnotherTakeChoice($"Saved {Path.GetFileName(finalPath)}. Record another from this area?", finalPath);
            return finalPath;
        }
        TeardownSession(finalPath, encoderAbandoned: false);
        return finalPath;
    }

    /// <summary>After a successful save: back to Setup with the SAME selected region instead of
    /// tearing down, so another take can be recorded immediately.</summary>
    private void RearmForAnotherTake()
    {
        _tempPath = null;
        NoteKeptFailedUpload();
        AwaitingAnotherTakeChoice = false;
        TakeChoiceGeneration++;
        FinishedTakePath = null;
        SetPhase(Phase.Setup);
    }

    /// <summary>True while a finished take (saved, copied or shared) is waiting on the user's
    /// "Record another?" answer. Mirrors the WPF app: finishing a take used to re-arm the session
    /// silently, leaving a recording panel on screen as if a new take had been started for you.</summary>
    public bool AwaitingAnotherTakeChoice { get; private set; }

    /// <summary>Where the take parked on that prompt actually lives - the saved file, or the
    /// clipboard staging copy - so the prompt's own "Copy again" and "Save" have something to act
    /// on. Null when nothing re-usable is left (a shared take, whose only copy the upload deletes
    /// on success), which is what hides those two buttons.</summary>
    public string? FinishedTakePath { get; private set; }

    /// <summary>Raised when a take finishes, carrying the prompt text the chrome should show. The
    /// orchestration layer owns the chrome, so it renders this - same division of labour as
    /// <see cref="PhaseChanged"/>.</summary>
    public event Action<string>? TakeFinished;

    private void AwaitAnotherTakeChoice(string message, string? finishedTakePath)
    {
        _tempPath = null;
        FinishedTakePath = finishedTakePath;
        AwaitingAnotherTakeChoice = true;
        TakeChoiceGeneration++;
        TakeFinished?.Invoke(message);
    }

    /// <summary>Bumped each time a take parks on the prompt, so a late upload result can tell
    /// whether the prompt on screen is still for its take.</summary>
    public int TakeChoiceGeneration { get; private set; }

    /// <summary>True while the prompt shows a failed upload; <see cref="FinishedTakePath"/> is then
    /// the kept temp take.</summary>
    public bool UploadFailed { get; private set; }

    /// <summary>The take's upload failed: if the prompt is still up for that take, keep the temp
    /// file reachable from it. Returns whether the prompt should show the upload-failed form.</summary>
    public bool TryMarkUploadFailed(int generation, string tempPath)
    {
        if (_ended != 0 || !AwaitingAnotherTakeChoice || generation != TakeChoiceGeneration)
        {
            return false;
        }
        UploadFailed = true;
        FinishedTakePath = tempPath;
        return true;
    }

    /// <summary>An upload (first try or retry) for the prompt's take succeeded or is starting again:
    /// the temp take is about to be, or has been, deleted. Returns whether the prompt is still for
    /// that take.</summary>
    public bool TryClearUploadState(int generation)
    {
        if (_ended != 0 || !AwaitingAnotherTakeChoice || generation != TakeChoiceGeneration)
        {
            return false;
        }
        UploadFailed = false;
        FinishedTakePath = null;
        return true;
    }

    /// <summary>Leaving the prompt (Done, Record another) with a failed upload: the take stays in
    /// the temp folder, so say where instead of letting it vanish from view.</summary>
    private void NoteKeptFailedUpload()
    {
        if (UploadFailed && FinishedTakePath is { } path && File.Exists(path))
        {
            FileLog.Write($"RoeSnip: leaving the prompt with a failed upload; the take is kept at {path}");
            _notifier?.ShowError($"The recording was not uploaded. It is kept at {path}");
        }
        UploadFailed = false;
    }

    /// <summary>"Record another" on the finished-take prompt.</summary>
    public void RecordAnotherTake()
    {
        if (!AwaitingAnotherTakeChoice) return;
        RearmForAnotherTake();
    }

    /// <summary>"Done" on the finished-take prompt - the take is already saved/copied/uploaded, so
    /// there is nothing left to discard (a failed upload's take is kept, see NoteKeptFailedUpload).</summary>
    public void FinishAfterTake()
    {
        if (!AwaitingAnotherTakeChoice) return;
        NoteKeptFailedUpload();
        AwaitingAnotherTakeChoice = false;
        FinishedTakePath = null;
        TeardownSession(finalPath: null, encoderAbandoned: false);
    }

    /// <summary>Reviewing state's Copy: hard-stops the still-alive pipeline exactly like the share
    /// handoff (a soft-stopped encoder has not finalized its container yet, so copying before the
    /// join would hand out a truncated recording), moves the finished file somewhere that outlives
    /// this session, and parks on the "Record another?" prompt. Returns the staged path for the
    /// caller to hand to the platform clipboard, or null if there was nothing to copy.</summary>
    public string? BeginClipboardHandoff()
    {
        if (_phase != Phase.Reviewing || _saving)
        {
            return null;
        }
        _saving = true;

        try
        {
            bool joined = HardStopCaptureIfNeeded();
            if (!joined)
            {
                _notifier?.ShowError("Recording could not be copied: the encoder did not stop in time.");
                TeardownSession(finalPath: null, encoderAbandoned: true);
                return null;
            }

            return ClipboardStaging.Stage(_tempPath!, DateTime.Now);
        }
        catch (Exception ex)
        {
            // The take is NOT discarded on failure - the same data-loss rule Share follows.
            FileLog.Write($"RoeSnip: staging the recording for the clipboard failed: {ex}");
            _notifier?.ShowError($"Could not copy the recording: {ex.Message}");
            return null;
        }
        finally
        {
            _saving = false;
        }
    }

    /// <summary>Called by the orchestrator once the staged file is actually on the clipboard, so the
    /// prompt only claims success after the platform clipboard agreed.</summary>
    public void CompleteClipboardHandoff(string stagedPath)
        => AwaitAnotherTakeChoice("Copied to the clipboard. Record another from this area?", stagedPath);

    public void CancelAndDiscard()
    {
        bool joined = HardStopCaptureIfNeeded();
        if (joined)
        {
            CleanupTempFile();
        }
        TeardownSession(finalPath: null, encoderAbandoned: !joined);
    }

    /// <summary>Chrome's confirmed Restart (item 21 - the inline "discard and start over?" prompt
    /// itself lives in RecordingChrome). Discards whatever the current take is - mid-capture or
    /// already stopped and under review - and re-arms for a fresh <see cref="BeginCapture"/> with a
    /// new temp file, WITHOUT tearing the session down (same region, same session identity - mirrors
    /// the WPF reference's RestartTake). A hard-stop failure (wedged encoder) is handled exactly like
    /// <see cref="Save"/>'s own failure branch: error balloon, tear the whole session down.</summary>
    public void Restart()
    {
        if (_phase == Phase.Setup)
        {
            return; // nothing captured yet - Restart is a no-op until something has been recorded
        }

        bool joined = HardStopCaptureIfNeeded();
        if (!joined)
        {
            _notifier?.ShowError("Could not restart: the recording did not stop in time.");
            TeardownSession(finalPath: null, encoderAbandoned: true);
            return;
        }

        CleanupTempFile();
        _tempPath = null;
        FinishedTakePath = null;
        SetPhase(Phase.Setup);
    }

    /// <summary>Reviewing-state Share handoff (item 21, RequestShare contract ported verbatim from
    /// the WPF reference's Recording/RecordingController.cs, commit 422e87a). The CALLER (item 21's
    /// RecordingOrchestrator, which owns Sharing/ShareManager/ITrayNotifier/SettingsStore - this
    /// class has none of those) is responsible for resolving a share provider from a FRESH settings
    /// read and rejecting the whole request BEFORE ever calling this method: this method's own job
    /// starts only once a provider is already known to resolve, exactly like RequestShare's WPF
    /// original hard-stops only after that same check. Hard-stops the still-alive pipeline (same
    /// irreversible join <see cref="Save"/> uses) and, on success, rearms for another take (mirrors
    /// Save's own successful-save branch) - the caller then uploads the returned temp file path
    /// completely independently of this session (which may already be recording a brand-new take by
    /// the time the upload finishes). Returns null (with the session already torn down and the error
    /// balloon already shown) only when the encoder failed to stop in time; the reentrancy guard
    /// mirrors <see cref="Save"/>'s own <see cref="_saving"/> check (this port's Save has no modal
    /// save-dialog nested pump, unlike the WPF reference, so one shared flag is enough - no separate
    /// _sharing flag is needed here).</summary>
    public RecordingShareHandoff? BeginShareHandoff()
    {
        if (_phase != Phase.Reviewing || _saving)
        {
            return null;
        }
        _saving = true;

        bool joined = HardStopCaptureIfNeeded();
        if (!joined)
        {
            _saving = false;
            _notifier?.ShowError("Recording could not be shared: the encoder did not stop in time.");
            TeardownSession(finalPath: null, encoderAbandoned: true);
            return null;
        }

        string tempPath = _tempPath!;
        string ext = _format == RecordingFormat.Mp4 ? ".mp4" : ".gif";
        string contentType = _format == RecordingFormat.Mp4 ? "video/mp4" : "image/gif";
        string fileName = $"roesnip_{DateTime.Now:yyyyMMdd_HHmmss}{ext}";

        _saving = false;
        // Ends the same way Save does: the take is finished, so ask rather than silently re-arming
        // (the upload itself continues in the background either way).
        // No re-usable path: the upload's own success callback deletes this file, and what the
        // user wants back on the clipboard after a share is the URL, which the presenter owns.
        AwaitAnotherTakeChoice("Uploading this take. Record another from this area?", finishedTakePath: null);

        return new RecordingShareHandoff(tempPath, _format, fileName, contentType, CaptureMonitor);
    }

    private void CleanupTempFile()
    {
        if (_tempPath is null)
        {
            return;
        }
        try
        {
            if (File.Exists(_tempPath)) File.Delete(_tempPath);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: failed to clean up recording temp file: {ex.Message}");
        }
    }

    /// <summary>The single terminal path every end-of-recording route funnels through. Idempotent
    /// via <see cref="_ended"/>.</summary>
    private void TeardownSession(string? finalPath, bool encoderAbandoned)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }
        FileLog.Write($"RoeSnip: recording session ending (saved={finalPath is not null})");
        _spanRebuildDebounce?.Stop();
        NoteKeptFailedUpload();
        AwaitingAnotherTakeChoice = false;
        FinishedTakePath = null;

        if (finalPath is not null)
        {
            _notifier?.ShowSavedBalloon(finalPath);
        }
        else if (encoderAbandoned)
        {
            _notifier?.ShowError("Recording could not be saved: the encoder did not stop in time.");
        }

        RecordingController.OnSessionEnded(this);
        Ended?.Invoke();
    }

    // ---------- Encoder thread ----------

    private void EncoderLoop()
    {
        double freq = System.Diagnostics.Stopwatch.Frequency;
        var recorder = Volatile.Read(ref _recorder)!;
        var reader = recorder.Frames;
        int framesWritten = 0;
        var pacing = new RecordingPacingStats(_targetFps);
        // Epoch is the FIRST frame actually dequeued here, not an independent Stopwatch sample taken
        // on this thread's own first line - RegionRecorder.Start() (and thus frame production)
        // begins before this thread is even created/scheduled/JITed, so a timestamp sampled here
        // could land AFTER one or more frames already sitting in the queue, producing a negative-
        // then-clamped-to-0 timestamp. Deriving the epoch from the first real frame makes timestamp
        // 0 always correspond to an actual frame and every later one strictly larger.
        long? epochTicks = null;
        // The raw pixels of the last frame actually handed to the encoder - comparing raw bytes here
        // skips a frame whose recorded crop is byte-identical to the previous one (WGC's dirty
        // tracking is monitor-wide, so a change anywhere on the monitor can deliver a frame even when
        // the recorded crop itself is untouched) before paying the much more expensive tone-map.
        CapturedFrame? prevRaw = null;
        // GIF only: two persistent exactly-canvas-sized tone-map targets so the recording-cadence
        // path never allocates a fresh (LOH-sized) output array per frame (LOH-avoidance buffer
        // reuse - item 20's own required item, via SdrImage.FromCapturedFrame's reuseOutput param).
        byte[]? gifTonemapA = null, gifTonemapB = null, mp4Tonemap = null;
        bool gifUseA = true;
        // GIF downscaled render (Compact/Minimal tiers): a THIRD persistent exactly-scaled-canvas
        // buffer, allocated once on first use.
        byte[]? gifScaledScratch = null;

        try
        {
            var waitTask = reader.WaitToReadAsync().AsTask();
            while (true)
            {
                // Bounded wait rather than a plain block: audio must keep flowing into the writer
                // even when the screen is static and the source delivers no video frame - otherwise
                // queued audio would pile up until the next pixel moved.
                if (!waitTask.Wait(50))
                {
                    DrainAudio(freq, epochTicks);
                    continue;
                }
                if (!waitTask.Result)
                {
                    // Completed: a real stop leaves _recorder as it is until this thread is joined;
                    // a handoff publishes the new recorder before stopping the old one.
                    var live = Volatile.Read(ref _recorder);
                    if (live is null || ReferenceEquals(live, recorder))
                    {
                        break;
                    }
                    recorder = live;
                    reader = live.Frames;
                    prevRaw?.Dispose(); // never compare across monitors
                    prevRaw = null;
                    waitTask = reader.WaitToReadAsync().AsTask();
                    continue;
                }

                while (reader.TryRead(out var queued))
                {
                    var frame = queued.Frame;
                    pacing.Source(queued.Source);
                    bool frameKeptAsRawBaseline = false;
                    try
                    {
                        // Subtract the accumulated paused time so the media clock is continuous
                        // across a pause - see this class's own _pausedTicks doc comment.
                        long paused = Volatile.Read(ref _pausedTicks);
                        long effectiveTicks = queued.TimestampTicks - paused;

                        if (prevRaw is not null && RawFrameEquality.RawFramesEqual(prevRaw, frame))
                        {
                            pacing.Duplicate();
                            continue; // crop unchanged (monitor was dirty elsewhere) - skip pre-tone-map
                        }

                        epochTicks ??= effectiveTicks;
                        framesWritten++;
                        // Both encoders take 100 ns since the first frame. Raw Stopwatch ticks are
                        // 100 ns only on Windows (1 ns on Linux/macOS: GIF delays came out 100x long).
                        long timestamp100ns = (long)((effectiveTicks - epochTicks.Value) / freq * 10_000_000.0);

                        if (_format == RecordingFormat.Mp4)
                        {
                            // Reused target: the encoder copies the pixels synchronously, so no
                            // per-frame LOH array and no per-frame tonemap log line.
                            int mp4Len = frame.Width * 4 * frame.Height;
                            if (mp4Tonemap is null || mp4Tonemap.Length != mp4Len) mp4Tonemap = new byte[mp4Len];
                            var sdr = RoeSnip.Core.Imaging.SdrImage.FromCapturedFrame(frame, _fixedToneMapOpts, mp4Tonemap);
                            var mp4Source = sdr;
                            if (_scaled)
                            {
                                gifScaledScratch ??= new byte[_outWidth * 4 * _outHeight];
                                GifRegionDownsample.AreaDownsample(sdr.Pixels, sdr.Width, sdr.Height, gifScaledScratch, _outWidth, _outHeight);
                                mp4Source = new RoeSnip.Core.Imaging.SdrImage(_outWidth, _outHeight, gifScaledScratch);
                            }
                            _encoder!.WriteFrame(mp4Source, timestamp100ns);
                            pacing.Emit(timestamp100ns);
                        }
                        else
                        {
                            byte[] target = gifUseA
                                ? (gifTonemapA ??= new byte[frame.Width * 4 * frame.Height])
                                : (gifTonemapB ??= new byte[frame.Width * 4 * frame.Height]);
                            var sdr = RoeSnip.Core.Imaging.SdrImage.FromCapturedFrame(frame, _fixedToneMapOpts, target);

                            var encodeSource = sdr;
                            if (_scaled)
                            {
                                gifScaledScratch ??= new byte[_outWidth * 4 * _outHeight];
                                GifRegionDownsample.AreaDownsample(sdr.Pixels, sdr.Width, sdr.Height, gifScaledScratch, _outWidth, _outHeight);
                                encodeSource = new RoeSnip.Core.Imaging.SdrImage(_outWidth, _outHeight, gifScaledScratch);
                            }

                            // GIF's encoder owns the timing: it diffs against the last emitted frame,
                            // skips no-change frames, crops to the changed region, and patches each
                            // frame's delay to its real display duration once the next frame lands
                            // (the "patch-behind delta delay" this item is required to preserve).
                            if (_encoder!.WriteFrame(encodeSource, timestamp100ns))
                            {
                                gifUseA = !gifUseA; // harmless housekeeping only
                                pacing.Emit(timestamp100ns);
                            }
                            else
                            {
                                pacing.Duplicate(); // within the GIF tolerance of the shown frame
                            }
                        }

                        prevRaw?.Dispose();
                        prevRaw = frame; // becomes the raw-skip baseline for the next frame
                        frameKeptAsRawBaseline = true;
                    }
                    finally
                    {
                        if (!frameKeptAsRawBaseline)
                        {
                            frame.Dispose();
                        }
                    }
                }

                DrainAudio(freq, epochTicks);
                waitTask = reader.WaitToReadAsync().AsTask();
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: recording encoder failed mid-session after {framesWritten} frame(s): {ex}");
        }
        finally
        {
            FileLog.Write($"RoeSnip: encoder loop exiting, {framesWritten} frame(s) processed");
            FileLog.Write("RoeSnip: " + pacing.Summary());
            prevRaw?.Dispose();
            FinishEncoder(freq, epochTicks);
        }
    }

    /// <summary>Final audio drain, then finalize with the take's stop moment on the pause-adjusted
    /// clock so the LAST frame's delay (GIF) covers the static tail the user held before stopping;
    /// MP4 ignores the timestamp (see IVideoEncoder.FinishAsync).</summary>
    private void FinishEncoder(double freq, long? epochTicks)
    {
        try { DrainAudio(freq, epochTicks); }
        catch (Exception ex) { FileLog.Write($"RoeSnip: final audio drain failed: {ex}"); }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long pausedTotal = Volatile.Read(ref _pausedTicks);
        if (_paused)
        {
            pausedTotal += now - Volatile.Read(ref _pauseStartTicks); // stopped mid-pause
        }
        long endTicks = now - pausedTotal;
        // Same domain the frames were fed in: 100 ns since the first frame.
        long? end = epochTicks is long e ? (long)((endTicks - e) / freq * 10_000_000.0) : null;
        try { _encoder?.FinishAsync(end).GetAwaiter().GetResult(); }
        catch (Exception ex) { FileLog.Write($"RoeSnip: recording finalize failed: {ex}"); }
    }

    /// <summary>Spanning take (WPF EncoderLoopSpanning): N sources on N unsynchronised presentation
    /// clocks, so this loop runs its own 1/fps tick; each tick drains every source to its latest
    /// frame, composites the ones that changed into the canvas (a monitor with nothing new keeps its
    /// sub-rect) and emits the canvas stamped with the newest contributing crop's presented time.
    /// It re-reads <see cref="_span"/> every tick (a drag publishes new slots or a new recorder set)
    /// and ends once every recorder of the published set has completed.</summary>
    private void EncoderLoopSpanning()
    {
        double freq = System.Diagnostics.Stopwatch.Frequency;
        long interval = Math.Max(1, (long)(freq / Math.Max(1, _targetFps)));
        var topology = Volatile.Read(ref _span)!;
        var recorders = topology.Recorders;
        var slots = topology.Slots;
        // Size is fixed once capturing; read once here (the UI thread rewrites the struct on drags).
        int canvasWidth = _selectionPx.Width, canvasHeight = _selectionPx.Height;
        byte[] canvas = SpanningCanvasCompositor.CreateCanvas(canvasWidth, canvasHeight);
        var canvasImage = new RoeSnip.Core.Imaging.SdrImage(canvasWidth, canvasHeight, canvas);
        byte[]? gifScaledScratch = null;
        RoeSnip.Core.Imaging.SdrImage? scaledImage = null;
        byte[]?[] scratch = new byte[recorders.Length][];
        var prevRaw = new CapturedFrame?[recorders.Length];
        var flushTried = new bool[recorders.Length];
        int framesWritten = 0;
        var pacing = new RecordingPacingStats(_targetFps);
        long? epochTicks = null;
        long lastStamp = long.MinValue;
        long nextDue = System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            while (true)
            {
                var live = Volatile.Read(ref _span);
                if (live is null)
                {
                    break;
                }
                if (!ReferenceEquals(live.Recorders, recorders))
                {
                    // New recorder set: carry per-monitor state over by monitor, drop the rest.
                    var newScratch = new byte[live.Slots.Length][];
                    var newPrev = new CapturedFrame?[live.Slots.Length];
                    var newFlush = new bool[live.Slots.Length];
                    for (int i = 0; i < live.Slots.Length; i++)
                    {
                        int old = Array.FindIndex(slots, s => s.Monitor.DeviceName == live.Slots[i].Monitor.DeviceName);
                        if (old >= 0)
                        {
                            newScratch[i] = scratch[old];
                            newPrev[i] = prevRaw[old];
                            prevRaw[old] = null;
                            newFlush[i] = flushTried[old];
                        }
                    }
                    foreach (var stale in prevRaw)
                    {
                        stale?.Dispose();
                    }
                    (scratch, prevRaw, flushTried, recorders) = (newScratch, newPrev, newFlush, live.Recorders);
                }
                if (!ReferenceEquals(live.Slots, slots))
                {
                    // Moved sub-rects: a gap must not keep old pixels, and a slot whose place in the
                    // canvas changed must be redrawn even if its crop is byte-identical.
                    for (int i = 0; i < live.Slots.Length; i++)
                    {
                        int old = Array.FindIndex(slots, s => s.Monitor.DeviceName == live.Slots[i].Monitor.DeviceName);
                        if (old < 0 || slots[old].CanvasSubRect != live.Slots[i].CanvasSubRect)
                        {
                            prevRaw[i]?.Dispose();
                            prevRaw[i] = null;
                        }
                    }
                    SpanningCanvasCompositor.FillGaps(canvas, canvasWidth, canvasHeight, live.Slots);
                    slots = live.Slots;
                }

                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now < nextDue)
                {
                    DrainAudio(freq, epochTicks); // audio keeps flowing while the screen is still
                    Thread.Sleep(2);
                    continue;
                }
                nextDue = Math.Max(nextDue + interval, now - interval);

                bool anyComposited = false, allCompleted = true;
                long newestTicks = 0;
                for (int i = 0; i < recorders.Length; i++)
                {
                    var reader = recorders[i].Frames;
                    allCompleted &= reader.Completion.IsCompleted;
                    CapturedFrame? latest = null;
                    long latestTicks = 0;
                    while (reader.TryRead(out var queued))
                    {
                        latest?.Dispose();
                        latest = queued.Frame;
                        latestTicks = queued.TimestampTicks;
                        pacing.Source(queued.Source);
                    }
                    if (latest is null && prevRaw[i] is null && !flushTried[i])
                    {
                        // Never drawn yet: push a stuck first frame out once (static monitor).
                        flushTried[i] = true;
                        if (recorders[i].TryFlushPendingInitialFrame())
                        {
                            while (reader.TryRead(out var queued))
                            {
                                latest?.Dispose();
                                latest = queued.Frame;
                                latestTicks = queued.TimestampTicks;
                            }
                        }
                    }
                    if (latest is null)
                    {
                        continue;
                    }

                    bool kept = false;
                    try
                    {
                        if (prevRaw[i] is { } prev && RawFrameEquality.RawFramesEqual(prev, latest))
                        {
                            pacing.Duplicate();
                            continue;
                        }
                        SpanningCanvasCompositor.CompositeSlot(canvas, canvasWidth, canvasHeight, slots[i], latest, ref scratch[i]);
                        anyComposited = true;
                        newestTicks = Math.Max(newestTicks, latestTicks);
                        prevRaw[i]?.Dispose();
                        prevRaw[i] = latest;
                        kept = true;
                    }
                    finally
                    {
                        if (!kept)
                        {
                            latest.Dispose();
                        }
                    }
                }

                if (anyComposited)
                {
                    long effective = SpanningCanvasCompositor.StampFor(newestTicks, now, Volatile.Read(ref _pausedTicks), lastStamp);
                    lastStamp = effective;
                    epochTicks ??= effective;
                    framesWritten++;
                    long timestamp100ns = (long)((effective - epochTicks.Value) / freq * 10_000_000.0);
                    var encodeSource = canvasImage;
                    if (_scaled)
                    {
                        gifScaledScratch ??= new byte[_outWidth * 4 * _outHeight];
                        scaledImage ??= new RoeSnip.Core.Imaging.SdrImage(_outWidth, _outHeight, gifScaledScratch);
                        GifRegionDownsample.AreaDownsample(canvas, canvasWidth, canvasHeight, gifScaledScratch, _outWidth, _outHeight);
                        encodeSource = scaledImage;
                    }
                    if (_encoder!.WriteFrame(encodeSource, timestamp100ns) || _format == RecordingFormat.Mp4)
                    {
                        pacing.Emit(timestamp100ns);
                    }
                    else
                    {
                        pacing.Duplicate(); // within the GIF tolerance of the shown frame
                    }
                }

                DrainAudio(freq, epochTicks);

                // A rebuild can publish a new set and stop this one within this iteration: end only
                // when the set just drained is still the published one.
                if (allCompleted && ReferenceEquals(Volatile.Read(ref _span), live))
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: spanning recording encoder failed mid-session after {framesWritten} frame(s): {ex}");
        }
        finally
        {
            FileLog.Write($"RoeSnip: spanning encoder loop exiting, {framesWritten} frame(s) processed");
            FileLog.Write("RoeSnip: " + pacing.Summary());
            foreach (var f in prevRaw)
            {
                f?.Dispose();
            }
            FinishEncoder(freq, epochTicks);
        }
    }

    private void DrainAudio(double freq, long? epochTicks)
    {
        var audio = _audio;
        var encoder = _encoder;
        if (audio is null || encoder is null || !encoder.HasAudio)
        {
            return;
        }

        while (audio.TryDequeue(out var chunk))
        {
            // Judge by when the chunk was CAPTURED, not by the flag at drain time: at the moment of
            // a Pause or soft Stop there is a small backlog of genuinely-recorded audio still queued
            // (plus the engine's final flush, for a soft stop), and a flag-only check would silently
            // chop that tail off the take. Chunks captured during the pause itself drop.
            if (_paused && chunk.QpcTicks >= Volatile.Read(ref _pauseStartTicks))
            {
                continue;
            }
            long paused = Volatile.Read(ref _pausedTicks);
            long effectiveTicks = chunk.QpcTicks - paused;
            if (epochTicks is null || effectiveTicks < epochTicks.Value)
            {
                continue; // pre-roll audio from before the first video frame
            }
            long timestamp100ns = (long)((effectiveTicks - epochTicks.Value) / freq * 10_000_000.0);
            encoder.WriteAudioSamples(chunk.Pcm, chunk.Pcm.Length, timestamp100ns);
        }
    }
}
