using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.AppShell;

/// <summary>macOS system screenshot shortcuts (Cmd+Shift+3, 4, 5): unless
/// <see cref="RoeSnipSettings.TakeOverSystemPrintScreen"/> is off, disables them in
/// com.apple.symbolichotkeys with `defaults` (originals in
/// <see cref="RoeSnipSettings.MacSymbolicHotkeyBackup"/>) and writes them back when it is turned off.
/// `activateSettings -u` makes the running session apply the change without a logout.
/// Not run on a Mac yet.</summary>
public sealed class MacScreenshotKeyTakeover
{
    public const string Domain = "com.apple.symbolichotkeys";
    public const string Defaults = "/usr/bin/defaults";
    public const string ActivateSettings =
        "/System/Library/PrivateFrameworks/SystemAdministration.framework/Resources/activateSettings";

    private readonly Func<string, string[], string?> _run;

    /// <param name="run">Runs a program; stdout on exit 0, else null.</param>
    public MacScreenshotKeyTakeover(Func<string, string[], string?>? run = null)
    {
        _run = run ?? RunProcess;
    }

    public RoeSnipSettings Apply(RoeSnipSettings settings, Action<RoeSnipSettings> save)
    {
        try
        {
            var backup = new Dictionary<string, string>(settings.MacSymbolicHotkeyBackup);
            bool changed = false;
            if (settings.TakeOverSystemPrintScreen)
            {
                string? export = _run(Defaults, new[] { "export", Domain, "-" });
                if (export is null)
                {
                    FileLog.Write("RoeSnip: macOS screenshot shortcuts could not be read; leaving them.");
                    return settings;
                }

                foreach (int id in MacSymbolicHotkeys.ScreenshotShortcuts.Keys)
                {
                    string? entry = MacSymbolicHotkeys.ExtractEntry(export, id);
                    if (!MacSymbolicHotkeys.IsEnabled(entry))
                    {
                        continue;
                    }

                    if (Write(id, MacSymbolicHotkeys.DisabledEntry(entry, id)))
                    {
                        backup.TryAdd(id.ToString(CultureInfo.InvariantCulture), entry ?? "");
                        changed = true;
                        FileLog.Write($"RoeSnip: macOS screenshot shortcut {id} disabled so RoeSnip takes the screenshot keys.");
                    }
                }
            }
            else
            {
                foreach (var (key, original) in backup.ToList())
                {
                    if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
                        && MacSymbolicHotkeys.ScreenshotShortcuts.ContainsKey(id)
                        && Write(id, MacSymbolicHotkeys.RestoredEntry(original, id)))
                    {
                        backup.Remove(key);
                        changed = true;
                        FileLog.Write($"RoeSnip: macOS screenshot shortcut {id} restored.");
                    }
                }
            }

            if (!changed)
            {
                return settings;
            }

            bool activated = _run(ActivateSettings, new[] { "-u" }) is not null;
            FileLog.Write($"RoeSnip: macOS shortcut change {(activated ? "applied" : "saved; applies at next login (activateSettings failed)")}.");
            var updated = settings with { MacSymbolicHotkeyBackup = backup };
            try
            {
                save(updated);
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: failed to persist the macOS shortcut takeover: {ex.Message}");
            }
            return updated;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: macOS shortcut takeover failed, leaving the system shortcuts: {ex.Message}");
            return settings;
        }
    }

    private bool Write(int id, string entry) =>
        _run(Defaults, new[]
        {
            "write", Domain, "AppleSymbolicHotKeys", "-dict-add", id.ToString(CultureInfo.InvariantCulture), entry,
        }) is not null;

    private static string? RunProcess(string program, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(program)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(); } catch { /* already gone */ }
                return null;
            }

            if (process.ExitCode != 0)
            {
                FileLog.Write($"RoeSnip: {program} {string.Join(" ", args.Take(2))} failed: {stderr.Result.Trim()}");
                return null;
            }
            return stdout.Result;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: {program} unavailable: {ex.Message}");
            return null;
        }
    }
}
