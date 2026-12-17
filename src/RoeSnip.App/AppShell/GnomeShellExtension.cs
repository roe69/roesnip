using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.AppShell;

/// <summary>A gnome-settings-daemon custom keybinding is grabbed for gnome-shell's NORMAL and OVERVIEW
/// modes only (gsd passes mode flags 3), so PrintScreen does nothing while a shell menu (dock, top
/// bar) or a system modal is open; gnome-shell's own screenshot key works there. This bundled shell
/// extension grabs the capture hotkey for every mode except the login and lock screens and runs the
/// same "RoeSnip capture" command. RoeSnip installs and enables it silently; gnome-shell loads a new
/// extension only at the next login, so the gsd keybinding stays until the extension reports ACTIVE.
/// The extension reads the hotkey and command from <see cref="ConfigFile"/> and follows its changes.</summary>
public static class GnomeShellExtension
{
    public const string Uuid = "roesnip@roelite.net";
    private const string ShellSchema = "org.gnome.shell";
    private static int s_prepared;

    public static string ConfigFile => Path.Combine(ConfigPaths.ConfigDirectory, "gnome-shortcut.json");

    private static string ExtensionDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is string xdg && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "gnome-shell", "extensions", Uuid);

    /// <summary>Writes the extension files when they differ and adds it to enabled-extensions (once per
    /// process). Never flips the user's disable-user-extensions switch.</summary>
    public static void Prepare()
    {
        if (System.Threading.Interlocked.Exchange(ref s_prepared, 1) != 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(ExtensionDirectory);
            bool changed = WriteIfDifferent(Path.Combine(ExtensionDirectory, "metadata.json"), MetadataJson);
            changed |= WriteIfDifferent(Path.Combine(ExtensionDirectory, "extension.js"), ExtensionJs);
            if (changed)
            {
                FileLog.Write($"RoeSnip: GNOME Shell extension {Uuid} written; gnome-shell loads it at the next login.");
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: GNOME Shell extension not written: {ex.Message}");
            return;
        }

        string? enabled = GnomePrintScreenTakeover.RunGsettings(new[] { "get", ShellSchema, "enabled-extensions" });
        if (enabled is null)
        {
            return;
        }

        var list = LinuxShortcutFormat.ParseStringArray(enabled);
        if (!list.Contains(Uuid))
        {
            string value = LinuxShortcutFormat.FormatStringArray(list.Append(Uuid));
            if (GnomePrintScreenTakeover.RunGsettings(new[] { "set", ShellSchema, "enabled-extensions", value }) is not null)
            {
                FileLog.Write($"RoeSnip: GNOME Shell extension {Uuid} enabled.");
            }
        }

        if (GnomePrintScreenTakeover.RunGsettings(new[] { "get", ShellSchema, "disable-user-extensions" }) == "true")
        {
            FileLog.Write("RoeSnip: GNOME user extensions are switched off; PrintScreen stays off while shell menus are open.");
        }
    }

    /// <summary>True when gnome-shell has the extension loaded and running (state ACTIVE).</summary>
    public static bool IsActive()
    {
        try
        {
            var psi = new ProcessStartInfo("gdbus")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string arg in new[]
            {
                "call", "--session", "--dest", "org.gnome.Shell.Extensions",
                "--object-path", "/org/gnome/Shell/Extensions",
                "--method", "org.gnome.Shell.Extensions.GetExtensionInfo", Uuid,
            })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(); } catch { /* already gone */ }
                return false;
            }

            return process.ExitCode == 0 && IsActiveInfo(stdout.Result);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Parses GetExtensionInfo's printed reply: ACTIVE is state 1.</summary>
    public static bool IsActiveInfo(string? reply) =>
        reply is not null
        && System.Text.RegularExpressions.Regex.IsMatch(reply, @"'state': <(?:double )?1(?:\.0)?>");

    /// <summary>The hotkey the extension grabs and the command it runs; null for both releases the grab.</summary>
    public static void WriteConfig(string? accelerator, string? command)
    {
        try
        {
            Directory.CreateDirectory(ConfigPaths.ConfigDirectory);
            string json = JsonSerializer.Serialize(new { accelerator, command });
            WriteIfDifferent(ConfigFile, json);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: GNOME Shell extension config not written: {ex.Message}");
        }
    }

    private static bool WriteIfDifferent(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return false;
        }

        string temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true); // the extension's file monitor sees one complete write
        return true;
    }

    public const string MetadataJson = """
        {
          "uuid": "roesnip@roelite.net",
          "name": "RoeSnip PrintScreen",
          "description": "Lets RoeSnip's capture key work while shell menus are open. Installed and managed by RoeSnip.",
          "shell-version": ["45", "46", "47", "48", "49", "50", "51", "52", "53", "54", "55"],
          "session-modes": ["user", "unlock-dialog"],
          "version": 2,
          "version-name": "2",
          "url": "https://github.com/roe69/roesnip"
        }
        """;

    // session-modes keeps it enabled across a screen lock (else every lock disables and re-enables it);
    // the grab still excludes the lock screen through its action modes.
    public const string ExtensionJs = """
        import Gio from 'gi://Gio';
        import GLib from 'gi://GLib';
        import Meta from 'gi://Meta';
        import Shell from 'gi://Shell';
        import * as Main from 'resource:///org/gnome/shell/ui/main.js';
        import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';
        import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

        // Every mode but the login and lock screens: gsd custom keybindings get NORMAL | OVERVIEW only.
        const MODES = Shell.ActionMode.ALL &
            ~(Shell.ActionMode.LOGIN_SCREEN | Shell.ActionMode.LOCK_SCREEN | Shell.ActionMode.UNLOCK_SCREEN);
        const RETRY_MS = 2000;
        const CLOSE_MENUS_WITHIN_MS = 3000;

        // The resident's D-Bus object (AppShell/ResidentCaptureService.cs): a key press calls Capture
        // there with the key time; only when that fails is the capture command spawned.
        const BUS_NAME = 'net.roelite.roesnip.Resident';
        const OBJECT_PATH = '/net/roelite/roesnip/Resident';
        const IFACE = 'net.roelite.roesnip.Resident';
        const CALL_TIMEOUT_MS = 1000;

        export default class RoeSnipExtension extends Extension {
            enable() {
                this._action = Meta.KeyBindingAction.NONE;
                this._accel = null;
                this._command = null;
                this._timer = 0;
                this._closeTimer = 0;
                this._closeUntil = 0;
                this._failLogged = null;
                this._file = Gio.File.new_for_path(
                    GLib.build_filenamev([GLib.get_user_config_dir(), 'roesnip-app', 'gnome-shortcut.json']));
                this._monitor = this._file.monitor_file(Gio.FileMonitorFlags.WATCH_MOVES, null);
                this._monitorId = this._monitor.connect('changed', () => this._schedule(100));
                this._activatedId = global.display.connect('accelerator-activated', (display, action) => {
                    if (action === this._action)
                        this._launch();
                });
                this._windowId = global.display.connect('window-created', (display, window) => {
                    if (Date.now() < this._closeUntil && /roesnip/i.test(window.get_wm_class() ?? ''))
                        this._closeMenus();
                });
                this._schedule(0);
            }

            disable() {
                if (this._timer)
                    GLib.source_remove(this._timer);
                if (this._closeTimer)
                    GLib.source_remove(this._closeTimer);
                this._timer = 0;
                this._closeTimer = 0;
                this._monitor.disconnect(this._monitorId);
                this._monitor.cancel();
                this._monitor = null;
                global.display.disconnect(this._activatedId);
                global.display.disconnect(this._windowId);
                this._ungrab();
                this._file = null;
            }

            _schedule(ms) {
                if (this._timer)
                    GLib.source_remove(this._timer);
                this._timer = GLib.timeout_add(GLib.PRIORITY_DEFAULT, ms, () => {
                    this._timer = 0;
                    this._sync();
                    return GLib.SOURCE_REMOVE;
                });
            }

            _readConfig() {
                try {
                    const [, bytes] = this._file.load_contents(null);
                    return JSON.parse(new TextDecoder().decode(bytes));
                } catch {
                    return null;
                }
            }

            _sync() {
                const config = this._readConfig();
                const accel = typeof config?.accelerator === 'string' && config.accelerator ? config.accelerator : null;
                const command = typeof config?.command === 'string' && config.command ? config.command : null;
                this._command = command;
                if (accel === this._accel && this._action !== Meta.KeyBindingAction.NONE)
                    return;
                this._ungrab();
                if (!accel || !command)
                    return;
                const action = global.display.grab_accelerator(accel, Meta.KeyBindingFlags.IGNORE_AUTOREPEAT);
                if (action === Meta.KeyBindingAction.NONE) {
                    // gnome-settings-daemon may still hold it until RoeSnip clears its keybinding.
                    if (this._failLogged !== accel)
                        console.log(`RoeSnip: ${accel} is grabbed elsewhere; retrying`);
                    this._failLogged = accel;
                    this._schedule(RETRY_MS);
                    return;
                }
                this._failLogged = null;
                this._action = action;
                this._accel = accel;
                Main.wm.allowKeybinding(Meta.external_binding_name_for_action(action), MODES);
                console.log(`RoeSnip: grabbed ${accel}`);
            }

            _ungrab() {
                if (this._action !== Meta.KeyBindingAction.NONE) {
                    const name = Meta.external_binding_name_for_action(this._action);
                    global.display.ungrab_accelerator(this._action);
                    Main.wm.allowKeybinding(name, Shell.ActionMode.NONE);
                }
                this._action = Meta.KeyBindingAction.NONE;
                this._accel = null;
            }

            _launch() {
                if (!this._command)
                    return;
                // A shell menu holds a modal grab over the overlay: close it once the overlay window
                // appears (the frozen capture already shows the menu), or after a short timeout.
                if (Main.modalCount > 0) {
                    this._closeUntil = Date.now() + CLOSE_MENUS_WITHIN_MS;
                    if (this._closeTimer)
                        GLib.source_remove(this._closeTimer);
                    this._closeTimer = GLib.timeout_add(GLib.PRIORITY_DEFAULT, CLOSE_MENUS_WITHIN_MS, () => {
                        this._closeTimer = 0;
                        this._closeMenus();
                        return GLib.SOURCE_REMOVE;
                    });
                }
                const keyUs = GLib.get_monotonic_time();
                const command = this._command;
                try {
                    Gio.DBus.session.call(BUS_NAME, OBJECT_PATH, IFACE, 'Capture',
                        new GLib.Variant('(t)', [keyUs]), null, Gio.DBusCallFlags.NO_AUTO_START,
                        CALL_TIMEOUT_MS, null, (connection, result) => {
                            try {
                                connection.call_finish(result);
                                console.log('RoeSnip: key served over D-Bus');
                            } catch (e) {
                                console.log(`RoeSnip: D-Bus capture failed (${e.message}); spawning`);
                                this._spawn(command);
                            }
                        });
                } catch (e) {
                    console.log(`RoeSnip: D-Bus capture not sent (${e.message}); spawning`);
                    this._spawn(command);
                }
            }

            _spawn(command) {
                try {
                    const app = Gio.AppInfo.create_from_commandline(command, 'RoeSnip', Gio.AppInfoCreateFlags.NONE);
                    app.launch([], global.create_app_launch_context(0, -1));
                    console.log('RoeSnip: key served by spawning the capture command');
                } catch (e) {
                    console.error(`RoeSnip: could not run ${command}: ${e.message}`);
                }
            }

            _closeMenus() {
                if (this._closeUntil === 0)
                    return;
                this._closeUntil = 0;
                if (this._closeTimer) {
                    GLib.source_remove(this._closeTimer);
                    this._closeTimer = 0;
                }
                for (const child of Main.uiGroup.get_children()) {
                    const menu = child._delegate;
                    if (menu instanceof PopupMenu.PopupMenu && menu.isOpen)
                        menu.close();
                }
            }
        }
        """;
}
