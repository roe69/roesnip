using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording;
using RoeSnip.Core.Recording.Gif;
using RoeSnip.App.Overlay;
using RoeSnip.App.Recording;

namespace RoeSnip.App.AppShell;

/// <summary>Wire contract for the dev-gated automation channel - ported from the frozen WPF app's
/// src/RoeSnip/App/AutomationServer.cs (that file's own doc comment has the full picture;
/// docs/testing.md's "Driving the Avalonia app" section is the user-facing reference here).
/// Split out into pure static functions - no live window, no Dispatcher, no pipe - so the JSON
/// parse/dispatch/serialize logic is unit-testable on its own, matching the WPF app's convention.
///
/// KEPT byte-identical to the WPF wire contract for every command's SHAPE (including record/preset/
/// fps/chrome, which this port does not yet implement live - see AutomationServer.HandleLine's own
/// comment for why they're still validated here rather than folded into "unknown command") so a
/// future recording port (tracked separately) only has to swap live handlers, never the protocol.
/// "confirm" accepts copy|save|share (Sharing/* subsystem, item 12), matching the WPF wire
/// contract exactly now that this port has a live Share path.</summary>
public static class AutomationProtocol
{
    /// <summary>Named-pipe name shared by AutomationServer (listens) and AutomationClient
    /// (connects). Deliberately DISTINCT from the WPF app's "RoeSnip-Automation" - both apps' own
    /// residents can run side by side (same rationale as AppShell/SingleInstance.cs's own pipe
    /// name split), and sharing a name would let whichever app's --auto client connects second
    /// silently drive the OTHER app's resident.</summary>
    public const string PipeName = "RoeSnip.App-Automation";

    /// <summary>Hard cap on one response line (spec: "ONE file write per response, 64k output
    /// cap") - a response that would exceed this is itself a protocol error, not a truncated line
    /// silently sent over the wire.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    public static readonly IReadOnlyList<string> KnownCommands = new[]
    {
        "state", "trigger", "select", "record", "preset", "fps", "chrome", "escape", "screenshot",
        "confirm", "settings", "lastcapture", "tray", "zoom", "toast", "key", "palette", "recopts",
    };

    /// <summary>Optional true/false fields of the `key` command.</summary>
    public static readonly IReadOnlyList<string> KeyFlags = new[] { "ctrl", "shift", "alt", "meta", "up" };

