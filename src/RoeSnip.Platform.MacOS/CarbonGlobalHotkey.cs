using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.Platform.MacOS;

/// <summary>Carbon RegisterEventHotKey: the system claims the combination for RoeSnip (the
/// foreground app never sees it) and needs no Accessibility or Input Monitoring permission.
/// Every call must run on the main thread (the app's run loop delivers the hotkey event).
/// Since macOS 15 a combination whose only modifiers are Option or Option+Shift is refused.</summary>
[SupportedOSPlatform("macos")]
public sealed class CarbonGlobalHotkey : IGlobalHotkey
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const uint Signature = 0x52536E70; // 'RSnp'
    private const uint KEventClassKeyboard = 0x6B657962; // 'keyb'
    private const uint KEventHotKeyPressed = 5;
    private const uint KEventParamDirectObject = 0x2D2D2D2D; // '----'
    private const uint TypeEventHotKeyId = 0x686B6964; // 'hkid'

    private static CarbonGlobalHotkey? s_instance;
    private static readonly EventHandlerProc s_handler = OnHotKeyEvent; // rooted for the native side
    private static IntPtr s_handlerRef;

    private readonly Action _onPressed;
    private IntPtr _hotKeyRef;

    public CarbonGlobalHotkey(Action onPressed)
    {
        _onPressed = onPressed;
        s_instance = this;
    }

    public bool Register(uint modifiers, uint virtualKey)
    {
        Unregister();
        if (HotkeyKeyMaps.ToMacKeyCode(virtualKey) is not uint keyCode)
        {
            FileLog.Write($"RoeSnip: hotkey vk 0x{virtualKey:X} has no Mac key; no hotkey is active.");
            return false;
        }

        if (!EnsureHandler())
        {
            return false;
        }

        var id = new EventHotKeyId { Signature = Signature, Id = 1 };
        int status = RegisterEventHotKey(keyCode, HotkeyKeyMaps.ToMacModifiers(modifiers), id, GetEventDispatcherTarget(), 0, out _hotKeyRef);
        if (status != 0)
        {
            _hotKeyRef = IntPtr.Zero;
            FileLog.Write($"RoeSnip: RegisterEventHotKey failed (status {status}, key 0x{keyCode:X}, modifiers 0x{modifiers:X}).");
            return false;
        }

        FileLog.Write($"RoeSnip: Carbon hotkey registered (key 0x{keyCode:X}, modifiers 0x{modifiers:X}).");
        return true;
    }

    public void Unregister()
    {
        if (_hotKeyRef != IntPtr.Zero)
        {
            UnregisterEventHotKey(_hotKeyRef);
            _hotKeyRef = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        Unregister();
        if (ReferenceEquals(s_instance, this))
        {
            s_instance = null;
        }
    }

    private static bool EnsureHandler()
    {
        if (s_handlerRef != IntPtr.Zero)
        {
            return true;
        }

        var spec = new[] { new EventTypeSpec { EventClass = KEventClassKeyboard, EventKind = KEventHotKeyPressed } };
        int status = InstallEventHandler(GetEventDispatcherTarget(), Marshal.GetFunctionPointerForDelegate(s_handler),
            1, spec, IntPtr.Zero, out s_handlerRef);
        if (status != 0)
        {
            s_handlerRef = IntPtr.Zero;
            FileLog.Write($"RoeSnip: Carbon InstallEventHandler failed (status {status}); no hotkey is active.");
            return false;
        }
        return true;
    }

    private static int OnHotKeyEvent(IntPtr nextHandler, IntPtr theEvent, IntPtr userData)
    {
        try
        {
            int status = GetEventParameter(theEvent, KEventParamDirectObject, TypeEventHotKeyId, IntPtr.Zero,
                (nuint)Marshal.SizeOf<EventHotKeyId>(), IntPtr.Zero, out EventHotKeyId id);
            if (status == 0 && id.Signature == Signature)
            {
                s_instance?._onPressed();
                return 0;
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: Carbon hotkey handler failed: {ex.Message}");
        }
        return -9874; // eventNotHandledErr
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EventHandlerProc(IntPtr nextHandler, IntPtr theEvent, IntPtr userData);

    [StructLayout(LayoutKind.Sequential)]
    private struct EventHotKeyId
    {
        public uint Signature;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTypeSpec
    {
        public uint EventClass;
        public uint EventKind;
    }

    [DllImport(Carbon)]
    private static extern IntPtr GetEventDispatcherTarget();

    [DllImport(Carbon)]
    private static extern int InstallEventHandler(IntPtr target, IntPtr handler, uint numTypes,
        EventTypeSpec[] list, IntPtr userData, out IntPtr handlerRef);

    [DllImport(Carbon)]
    private static extern int RegisterEventHotKey(uint keyCode, uint modifiers, EventHotKeyId id,
        IntPtr target, uint options, out IntPtr hotKeyRef);

    [DllImport(Carbon)]
    private static extern int UnregisterEventHotKey(IntPtr hotKeyRef);

    [DllImport(Carbon)]
    private static extern int GetEventParameter(IntPtr theEvent, uint name, uint desiredType, IntPtr actualType,
        nuint bufferSize, IntPtr actualSize, out EventHotKeyId data);
}
