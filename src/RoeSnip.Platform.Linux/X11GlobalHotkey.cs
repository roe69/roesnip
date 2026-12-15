using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.Platform.Linux;

/// <summary>X11 capture hotkey: XGrabKey on the root window from a private display connection,
/// so the key is claimed and the focused app never sees it. One grab per CapsLock/NumLock
/// combination. Another client's grab of the same combination is a BadAccess, caught by an error
/// handler set only around the grab (errors on other displays go on to the previous handler).
/// Its own thread waits on the X connection and a wake pipe; every Xlib call on this display is
/// made from that thread.</summary>
[SupportedOSPlatform("linux")]
public sealed class X11GlobalHotkey : IGlobalHotkey
{
    private const string LibX11 = "libX11.so.6";
    private const int KeyPress = 2, KeyRelease = 3, GrabModeAsync = 1;

    private static readonly XErrorHandler s_errorHandler = OnXError; // rooted for the native side
    private static readonly object s_errorLock = new();
    private static IntPtr s_grabDisplay;
    private static IntPtr s_previousHandler;
    private static int s_grabError;

    private readonly Action _onPressed;
    private readonly IntPtr _display;
    private readonly nuint _root;
    private readonly int[] _wakePipe;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Thread _thread;
    private volatile bool _stop;
    private int _keycode;
    private uint _modifiers;
    private bool _down;

    private X11GlobalHotkey(Action onPressed, IntPtr display, int[] wakePipe)
    {
        _onPressed = onPressed;
        _display = display;
        _wakePipe = wakePipe;
        _root = XDefaultRootWindow(display);
        XkbSetDetectableAutoRepeat(display, true, IntPtr.Zero); // a held key sends no release/press pairs
        _thread = new Thread(Run) { IsBackground = true, Name = "RoeSnip-X11Hotkey" };
        _thread.Start();
    }

    /// <summary>Null when no X display is reachable or the wake pipe cannot be made.</summary>
    public static X11GlobalHotkey? TryCreate(Action onPressed)
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
        {
            FileLog.Write("RoeSnip: X11 hotkey: no X display; no hotkey is active.");
            return null;
        }

