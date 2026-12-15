using RoeSnip.Core.Diagnostics;

namespace RoeSnip.Core.Settings;

/// <summary>HKCU\Control Panel\Keyboard\PrintScreenKeyForSnippingEnabled, behind a seam for tests.
/// Null from <see cref="Read"/> means the value is absent (Windows 11 then opens Snipping Tool).</summary>
public interface IPrintScreenSnippingValue
{
    int? Read();
    void Write(int value);
    void Delete();
    /// <summary>WM_SETTINGCHANGE "Control Panel\Keyboard", so the shell applies it at once.</summary>
    void Broadcast();
}

/// <summary>The Windows system screenshot key takeover, shared by the WPF and Avalonia apps: no
/// prompt. On: while the hotkey is bare PrintScreen, Snipping Tool's intercept is switched off
/// (original value kept in the backup) and restored when the hotkey moves off PrintScreen;
/// re-ticking after an opt-out moves Ctrl+PrintScreen back to PrintScreen. Off: the original value
/// comes back and, when Windows then holds bare PrintScreen, RoeSnip uses Ctrl+PrintScreen.</summary>
public static class SnippingToolTakeover
{
    public const string Absent = "absent";

    public readonly record struct Result(uint Modifiers, string? Backup)
    {
        public bool ChangedFrom(uint modifiers, string? backup) => Modifiers != modifiers || Backup != backup;
    }

    public static Result Apply(
        bool takeOver, bool? previousTakeOver, uint modifiers, uint virtualKey, string? backup, IPrintScreenSnippingValue value)
    {
        bool printScreen = virtualKey == HotkeyDefaults.VkSnapshot;
        if (takeOver)
        {
            if (previousTakeOver == false && printScreen && modifiers == HotkeyDefaults.ModControl)
            {
                modifiers = 0;
            }

            if (printScreen && modifiers == 0)
            {
                int? current = value.Read();
                if (current != 0)
                {
                    value.Write(0);
                    value.Broadcast();
                    backup ??= current?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? Absent;
                    FileLog.Write($"RoeSnip: Snipping Tool PrintScreen turned off (was {current?.ToString() ?? Absent}) so PrintScreen reaches RoeSnip.");
                }
            }
            else if (backup is not null)
            {
                Restore(backup, value);
                backup = null;
            }

            return new Result(modifiers, backup);
        }

        if (backup is not null)
        {
            Restore(backup, value);
            backup = null;
        }

        if (printScreen && modifiers == 0 && value.Read() != 0)
        {
            FileLog.Write("RoeSnip: PrintScreen takeover is off and Snipping Tool holds PrintScreen; RoeSnip uses Ctrl+PrintScreen.");
            modifiers = HotkeyDefaults.ModControl;
        }

        return new Result(modifiers, backup);
    }

    private static void Restore(string backup, IPrintScreenSnippingValue value)
    {
        if (int.TryParse(backup, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int original))
        {
            value.Write(original);
        }
        else
        {
            value.Delete();
        }

        value.Broadcast();
        FileLog.Write($"RoeSnip: Snipping Tool PrintScreen restored ({backup}).");
    }
}
