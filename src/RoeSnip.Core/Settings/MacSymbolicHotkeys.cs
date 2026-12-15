using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace RoeSnip.Core.Settings;

/// <summary>macOS screenshot shortcuts in com.apple.symbolichotkeys (AppleSymbolicHotKeys): reads
/// one entry out of `defaults export` XML and builds the entry text `defaults write ... -dict-add`
/// takes. An absent entry means the stock shortcut, enabled.</summary>
public static class MacSymbolicHotkeys
{
    /// <summary>Cmd+Shift+3 (save screen), Cmd+Shift+4 (save area), Cmd+Shift+5 (screenshot
    /// toolbar), with their stock parameters (character, Carbon key code, NSEvent modifier flags).</summary>
    public static readonly IReadOnlyDictionary<int, (int Char, int KeyCode, int Modifiers)> ScreenshotShortcuts =
        new Dictionary<int, (int, int, int)>
        {
            [28] = (51, 20, 1179648),
            [30] = (52, 21, 1179648),
            [184] = (53, 23, 1179648),
        };

    /// <summary>The entry's &lt;dict&gt; as one line of XML, or null when the export has none.</summary>
    public static string? ExtractEntry(string exportXml, int id)
    {
        var doc = Parse(exportXml);
        var hotkeys = ValueAfterKey(doc?.Root?.Element("dict"), "AppleSymbolicHotKeys");
        var entry = ValueAfterKey(hotkeys, id.ToString(CultureInfo.InvariantCulture));
        return entry?.Name == "dict" ? Compact(entry) : null;
    }

    /// <summary>False only when the entry says enabled false.</summary>
    public static bool IsEnabled(string? entry)
    {
        if (string.IsNullOrEmpty(entry))
        {
            return true;
        }

        var enabled = ValueAfterKey(XElement.Parse(entry), "enabled");
        return enabled?.Name != "false";
    }

    /// <summary>The entry with enabled set false; the stock entry when there was none.</summary>
    public static string DisabledEntry(string? original, int id) => WithEnabled(original, id, false);

    /// <summary>What writing back a backup means: the original entry, or the stock entry enabled
    /// when there was none.</summary>
    public static string RestoredEntry(string backup, int id) =>
        string.IsNullOrEmpty(backup) ? StockEntry(id, true) : backup;

    public static string StockEntry(int id, bool enabled)
    {
        var (ch, keyCode, modifiers) = ScreenshotShortcuts[id];
        return $"<dict><key>enabled</key><{(enabled ? "true" : "false")}/><key>value</key><dict>" +
               $"<key>parameters</key><array><integer>{ch}</integer><integer>{keyCode}</integer>" +
               $"<integer>{modifiers}</integer></array><key>type</key><string>standard</string></dict></dict>";
    }

    private static string WithEnabled(string? original, int id, bool enabled)
    {
        if (string.IsNullOrEmpty(original))
        {
            return StockEntry(id, enabled);
        }

        var dict = XElement.Parse(original);
        var value = new XElement(enabled ? "true" : "false");
        var current = ValueAfterKey(dict, "enabled");
        if (current is not null)
        {
            current.ReplaceWith(value);
        }
        else
        {
            dict.AddFirst(new XElement("key", "enabled"), value);
        }

        return Compact(dict);
    }

    // One line, and <true/> rather than XLinq's <true />, the shape `defaults export` writes.
    private static string Compact(XElement element)
    {
        var copy = new XElement(element);
        // The export is indented; its whitespace text nodes survive the load.
        foreach (var text in System.Linq.Enumerable.ToList(copy.DescendantNodes()))
        {
            if (text is XText t && string.IsNullOrWhiteSpace(t.Value))
            {
                t.Remove();
            }
        }

        return copy.ToString(SaveOptions.DisableFormatting).Replace(" />", "/>", StringComparison.Ordinal);
    }

    private static XDocument? Parse(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XDocument.Load(reader);
    }

    /// <summary>In a plist &lt;dict&gt;, the element following &lt;key&gt;name&lt;/key&gt;.</summary>
    private static XElement? ValueAfterKey(XElement? dict, string name)
    {
        if (dict is null)
        {
            return null;
        }

        var key = dict.Elements("key").FirstOrDefault(k => k.Value == name);
        return key?.ElementsAfterSelf().FirstOrDefault();
    }
}
