using System.Runtime.InteropServices;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.Platform.Windows;

/// <summary>Keyboard focus for the snip overlay, ported from the WPF app's
/// Overlay/ForegroundActivator.cs and Overlay/OverlayInputInterop.cs. A tray process cannot always
/// take the foreground (SetForegroundWindow's lock), so Activate() alone can leave the keyboard in
/// the app behind the overlay. <see cref="Claim"/> runs WPF's tiers 1 and 2 (SetForegroundWindow,
/// then AttachThreadInput to the foreground thread); WPF's tier 3 injects an Alt press and is not
/// ported (no synthetic input). <see cref="SessionKeyHook"/> is WPF's session WH_KEYBOARD_LL hook:
/// it covers the session keys when the claim still lost.</summary>
public static class OverlayForeground
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    public static bool IsForeground(IntPtr hwnd) => hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;

    /// <summary>Call after the window's own Activate(). Returns whether <paramref name="hwnd"/> is
    /// the foreground window afterwards; logs the tier that won. UI thread; never throws.</summary>
    public static bool Claim(IntPtr hwnd, string context)
    {
        if (hwnd == IntPtr.Zero)
        {
            FileLog.Write($"RoeSnip: {context} activation skipped, window has no HWND yet.");
            return false;
        }
        IntPtr before = GetForegroundWindow();
        if (before == hwnd)
        {
            FileLog.Write($"RoeSnip: {context} activation via Activate (already foreground).");
            return true;
        }
        if (TryTier1(hwnd))
        {
            FileLog.Write($"RoeSnip: {context} activation via tier 1 (foreground was 0x{before.ToInt64():X}).");
            return true;
        }
        if (TryTier2(hwnd))
        {
            FileLog.Write($"RoeSnip: {context} activation via tier 2 (foreground was 0x{before.ToInt64():X}).");
            return true;
        }
        FileLog.Write(
            $"RoeSnip: {context} activation lost; foreground stays 0x{GetForegroundWindow().ToInt64():X} " +
            "(the session key hook covers the overlay keys).");
        return false;
    }

    private static bool TryTier1(IntPtr hwnd)
    {
        try
        {
            SetForegroundWindow(hwnd);
            return IsForeground(hwnd);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: tier-1 activation failed: {ex.Message}");
            return false;
        }
    }

    private static bool TryTier2(IntPtr hwnd)
    {
        try
        {
            uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            uint thisThread = GetCurrentThreadId();
            if (foregroundThread == 0 || foregroundThread == thisThread)
            {
                return false;
            }
            bool attached = AttachThreadInput(foregroundThread, thisThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                SetFocus(hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(foregroundThread, thisThread, false);
                }
            }
            return IsForeground(hwnd);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: tier-2 (AttachThreadInput) activation failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Installs the session keyboard hook. <paramref name="onKeyDown"/> gets the virtual
    /// key and the held modifiers (<see cref="OverlayShortcuts"/> MOD_* flags) of each key press and
    /// returns true to swallow it; it runs inside the hook callback, so it must only decide and
    /// post its work (a slow callback gets the hook removed by LowLevelHooksTimeout). Null when the
    /// hook could not be installed. Install on the UI thread (it pumps messages).</summary>
    public static IDisposable? InstallSessionKeyHook(Func<uint, uint, bool> onKeyDown)
    {
        var hook = new SessionKeyHook(onKeyDown);
        return hook.IsInstalled ? hook : null;
    }

    private sealed class SessionKeyHook : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WmKeydown = 0x0100;
        private const int WmSyskeydown = 0x0104;
        private const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkLwin = 0x5B, VkRwin = 0x5C;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        // GetAsyncKeyState, not GetKeyState: in a global hook GetKeyState reads this thread's own
        // queue state, which never sees keys headed to another app (Ctrl read as up).
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private readonly Func<uint, uint, bool> _onKeyDown;
        private readonly LowLevelKeyboardProc _proc; // rooted for the hook's lifetime
        private IntPtr _hookHandle;
        private int _disposed;

        public bool IsInstalled => _hookHandle != IntPtr.Zero;

        public SessionKeyHook(Func<uint, uint, bool> onKeyDown)
        {
            _onKeyDown = onKeyDown;
            _proc = HookProc;
            try
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                using var module = process.MainModule;
                IntPtr hMod = module is not null ? GetModuleHandle(module.ModuleName) : IntPtr.Zero;
                _hookHandle = SetWindowsHookEx(WhKeyboardLl, _proc, hMod, 0);
                if (_hookHandle == IntPtr.Zero)
                {
                    FileLog.Write(
                        $"RoeSnip: session keyboard hook not installed (error 0x{Marshal.GetLastWin32Error():X}); " +
                        "the overlay keys work only while it has focus.");
                }
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: session keyboard hook not installed: {ex.Message}");
                _hookHandle = IntPtr.Zero;
            }
        }

        private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (wParam == (IntPtr)WmKeydown || wParam == (IntPtr)WmSyskeydown))
            {
                try
                {
                    uint vk = (uint)Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
                    uint mods = 0;
                    if (Down(VkControl)) mods |= OverlayShortcuts.ModControl;
                    if (Down(VkShift)) mods |= OverlayShortcuts.ModShift;
                    if (Down(VkMenu)) mods |= OverlayShortcuts.ModAlt;
                    if (Down(VkLwin) || Down(VkRwin)) mods |= OverlayShortcuts.ModWin;
                    if (_onKeyDown(vk, mods))
                    {
                        return (IntPtr)1; // swallowed: the key was meant for the overlay
                    }
                }
                catch (Exception ex)
                {
                    // Never break the hook chain (it would break keyboard input system-wide).
                    FileLog.Write($"RoeSnip: session keyboard hook callback error: {ex.Message}");
                }
            }
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            if (_hookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
        }
    }
}
