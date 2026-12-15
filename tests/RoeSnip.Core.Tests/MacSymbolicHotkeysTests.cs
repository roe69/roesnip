using RoeSnip.Core.Settings;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>macOS com.apple.symbolichotkeys entry edits.</summary>
public class MacSymbolicHotkeysTests
{
    private const string Export = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
        	<key>AppleSymbolicHotKeys</key>
        	<dict>
        		<key>28</key>
        		<dict>
        			<key>enabled</key>
        			<true/>
        			<key>value</key>
        			<dict>
        				<key>parameters</key>
        				<array>
        					<integer>51</integer>
        					<integer>20</integer>
        					<integer>1179648</integer>
        				</array>
        				<key>type</key>
        				<string>standard</string>
        			</dict>
        		</dict>
        		<key>30</key>
        		<dict>
        			<key>enabled</key>
        			<false/>
        		</dict>
        	</dict>
        </dict>
        </plist>
        """;

    [Fact]
    public void Mac_ExtractEntry()
    {
        string? entry = MacSymbolicHotkeys.ExtractEntry(Export, 28);
        Assert.NotNull(entry);
        Assert.StartsWith("<dict><key>enabled</key><true/>", entry);
        Assert.Contains("<integer>1179648</integer>", entry);
        Assert.True(MacSymbolicHotkeys.IsEnabled(entry));
        Assert.False(MacSymbolicHotkeys.IsEnabled(MacSymbolicHotkeys.ExtractEntry(Export, 30)));
        Assert.Null(MacSymbolicHotkeys.ExtractEntry(Export, 184));
        Assert.True(MacSymbolicHotkeys.IsEnabled(null));
    }

    [Fact]
    public void Mac_DisabledEntry_KeepsParameters()
    {
        string disabled = MacSymbolicHotkeys.DisabledEntry(MacSymbolicHotkeys.ExtractEntry(Export, 28), 28);
        Assert.False(MacSymbolicHotkeys.IsEnabled(disabled));
        Assert.Contains("<integer>51</integer><integer>20</integer><integer>1179648</integer>", disabled);
        Assert.DoesNotContain("\n", disabled);
    }

    [Fact]
    public void Mac_AbsentEntry_DisablesAndRestoresStock()
    {
        string disabled = MacSymbolicHotkeys.DisabledEntry(null, 184);
        Assert.False(MacSymbolicHotkeys.IsEnabled(disabled));
        Assert.Contains("<integer>53</integer><integer>23</integer>", disabled);

        string restored = MacSymbolicHotkeys.RestoredEntry("", 184);
        Assert.True(MacSymbolicHotkeys.IsEnabled(restored));
        Assert.Equal(MacSymbolicHotkeys.StockEntry(184, true), restored);
    }

    [Fact]
    public void Mac_EntryWithoutEnabledKey_GetsOne()
    {
        string disabled = MacSymbolicHotkeys.DisabledEntry("<dict><key>value</key><dict/></dict>", 28);
        Assert.StartsWith("<dict><key>enabled</key><false/>", disabled);
    }
}
