using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Notifications;
using RoeSnip.Interop;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;

namespace RoeSnip.App;

/// <summary>The tray app's notification: a small topmost toast next to the mouse cursor, the same
/// window the cross-platform app shows (its TrayApp.ShowToast + ToastAnchor) in place of shell
/// balloons. Never takes focus (ShowActivated false + WS_EX_NOACTIVATE), kept out of captures
/// (WDA_EXCLUDEFROMCAPTURE), follows the pointer until approached (Core ToastFollower), closes on a
/// click (running its action) or after its lifetime, capped at 10 s by ToastDuration.Cap. Log lines
/// match the other app's: "toast placed at", "toast clicked", "toast closed after",
/// "toast followed the pointer".</summary>
internal sealed class ToastWindow : Window
{
    private const double ToastWidth = 360;
    private const double ToastHeight = 84;

    /// <summary>The newest open toast's click path, for the automation `toast` mode "click".</summary>
    private static Action? s_openToastClick;

    private readonly DispatcherTimer _lifetime;
    private readonly DispatcherTimer _followTimer;
    private ToastFollower? _follower;
    private RectPhysical _placed;
    private int _followMoves;

    public static void ShowToast(string message, bool isError, int durationMs, Action? onClick)
    {
        try
        {
            new ToastWindow(message, isError, durationMs, onClick).Show();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: toast notification failed ({ex.Message}); message was: {message}");
        }
    }

    /// <summary>Runs the open toast's click path, as a real click would.</summary>
    public static void ClickOpenToast()
    {
        if (s_openToastClick is { } click) click();
        else FileLog.Write("RoeSnip: toast click requested but no toast is open");
    }

    private ToastWindow(string message, bool isError, int durationMs, Action? onClick)
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Theme/RoeSnipTheme.xaml"),
        });

        Title = "RoeSnip";
        Width = ToastWidth;
        Height = ToastHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;

        Content = new Border
        {
            Background = (Brush)Resources["RlBgElevatedBrush"],
            BorderBrush = (Brush)Resources[isError ? "RlDangerHoverBrush" : "RlPrimaryGoldBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)Resources["RlTextPrimaryBrush"],
                Margin = new Thickness(14, 10, 14, 10),
            },
        };

        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE,
            new IntPtr(ex | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW));
        if (Environment.GetEnvironmentVariable("ROESNIP_DIAG_NOEXCLUDE") != "1"
            && !NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE))
        {
            FileLog.Write("RoeSnip: SetWindowDisplayAffinity(EXCLUDEFROMCAPTURE) failed on a toast (non-fatal).");
        }
        PositionNextToCursor(hwnd);

        int lifetimeMs = ToastDuration.Cap(durationMs);
        long shownAt = Stopwatch.GetTimestamp();
        string closedBy = "window closed";
        _lifetime = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(lifetimeMs) };
        _lifetime.Tick += (_, _) => { _lifetime.Stop(); closedBy = "timeout"; Close(); };

        Action click = () =>
        {
            FileLog.Write($"RoeSnip: toast clicked ({(onClick is null ? "no action" : "action")}): {message}");
            _lifetime.Stop();
            closedBy = "click";
            Close();
            try { onClick?.Invoke(); }
            catch (Exception e) { FileLog.Write($"RoeSnip: toast click action failed ({e.Message})"); }
        };
        PreviewMouseDown += (_, _) => click();
        MouseEnter += (_, _) => _follower?.Freeze();

        _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _followTimer.Tick += (_, _) => FollowPointer();

        Closed += (_, _) =>
        {
            _lifetime.Stop();
            _followTimer.Stop();
            if (ReferenceEquals(s_openToastClick, click)) s_openToastClick = null;
            if (_followMoves > 0)
            {
                FileLog.Write($"RoeSnip: toast followed the pointer ({_followMoves} moves, {(_follower?.Frozen == true ? "frozen when approached" : "never approached")}, cursor)");
            }
            FileLog.Write($"RoeSnip: toast closed after {Stopwatch.GetElapsedTime(shownAt).TotalMilliseconds:0} ms ({closedBy}, limit {lifetimeMs} ms)");
        };
        s_openToastClick = click;
        _lifetime.Start();
        _followTimer.Start();
    }

    /// <summary>Monitor, work area and DPI scale for a physical point (nearest monitor).</summary>
    private static bool TryMonitorAt(int x, int y, uint flags, out RectPhysical workArea, out double scale)
    {
        workArea = default;
        scale = 1.0;
        IntPtr hMonitor = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = x, Y = y }, flags);
        var info = new NativeMethods.MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
        if (!NativeMethods.GetMonitorInfo(hMonitor, ref info))
        {
            return false;
        }
        uint dpiX = 96;
        try { NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out dpiX, out _); }
        catch { dpiX = 96; }
        scale = dpiX / 96.0;
        var wa = info.rcWork;
        workArea = new RectPhysical(wa.Left, wa.Top, wa.Right, wa.Bottom);
        return true;
    }

    /// <summary>Physical-pixel placement before Show (ToastPlacement: down-right of the cursor inside
    /// its monitor's work area; no cursor: bottom-centre of the primary monitor).</summary>
    private void PositionNextToCursor(IntPtr hwnd)
    {
        try
        {
            bool haveCursor = RoeSnip.Overlay.FlashDimmer.TryGetCursorPos(out int cx, out int cy);
            if (!TryMonitorAt(cx, cy, haveCursor ? NativeMethods.MONITOR_DEFAULTTONEAREST : NativeMethods.MONITOR_DEFAULTTOPRIMARY,
                    out var workArea, out double scale))
            {
                return;
            }
            int w = (int)Math.Round(ToastWidth * scale), h = (int)Math.Round(ToastHeight * scale);
            var (x, y) = haveCursor
                ? ToastPlacement.NextToCursor(cx, cy, w, h, workArea, (int)Math.Round(ToastPlacement.CursorOffsetDip * scale))
                : ToastPlacement.BottomCentre(w, h, workArea, (int)Math.Round(ToastPlacement.EdgeMarginDip * scale));
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, w, h, NativeMethods.SWP_NOACTIVATE);
            _placed = RectPhysical.FromSize(x, y, w, h);
            _follower = new ToastFollower(haveCursor ? (cx, cy) : null, _placed);
            FileLog.Write($"RoeSnip: toast placed at {x},{y} ({(haveCursor ? "cursor" : "monitor fallback")})");
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: toast placement failed (non-fatal): {ex.Message}");
        }
    }

    private void FollowPointer()
    {
        if (_follower is null || _follower.Frozen || !IsVisible)
        {
            return;
        }
        try
        {
            if (!RoeSnip.Overlay.FlashDimmer.TryGetCursorPos(out int cx, out int cy)
                || !TryMonitorAt(cx, cy, NativeMethods.MONITOR_DEFAULTTONEAREST, out var workArea, out double scale))
            {
                return;
            }
            int w = (int)Math.Round(ToastWidth * scale), h = (int)Math.Round(ToastHeight * scale);
            if (_follower.Step(cx, cy, _placed, workArea, w, h, scale) is { } next)
            {
                NativeMethods.SetWindowPos(new WindowInteropHelper(this).Handle, NativeMethods.HWND_TOPMOST,
                    next.X, next.Y, w, h, NativeMethods.SWP_NOACTIVATE);
                _placed = RectPhysical.FromSize(next.X, next.Y, w, h);
                _followMoves++;
            }
        }
        catch (Exception ex)
        {
            _followTimer.Stop();
            FileLog.Write($"RoeSnip: toast follow stopped ({ex.Message})");
        }
    }
}
