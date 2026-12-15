using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Overlay;

namespace RoeSnip.Platform.Linux;

/// <summary>Plain X11: scales each slave pointer's XInput2 "Coordinate Transformation Matrix"
/// (the X server applies it to relative motion too, so the result is exact on any accel profile;
/// no root, gone with the X server). Keys are "id:name"; XTEST devices are left alone. Useless
/// under XWayland (its devices are virtual), so the backend never picks it on Wayland.</summary>
[SupportedOSPlatform("linux")]
internal sealed unsafe class X11PointerMatrixKnob : IPointerSpeedKnob
{
    private const string LibX11 = "libX11.so.6";
    private const string LibXi = "libXi.so.6";
    private const int XIAllDevices = 0;
    private const int XISlavePointer = 3;
    private const int PropModeReplace = 0;

    // XIDeviceInfo on LP64: int deviceid; char* name; int use; int attachment; Bool enabled;
    // int num_classes; XIAnyClassInfo** classes.
    [StructLayout(LayoutKind.Sequential)]
    private struct XIDeviceInfo
    {
        public int DeviceId;
        public IntPtr Name;
        public int Use;
        public int Attachment;
        public int Enabled;
        public int NumClasses;
        public IntPtr Classes;
    }

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport(LibX11)] private static extern int XFree(IntPtr data);
    [DllImport(LibX11)] private static extern int XSync(IntPtr display, bool discard);
    [DllImport(LibXi)] private static extern int XIQueryVersion(IntPtr display, ref int major, ref int minor);
    [DllImport(LibXi)] private static extern XIDeviceInfo* XIQueryDevice(IntPtr display, int deviceId, out int count);
    [DllImport(LibXi)] private static extern void XIFreeDeviceInfo(XIDeviceInfo* info);

    [DllImport(LibXi)]
    private static extern int XIGetProperty(IntPtr display, int deviceId, nuint property, nint offset, nint length,
        bool delete, nuint type, out nuint typeReturn, out int formatReturn, out nuint itemsReturn,
        out nuint bytesAfter, out IntPtr data);

    [DllImport(LibXi)]
    private static extern void XIChangeProperty(IntPtr display, int deviceId, nuint property, nuint type,
        int format, int mode, float* data, int items);

    private readonly object _gate = new();
    private readonly IntPtr _display;
    private readonly nuint _matrixAtom, _floatAtom;

    private X11PointerMatrixKnob(IntPtr display, nuint matrixAtom, nuint floatAtom)
    {
        _display = display;
        _matrixAtom = matrixAtom;
        _floatAtom = floatAtom;
    }

    public string Name => "X11 transformation matrix";

    /// <summary>Own display connection, kept for the process. Null when XInput2 or the property is
    /// missing.</summary>
    public static X11PointerMatrixKnob? TryCreate(out string why)
    {
        try
        {
            IntPtr display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
            {
                why = "no X display";
                return null;
            }
            int major = 2, minor = 0;
            nuint matrix = XInternAtom(display, "Coordinate Transformation Matrix", true);
            if (XIQueryVersion(display, ref major, ref minor) != 0 || matrix == 0)
            {
                XCloseDisplay(display);
                why = "X server has no XInput2 transformation matrix";
                return null;
            }
            var knob = new X11PointerMatrixKnob(display, matrix, XInternAtom(display, "FLOAT", false));
            if (knob.ReadAll() is not { Count: > 0 })
            {
                XCloseDisplay(display);
                why = "no X11 pointer device has a transformation matrix";
                return null;
            }
            why = "";
            return knob;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            why = "libXi not installed";
            return null;
        }
    }

    public IReadOnlyDictionary<string, string>? ReadAll()
    {
        lock (_gate)
        {
            var values = new Dictionary<string, string>();
            XIDeviceInfo* devices = XIQueryDevice(_display, XIAllDevices, out int count);
            if (devices == null)
            {
                return null;
            }
            try
            {
                for (int i = 0; i < count; i++)
                {
                    XIDeviceInfo d = devices[i];
                    string name = Marshal.PtrToStringUTF8(d.Name) ?? "";
                    if (d.Use != XISlavePointer || d.Enabled == 0 || name.Contains("XTEST", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (ReadMatrix(d.DeviceId) is { } m)
                    {
                        values[$"{d.DeviceId}:{name}"] = PointerSpeedMath.FormatMatrix(m);
                    }
                }
            }
            finally
            {
                XIFreeDeviceInfo(devices);
            }
            return values;
        }
    }

    public string? Read(string key)
    {
        lock (_gate)
        {
            // A device id may be reused by another device after a replug: the name must match too.
            var all = ReadAll();
            return all is not null && all.TryGetValue(key, out string? v) ? v : null;
        }
    }

    public bool Write(string key, string value)
    {
        float[]? m = PointerSpeedMath.ParseMatrix(value);
        if (m is null || !int.TryParse(key.AsSpan(0, Math.Max(0, key.IndexOf(':'))), out int id))
        {
            return false;
        }
        lock (_gate)
        {
            fixed (float* data = m)
            {
                XIChangeProperty(_display, id, _matrixAtom, _floatAtom, 32, PropModeReplace, data, 9);
            }
            XSync(_display, false);
            return true;
        }
    }

    public IReadOnlyDictionary<string, string> Targets(IReadOnlyDictionary<string, string> originals, double factor)
    {
        var targets = new Dictionary<string, string>();
        foreach (var (key, value) in originals)
        {
            if (PointerSpeedMath.ParseMatrix(value) is { } m)
            {
                targets[key] = PointerSpeedMath.FormatMatrix(PointerSpeedMath.ScaleMatrix(m, factor));
            }
        }
        return targets;
    }

    private float[]? ReadMatrix(int deviceId)
    {
        if (XIGetProperty(_display, deviceId, _matrixAtom, 0, 9, false, 0,
                out nuint type, out int format, out nuint items, out _, out IntPtr data) != 0)
        {
            return null;
        }
        try
        {
            // XI2 returns format-32 items packed as 32 bits each (not longs like core XGetWindowProperty).
            if (type != _floatAtom || format != 32 || items != 9 || data == IntPtr.Zero)
            {
                return null;
            }
            var m = new float[9];
            Marshal.Copy(data, m, 0, 9);
            return m;
        }
        finally
        {
            if (data != IntPtr.Zero)
            {
                XFree(data);
            }
        }
    }
}
