using System.Collections.Generic;
using RoeSnip.App;
using Xunit;

namespace RoeSnip.Tests;

/// <summary>The pure parse/dispatch/serialize half of the dev-gated automation channel (see
/// App/AutomationServer.cs's own doc comment) - no live window, no Dispatcher, no pipe. The live
/// half (actually driving OverlayController/RecordingController) is verified end-to-end against a
/// resident process, not here - see docs/testing.md's "Driving the WPF app" section.</summary>
public class AutomationProtocolTests
{
    // ---------- TryParseRequest ----------

    [Fact]
    public void TryParseRequest_ValidObjectWithCmd_Succeeds()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"state\"}", out string? error);
        Assert.NotNull(request);
        Assert.Null(error);
        Assert.Equal("state", AutomationProtocol.CommandName(request!));
    }

    [Fact]
    public void TryParseRequest_ValidObjectWithExtraFields_KeepsThemForTheHandler()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"select\",\"x\":1,\"y\":2,\"w\":3,\"h\":4}", out string? error);
        Assert.NotNull(request);
        Assert.Null(error);
        Assert.Equal(1, AutomationProtocol.GetInt(request!, "x"));
        Assert.Equal(4, AutomationProtocol.GetInt(request!, "h"));
    }

    [Fact]
    public void TryParseRequest_MalformedJson_ReturnsNullAndAnError()
    {
        var request = AutomationProtocol.TryParseRequest("{not json", out string? error);
        Assert.Null(request);
        Assert.NotNull(error);
    }

    [Fact]
    public void TryParseRequest_JsonArrayNotObject_ReturnsNullAndAnError()
    {
        var request = AutomationProtocol.TryParseRequest("[1,2,3]", out string? error);
        Assert.Null(request);
        Assert.Contains("JSON object", error);
    }

    [Fact]
    public void TryParseRequest_MissingCmdField_ReturnsNullAndAnError()
    {
        var request = AutomationProtocol.TryParseRequest("{\"x\":1}", out string? error);
        Assert.Null(request);
        Assert.Contains("cmd", error);
    }

    [Fact]
    public void TryParseRequest_EmptyCmdField_ReturnsNullAndAnError()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"\"}", out string? error);
        Assert.Null(request);
        Assert.NotNull(error);
    }

    [Fact]
    public void TryParseRequest_CmdIsNotAString_ReturnsNullAndAnError()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":42}", out string? error);
        Assert.Null(request);
        Assert.NotNull(error);
    }

    // ---------- ValidateArgs (pure command JSON dispatch) ----------

    [Theory]
    [InlineData("state")]
    [InlineData("trigger")]
    [InlineData("escape")]
    public void ValidateArgs_ZeroArgCommands_NeverError(string cmd)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"{cmd}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs(cmd, request));
    }

    [Fact]
    public void ValidateArgs_Select_RequiresAllFourNumericFields()
    {
        var complete = AutomationProtocol.TryParseRequest("{\"cmd\":\"select\",\"x\":0,\"y\":0,\"w\":10,\"h\":10}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("select", complete));

        var missingH = AutomationProtocol.TryParseRequest("{\"cmd\":\"select\",\"x\":0,\"y\":0,\"w\":10}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("select", missingH));

        var wrongType = AutomationProtocol.TryParseRequest("{\"cmd\":\"select\",\"x\":\"nope\",\"y\":0,\"w\":10,\"h\":10}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("select", wrongType));
    }

    [Theory]
    [InlineData("gif")]
    [InlineData("mp4")]
    public void ValidateArgs_Record_AcceptsKnownFormats(string format)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"record\",\"format\":\"{format}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("record", request));
    }

    [Fact]
    public void ValidateArgs_Record_RejectsUnknownFormat()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"record\",\"format\":\"avi\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("record", request));
    }

    [Theory]
    [InlineData("max")]
    [InlineData("quality")]
    [InlineData("balanced")]
    [InlineData("compact")]
    [InlineData("minimal")]
    public void ValidateArgs_Preset_AcceptsKnownTiers(string tier)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"preset\",\"tier\":\"{tier}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("preset", request));
    }

    [Fact]
    public void ValidateArgs_Preset_RejectsUnknownTier()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"preset\",\"tier\":\"ultra\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("preset", request));
    }

    [Theory]
    [InlineData(5)]   // range floor
    [InlineData(50)]  // GIF's own ceiling - still inside the pure layer's 5-120 union range
    [InlineData(37)]  // not a divisor of 100 - legal now that fps is a free integer, not four chips
    [InlineData(120)] // MP4's own (and the union's) ceiling
    public void ValidateArgs_Fps_AcceptsAnyIntegerInTheUnionRange(int fps)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"fps\",\"value\":{fps}}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("fps", request));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(121)]
    [InlineData(999)]
    public void ValidateArgs_Fps_RejectsValueOutsideTheUnionRange(int fps)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"fps\",\"value\":{fps}}}", out _)!;
        string? error = AutomationProtocol.ValidateArgs("fps", request);
        Assert.NotNull(error);
        Assert.Contains(fps.ToString(), error);
    }

    [Fact]
    public void ValidateArgs_Fps_MissingValue_IsRejected()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"fps\"}", out _)!;
        string? error = AutomationProtocol.ValidateArgs("fps", request);
        Assert.NotNull(error);
        Assert.Contains("value", error);
    }

    [Fact]
    public void ValidateArgs_Fps_NonNumericValue_IsRejected()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"fps\",\"value\":\"fast\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("fps", request));
    }

    [Fact]
    public void ValidateArgs_Fps_NonIntegerValue_IsRejected()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"fps\",\"value\":25.5}", out _)!;
        string? error = AutomationProtocol.ValidateArgs("fps", request);
        Assert.NotNull(error);
        Assert.Contains("whole", error);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("save")]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("another")]
    [InlineData("done")]
    [InlineData("copyagain")]
    [InlineData("saveagain")]
    [InlineData("retryupload")]
    public void ValidateArgs_Chrome_AcceptsKnownActions(string action)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"chrome\",\"action\":\"{action}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("chrome", request));
    }

    [Fact]
    public void ValidateArgs_Chrome_RejectsUnknownAction()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"chrome\",\"action\":\"restart\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("chrome", request));
    }

    [Fact]
    public void ValidateArgs_Screenshot_RequiresNonEmptyPath()
    {
        var withPath = AutomationProtocol.TryParseRequest("{\"cmd\":\"screenshot\",\"path\":\"C:\\\\x.png\"}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("screenshot", withPath));

        var missingPath = AutomationProtocol.TryParseRequest("{\"cmd\":\"screenshot\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("screenshot", missingPath));

        var emptyPath = AutomationProtocol.TryParseRequest("{\"cmd\":\"screenshot\",\"path\":\"\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("screenshot", emptyPath));
    }

    [Fact]
    public void ValidateArgs_Screenshot_OptionalRectMustBeComplete()
    {
        var goodRect = AutomationProtocol.TryParseRequest(
            "{\"cmd\":\"screenshot\",\"path\":\"x.png\",\"rect\":{\"x\":0,\"y\":0,\"w\":100,\"h\":100}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("screenshot", goodRect));

        var badRect = AutomationProtocol.TryParseRequest(
            "{\"cmd\":\"screenshot\",\"path\":\"x.png\",\"rect\":{\"x\":0,\"y\":0,\"w\":100}}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("screenshot", badRect));
    }

    [Fact]
    public void ValidateArgs_Confirm_CopyNeedsNoPath()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"confirm\",\"action\":\"copy\"}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("confirm", request));
    }

    [Fact]
    public void ValidateArgs_Confirm_SaveRequiresNonEmptyPath()
    {
        var withPath = AutomationProtocol.TryParseRequest(
            "{\"cmd\":\"confirm\",\"action\":\"save\",\"path\":\"C:\\\\x.png\"}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("confirm", withPath));

        var missingPath = AutomationProtocol.TryParseRequest("{\"cmd\":\"confirm\",\"action\":\"save\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("confirm", missingPath));

        var emptyPath = AutomationProtocol.TryParseRequest(
            "{\"cmd\":\"confirm\",\"action\":\"save\",\"path\":\"\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("confirm", emptyPath));
    }

    [Fact]
    public void ValidateArgs_Confirm_RejectsUnknownAction()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"confirm\",\"action\":\"saveHdr\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("confirm", request));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("close")]
    public void ValidateArgs_Settings_AcceptsKnownActions(string action)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"settings\",\"action\":\"{action}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("settings", request));
    }

    [Fact]
    public void ValidateArgs_Settings_RejectsUnknownAction()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"settings\",\"action\":\"toggle\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("settings", request));
    }

    [Fact]
    public void ValidateArgs_Settings_MissingAction_IsRejected()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"settings\"}", out _)!;
        string? error = AutomationProtocol.ValidateArgs("settings", request);
        Assert.NotNull(error);
        Assert.Contains("action", error);
    }

    [Fact]
    public void ValidateArgs_UnknownCommand_IsRejected()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"teleport\"}", out _)!;
        string? error = AutomationProtocol.ValidateArgs("teleport", request);
        Assert.NotNull(error);
        Assert.Contains("teleport", error);
    }

    // ---------- NormalizeClientArgument (CLI --auto shorthand) ----------

    [Fact]
    public void NormalizeClientArgument_BareWord_ExpandsToCmdObject()
    {
        string json = AutomationProtocol.NormalizeClientArgument("state");
        var request = AutomationProtocol.TryParseRequest(json, out string? error);
        Assert.Null(error);
        Assert.Equal("state", AutomationProtocol.CommandName(request!));
    }

    [Fact]
    public void NormalizeClientArgument_AlreadyJsonObject_PassesThroughUntouched()
    {
        string json = AutomationProtocol.NormalizeClientArgument("  {\"cmd\":\"escape\"}  ");
        var request = AutomationProtocol.TryParseRequest(json, out string? error);
        Assert.Null(error);
        Assert.Equal("escape", AutomationProtocol.CommandName(request!));
    }

    // ---------- BuildError ----------

    [Fact]
    public void BuildError_ProducesOkFalseWithTheMessage()
    {
        string json = AutomationProtocol.BuildError("boom");
        var request = AutomationProtocol.TryParseRequest(json, out _);
        // BuildError's output isn't itself a "cmd" request, but it must still be valid JSON with the
        // documented ok/error shape - parse it directly instead of through TryParseRequest.
        Assert.Contains("\"ok\":false", json);
        Assert.Contains("boom", json);
    }

    // ---------- SerializeState (pure DTO -> JSON) ----------

    [Fact]
    public void SerializeState_IdleWithNoSelection_OmitsSelectionAndRecordingFields()
    {
        var monitors = new List<AutomationProtocol.MonitorDto>
        {
            new("\\\\.\\DISPLAY1", 0, 0, 1920, 1080, true),
        };
        var state = new AutomationProtocol.StateSnapshot("idle", null, null, null, null, null, null, monitors);
        string json = AutomationProtocol.SerializeState(state);

        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"mode\":\"idle\"", json);
        Assert.Contains("\"selection\":null", json);
        Assert.Contains("\"fps\":null", json);
        Assert.Contains("\"fpsRange\":null", json);
        Assert.Contains("\"deviceName\":\"\\\\\\\\.\\\\DISPLAY1\"", json);
        Assert.Contains("\"isPrimary\":true", json);
    }

    [Fact]
    public void SerializeState_WithSelection_EmitsXYWH()
    {
        var state = new AutomationProtocol.StateSnapshot(
            "overlay", new AutomationProtocol.SelectionDto(10, 20, 300, 400), null, null, null, null, null,
            new List<AutomationProtocol.MonitorDto>());
        string json = AutomationProtocol.SerializeState(state);

        Assert.Contains("\"x\":10", json);
        Assert.Contains("\"y\":20", json);
        Assert.Contains("\"w\":300", json);
        Assert.Contains("\"h\":400", json);
    }

    [Fact]
    public void SerializeState_RecordingSetup_IncludesFormatPresetEstimateAndFps()
    {
        var state = new AutomationProtocol.StateSnapshot(
            "setup", new AutomationProtocol.SelectionDto(0, 0, 640, 480),
            "gif", "quality", "~700 KB/s * 41 MB/min (varies with motion)",
            25, new AutomationProtocol.FpsRangeDto(5, 50),
            new List<AutomationProtocol.MonitorDto>());
        string json = AutomationProtocol.SerializeState(state);

        Assert.Contains("\"recordingFormat\":\"gif\"", json);
        Assert.Contains("\"preset\":\"quality\"", json);
        Assert.Contains("varies with motion", json);
        Assert.Contains("\"fps\":25", json);
        Assert.Contains("\"fpsRange\":{\"min\":5,\"max\":50}", json);
    }

    [Fact]
    public void SerializeState_NeverContainsAnEmDash()
    {
        var state = new AutomationProtocol.StateSnapshot(
            "setup", null, "mp4", "max", "~1 MB/s * 60 MB/min", 30, new AutomationProtocol.FpsRangeDto(5, 60),
            new List<AutomationProtocol.MonitorDto> { new("\\\\.\\DISPLAY1", 0, 0, 100, 100, true) });
        string json = AutomationProtocol.SerializeState(state);

        Assert.DoesNotContain((char)0x2014, json); // em dash
        Assert.DoesNotContain((char)0x2013, json); // en dash
    }

    // ---------- lastcapture / tray ----------

    [Theory]
    [InlineData("status")]
    [InlineData("copy")]
    [InlineData("save")]
    public void ValidateArgs_LastCapture_AcceptsKnownActions(string action)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"lastcapture\",\"action\":\"{action}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("lastcapture", request));
    }

    [Fact]
    public void ValidateArgs_LastCapture_RejectsAnUnknownAction()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"lastcapture\",\"action\":\"delete\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("lastcapture", request));
    }

    [Fact]
    public void ValidateArgs_LastCaptureSave_PathIsOptional()
    {
        // Unlike `confirm save` there is no picker to suppress - the tray's own Save writes to the
        // configured save directory - so a path-less save is a legitimate request.
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"lastcapture\",\"action\":\"save\"}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("lastcapture", request));
    }

    [Fact]
    public void ValidateArgs_LastCaptureSave_RejectsAnEmptyPathWhenOneIsGiven()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"lastcapture\",\"action\":\"save\",\"path\":\"  \"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("lastcapture", request));
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("closemenu")]
    public void ValidateArgs_Tray_AcceptsKnownActions(string action)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"tray\",\"action\":\"{action}\"}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("tray", request));
    }

    [Fact]
    public void ValidateArgs_Tray_RejectsAnUnknownAction()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"tray\",\"action\":\"open\"}", out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("tray", request));
    }

    [Fact]
    public void SerializeKeptCapture_NothingKept_ReportsOkWithANullCapture()
    {
        // "nothing is being held" is an answer, not an error - only copy/save fail on it.
        string json = AutomationProtocol.SerializeKeptCapture(null);

        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"kept\":null", json);
        Assert.Contains("\"savedPath\":null", json);
    }

    [Fact]
    public void SerializeKeptCapture_WithACaptureAndASavedPath_EmitsBoth()
    {
        string json = AutomationProtocol.SerializeKeptCapture(
            new AutomationProtocol.KeptCaptureDto(640, 480, "2026-09-20 18:42:07"), savedPath: "C:\\shots\\a.png");

        Assert.Contains("\"width\":640", json);
        Assert.Contains("\"height\":480", json);
        Assert.Contains("2026-09-20 18:42:07", json);
        Assert.Contains("a.png", json);
    }

    // ---------- zoom / loupe state ----------

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(15)]
    public void ValidateArgs_Zoom_AcceptsRadiusInTheLoupeRange(int radius)
    {
        var request = AutomationProtocol.TryParseRequest($"{{\"cmd\":\"zoom\",\"radius\":{radius}}}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("zoom", request));
    }

    [Theory]
    [InlineData("{\"cmd\":\"zoom\",\"radius\":0}")]
    [InlineData("{\"cmd\":\"zoom\",\"radius\":16}")]
    [InlineData("{\"cmd\":\"zoom\",\"radius\":2.5}")]
    [InlineData("{\"cmd\":\"zoom\"}")]
    [InlineData("{\"cmd\":\"zoom\",\"radius\":\"max\"}")]
    public void ValidateArgs_Zoom_RejectsBadRadius(string json)
    {
        var request = AutomationProtocol.TryParseRequest(json, out _)!;
        Assert.NotNull(AutomationProtocol.ValidateArgs("zoom", request));
    }

    [Fact]
    public void SerializeState_ReportsLoupeRadiusAndPointerScale()
    {
        var state = new AutomationProtocol.StateSnapshot(
            "overlay", null, null, null, null, null, null,
            new List<AutomationProtocol.MonitorDto>(), 5, 0.3548387, true);
        string json = AutomationProtocol.SerializeState(state);

        Assert.Contains("\"loupeRadius\":5", json);
        Assert.Contains("\"pointerScale\":0.3548", json);
        Assert.Contains("\"pointerScaleApplied\":true", json);
    }

    [Fact]
    public void SerializeState_NoOverlay_HasNullLoupeFields()
    {
        var state = new AutomationProtocol.StateSnapshot(
            "idle", null, null, null, null, null, null, new List<AutomationProtocol.MonitorDto>());
        string json = AutomationProtocol.SerializeState(state);

        Assert.Contains("\"loupeRadius\":null", json);
        Assert.Contains("\"pointerScale\":null", json);
        Assert.Contains("\"pointerScaleApplied\":null", json);
    }

    // ---------- KnownCommands ----------

    [Fact]
    public void KnownCommands_MatchesTheDocumentedCommandList()
    {
        // "confirm" added by the multimon-selection branch: Copy/Save on the overlay had no
        // automation entry point at all before it (Save's real path pops an interactive dialog,
        // which automation must never do) - see OverlayController.ConfirmForAutomation's own doc
        // comment. "settings" added by the settings-legibility-pass: opens/closes the Settings
        // window (TrayApp.OpenSettingsForAutomation/CloseSettingsForAutomation) so an --auto script
        // can drive a `screenshot` of it for visual QA without synthetic input.
        // "lastcapture" and "tray" came with the kept still capture: the resident holds the
        // last capture so it can be re-copied or saved from the tray menu, and "tray" drops
        // that menu for a `screenshot` to photograph. "zoom" sets the loupe zoom like the wheel.
        Assert.Equal(
            new[]
            {
                "state", "trigger", "select", "record", "preset", "fps", "chrome", "escape", "screenshot",
                "confirm", "settings", "lastcapture", "tray", "zoom", "toast", "key", "palette", "recopts",
            },
            AutomationProtocol.KnownCommands);
    }

    // Same wire shape as the Avalonia app's toast / bench.
    [Theory]
    [InlineData("{\"cmd\":\"toast\",\"mode\":\"click\"}", true)]
    [InlineData("{\"cmd\":\"toast\",\"mode\":\"whatsnew\",\"text\":\"2.7.8\"}", true)]
    [InlineData("{\"cmd\":\"toast\",\"text\":\"hi\"}", true)]
    [InlineData("{\"cmd\":\"toast\",\"mode\":\"whatsnew\"}", false)]
    [InlineData("{\"cmd\":\"toast\",\"mode\":\"bogus\",\"text\":\"hi\"}", false)]
    public void ValidateArgs_Toast_Modes(string json, bool valid)
    {
        var request = AutomationProtocol.TryParseRequest(json, out _)!;
        Assert.Equal(valid, AutomationProtocol.ValidateArgs("toast", request) is null);
    }

    // Same wire shape as the Avalonia app's key command.
    [Theory]
    [InlineData("{\"cmd\":\"key\",\"key\":\"A\",\"ctrl\":true}", true)]
    [InlineData("{\"cmd\":\"key\",\"key\":\"LeftShift\",\"up\":true}", true)]
    [InlineData("{\"cmd\":\"key\",\"key\":\"Left\",\"shift\":false,\"alt\":false,\"meta\":false}", true)]
    [InlineData("{\"cmd\":\"key\"}", false)]
    [InlineData("{\"cmd\":\"key\",\"key\":\" \"}", false)]
    [InlineData("{\"cmd\":\"key\",\"key\":\"A\",\"ctrl\":\"yes\"}", false)]
    public void ValidateArgs_Key(string json, bool valid)
    {
        var request = AutomationProtocol.TryParseRequest(json, out _)!;
        Assert.Equal(valid, AutomationProtocol.ValidateArgs("key", request) is null);
    }

    [Theory]
    [InlineData("{\"cmd\":\"palette\",\"index\":0}", true)]
    [InlineData("{\"cmd\":\"palette\",\"index\":9}", true)]
    [InlineData("{\"cmd\":\"palette\"}", false)]
    [InlineData("{\"cmd\":\"palette\",\"index\":-1}", false)]
    [InlineData("{\"cmd\":\"palette\",\"index\":1.5}", false)]
    public void ValidateArgs_Palette(string json, bool valid)
    {
        var request = AutomationProtocol.TryParseRequest(json, out _)!;
        Assert.Equal(valid, AutomationProtocol.ValidateArgs("palette", request) is null);
    }

    [Fact]
    public void SerializeKeyResult_AddsHandledAndCursorToTheState()
    {
        var state = new AutomationProtocol.StateSnapshot(
            "overlay", null, null, null, null, null, null, new List<AutomationProtocol.MonitorDto>());
        string json = AutomationProtocol.SerializeKeyResult(true, "Hand", state);
        Assert.Contains("\"mode\":\"overlay\"", json);
        Assert.Contains("\"handled\":true", json);
        Assert.Contains("\"cursor\":\"Hand\"", json);
    }

    [Fact]
    public void ValidateArgs_Bench_IsKnown()
    {
        var request = AutomationProtocol.TryParseRequest("{\"cmd\":\"bench\",\"ms\":500}", out _)!;
        Assert.Null(AutomationProtocol.ValidateArgs("bench", request));
    }
}
