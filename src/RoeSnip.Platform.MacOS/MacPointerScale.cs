using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Overlay;

namespace RoeSnip.Platform.MacOS;

/// <summary>Slows the pointer with the loupe zoom on macOS, the Windows way: while the factor is
/// below 1 the cursor is detached from the mouse (CGAssociateMouseAndMouseCursorPosition(false)), a
/// listen-only session event tap reads each move's delta, scales it with the sub-pixel remainder
/// and warps the cursor (CGWarpMouseCursorPosition, local event suppression set to 0). Nothing is
/// persisted: the association is per process and the window server drops it when the process ends.
/// Unverified on a Mac; any failure logs once and leaves the pointer unscaled.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacPointerSensitivityBackend : IPointerSensitivityBackend
{
    private static bool s_unavailableLogged;

    public IDisposable? Install(Func<double> getFactor)
    {
        var ui = SynchronizationContext.Current;
        if (ui is null)
        {
            LogUnavailable("no UI synchronization context");
            return null;
        }
        try
        {
            var session = new MacPointerScaleSession(ui, getFactor);
            if (session.IsInstalled)
            {
                return session;
            }
            session.Dispose();
            LogUnavailable("CGEventTapCreate refused the mouse tap");
        }
        catch (Exception ex)
        {
            LogUnavailable(ex.Message);
        }
        return null;
    }

    private static void LogUnavailable(string why)
    {
        if (!s_unavailableLogged)
        {
            s_unavailableLogged = true;
            FileLog.Write($"RoeSnip: pointer scaling unavailable ({why})");
        }
    }
}

