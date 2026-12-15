using System.Runtime.InteropServices;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.Platform.Windows;

/// <summary>RegisterHotKey on a dedicated thread's message queue (hWnd null: WM_HOTKEY is posted
/// to the registering thread), like the WPF app's message-only window: the key is claimed, so the
/// foreground app never sees it. RegisterHotKey is thread-bound, so every (un)register runs on
/// that thread.</summary>
public sealed class Win32GlobalHotkey : IGlobalHotkey
{
    private const int HotkeyId = 1;
    private const uint WmHotkey = 0x0312, WmQuit = 0x0012, WmRun = 0x8001; // WM_APP + 1
    private const uint ModNoRepeat = 0x4000;

    private readonly Action _onPressed;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly Queue<Action> _work = new();
    private uint _threadId;
    private bool _registered;

    public Win32GlobalHotkey(Action onPressed)
    {
        _onPressed = onPressed;
        _thread = new Thread(Run) { IsBackground = true, Name = "RoeSnip-Hotkey" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public bool Register(uint modifiers, uint virtualKey) => Invoke(() =>
    {
        UnregisterOnThread();
        _registered = RegisterHotKey(IntPtr.Zero, HotkeyId, modifiers | ModNoRepeat, virtualKey);
        if (!_registered)
        {
            FileLog.Write($"RoeSnip: RegisterHotKey failed (modifiers=0x{modifiers:X}, vk=0x{virtualKey:X}, error {Marshal.GetLastWin32Error()}); " +
                "another application likely already owns this key combination.");
        }
        return _registered;
    });

    public void Unregister() => Invoke(() =>
    {
        UnregisterOnThread();
        return true;
    });

    public void Dispose()
    {
        Unregister();
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void UnregisterOnThread()
    {
        if (_registered)
        {
            UnregisterHotKey(IntPtr.Zero, HotkeyId);
            _registered = false;
        }
    }

    private bool Invoke(Func<bool> action)
    {
        if (_threadId == 0)
        {
            return false;
        }

        bool result = false;
        var done = new ManualResetEventSlim(); // not disposed: a late Set after a timeout must not throw
        lock (_work)
        {
            _work.Enqueue(() =>
            {
                try { result = action(); }
                finally { done.Set(); }
            });
        }
        if (!PostThreadMessage(_threadId, WmRun, IntPtr.Zero, IntPtr.Zero) || !done.Wait(TimeSpan.FromSeconds(5)))
        {
            FileLog.Write("RoeSnip: the hotkey thread did not answer.");
            return false;
        }
        return result;
    }

    private void Run()
    {
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // creates this thread's message queue
        _threadId = GetCurrentThreadId();
        _ready.Set();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmHotkey && (int)msg.wParam == HotkeyId)
            {
                _onPressed();
            }
            else if (msg.message == WmRun)
            {
                while (true)
                {
                    Action? next;
                    lock (_work)
                    {
                        if (!_work.TryDequeue(out next)) break;
                    }
                    next();
                }
            }
        }
        UnregisterOnThread();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Msg msg, IntPtr hWnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
