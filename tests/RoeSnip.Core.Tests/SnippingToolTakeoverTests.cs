using RoeSnip.Core.Settings;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>The Windows Snipping Tool PrintScreen takeover against a fake registry value.</summary>
public class SnippingToolTakeoverTests
{
    private sealed class FakeValue : IPrintScreenSnippingValue
    {
        public int? Value;
        public int Broadcasts;

        public FakeValue(int? value) => Value = value;

        public int? Read() => Value;
        public void Write(int value) => Value = value;
        public void Delete() => Value = null;
        public void Broadcast() => Broadcasts++;
    }

    private const uint Print = HotkeyDefaults.VkSnapshot;
    private const uint Ctrl = HotkeyDefaults.ModControl;

    [Fact]
    public void On_AbsentValue_TurnedOffAndBackedUp()
    {
        var value = new FakeValue(null);
        var result = SnippingToolTakeover.Apply(true, null, 0, Print, null, value);
        Assert.Equal(0, value.Value);
        Assert.Equal(1, value.Broadcasts);
        Assert.Equal(new SnippingToolTakeover.Result(0, SnippingToolTakeover.Absent), result);
    }

    [Fact]
    public void On_AlreadyOff_NothingWritten()
    {
        var value = new FakeValue(0);
        var result = SnippingToolTakeover.Apply(true, null, 0, Print, null, value);
        Assert.Equal(0, value.Broadcasts);
        Assert.Null(result.Backup);
    }

    [Fact]
    public void On_CtrlPrintScreen_LeftAlone()
    {
        var value = new FakeValue(1);
        var result = SnippingToolTakeover.Apply(true, null, Ctrl, Print, null, value);
        Assert.Equal(1, value.Value);
        Assert.Equal(Ctrl, result.Modifiers);
    }

    [Fact]
    public void On_KeepsOldestBackup()
    {
        var value = new FakeValue(1);
        var result = SnippingToolTakeover.Apply(true, null, 0, Print, SnippingToolTakeover.Absent, value);
        Assert.Equal(0, value.Value);
        Assert.Equal(SnippingToolTakeover.Absent, result.Backup);
    }

    [Fact]
    public void On_HotkeyMovedOff_Restores()
    {
        var value = new FakeValue(0);
        var result = SnippingToolTakeover.Apply(true, true, Ctrl, 0x41, "1", value);
        Assert.Equal(1, value.Value);
        Assert.Null(result.Backup);
    }

    [Fact]
    public void Off_RestoresAbsentAndMovesToCtrl()
    {
        var value = new FakeValue(0);
        var result = SnippingToolTakeover.Apply(false, true, 0, Print, SnippingToolTakeover.Absent, value);
        Assert.Null(value.Value);
        Assert.Equal(new SnippingToolTakeover.Result(Ctrl, null), result);
    }

    [Fact]
    public void Off_WindowsNotIntercepting_KeepsPrintScreen()
    {
        var value = new FakeValue(0);
        var result = SnippingToolTakeover.Apply(false, true, 0, Print, null, value);
        Assert.Equal(0u, result.Modifiers);
    }

    [Fact]
    public void Retick_MovesCtrlBackToPrintScreen()
    {
        var value = new FakeValue(1);
        var result = SnippingToolTakeover.Apply(true, false, Ctrl, Print, null, value);
        Assert.Equal(new SnippingToolTakeover.Result(0, "1"), result);
        Assert.Equal(0, value.Value);
    }
}
