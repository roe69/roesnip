using RoeSnip.App.AppShell;
using RoeSnip.Core.Settings;
using Xunit;

namespace RoeSnip.App.Tests;

/// <summary>KDE Spectacle and macOS screenshot shortcut takeovers against fake stores.</summary>
public class SystemScreenshotKeyTakeoverTests
{
    private const int QtPrint = 0x01000009, QtShift = 0x02000000, QtMeta = 0x10000000;

    private static readonly RoeSnipSettings BarePrint = new() { HotkeyModifiers = 0, HotkeyVirtualKey = HotkeyManager.VkSnapshot };

    private sealed class FakeKglobalaccel
    {
        public readonly Dictionary<string, int[]> Keys = new()
        {
            ["_launch"] = new[] { QtPrint },
            ["FullScreenScreenShot"] = new[] { QtShift | QtPrint },
            ["ActiveWindowScreenShot"] = new[] { QtMeta | QtPrint },
            ["RectangularRegionScreenShot"] = new[] { QtMeta | QtShift | QtPrint },
        };

        public int[]? Read(string action) => Keys.TryGetValue(action, out var k) ? k : Array.Empty<int>();

        public bool Write(string action, int[] keys)
        {
            Keys[action] = keys;
            return true;
        }

        public KdeSpectacleTakeover Takeover() => new(Read, Write);
    }

    [Fact]
    public void Kde_BarePrint_ClearsLaunchOnly()
    {
        var kde = new FakeKglobalaccel();
        var updated = kde.Takeover().Apply(BarePrint, null, _ => { });
        Assert.Empty(kde.Keys["_launch"]);
        Assert.Equal(new[] { QtShift | QtPrint }, kde.Keys["FullScreenScreenShot"]);
        Assert.Equal(QtPrint.ToString(), updated.KdeShortcutBackup["_launch"]);
        Assert.Single(updated.KdeShortcutBackup);
    }

    [Fact]
    public void Kde_OptOut_RestoresAndMovesToCtrl()
    {
        var kde = new FakeKglobalaccel();
        var taken = kde.Takeover().Apply(BarePrint, null, _ => { });
        var optedOut = kde.Takeover().Apply(taken with { TakeOverSystemPrintScreen = false }, taken, _ => { });
        Assert.Equal(new[] { QtPrint }, kde.Keys["_launch"]);
        Assert.Empty(optedOut.KdeShortcutBackup);
        Assert.Equal(HotkeyManager.ModControl, optedOut.HotkeyModifiers);

        var back = kde.Takeover().Apply(optedOut with { TakeOverSystemPrintScreen = true }, optedOut, _ => { });
        Assert.Equal(0u, back.HotkeyModifiers);
        Assert.Empty(kde.Keys["_launch"]);
    }

    [Fact]
    public void Kde_HotkeyMovedOff_Restores()
    {
        var kde = new FakeKglobalaccel();
        var taken = kde.Takeover().Apply(BarePrint, null, _ => { });
        var moved = kde.Takeover().Apply(taken with { HotkeyModifiers = HotkeyManager.ModControl, HotkeyVirtualKey = 0x41 }, taken, _ => { });
        Assert.Equal(new[] { QtPrint }, kde.Keys["_launch"]);
        Assert.Empty(moved.KdeShortcutBackup);
    }

    [Fact]
    public void Kde_KeysFormat_RoundTrips()
    {
        Assert.Equal("16777225,50331657", KdeSpectacleTakeover.FormatKeys(new[] { QtPrint, QtShift | QtPrint }));
        Assert.Equal(new[] { QtPrint, QtShift | QtPrint }, KdeSpectacleTakeover.ParseKeys("16777225, 50331657,"));
        Assert.Empty(KdeSpectacleTakeover.ParseKeys(""));
    }

    private sealed class FakeDefaults
    {
        public string Export = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
            	<key>AppleSymbolicHotKeys</key>
            	<dict>
            		<key>30</key>
            		<dict>
            			<key>enabled</key>
            			<false/>
            		</dict>
            	</dict>
            </dict>
            </plist>
            """;

        public readonly List<string[]> Calls = new();

        public string? Run(string program, string[] args)
        {
            Calls.Add(new[] { program }.Concat(args).ToArray());
            return program == MacScreenshotKeyTakeover.Defaults && args[0] == "export" ? Export : "";
        }

        public IEnumerable<string[]> Writes => Calls.Where(c => c.Length > 1 && c[1] == "write");
    }

    [Fact]
    public void Mac_On_DisablesEnabledShortcutsAndActivates()
    {
        var defaults = new FakeDefaults();
        var updated = new MacScreenshotKeyTakeover(defaults.Run).Apply(new RoeSnipSettings(), _ => { });

        // 30 was already off by the user: left alone, not backed up.
        Assert.Equal(new[] { "184", "28" }, updated.MacSymbolicHotkeyBackup.Keys.OrderBy(k => k));
        Assert.All(updated.MacSymbolicHotkeyBackup.Values, v => Assert.Equal("", v));
        var writes = defaults.Writes.ToList();
        Assert.Equal(2, writes.Count);
        Assert.All(writes, w => Assert.Contains("<key>enabled</key><false/>", w[^1]));
        Assert.Equal(MacScreenshotKeyTakeover.ActivateSettings, defaults.Calls[^1][0]);
    }

    [Fact]
    public void Mac_Off_RestoresBackup()
    {
        var defaults = new FakeDefaults();
        var settings = new RoeSnipSettings
        {
            TakeOverSystemPrintScreen = false,
            MacSymbolicHotkeyBackup = new Dictionary<string, string> { ["28"] = "" },
        };
        var updated = new MacScreenshotKeyTakeover(defaults.Run).Apply(settings, _ => { });
        Assert.Empty(updated.MacSymbolicHotkeyBackup);
        var write = Assert.Single(defaults.Writes);
        Assert.Equal("28", write[^2]);
        Assert.Equal(MacSymbolicHotkeys.StockEntry(28, true), write[^1]);
    }

    [Fact]
    public void Mac_NothingToDo_NoActivation()
    {
        var defaults = new FakeDefaults();
        var settings = new RoeSnipSettings { TakeOverSystemPrintScreen = false };
        var updated = new MacScreenshotKeyTakeover(defaults.Run).Apply(settings, _ => throw new InvalidOperationException());
        Assert.Same(settings, updated);
        Assert.Empty(defaults.Calls);
    }
}
