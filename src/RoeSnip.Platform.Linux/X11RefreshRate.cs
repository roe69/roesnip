using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RoeSnip.Platform.Linux;

/// <summary>Highest refresh rate among the active monitors, from XRandR's current modes
/// (dotClock / (hTotal * vTotal)). Works under XWayland too, which mirrors the real modes.</summary>
[SupportedOSPlatform("linux")]
public static class X11RefreshRate
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXrandr = "libXrandr.so.2";

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(LibXrandr)] private static extern IntPtr XRRGetScreenResourcesCurrent(IntPtr display, nuint window);
    [DllImport(LibXrandr)] private static extern void XRRFreeScreenResources(IntPtr resources);
    [DllImport(LibXrandr)] private static extern IntPtr XRRGetCrtcInfo(IntPtr display, IntPtr resources, nuint crtc);
    [DllImport(LibXrandr)] private static extern void XRRFreeCrtcInfo(IntPtr crtcInfo);

    /// <summary>Null when no X display or XRandR is reachable, or no monitor is lit.</summary>
    public static double? MaxHz()
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            IntPtr res = XRRGetScreenResourcesCurrent(display, XDefaultRootWindow(display));
            if (res == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                // XRRScreenResources (LP64): ncrtc @16, crtcs @24, nmode @48, modes @56.
                int ncrtc = Marshal.ReadInt32(res, 16);
                IntPtr crtcs = Marshal.ReadIntPtr(res, 24);
                int nmode = Marshal.ReadInt32(res, 48);
                IntPtr modes = Marshal.ReadIntPtr(res, 56);
                double best = 0;
                for (int c = 0; c < ncrtc; c++)
                {
                    IntPtr info = XRRGetCrtcInfo(display, res, (nuint)Marshal.ReadInt64(crtcs, c * 8));
                    if (info == IntPtr.Zero)
                    {
                        continue;
                    }
                    long modeId = Marshal.ReadInt64(info, 24); // XRRCrtcInfo.mode; 0 = monitor off
                    XRRFreeCrtcInfo(info);
                    for (int m = 0; modeId != 0 && m < nmode; m++)
                    {
                        // XRRModeInfo is 80 bytes: id @0, dotClock @16, hTotal @32, vTotal @48.
                        IntPtr mode = modes + m * 80;
                        if (Marshal.ReadInt64(mode, 0) != modeId)
                        {
                            continue;
                        }
                        double dots = (double)(uint)Marshal.ReadInt32(mode, 32) * (uint)Marshal.ReadInt32(mode, 48);
                        if (dots > 0)
                        {
                            best = Math.Max(best, Marshal.ReadInt64(mode, 16) / dots);
                        }
                        break;
                    }
                }
                return best > 0 ? best : null;
            }
            finally
            {
                XRRFreeScreenResources(res);
            }
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }
}