    /// <summary>Parses one line of the wire protocol: must be a JSON object with a non-empty string
    /// "cmd" field (every other field is command-specific and read directly off this same object -
    /// there is no separate "args" wrapper). Never throws; returns null and sets
    /// <paramref name="error"/> on anything else.</summary>
    public static JsonObject? TryParseRequest(string line, out string? error)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            error = $"malformed JSON: {ex.Message}";
            return null;
        }

        if (node is not JsonObject obj)
        {
            error = "request must be a JSON object";
            return null;
        }
        if (obj["cmd"] is not JsonValue cmdValue || !cmdValue.TryGetValue(out string? cmd) || string.IsNullOrWhiteSpace(cmd))
        {
            error = "request is missing a non-empty \"cmd\" string field";
            return null;
        }

        error = null;
        return obj;
    }

    public static string CommandName(JsonObject request) => (string)request["cmd"]!;

    /// <summary>Validates a request's command-specific fields WITHOUT touching any live app state -
    /// the pure half of "command JSON parse/dispatch". Returns null when the request is well-formed
    /// for its command, else an error string. Unknown commands are rejected here too, so
    /// AutomationServer's live dispatch switch never has to define its own "unknown command"
    /// fallback message.</summary>
    public static string? ValidateArgs(string cmd, JsonObject request)
    {
        switch (cmd)
        {
            case "recopts": // fields validated by RecordingOptionsJson.Apply against the live settings
            case "state":
            case "trigger":
            case "escape":
            case "bench": // optional "ms" (default 2000): drag-render benchmark, see HandleBench
                return null;

            case "select":
                foreach (string field in SelectFields)
                {
                    if (!TryGetNumber(request, field, out _))
                    {
                        return $"select requires a numeric \"{field}\"";
                    }
                }
                return null;

            case "record":
                return TryGetString(request, "format", out string? format) && format is "gif" or "mp4"
                    ? null
                    : "record requires \"format\": \"gif\" or \"mp4\"";

            case "confirm":
                // Sharing/* subsystem (item 12): "share" is accepted alongside copy|save, matching
                // the WPF app - it needs no "path" (the upload result is a URL, not a local file),
                // same as "copy".
                if (!TryGetString(request, "action", out string? confirmAction) || confirmAction is not ("copy" or "save" or "share"))
                {
                    return "confirm requires \"action\": one of copy|save|share";
                }
                if (confirmAction == "save"
                    && (!TryGetString(request, "path", out string? confirmPath) || string.IsNullOrWhiteSpace(confirmPath)))
                {
                    return "confirm \"save\" requires a non-empty \"path\"";
                }
                return null;

            case "preset":
                return TryGetString(request, "tier", out string? tier) && tier is "max" or "quality" or "balanced" or "compact" or "minimal"
                    ? null
                    : "preset requires \"tier\": one of max|quality|balanced|compact|minimal";

            // Loupe zoom (sample radius), the same value the mouse wheel changes; `state` reports
            // loupeRadius, pointerScale and pointerScaleApplied so the pointer-speed tie can be
            // checked without a mouse.
            case "zoom":
                if (!TryGetNumber(request, "radius", out double rawRadius) || rawRadius != Math.Floor(rawRadius))
                {
                    return "zoom requires a whole-number \"radius\"";
                }
                return rawRadius < Magnifier.MinSampleRadius || rawRadius > Magnifier.MaxSampleRadius
                    ? $"zoom \"radius\" must be {Magnifier.MinSampleRadius}-{Magnifier.MaxSampleRadius}"
                    : null;

            case "fps":
                // Ported verbatim from the WPF app even though recording isn't live here yet: kept
                // format-agnostic and range-only so a future recording port can reuse this line
                // untouched (see this class's own doc comment).
                if (!TryGetNumber(request, "value", out double rawFps))
                {
                    return "fps requires a numeric \"value\"";
                }
                if (rawFps != Math.Floor(rawFps))
                {
                    return "fps requires a whole-number \"value\"";
                }
                int fpsValue = (int)rawFps;
                if (fpsValue < RecordingSizeEstimator.GifMinFps || fpsValue > RecordingSizeEstimator.Mp4MaxFps)
                {
                    return $"fps \"{fpsValue}\" is outside the allowed {RecordingSizeEstimator.GifMinFps}-{RecordingSizeEstimator.Mp4MaxFps} range";
                }
                return null;

            case "chrome":
                if (!(TryGetString(request, "action", out string? action)
                      && action is "start" or "stop" or "save" or "share" or "copy" or "cancel"
                          or "pause" or "resume" or "another" or "done" or "copyagain" or "saveagain" or "retryupload"))
                {
                    return "chrome requires \"action\": one of start|stop|save|share|copy|cancel|pause|resume|another|done|copyagain|saveagain|retryupload";
                }
                // Optional "path" on save/saveagain writes there without the save dialog.
                if (request["path"] is not null)
                {
                    if (action is not ("save" or "saveagain"))
                    {
                        return "chrome \"path\" is only valid with \"save\" or \"saveagain\"";
                    }
                    if (!TryGetString(request, "path", out string? chromePath) || string.IsNullOrWhiteSpace(chromePath))
                    {
                        return "chrome \"path\" must be a non-empty string";
                    }
                }
                return null;

            case "screenshot":
                if (!TryGetString(request, "path", out string? path) || string.IsNullOrWhiteSpace(path))
                {
                    return "screenshot requires a non-empty \"path\"";
                }
                if (request["rect"] is JsonObject rect)
                {
                    foreach (string field in SelectFields)
                    {
                        if (!TryGetNumber(rect, field, out _))
                        {
                            return $"screenshot's \"rect\" requires a numeric \"{field}\"";
                        }
                    }
                }
                return null;

            // The capture the resident is holding on to after the overlay closed (Core/Clipboard/
            // LastCapture.cs) - the same two actions the tray menu offers, plus a "status" read so
            // a script can check whether anything is being kept at all. "save" takes an OPTIONAL
            // "path": unlike `confirm save` there is no picker to suppress (the tray's own Save
            // writes to the configured save directory), so the path is only about writing somewhere
            // deterministic.
            case "lastcapture":
                if (!TryGetString(request, "action", out string? keptAction)
                    || keptAction is not ("status" or "copy" or "save"))
                {
                    return "lastcapture requires \"action\": one of status|copy|save";
                }
                if (keptAction == "save" && request["path"] is JsonValue keptPath
                    && (!keptPath.TryGetValue(out string? keptPathText) || string.IsNullOrWhiteSpace(keptPathText)))
                {
                    return "lastcapture \"save\" needs a non-empty \"path\" when one is given";
                }
                return null;

            // Tray-menu visual-QA hook: kept in this port's wire contract to match the WPF app
            // byte for byte (see this class's own doc comment), but it has no live handler here and
            // never will - this port's tray menu is a NATIVE menu the OS owns, which cannot be
            // dropped programmatically the way a WinForms ContextMenuStrip can.
            // Shows a plain info toast through TrayApp.ShowToast, so placement can be checked with
            // a `screenshot` and the "toast placed at" log line.
            // Optional "mode": "whatsnew" shows the post-update toast (text = version), "click"
            // runs the open toast's click path (same handler as a real press).
            case "toast":
                if (TryGetString(request, "mode", out string? toastMode))
                {
                    if (toastMode == "click") return null;
                    if (toastMode != "whatsnew") return "toast \"mode\" must be whatsnew or click";
                }
                return TryGetString(request, "text", out string? toastText) && !string.IsNullOrWhiteSpace(toastText)
                    ? null
                    : "toast requires a non-empty \"text\"";

            // One key press (or release with "up") fed to the active overlay window's own key
            // handlers; "key" is a key name both apps' Key enums share (A, Left, LeftShift, Escape).
            case "key":
                if (!TryGetString(request, "key", out string? keyName) || string.IsNullOrWhiteSpace(keyName))
                {
                    return "key requires a non-empty \"key\" name (A, Left, LeftShift, Escape...)";
                }
                foreach (string flag in KeyFlags)
                {
                    if (request[flag] is not null && !(request[flag] is JsonValue fv && fv.TryGetValue(out bool _)))
                    {
                        return $"key \"{flag}\" must be true or false";
                    }
                }
                return null;

            // Opens toolbar swatch "index"'s Replace colour picker, as its right-click menu does.
            case "palette":
                return TryGetNumber(request, "index", out double rawIndex) && rawIndex == Math.Floor(rawIndex) && rawIndex >= 0
                    ? null
                    : "palette requires a whole-number \"index\" (0 = first swatch)";

            case "tray":
                return TryGetString(request, "action", out string? trayAction) && trayAction is "menu" or "closemenu"
                    ? null
                    : "tray requires \"action\": one of menu|closemenu";

            // Settings-window visual-QA hook (settings-legibility-pass), ported from the WPF app's
            // own AutomationProtocol.ValidateArgs: lets an --auto script open the window for a
            // `screenshot` command to capture, then close it again, without any synthetic input.
            case "settings":
                return TryGetString(request, "action", out string? settingsAction) && settingsAction is "open" or "close"
                    ? null
                    : "settings requires \"action\": one of open|close";

            default:
                return $"unknown command \"{cmd}\"";
        }
    }

    private static readonly string[] SelectFields = { "x", "y", "w", "h" };

    private static bool TryGetString(JsonObject obj, string field, out string? value)
    {
        if (obj[field] is JsonValue v && v.TryGetValue(out value))
        {
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryGetNumber(JsonObject obj, string field, out double value)
    {
        if (obj[field] is JsonValue v && v.TryGetValue(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    public static int GetInt(JsonObject obj, string field) => (int)obj[field]!.AsValue().GetValue<double>();

    public static bool GetFlag(JsonObject obj, string field) => obj[field] is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>The `key` reply: the state snapshot plus whether the press was consumed and the
    /// overlay's cursor afterwards.</summary>
    public static string SerializeKeyResult(bool handled, string cursor, StateSnapshot state)
    {
        var obj = JsonNode.Parse(SerializeState(state))!.AsObject();
        obj["handled"] = handled;
        obj["cursor"] = cursor;
        return obj.ToJsonString();
    }

    /// <summary>Shorthand expansion for the CLI client: `--auto state` == `--auto '{"cmd":"state"}'`.
    /// An argument that already looks like a JSON object (starts with '{') is passed through
    /// untouched, so a caller can always fall back to full JSON even for a zero-arg command.</summary>
    public static string NormalizeClientArgument(string arg)
    {
        string trimmed = arg.Trim();
        if (trimmed.StartsWith('{'))
        {
            return trimmed;
        }
        return new JsonObject { ["cmd"] = trimmed }.ToJsonString();
    }

    public static string BuildError(string message) =>
        new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString();

    // ---------- `state` response shape (also reused by every other command's trailing snapshot) ----------

    public readonly record struct SelectionDto(int X, int Y, int W, int H);

    public readonly record struct MonitorDto(string DeviceName, int Left, int Top, int Right, int Bottom, bool IsPrimary);

    public readonly record struct FpsRangeDto(int Min, int Max);

    public readonly record struct StateSnapshot(
        string Mode,
        SelectionDto? Selection,
        string? RecordingFormat,
        string? Preset,
        string? EstimateText,
        int? Fps,
        FpsRangeDto? FpsRange,
        IReadOnlyList<MonitorDto> Monitors,
        int? LoupeRadius = null,
        double? PointerScale = null,
        bool? PointerScaleApplied = null,
        RecordingOptions? Recording = null);

    /// <summary>Pure DTO-to-JSON step of the `state` response (and the trailing snapshot every
    /// other command's response ends with) - no live app state read here, just serialization, so
    /// this is unit-testable by constructing a StateSnapshot by hand.</summary>
    public static string SerializeState(StateSnapshot state)
    {
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["mode"] = state.Mode,
            ["selection"] = state.Selection is { } s
                ? new JsonObject { ["x"] = s.X, ["y"] = s.Y, ["w"] = s.W, ["h"] = s.H }
                : null,
            ["recordingFormat"] = state.RecordingFormat,
            ["preset"] = state.Preset,
            ["estimateText"] = state.EstimateText,
            ["fps"] = state.Fps,
            ["loupeRadius"] = state.LoupeRadius,
            ["pointerScale"] = state.PointerScale is { } scale ? Math.Round(scale, 4) : null,
            // True when the OS pointer really moves at pointerScale (false: no backend on this OS).
            ["pointerScaleApplied"] = state.PointerScaleApplied,
            ["recording"] = state.Recording is { } ro ? RecordingOptionsJson.ToJson(ro) : null,
        };

        obj["fpsRange"] = state.FpsRange is { } fr
            ? new JsonObject { ["min"] = fr.Min, ["max"] = fr.Max }
            : null;

        var monitors = new JsonArray();
        foreach (var m in state.Monitors)
        {
            monitors.Add(new JsonObject
            {
                ["deviceName"] = m.DeviceName,
                ["left"] = m.Left,
                ["top"] = m.Top,
                ["right"] = m.Right,
                ["bottom"] = m.Bottom,
                ["isPrimary"] = m.IsPrimary,
            });
        }
        obj["monitors"] = monitors;

        return obj.ToJsonString();
    }

    // ---------- `lastcapture` response shape ----------

    /// <summary>What the resident is holding, as the `lastcapture` response reports it.</summary>
    public readonly record struct KeptCaptureDto(int Width, int Height, string TakenAt);

    /// <summary>Pure DTO-to-JSON step of the `lastcapture` response. A null <paramref name="kept"/>
    /// serializes as "kept": null - "nothing is being held" is a legitimate answer to `status`, not
    /// an error. <paramref name="savedPath"/> is set only by a successful "save".</summary>
    public static string SerializeKeptCapture(KeptCaptureDto? kept, string? savedPath = null)
    {
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["kept"] = kept is { } k
                ? new JsonObject { ["width"] = k.Width, ["height"] = k.Height, ["takenAt"] = k.TakenAt }
                : null,
            ["savedPath"] = savedPath,
        };
        return obj.ToJsonString();
    }
}

/// <summary>The dev-gated automation pipe server. ONLY constructed and started by
/// AppShell/TrayApp.cs when the process was launched with ROESNIP_AUTOMATION=1 or --automation
/// (see <see cref="IsRequested"/>) - with the gate off, this type is never instantiated: no pipe,
/// no listener thread, no behavior change whatsoever for a normal launch.
///
/// Every command below marshals onto the UI thread via <see cref="InvokeOnUi{T}"/> (a
/// bounded-timeout wrapper around Dispatcher.UIThread.InvokeAsync, not a plain synchronous call -
/// a wedged UI thread reports a clean timeout error back over the pipe instead of hanging the
/// automation client forever) and calls straight into the SAME production code a real click/drag
/// runs: OverlayWindow's own SetSelection/OnCommand via the `*ForAutomation` hooks on
/// OverlayController/OverlayWindow. Nothing here re-implements that logic.
///
/// Recording (item 21) is live: "record"/"preset"/"fps"/"chrome" dispatch to
/// OverlayController.RecordForAutomation / RecordingOrchestrator's own automation surface exactly
/// like the WPF app's own AutomationServer does against its RecordingController.</summary>
internal sealed class AutomationServer
{
    private static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(5);

    private readonly Action _triggerCapture;
    private readonly Func<string?> _openSettings;
    private readonly Func<string?> _closeSettings;
    private readonly Func<string?> _copyKeptCapture;
    private readonly Func<string?, string?> _saveKeptCapture;
    private CancellationTokenSource? _cts;

    public AutomationServer(
        Action triggerCapture, Func<string?> openSettings, Func<string?> closeSettings,
        Func<string?> copyKeptCapture, Func<string?, string?> saveKeptCapture)
    {
        _triggerCapture = triggerCapture;
        _openSettings = openSettings;
        _closeSettings = closeSettings;
        _copyKeptCapture = copyKeptCapture;
        _saveKeptCapture = saveKeptCapture;
    }

    /// <summary>True when this launch should start the automation pipe. Checked by TrayApp before
    /// it starts the Avalonia lifetime (via the real process args, Environment.GetCommandLineArgs())
    /// - AppComposition.RunTray's own hidden-flag allowlist separately makes sure a resident
    /// launched with --automation doesn't get rejected as an unknown CLI argument.</summary>
    public static bool IsRequested(string[] args) =>
        Array.IndexOf(args, "--automation") >= 0 ||
        Environment.GetEnvironmentVariable("ROESNIP_AUTOMATION") == "1";

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _ = RunAsync(_cts.Token);
        FileLog.Write("RoeSnip: automation pipe enabled (ROESNIP_AUTOMATION=1 / --automation).");
    }

    public void Stop() => _cts?.Cancel();

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    AutomationProtocol.PipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                await ServeConnectionAsync(server, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // shutting down
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                FileLog.Write($"RoeSnip: automation pipe listener error: {ex.Message}");
                await Task.Delay(1000, token).ContinueWith(_ => { }).ConfigureAwait(false);
            }
        }
    }

    /// <summary>One client connection: a persistent line-in/line-out session (a script can send many
    /// commands over one connection) rather than connect-per-command - ends when the client closes
    /// its side, at which point the outer loop goes back to accepting the next connection.</summary>
    private async Task ServeConnectionAsync(NamedPipeServerStream server, CancellationToken token)
    {
        using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        while (!token.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null)
            {
                return; // client disconnected
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string response = HandleLine(line);
            if (Encoding.UTF8.GetByteCount(response) > AutomationProtocol.MaxResponseBytes)
            {
                response = AutomationProtocol.BuildError("response exceeded the 64k output cap");
            }
            await writer.WriteLineAsync(response).ConfigureAwait(false);
        }
    }

    private string HandleLine(string line)
    {
        var request = AutomationProtocol.TryParseRequest(line, out string? parseError);
        if (request is null)
        {
            return AutomationProtocol.BuildError(parseError!);
        }

        string cmd = AutomationProtocol.CommandName(request);
        string? validationError = AutomationProtocol.ValidateArgs(cmd, request);
        if (validationError is not null)
        {
            return AutomationProtocol.BuildError(validationError);
        }

        try
        {
            return cmd switch
            {
                "state" => HandleState(),
                "trigger" => HandleTrigger(),
                "select" => HandleSelect(request),
                "record" => HandleRecord(request),
                "preset" => HandlePreset(request),
                "fps" => HandleFps(request),
                "chrome" => HandleChrome(request),
                "escape" => HandleEscape(),
                "screenshot" => HandleScreenshot(request),
                "confirm" => HandleConfirm(request),
                "settings" => HandleSettings(request),
                "lastcapture" => HandleLastCapture(request),
                "zoom" => HandleZoom(request),
                "bench" => HandleBench(request),
                "toast" => HandleToast(request),
                "key" => HandleKey(request),
                "palette" => HandlePalette(request),
                "recopts" => HandleRecOpts(request),
                "tray" => AutomationProtocol.BuildError(
                    "tray: this port's tray menu is a native menu the OS owns, so it cannot be opened programmatically"),
                _ => AutomationProtocol.BuildError($"unknown command \"{cmd}\""), // unreachable, ValidateArgs already rejected it
            };
        }
        catch (Exception ex)
        {
            return AutomationProtocol.BuildError($"command \"{cmd}\" failed: {ex.Message}");
        }
    }

    // ---------- Command handlers ----------

    private string HandleState() => AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));

    private string HandleTrigger()
    {
        InvokeOnUi(() => { _triggerCapture(); return true; });
        // TriggerCapture is fire-and-forget internally (RunCaptureFlowAsync starts, then awaits the
        // overlay) - poll for the overlay to actually be up rather than racing it, so the response
        // (and thus anything the caller sends right after, e.g. `select`) reflects the real
        // post-trigger state instead of a stale "idle". "!= idle" is safe here (rather than a
        // positive mode check) because the only live modes GetStateSnapshot can report in this
        // port are "overlay" and "idle" - both derived directly from
        // OverlayController.IsSessionActive, the exact flag a follow-up command depends on.
        return AutomationProtocol.SerializeState(PollUntil(s => s.Mode != "idle"));
    }

    private string HandleSelect(JsonObject request)
    {
        var rect = RectPhysical.FromSize(
            AutomationProtocol.GetInt(request, "x"), AutomationProtocol.GetInt(request, "y"),
            AutomationProtocol.GetInt(request, "w"), AutomationProtocol.GetInt(request, "h"));

        string? error = InvokeOnUi<string?>(() =>
        {
            if (RecordingOrchestrator.IsActive)
            {
                return RecordingOrchestrator.SetSelectionForAutomation(rect);
            }
            if (OverlayController.IsSessionActive)
            {
                return OverlayController.SetSelectionForAutomation(rect);
            }
            return "idle: nothing to select (use trigger first)";
        });
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    /// <summary>Item 21f. Closes the overlay (RecordForAutomation raises the exact
    /// OverlayCommand.RecordMp4/RecordGif a toolbar menu pick would) and hands off to
    /// RecordingOrchestrator - polls for "setup" (a freshly opened recording session) rather than
    /// treating "idle" as settled, since there is a real timing gap between the overlay session's own
    /// completion and RecordingOrchestrator.Start actually assigning its active instance (both hop
    /// through the UI dispatcher independently) - mirrors the WPF reference's own HandleRecord.</summary>
    private string HandleRecord(JsonObject request)
    {
        var format = ((string)request["format"]!) == "gif" ? RecordingFormat.Gif : RecordingFormat.Mp4;

        string? error = InvokeOnUi<string?>(() => OverlayController.IsSessionActive
            ? OverlayController.RecordForAutomation(format)
            : "record requires an active overlay session with a selection");
        if (error is not null)
        {
            return AutomationProtocol.BuildError(error);
        }
        return AutomationProtocol.SerializeState(PollUntil(s => s.Mode == "setup"));
    }

    /// <summary>`bench`: animates a live selection drag on the overlay for "ms" (default 2000, max
    /// 8000) and reports the frames rendered and the worst frame gap.</summary>
    private string HandleBench(JsonObject request)
    {
        int ms = request["ms"] is null ? 2000 : Math.Clamp(AutomationProtocol.GetInt(request, "ms"), 200, 8000);
        var task = InvokeOnUi(() => OverlayController.BenchForAutomation(ms));
        if (task is null)
        {
            return AutomationProtocol.BuildError("bench requires an active overlay session (use trigger first)");
        }
        if (!task.Wait(TimeSpan.FromMilliseconds(ms + 5000)))
        {
            return AutomationProtocol.BuildError("bench did not finish (no frames rendered?)");
        }
        return new JsonObject { ["ok"] = true, ["bench"] = task.Result }.ToJsonString();
    }

    private string HandleKey(JsonObject request)
    {
        string name = (string)request["key"]!;
        if (int.TryParse(name, out _) || !Enum.TryParse(name, ignoreCase: true, out Avalonia.Input.Key key))
        {
            return AutomationProtocol.BuildError($"key: unknown key name \"{name}\"");
        }
        var modifiers = Avalonia.Input.KeyModifiers.None;
        if (AutomationProtocol.GetFlag(request, "ctrl")) modifiers |= Avalonia.Input.KeyModifiers.Control;
        if (AutomationProtocol.GetFlag(request, "shift")) modifiers |= Avalonia.Input.KeyModifiers.Shift;
        if (AutomationProtocol.GetFlag(request, "alt")) modifiers |= Avalonia.Input.KeyModifiers.Alt;
        if (AutomationProtocol.GetFlag(request, "meta")) modifiers |= Avalonia.Input.KeyModifiers.Meta;
        bool up = AutomationProtocol.GetFlag(request, "up");

        var result = InvokeOnUi(() => OverlayController.KeyForAutomation(key, modifiers, up));
        return result is not { } r
            ? AutomationProtocol.BuildError("key requires an active overlay session (use trigger first)")
            : AutomationProtocol.SerializeKeyResult(r.Handled, r.Cursor, InvokeOnUi(GetStateSnapshot));
    }

    private string HandlePalette(JsonObject request)
    {
        int index = AutomationProtocol.GetInt(request, "index");
        string? error = InvokeOnUi<string?>(() => OverlayController.IsSessionActive
            ? OverlayController.OpenPaletteReplaceForAutomation(index)
            : "palette requires an active overlay session with a selection");
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    private string HandleZoom(JsonObject request)
    {
        int radius = AutomationProtocol.GetInt(request, "radius");

        string? error = InvokeOnUi<string?>(() => OverlayController.IsSessionActive
            ? OverlayController.SetZoomForAutomation(radius)
            : "zoom requires an active overlay session");
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    private string HandlePreset(JsonObject request)
    {
        var preset = ParsePreset((string)request["tier"]!);

        string? error = InvokeOnUi<string?>(() => RecordingOrchestrator.IsActive
            ? RecordingOrchestrator.SetSizePresetForAutomation(preset)
            : "preset requires an active recording session in Setup");
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    /// <summary>`recopts`: sets the Settings > Recording options (any subset of the fields `state` reports
    /// under "recording") and saves them like the Settings window does; takes effect on the next take.</summary>
    private string HandleRecOpts(JsonObject request)
    {
        string? error = InvokeOnUi<string?>(() =>
        {
            var current = RoeSnip.Core.Settings.SettingsStore.Load();
            string? err = RecordingOptionsJson.Apply(request, RecordingOptions.FromSettings(current), out var o);
            if (err is not null) return err;
            RoeSnip.Core.Settings.SettingsStore.Save(current with
            {
                RecRateControl = o.RateControl.ToString(), RecQuality = o.Quality, RecBitrateKbps = o.BitrateKbps,
                RecEncoder = o.Encoder.ToString(), RecKeyframeSeconds = o.KeyframeSeconds,
                RecAudioBitrateKbps = o.AudioBitrateKbps, RecScalePercent = o.ScalePercent, RecShowCursor = o.ShowCursor, RecSmoothMotion = o.SmoothMotion,
                RecCountdownSeconds = o.CountdownSeconds, RecMaxDurationSeconds = o.MaxDurationSeconds,
                RecGifColors = o.GifColors, RecGifDither = o.GifDither?.ToString() ?? "Auto",
                RecGifDitherStrength = o.GifDitherStrength, RecGifLoopCount = o.GifLoopCount,
            });
            return null;
        });
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    private string HandleFps(JsonObject request)
    {
        int fps = AutomationProtocol.GetInt(request, "value");

        string? error = InvokeOnUi<string?>(() => RecordingOrchestrator.IsActive
            ? RecordingOrchestrator.SetFpsForAutomation(fps)
            : "fps requires an active recording session in Setup");
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    private string HandleChrome(JsonObject request)
    {
        string action = (string)request["action"]!;
        string? path = request["path"] is JsonValue pv && pv.TryGetValue(out string? p) ? p : null;

        string? error = InvokeOnUi<string?>(() => RecordingOrchestrator.IsActive
            ? RecordingOrchestrator.InvokeChromeAction(action, path)
            : $"chrome \"{action}\" requires an active recording session");
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    private static GifSizePreset ParsePreset(string tier) => tier switch
    {
        "max" => GifSizePreset.Max,
        "quality" => GifSizePreset.Quality,
        "balanced" => GifSizePreset.Balanced,
        "compact" => GifSizePreset.Compact,
        "minimal" => GifSizePreset.Minimal,
        _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, "unreachable: ValidateArgs already rejected this"),
    };

    private string HandleEscape()
    {
        InvokeOnUi(() =>
        {
            if (RecordingOrchestrator.IsActive)
            {
                RecordingOrchestrator.InvokeChromeAction("cancel");
            }
            else if (OverlayController.IsSessionActive)
            {
                OverlayController.CancelForAutomation();
            }
            return true;
        });
        return AutomationProtocol.SerializeState(PollUntil(s => s.Mode == "idle"));
    }

    private string HandleScreenshot(JsonObject request)
    {
        string path = (string)request["path"]!;
        bool includeExcluded = request["includeExcluded"] is JsonValue v && v.TryGetValue(out bool b) && b;
        RectPhysical? explicitRect = request["rect"] is JsonObject r
            ? RectPhysical.FromSize(
                AutomationProtocol.GetInt(r, "x"), AutomationProtocol.GetInt(r, "y"),
                AutomationProtocol.GetInt(r, "w"), AutomationProtocol.GetInt(r, "h"))
            : null;

        var (width, height) = InvokeOnUi(() => CaptureScreenshot(path, explicitRect, includeExcluded));
        return new JsonObject { ["ok"] = true, ["path"] = path, ["width"] = width, ["height"] = height }.ToJsonString();
    }

    private string HandleConfirm(JsonObject request)
    {
        string action = (string)request["action"]!;
        string? path = request["path"] is JsonValue pv && pv.TryGetValue(out string? p) ? p : null;

        string? error = InvokeOnUi<string?>(() => OverlayController.IsSessionActive
            ? OverlayController.ConfirmForAutomation(action, path)
            : "confirm requires an active overlay session");
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    /// <summary>Settings-legibility-pass automation hook, ported from the WPF app's own
    /// HandleSettings: opens or closes the Settings window over TrayApp's own single-instance path
    /// (<see cref="TrayApp.OpenSettingsForAutomation"/> / <see cref="TrayApp.CloseSettingsForAutomation"/>)
    /// rather than constructing a second window, so a `screenshot` command right after `settings
    /// open` captures the SAME window a real tray click would show. Independent of overlay/
    /// recording `mode` - the trailing state snapshot below reflects whatever `mode` already was.</summary>
    /// <summary>Set by TrayApp when the pipe starts: shows an info toast with the given text.</summary>
    internal static Action<string, string?>? ShowToastHook;

    private string HandleToast(JsonObject request)
    {
        string? text = request["text"] is JsonValue tv && tv.TryGetValue(out string? t) ? t : null;
        string? mode = request["mode"] is JsonValue mv && mv.TryGetValue(out string? m) ? m : null;
        if (ShowToastHook is not { } show) return AutomationProtocol.BuildError("toast: no toast host in this build");
        InvokeOnUi<object?>(() => { show(text ?? "", mode); return null; });
        return AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    private string HandleSettings(JsonObject request)
    {
        string action = (string)request["action"]!;

        string? error = InvokeOnUi<string?>(() => action == "open" ? _openSettings() : _closeSettings());
        return error is not null
            ? AutomationProtocol.BuildError(error)
            : AutomationProtocol.SerializeState(InvokeOnUi(GetStateSnapshot));
    }

    /// <summary>`lastcapture`: reads or acts on the still capture the resident is holding
    /// (Core/Clipboard/LastCapture.cs) through TrayApp's own Copy again / Save last capture - the
    /// same calls the tray menu items make. "status" is a plain read, so it answers "kept": null
    /// rather than erroring when nothing is held; copy/save DO error, because being asked to
    /// re-copy nothing is a real failure.</summary>
    private string HandleLastCapture(JsonObject request)
    {
        string action = (string)request["action"]!;
        string? path = request["path"] is JsonValue pv && pv.TryGetValue(out string? p) ? p : null;

        if (action == "status")
        {
            return AutomationProtocol.SerializeKeptCapture(InvokeOnUi(ReadKeptCapture));
        }

        string? error = InvokeOnUi<string?>(() => action == "copy" ? _copyKeptCapture() : _saveKeptCapture(path));
        if (error is not null)
        {
            return AutomationProtocol.BuildError(error);
        }

        // The saved path is only knowable here when the caller named it: the tray's own Save picks
        // its own free name in the configured save directory, and reports it in the saved toast.
        return AutomationProtocol.SerializeKeptCapture(
            InvokeOnUi(ReadKeptCapture), savedPath: action == "save" ? path : null);
    }

    private static AutomationProtocol.KeptCaptureDto? ReadKeptCapture() =>
        RoeSnip.Core.Clipboard.LastCapture.Current is { } kept
            ? new AutomationProtocol.KeptCaptureDto(kept.Width, kept.Height, kept.TakenLocal.ToString("yyyy-MM-dd HH:mm:ss"))
            : null;

    // ---------- Live state gathering (UI thread only) ----------

    private static AutomationProtocol.StateSnapshot GetStateSnapshot() =>
        GetStateSnapshotCore() with { Recording = RecordingOptions.FromSettings(RoeSnip.Core.Settings.SettingsStore.Load()) };

    private static AutomationProtocol.StateSnapshot GetStateSnapshotCore()
    {
        var monitors = new CaptureService().EnumerateMonitors()
            .Select(m => new AutomationProtocol.MonitorDto(
                m.DeviceName, m.BoundsPx.Left, m.BoundsPx.Top, m.BoundsPx.Right, m.BoundsPx.Bottom, m.IsPrimary))
            .ToList();

        if (RecordingOrchestrator.GetAutomationSnapshot() is { } snapshot)
        {
            string mode = snapshot.Phase switch
            {
                "Setup" => "setup",
                "Capturing" => "capturing",
                "Reviewing" => "reviewing",
                _ => snapshot.Phase.ToLowerInvariant(),
            };
            var sel = snapshot.SelectionVirtualDesktopPx;
            var fpsRange = snapshot.Format == RecordingFormat.Gif
                ? new AutomationProtocol.FpsRangeDto(RecordingSizeEstimator.GifMinFps, RecordingSizeEstimator.GifMaxFps)
                : new AutomationProtocol.FpsRangeDto(RecordingSizeEstimator.Mp4MinFps, RecordingSizeEstimator.Mp4MaxFps);
            return new AutomationProtocol.StateSnapshot(
                mode,
                new AutomationProtocol.SelectionDto(sel.Left, sel.Top, sel.Width, sel.Height),
                snapshot.Format == RecordingFormat.Gif ? "gif" : "mp4",
                snapshot.Preset.ToString().ToLowerInvariant(),
                snapshot.EstimateText,
                snapshot.Fps,
                fpsRange,
                monitors);
        }

        if (OverlayController.IsSessionActive)
        {
            var sel = OverlayController.GetSelectionForAutomation();
            var loupe = OverlayController.GetLoupeForAutomation();
            return new AutomationProtocol.StateSnapshot(
                "overlay",
                sel is { } s ? new AutomationProtocol.SelectionDto(s.Left, s.Top, s.Width, s.Height) : null,
                null, null, null, null, null, monitors,
                loupe?.Radius, loupe?.Scale, loupe?.Applied);
        }

        return new AutomationProtocol.StateSnapshot("idle", null, null, null, null, null, null, monitors);
    }

    /// <summary>Captures <paramref name="explicitRect"/> (or the primary monitor's full bounds) and
    /// writes a PNG. Routed through the app's OWN CaptureService/SdrImage/PngWriter pipeline (the
    /// exact same one --capture and the interactive overlay use) rather than a GDI
    /// CopyFromScreen-style raw desktop grab - that keeps this command fully portable (Windows/
    /// macOS/Linux all already implement ICaptureBackend) instead of adding a Windows-only
    /// System.Drawing dependency to a shared/App-level file. One simplification versus the WPF
    /// app's version: an explicit <paramref name="explicitRect"/> must fall within a SINGLE
    /// monitor's bounds (its top-left corner is used to pick the monitor, then the rect is clamped
    /// to that monitor's captured frame) - WPF's raw GDI capture could span monitors freely, but
    /// this port's capture pipeline is inherently per-monitor.
    /// <paramref name="includeExcluded"/> temporarily clears WDA_EXCLUDEFROMCAPTURE on this
    /// process's own windows (via WindowCaptureExclusion, item 02) for the duration of the capture
    /// - same caveat as the WPF version: the affinity change and the capture are not atomic with
    /// the compositor, so a window mid-repaint at the exact capture instant could show a stale or
    /// partially composited frame for that one screenshot; acceptable for automation/E2E, not
    /// something this method tries to eliminate.</summary>
    private static (int Width, int Height) CaptureScreenshot(string path, RectPhysical? explicitRect, bool includeExcluded)
    {
        var captureService = new CaptureService();
        var monitors = captureService.EnumerateMonitors();
        if (monitors.Count == 0)
        {
            throw new InvalidOperationException("no monitors enumerated");
        }

        MonitorInfo monitor;
        RectPhysical localRect;
        if (explicitRect is { } rect)
        {
            var normalized = rect.Normalized();
            monitor = monitors.FirstOrDefault(m =>
                normalized.Left >= m.BoundsPx.Left && normalized.Left < m.BoundsPx.Right
                && normalized.Top >= m.BoundsPx.Top && normalized.Top < m.BoundsPx.Bottom)
                ?? throw new InvalidOperationException("screenshot rect's top-left corner is not on any monitor");
            localRect = new RectPhysical(
                normalized.Left - monitor.BoundsPx.Left, normalized.Top - monitor.BoundsPx.Top,
                normalized.Right - monitor.BoundsPx.Left, normalized.Bottom - monitor.BoundsPx.Top);
        }
        else
        {
            monitor = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
            localRect = new RectPhysical(0, 0, monitor.BoundsPx.Width, monitor.BoundsPx.Height);
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        List<IntPtr>? restore = includeExcluded ? WindowCaptureExclusion.ClearOnOwnWindows() : null;
        try
        {
            var frames = captureService.CaptureAll(onlyMonitorIndex: monitor.Index);
            if (frames.Count == 0)
            {
                throw new InvalidOperationException($"capture failed for monitor {monitor.Index} ({monitor.DeviceName})");
            }

            var frame = frames[0];
            try
            {
                var image = SdrImage.FromCapturedFrame(frame, new RoeSnip.Core.Color.ToneMapOptions());
                var clamped = ClampRectToImage(localRect, image.Width, image.Height);
                var cropped = image.Crop(clamped);
                PngWriter.WriteFile(path, cropped);
                return (cropped.Width, cropped.Height);
            }
            finally
            {
                frame.Dispose();
            }
        }
        finally
        {
            if (restore is not null)
            {
                WindowCaptureExclusion.Restore(restore);
            }
        }
    }

    private static RectPhysical ClampRectToImage(RectPhysical rect, int imageWidth, int imageHeight)
    {
        var n = rect.Normalized();
        int width = Math.Clamp(n.Width, 1, imageWidth);
        int height = Math.Clamp(n.Height, 1, imageHeight);
        int left = Math.Clamp(n.Left, 0, Math.Max(0, imageWidth - width));
        int top = Math.Clamp(n.Top, 0, Math.Max(0, imageHeight - height));
        return RectPhysical.FromSize(left, top, width, height);
    }

    // ---------- UI-thread marshaling ----------

    /// <summary>Runs <paramref name="func"/> on the Avalonia UI thread and blocks the calling (pipe)
    /// thread for its result, with a 10s bound. Uses Dispatcher.UIThread.InvokeAsync +
    /// DispatcherOperation.GetTask().Wait(timeout) rather than a plain await so a timeout is
    /// unambiguous: if the UI thread never gets to it, this throws TimeoutException (turned into an
    /// ok:false response) instead of silently returning a default value that looks like a real (if
    /// empty) result. Direct analog of the WPF app's own InvokeOnUi (Dispatcher.BeginInvoke +
    /// Task.Wait(timeout)).</summary>
    private static T InvokeOnUi<T>(Func<T> func)
    {
        var task = Dispatcher.UIThread.InvokeAsync(func).GetTask();
        if (!task.Wait(UiTimeout))
        {
            throw new TimeoutException("the resident's UI thread did not respond within 10s");
        }
        if (task.IsFaulted)
        {
            throw task.Exception!.GetBaseException();
        }
        return task.Result;
    }

    private static AutomationProtocol.StateSnapshot PollUntil(Func<AutomationProtocol.StateSnapshot, bool> settled)
    {
        var deadline = DateTime.UtcNow + PollTimeout;
        AutomationProtocol.StateSnapshot snapshot;
        do
        {
            snapshot = InvokeOnUi(GetStateSnapshot);
            if (settled(snapshot))
            {
                return snapshot;
            }
            Thread.Sleep(PollInterval);
        } while (DateTime.UtcNow < deadline);
        return snapshot;
    }
}

/// <summary>`RoeSnip --auto '<json>'` (or `--auto state` shorthand for a zero-arg command):
/// connects to the resident's automation pipe, sends one line, prints the response line to STDOUT,
/// and exits 0 on ok:true / 1 on ok:false or any failure to connect/parse. Called from Program.Main
/// BEFORE CliOptions.Parse/AppComposition.RunTray - see that call site's own comment - so a client
/// invocation never touches TrayApp's single-instance mutex/pipe the way a bare launch does. Direct
/// port of the WPF app's App/AutomationServer.cs AutomationClient (including the 3ecb895
/// disposal-order fix documented inline below) against this port's own pipe name.</summary>
public static class AutomationClient
{
    public static int Run(string argument) => Run(argument, AutomationProtocol.PipeName);

    /// <summary>Pipe-name-parameterized overload. Exists so AutomationClientTests can drive this
    /// method against a private, per-test pipe instead of the real "RoeSnip.App-Automation" name -
    /// a resident running with --automation already owns that name with
    /// maxNumberOfServerInstances:1, and squatting on it from a test would both race a real
    /// resident's bind and let a stray real `--auto` invocation talk to the test's fake server
    /// mid-run. Matches this repo's "make the testable slice a plain public overload" convention.</summary>
    public static int Run(string argument, string pipeName)
    {
        string json;
        try
        {
            json = AutomationProtocol.NormalizeClientArgument(argument);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: --auto argument is not valid JSON: {ex.Message}");
            return 1;
        }

        // Root cause of the old (WPF app) "prints the right JSON, then exits 1 with 'Cannot access
        // a closed pipe'" cosmetic bug, and why the fix has two parts:
        //
        // 1. `leaveOpen: true` on both wrappers below (the SERVER side of this same pipe - see
        //    AutomationServer's own read loop above - already does this). Without it, StreamReader/
        //    StreamWriter each close the shared `client` stream themselves on Dispose. That made the
        //    bug deterministic, not a rare race: with `using var` in declaration order
        //    client/writer/reader, disposal ran in REVERSE order - reader first, which silently
        //    closed `client` out from under the still-undisposed writer - then writer.Dispose() tried
        //    to flush an already-closed pipe and threw. `leaveOpen: true` means only the explicit
        //    `client.Dispose()` below ever actually closes the pipe, so the two wrappers disposing in
        //    either order can never race each other.
        // 2. Even with that fixed, the SERVER can still tear its own end down the instant after
        //    flushing the response (a fast request/response cycle) - a genuine remote race this
        //    process cannot prevent. `using var` would let a throw from that land inside this
        //    method's try block, get swallowed by the generic `catch (Exception)` below, and stomp
        //    the already-computed, already-printed, genuinely correct exit code with a spurious 1
        //    plus a misleading "--auto failed: Cannot access a closed pipe" - the response on
        //    STDOUT was right, only the exit code (and stderr noise) was wrong. So cleanup here is
        //    explicit and best-effort in `finally` instead, never allowed to change `exitCode` once
        //    it has been set from the parsed `ok` field.
        NamedPipeClientStream? client = null;
        StreamWriter? writer = null;
        StreamReader? reader = null;
        int exitCode;
        try
        {
            client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            client.Connect(2000);

            writer = new StreamWriter(client, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            writer.WriteLine(json);

            string? response = reader.ReadLine();
            if (response is null)
            {
                FileLog.Write("RoeSnip: automation pipe closed without a response.");
                return 1;
            }

            Console.WriteLine(response);
            using var doc = JsonDocument.Parse(response);
            bool ok = doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
            exitCode = ok ? 0 : 1;
        }
        catch (TimeoutException)
        {
            FileLog.Write(
                "RoeSnip: could not connect to the automation pipe - resident not started with ROESNIP_AUTOMATION=1 (or --automation).");
            return 1;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: --auto failed: {ex.Message}");
            return 1;
        }
        finally
        {
            // Reverse acquisition order, each swallowed independently - a failure disposing the
            // reader must not skip disposing the writer/client, and none of these are allowed to
            // throw out of a finally (that would still replace exitCode's already-decided value
            // with an unhandled-exception exit, the exact bug this rewrite fixes).
            try { reader?.Dispose(); } catch { /* quiet: best-effort cleanup only, see comment above */ }
            try { writer?.Dispose(); } catch { /* quiet: best-effort cleanup only, see comment above */ }
            try { client?.Dispose(); } catch { /* quiet: best-effort cleanup only, see comment above */ }
        }
        return exitCode;
    }
}
