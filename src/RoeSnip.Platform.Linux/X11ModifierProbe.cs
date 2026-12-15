using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RoeSnip.Platform.Linux;

/// <summary>Shift/Ctrl state from the X server's pointer query, without keyboard focus. On a real
/// X11 session this is the global state. XWayland only learns modifiers while one of its own
/// windows has keyboard focus, so with a native Wayland app focused it reads as not held.</summary>
[SupportedOSPlatform("linux")]
public sealed class X11ModifierProbe : IDisposable
{
    private const string LibX11 = "libX11.so.6";
    private const uint ShiftMask = 1 << 0;
    private const uint ControlMask = 1 << 2;

    [DllImport(LibX11)]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport(LibX11)]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport(LibX11)]
    private static extern nuint XDefaultRootWindow(IntPtr display);

    [DllImport(LibX11)]
    private static extern int XQueryPointer(IntPtr display, nuint window, out nuint rootReturn, out nuint childReturn,
        out int rootX, out int rootY, out int winX, out int winY, out uint mask);

    private IntPtr _display;
    private readonly nuint _root;

    private X11ModifierProbe(IntPtr display)
    {
        _display = display;
        _root = XDefaultRootWindow(display);
    }

    /// <summary>Null when no X display is reachable.</summary>
    public static X11ModifierProbe? TryOpen()
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        return display == IntPtr.Zero ? null : new X11ModifierProbe(display);
    }

    public bool ShiftOrControlHeld()
    {
        if (_display == IntPtr.Zero)
        {
            return false;
        }
        XQueryPointer(_display, _root, out _, out _, out _, out _, out _, out _, out uint mask);
        return (mask & (ShiftMask | ControlMask)) != 0;
    }

    public void Dispose()
    {
        if (_display != IntPtr.Zero)
        {
            XCloseDisplay(_display);
            _display = IntPtr.Zero;
        }
    }
}
