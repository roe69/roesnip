using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RoeSnip.Platform.Linux;

/// <summary>X11 setup for the recording region frame. Override-redirect keeps the window manager
/// out (mutter would keep a managed window inside the work area and animate its map); it must be
/// set before the first map. The input shape limits clicks to the frame band, so the recorded app
/// inside the frame still gets its own clicks.</summary>
[SupportedOSPlatform("linux")]
public static class X11FrameWindow
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXext = "libXext.so.6";
    private const nuint CWOverrideRedirect = 1 << 9;
    private const int ShapeInput = 2;
    private const int ShapeSet = 0;
    private const int Unsorted = 0;

    [DllImport(LibX11)]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport(LibX11)]
    private static extern int XCloseDisplay(IntPtr display);

    // XSetWindowAttributes on LP64 is 112 bytes; override_redirect (a Bool) sits at byte 88.
    [DllImport(LibX11)]
    private static extern int XChangeWindowAttributes(IntPtr display, nuint window, nuint valueMask, nint[] attributes);

    [DllImport(LibX11)]
    private static extern int XFlush(IntPtr display);

    [DllImport(LibXext)]
    private static extern void XShapeCombineRectangles(IntPtr display, nuint window, int destKind,
        int xOff, int yOff, short[] rectangles, int count, int op, int ordering);

    /// <summary>Call before the window is first shown. False when no X display is reachable.</summary>
    public static bool SetOverrideRedirect(IntPtr window)
    {
        return WithDisplay(display =>
        {
            var attributes = new nint[14];
            attributes[11] = 1; // override_redirect = True
            XChangeWindowAttributes(display, (nuint)window, CWOverrideRedirect, attributes);
        });
    }

    /// <summary>Accepts pointer input only on a band of <paramref name="band"/> px around a
    /// <paramref name="width"/> x <paramref name="height"/> window (all window pixels).</summary>
    public static bool SetBandInputShape(IntPtr window, int width, int height, int band)
    {
        static short S(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);
        // XRectangle: short x, y; unsigned short width, height.
        short[] rects =
        {
            0, 0, S(width), S(band),                          // top
            0, S(height - band), S(width), S(band),           // bottom
            0, S(band), S(band), S(height - band * 2),        // left
            S(width - band), S(band), S(band), S(height - band * 2), // right
        };
        return WithDisplay(display =>
            XShapeCombineRectangles(display, (nuint)window, ShapeInput, 0, 0, rects, 4, ShapeSet, Unsorted));
    }

    /// <summary>Accepts pointer input on the whole window (Shift/Ctrl held: the inner moves the region).</summary>
    public static bool SetFullInputShape(IntPtr window, int width, int height)
    {
        static short S(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);
        short[] rects = { 0, 0, S(width), S(height) };
        return WithDisplay(display =>
            XShapeCombineRectangles(display, (nuint)window, ShapeInput, 0, 0, rects, 1, ShapeSet, Unsorted));
    }

    private static bool WithDisplay(Action<IntPtr> action)
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            action(display);
            XFlush(display);
            return true;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }
}
