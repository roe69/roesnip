using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RoeSnip.Platform.Linux;

/// <summary>Root-window pointer position from one long-lived X connection of its own, cheap enough
/// to ask once per rendered frame. Used while an overlay drag is live: the overlay owns the pointer
/// then, so XWayland's position is current (it goes stale only over native Wayland windows).</summary>
[SupportedOSPlatform("linux")]
public sealed class X11PointerSampler : IDisposable
{
    private const string LibX11 = "libX11.so.6";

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

    private X11PointerSampler(IntPtr display)
    {
        _display = display;
        _root = XDefaultRootWindow(display);
    }

    /// <summary>Null when no X display is reachable.</summary>
    public static X11PointerSampler? TryOpen()
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        return display == IntPtr.Zero ? null : new X11PointerSampler(display);
    }

    /// <summary>Pointer in root (physical px) coordinates; false when it is on another screen.</summary>
    public bool TryGet(out int x, out int y)
    {
        x = y = 0;
        if (_display == IntPtr.Zero)
        {
            return false;
        }
        if (XQueryPointer(_display, _root, out _, out _, out int rx, out int ry, out _, out _, out _) == 0)
        {
            return false;
        }
        x = rx;
        y = ry;
        return true;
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
