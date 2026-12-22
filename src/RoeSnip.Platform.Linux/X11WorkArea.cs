using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RoeSnip.Platform.Linux;

/// <summary>The desktop's current <c>_NET_WORKAREA</c> (first desktop; one rectangle around all
/// monitors, physical pixels).</summary>
[SupportedOSPlatform("linux")]
public static class X11WorkArea
{
    private const string LibX11 = "libX11.so.6";
    private const nuint XaCardinal = 6;

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XInternAtom(IntPtr display, string atomName, bool onlyIfExists);
    [DllImport(LibX11)] private static extern int XFree(IntPtr data);

    [DllImport(LibX11)]
    private static extern int XGetWindowProperty(IntPtr display, nuint window, nuint property,
        nint offset, nint length, bool delete, nuint reqType, out nuint actualType, out int actualFormat,
        out nuint itemCount, out nuint bytesAfter, out IntPtr data);

    /// <summary>Null when no X display is reachable or the window manager sets no work area.</summary>
    public static (int X, int Y, int Width, int Height)? Read()
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            nuint property = XInternAtom(display, "_NET_WORKAREA", false);
            int status = XGetWindowProperty(display, XDefaultRootWindow(display), property, 0, 4, false,
                XaCardinal, out _, out int format, out nuint count, out _, out IntPtr data);
            if (status != 0 || data == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                // Format 32 items are C longs in client memory.
                return format == 32 && count >= 4
                    ? ((int)Marshal.ReadIntPtr(data, 0), (int)Marshal.ReadIntPtr(data, IntPtr.Size),
                        (int)Marshal.ReadIntPtr(data, 2 * IntPtr.Size), (int)Marshal.ReadIntPtr(data, 3 * IntPtr.Size))
                    : null;
            }
            finally
            {
                XFree(data);
            }
        }
        finally
        {
            XCloseDisplay(display);
        }
    }
}
