using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace RoeSnip.Core.Settings;

/// <summary>The real HKCU\Control Panel\Keyboard\PrintScreenKeyForSnippingEnabled. The shell reads
/// it only at logon unless WM_SETTINGCHANGE is broadcast (what the Windows Settings toggle does).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPrintScreenSnippingValue : IPrintScreenSnippingValue
{
    public const string KeyPath = @"Control Panel\Keyboard";
    public const string ValueName = "PrintScreenKeyForSnippingEnabled";

    public int? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(ValueName) switch
        {
            int i => i,
            string s when int.TryParse(s, out int parsed) => parsed,
            _ => null,
        };
    }

    public void Write(int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        key.SetValue(ValueName, value, RegistryValueKind.DWord);
    }

    public void Delete()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    public void Broadcast() =>
        SendMessageTimeout(new IntPtr(0xffff), 0x001A /* WM_SETTINGCHANGE */, IntPtr.Zero, KeyPath, 0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr result);
}