[SupportedOSPlatform("macos")]
internal sealed class MacPointerScaleSession : IDisposable, IPointerScaleStatus
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint SessionEventTap = 1, HeadInsert = 0, ListenOnly = 1;
    private const uint MouseMoved = 5, LeftDragged = 6, RightDragged = 7, OtherDragged = 27;
    private const uint DisabledByTimeout = 0xFFFFFFFE, DisabledByUserInput = 0xFFFFFFFF;
    private const uint DeltaXField = 4, DeltaYField = 5;
    private const int CombinedSessionState = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint { public double X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect { public double X, Y, W, H; }

    private delegate IntPtr TapCallback(IntPtr proxy, uint type, IntPtr cgEvent, IntPtr userInfo);

    [DllImport(CoreGraphics)] private static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong mask, IntPtr callback, IntPtr userInfo);
    [DllImport(CoreGraphics)] private static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.U1)] bool enable);
    [DllImport(CoreGraphics)] private static extern long CGEventGetIntegerValueField(IntPtr cgEvent, uint field);
    [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreate(IntPtr source);
    [DllImport(CoreGraphics)] private static extern CGPoint CGEventGetLocation(IntPtr cgEvent);
    [DllImport(CoreGraphics)] private static extern int CGWarpMouseCursorPosition(CGPoint point);
    [DllImport(CoreGraphics)] private static extern int CGAssociateMouseAndMouseCursorPosition(int connected);
    [DllImport(CoreGraphics)] private static extern IntPtr CGEventSourceCreate(int stateId);
    [DllImport(CoreGraphics)] private static extern void CGEventSourceSetLocalEventsSuppressionInterval(IntPtr source, double seconds);
    [DllImport(CoreGraphics)] private static extern int CGGetActiveDisplayList(uint max, [Out] uint[] displays, out uint count);
    [DllImport(CoreGraphics)] private static extern CGRect CGDisplayBounds(uint display);
    [DllImport(CoreFoundation)] private static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);
    [DllImport(CoreFoundation)] private static extern void CFMachPortInvalidate(IntPtr port);
    [DllImport(CoreFoundation)] private static extern IntPtr CFRunLoopGetMain();
    [DllImport(CoreFoundation)] private static extern void CFRunLoopAddSource(IntPtr loop, IntPtr source, IntPtr mode);
    [DllImport(CoreFoundation)] private static extern void CFRunLoopRemoveSource(IntPtr loop, IntPtr source, IntPtr mode);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);

    private readonly TapCallback _callback; // rooted for the tap's lifetime
    private readonly PointerDeltaScaler _scaler = new();
    private readonly PointerFactorPoller _poller;
    private readonly IntPtr _commonModes;
    private readonly double _minX, _minY, _maxX, _maxY;
    private IntPtr _tap, _source, _eventSource;
    private double _factor = 1.0, _x, _y;
    private bool _detached, _disposed;

    public MacPointerScaleSession(SynchronizationContext ui, Func<double> getFactor)
    {
        _callback = OnEvent;
        IntPtr cf = NativeLibrary.Load(CoreFoundation);
        _commonModes = Marshal.ReadIntPtr(NativeLibrary.GetExport(cf, "kCFRunLoopCommonModes"));
        (_minX, _minY, _maxX, _maxY) = DesktopBounds();

        ulong mask = (1UL << (int)MouseMoved) | (1UL << (int)LeftDragged) | (1UL << (int)RightDragged) | (1UL << (int)OtherDragged);
        _tap = CGEventTapCreate(SessionEventTap, HeadInsert, ListenOnly, mask,
            Marshal.GetFunctionPointerForDelegate(_callback), IntPtr.Zero);
        if (_tap != IntPtr.Zero)
        {
            _source = CFMachPortCreateRunLoopSource(IntPtr.Zero, _tap, 0);
            CFRunLoopAddSource(CFRunLoopGetMain(), _source, _commonModes);
            CGEventTapEnable(_tap, true);
            // A warp otherwise mutes local mouse events for 0.25 s.
            _eventSource = CGEventSourceCreate(CombinedSessionState);
            if (_eventSource != IntPtr.Zero)
            {
                CGEventSourceSetLocalEventsSuppressionInterval(_eventSource, 0.0);
            }
        }
        _poller = new PointerFactorPoller(ui, getFactor, SetFactor);
    }

    public bool IsInstalled => _tap != IntPtr.Zero;

    public double AppliedFactor => _detached ? _factor : 1.0;

    /// <summary>UI (main) thread, the same thread the tap callback runs on.</summary>
    private void SetFactor(double factor)
    {
        if (_disposed || _tap == IntPtr.Zero)
        {
            return;
        }
        _factor = factor;
        bool detach = factor < 0.999;
        if (detach == _detached)
        {
            return;
        }
        if (detach)
        {
            IntPtr probe = CGEventCreate(IntPtr.Zero);
            if (probe == IntPtr.Zero)
            {
                return;
            }
            CGPoint at = CGEventGetLocation(probe);
            CFRelease(probe);
            (_x, _y) = (at.X, at.Y);
            _scaler.Reset();
        }
        _detached = CGAssociateMouseAndMouseCursorPosition(detach ? 0 : 1) == 0 ? detach : _detached;
        FileLog.Write(_detached
            ? $"RoeSnip: pointer scale {factor.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} applied via event tap + cursor warp"
            : "RoeSnip: pointer speed restored (cursor re-attached to the mouse)");
    }

    private IntPtr OnEvent(IntPtr proxy, uint type, IntPtr cgEvent, IntPtr userInfo)
    {
        try
        {
            if (type is DisabledByTimeout or DisabledByUserInput)
            {
                if (!_disposed && _tap != IntPtr.Zero)
                {
                    CGEventTapEnable(_tap, true);
                }
                return cgEvent;
            }
            if (!_detached || _disposed)
            {
                return cgEvent;
            }
            int dx = (int)CGEventGetIntegerValueField(cgEvent, DeltaXField);
            int dy = (int)CGEventGetIntegerValueField(cgEvent, DeltaYField);
            if (dx == 0 && dy == 0)
            {
                return cgEvent;
            }
            _scaler.Scale(dx, dy, _factor, out int sx, out int sy);
            if (sx != 0 || sy != 0)
            {
                _x = Math.Clamp(_x + sx, _minX, _maxX);
                _y = Math.Clamp(_y + sy, _minY, _maxY);
                CGWarpMouseCursorPosition(new CGPoint { X = _x, Y = _y });
            }
        }
        catch (Exception)
        {
            // Never throw into CoreGraphics.
        }
        return cgEvent;
    }

    private static (double, double, double, double) DesktopBounds()
    {
        var ids = new uint[16];
        if (CGGetActiveDisplayList(16, ids, out uint count) != 0 || count == 0)
        {
            return (double.MinValue, double.MinValue, double.MaxValue, double.MaxValue);
        }
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < count; i++)
        {
            CGRect r = CGDisplayBounds(ids[i]);
            minX = Math.Min(minX, r.X);
            minY = Math.Min(minY, r.Y);
            maxX = Math.Max(maxX, r.X + r.W - 1);
            maxY = Math.Max(maxY, r.Y + r.H - 1);
        }
        return (minX, minY, maxX, maxY);
    }

    /// <summary>UI thread (OverlayController.Finish).</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _poller.Dispose();
        if (_detached)
        {
            CGAssociateMouseAndMouseCursorPosition(1);
            _detached = false;
            FileLog.Write("RoeSnip: pointer speed restored (cursor re-attached to the mouse)");
        }
        _disposed = true;
        if (_tap != IntPtr.Zero)
        {
            CGEventTapEnable(_tap, false);
            if (_source != IntPtr.Zero)
            {
                CFRunLoopRemoveSource(CFRunLoopGetMain(), _source, _commonModes);
                CFRelease(_source);
            }
            CFMachPortInvalidate(_tap);
            CFRelease(_tap);
            _tap = IntPtr.Zero;
        }
        if (_eventSource != IntPtr.Zero)
        {
            CFRelease(_eventSource);
            _eventSource = IntPtr.Zero;
        }
    }
}

[SupportedOSPlatform("macos")]
file static class MacPointerScaleModuleInit
{
#pragma warning disable CA2255
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        if (OperatingSystem.IsMacOS())
        {
            PointerSensitivityRegistry.Current = new MacPointerSensitivityBackend();
        }
    }
}
