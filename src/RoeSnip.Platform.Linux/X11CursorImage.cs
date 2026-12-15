using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Recording;

namespace RoeSnip.Platform.Linux;

/// <summary>X11 session recordings: the pointer position and sprite from XFixesGetCursorImage (root
/// coordinates = the RandR monitor space), for the polled region source, whose XGetImage frames
/// carry no cursor. Own display connection, used only from that source's capture thread. The
/// sprite is converted again only when the cursor serial changes. Not for Wayland: XWayland's
/// pointer is stale over native Wayland windows.</summary>
[SupportedOSPlatform("linux")]
public sealed class X11CursorImage : IPointerSpriteSource
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXfixes = "libXfixes.so.3";

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern int XFree(IntPtr data);
    [DllImport(LibXfixes)] private static extern int XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);
    [DllImport(LibXfixes)] private static extern int XFixesQueryVersion(IntPtr display, ref int major, ref int minor);
    [DllImport(LibXfixes)] private static extern IntPtr XFixesGetCursorImage(IntPtr display);

    private IntPtr _display;
    private ulong _serial = ulong.MaxValue;
    private CursorSprite? _sprite;

    private X11CursorImage(IntPtr display) => _display = display;

    /// <summary>Null (recording without a cursor, logged) when there is no X display or no XFixes.</summary>
    public static X11CursorImage? TryOpen()
    {
        try
        {
            IntPtr display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
            {
                FileLog.Write("RoeSnip: recording without cursor (no X display for XFixes)");
                return null;
            }
            int major = 2, minor = 0;
            if (XFixesQueryExtension(display, out _, out _) == 0 || XFixesQueryVersion(display, ref major, ref minor) == 0 || major < 1)
            {
                XCloseDisplay(display);
                FileLog.Write("RoeSnip: recording without cursor (XFixes unavailable)");
                return null;
            }
            FileLog.Write($"RoeSnip: recording cursor from XFixes {major}.{minor}");
            return new X11CursorImage(display);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            FileLog.Write($"RoeSnip: recording without cursor ({ex.Message})");
            return null;
        }
    }

    public bool TryRead(out CursorSprite sprite, out int x, out int y)
    {
        sprite = null!;
        x = y = 0;
        if (_display == IntPtr.Zero)
        {
            return false;
        }
        IntPtr image = XFixesGetCursorImage(_display);
        if (image == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            // XFixesCursorImage: short x, y; ushort width, height, xhot, yhot; unsigned long
            // cursor_serial; unsigned long *pixels (one premultiplied ARGB per unsigned long).
            int longSize = IntPtr.Size;
            int serialOffset = longSize == 8 ? 16 : 12;
            x = Marshal.ReadInt16(image, 0);
            y = Marshal.ReadInt16(image, 2);
            int width = (ushort)Marshal.ReadInt16(image, 4);
            int height = (ushort)Marshal.ReadInt16(image, 6);
            ulong serial = longSize == 8 ? (ulong)Marshal.ReadInt64(image, serialOffset) : (uint)Marshal.ReadInt32(image, serialOffset);
            if (serial != _serial || _sprite is null)
            {
                int hotX = (ushort)Marshal.ReadInt16(image, 8);
                int hotY = (ushort)Marshal.ReadInt16(image, 10);
                IntPtr pixels = Marshal.ReadIntPtr(image, serialOffset + longSize);
                if (width <= 0 || height <= 0 || width > 512 || height > 512 || pixels == IntPtr.Zero)
                {
                    return false;
                }
                var bgra = new byte[width * height * 4];
                for (int i = 0; i < width * height; i++)
                {
                    uint argb = (uint)Marshal.ReadInt32(pixels, i * longSize); // low 32 bits (little-endian)
                    bgra[i * 4] = (byte)argb;
                    bgra[i * 4 + 1] = (byte)(argb >> 8);
                    bgra[i * 4 + 2] = (byte)(argb >> 16);
                    bgra[i * 4 + 3] = (byte)(argb >> 24);
                }
                _sprite = new CursorSprite(width, height, hotX, hotY, bgra);
                _serial = serial;
            }
            sprite = _sprite;
            return true;
        }
        finally
        {
            XFree(image);
        }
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