        var wakePipe = new int[2];
        if (pipe2(wakePipe, 0x80000 /* O_CLOEXEC */) != 0)
        {
            FileLog.Write("RoeSnip: X11 hotkey: pipe2() failed; no hotkey is active.");
            XCloseDisplay(display);
            return null;
        }
        return new X11GlobalHotkey(onPressed, display, wakePipe);
    }

    public bool Register(uint modifiers, uint virtualKey) => Invoke(() =>
    {
        UngrabOnThread();
        if (HotkeyKeyMaps.ToX11Keysym(virtualKey) is not uint keysym)
        {
            FileLog.Write($"RoeSnip: hotkey vk 0x{virtualKey:X} has no X11 keysym; no hotkey is active.");
            return false;
        }

        int keycode = XKeysymToKeycode(_display, (nuint)keysym);
        if (keycode == 0)
        {
            FileLog.Write($"RoeSnip: X11 hotkey: keysym 0x{keysym:X} is on no key of this keyboard.");
            return false;
        }

        uint mods = HotkeyKeyMaps.ToX11Modifiers(modifiers);
        int error;
        lock (s_errorLock)
        {
            s_grabDisplay = _display;
            s_grabError = 0;
            s_previousHandler = XSetErrorHandler(s_errorHandler);
            foreach (uint lockVariant in HotkeyKeyMaps.X11LockVariants)
            {
                XGrabKey(_display, keycode, mods | lockVariant, _root, false, GrabModeAsync, GrabModeAsync);
            }
            XSync(_display, false);
            XSetErrorHandlerRaw(s_previousHandler);
            error = s_grabError;
            s_grabDisplay = IntPtr.Zero;
        }

        _keycode = keycode;
        _modifiers = mods;
        if (error != 0)
        {
            UngrabOnThread();
            FileLog.Write($"RoeSnip: XGrabKey failed (X error {error}, keycode {keycode}, mask 0x{mods:X}); " +
                "another application already owns this key combination.");
            return false;
        }

        FileLog.Write($"RoeSnip: X11 hotkey grabbed (keycode {keycode}, mask 0x{mods:X}).");
        return true;
    });

    public void Unregister() => Invoke(() =>
    {
        UngrabOnThread();
        return true;
    });

    public void Dispose()
    {
        Unregister();
        _stop = true;
        Wake();
        _thread.Join(TimeSpan.FromSeconds(2));
        XCloseDisplay(_display);
        close(_wakePipe[0]);
        close(_wakePipe[1]);
    }

    private void UngrabOnThread()
    {
        if (_keycode == 0)
        {
            return;
        }

        foreach (uint lockVariant in HotkeyKeyMaps.X11LockVariants)
        {
            XUngrabKey(_display, _keycode, _modifiers | lockVariant, _root);
        }
        XFlush(_display);
        _keycode = 0;
        _down = false;
    }

    private bool Invoke(Func<bool> action)
    {
        bool result = false;
        var done = new ManualResetEventSlim(); // not disposed: a late Set after a timeout must not throw
        _work.Enqueue(() =>
        {
            try { result = action(); }
            catch (Exception ex) { FileLog.Write($"RoeSnip: X11 hotkey: {ex.Message}"); }
            finally { done.Set(); }
        });
        Wake();
        if (!done.Wait(TimeSpan.FromSeconds(3)))
        {
            FileLog.Write("RoeSnip: X11 hotkey thread did not answer.");
            return false;
        }
        return result;
    }

    private void Wake()
    {
        byte b = 1;
        write(_wakePipe[1], ref b, 1);
    }

    private void Run()
    {
        int xfd = XConnectionNumber(_display);
        var fds = new PollFd[] { new() { Fd = xfd, Events = 1 }, new() { Fd = _wakePipe[0], Events = 1 } };
        IntPtr ev = Marshal.AllocHGlobal(192); // sizeof(XEvent)
        var drain = new byte[64];
        try
        {
            while (!_stop)
            {
                while (_work.TryDequeue(out var work))
                {
                    work();
                }

                while (XPending(_display) > 0)
                {
                    XNextEvent(_display, ev);
                    HandleEvent(ev);
                }

                fds[0].Revents = fds[1].Revents = 0;
                if (poll(fds, 2, -1) < 0)
                {
                    continue; // EINTR
                }
                if ((fds[1].Revents & 1) != 0)
                {
                    read(_wakePipe[0], drain, (nuint)drain.Length);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ev);
        }
    }

    private void HandleEvent(IntPtr ev)
    {
        // XKeyEvent on LP64: type at 0, state at 80, keycode at 84.
        int type = Marshal.ReadInt32(ev, 0);
        if ((type != KeyPress && type != KeyRelease) || Marshal.ReadInt32(ev, 84) != _keycode)
        {
            return;
        }

        if (type == KeyRelease)
        {
            _down = false;
            return;
        }

        if (!_down)
        {
            _down = true;
            _onPressed();
        }
    }

    private static int OnXError(IntPtr display, IntPtr errorEvent)
    {
        if (display == s_grabDisplay)
        {
            s_grabError = Marshal.ReadByte(errorEvent, 32); // XErrorEvent.error_code on LP64
            return 0;
        }

        if (s_previousHandler != IntPtr.Zero)
        {
            var previous = Marshal.GetDelegateForFunctionPointer<XErrorHandler>(s_previousHandler);
            return previous(display, errorEvent);
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(IntPtr display, IntPtr errorEvent);

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11)] private static extern int XConnectionNumber(IntPtr display);
    [DllImport(LibX11)] private static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
    [DllImport(LibX11)] private static extern int XGrabKey(IntPtr display, int keycode, uint modifiers, nuint window, bool ownerEvents, int pointerMode, int keyboardMode);
    [DllImport(LibX11)] private static extern int XUngrabKey(IntPtr display, int keycode, uint modifiers, nuint window);
    [DllImport(LibX11)] private static extern int XSync(IntPtr display, bool discard);
    [DllImport(LibX11)] private static extern int XFlush(IntPtr display);
    [DllImport(LibX11)] private static extern int XPending(IntPtr display);
    [DllImport(LibX11)] private static extern int XNextEvent(IntPtr display, IntPtr ev);
    [DllImport(LibX11)] private static extern bool XkbSetDetectableAutoRepeat(IntPtr display, bool detectable, IntPtr supported);
    [DllImport(LibX11)] private static extern IntPtr XSetErrorHandler(XErrorHandler handler);
    [DllImport(LibX11, EntryPoint = "XSetErrorHandler")] private static extern IntPtr XSetErrorHandlerRaw(IntPtr handler);

    [DllImport("libc", SetLastError = true)] private static extern int pipe2(int[] fds, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int poll([In, Out] PollFd[] fds, nuint count, int timeout);
    [DllImport("libc")] private static extern nint read(int fd, byte[] buffer, nuint count);
    [DllImport("libc")] private static extern nint write(int fd, ref byte buffer, nuint count);
    [DllImport("libc")] private static extern int close(int fd);
}
