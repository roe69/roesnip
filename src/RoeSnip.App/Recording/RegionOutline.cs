using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using RoeSnip.App.Overlay;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Overlay;
using RoeSnip.Core.Recording;

namespace RoeSnip.App.Recording;

/// <summary>The "this is being recorded" frame AND the handle for resizing/moving the recorded
/// region - ported from the WPF reference's src/RoeSnip/Recording/RegionOutline.cs (that file's own
/// doc comment is the design rationale for the band/inner click-through contract):
///   - Setup (allowResize=true): drag an EDGE or CORNER of the band to RESIZE; hold Shift or Ctrl and
///     drag anywhere inside to MOVE (the inner shows a faint tint while the key is held). A plain
///     click inside does nothing (passes through to the app being recorded).
///   - Capturing/Reviewing (allowResize=false, size locked to the encoder): dragging any edge/corner
///     MOVES the region, no modifier needed.
/// The frame itself is Core SelectionFrame, the snip overlay's selection frame, laid in the band
/// outside the recorded pixels.
///
/// Click-through per OS:
///   - Windows: a ~16 ms poll toggles WS_EX_TRANSPARENT (whole window click-through) by the zone
///     under the cursor and reads the button via GetAsyncKeyState - no window-procedure subclassing
///     of Avalonia's own window.
///   - Linux (X11/XWayland): override-redirect window whose X input shape is the band only; while
///     Shift/Ctrl is held (X11ModifierProbe) the shape covers the inner too. XWayland does not see
///     modifiers while a native Wayland app has focus, so a RIGHT-button drag on the band also moves
///     the region in Setup.
///   - macOS: the window server passes clicks through transparent pixels, so the band carries a
///     faint fill and the inner is painted only while Shift/Ctrl is held (CGEventSourceFlagsState).</summary>
public sealed class RegionOutline : Window
{
    private const int MinSizePx = 32;

    private enum DragKind { None, Move, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

    private readonly MonitorInfo _monitor; // coordinate origin of _selectionPx (RecordingSession.Monitor)
    private readonly IReadOnlyList<MonitorInfo> _monitors;
    private RectPhysical _bounds; // where the region may go, _monitor-relative: every monitor's bounding box, or one monitor (ConfineTo)
    private readonly int _bandPx; // grab band and frame room, physical pixels (Core SelectionFrame.BandPx)
    private RectPhysical _selectionPx; // _monitor-relative physical pixels - same convention as RecordingSession's own field
    private readonly OutlineElement _element;

    private bool _allowResize = true;
    private DragKind _drag = DragKind.None;
    private int _dragStartCursorX, _dragStartCursorY;
    private RectPhysical _dragStartSel;
    private bool _wasTransparent = true; // last WS_EX_TRANSPARENT state actually applied - avoids a redundant SetWindowLongPtr every tick
    private bool _wasLeftDown;
    private bool _modifierHeld; // Shift/Ctrl, as last polled (Linux/macOS)
    private DispatcherTimer? _poll;
#if LINUX_BACKEND
    // XWayland can keep reporting a modifier as held after focus left its windows (e.g. Ctrl
    // pressed in the snip overlay). A held state must follow a polled release, or the move tint
    // covers the whole region for the setup, which washes out HDR content under it.
    private bool _modifierSeenReleased;
    private bool _staleModifierLogged;
    private RoeSnip.Platform.Linux.X11ModifierProbe? _x11Modifiers;
#endif

    /// <summary>Raised on the UI thread whenever a drag changes the region (move or resize), with the
    /// new MONITOR-RELATIVE selection (RecordingSession's own convention - see its field doc).</summary>
    public event Action<RectPhysical>? RegionChanged;

    public RegionOutline(MonitorInfo monitor, IReadOnlyList<MonitorInfo> monitors, RectPhysical selectionPx)
    {
        _monitor = monitor;
        _monitors = monitors.Count > 0 ? monitors : new[] { monitor };
        _bounds = MultiMonitorRecording.ToMonitorRelative(MultiMonitorRecording.UnionBounds(_monitors), monitor);
        _selectionPx = selectionPx;
        _bandPx = SelectionFrame.BandPx(Math.Max(1.0, Math.Max(monitor.Scale, monitor.DpiX / 96.0)));

        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        Focusable = false;
        Cursor = StandardCursors.Of(StandardCursorType.Arrow);

        _element = new OutlineElement { Selection = selectionPx, BandPx = _bandPx, Setup = true };
        Content = _element;

        Opened += OnOpened;
        Closed += (_, _) =>
        {
            _poll?.Stop();
            _poll = null;
#if LINUX_BACKEND
            if (OperatingSystem.IsLinux())
            {
                _x11Modifiers?.Dispose();
                _x11Modifiers = null;
            }
#endif
        };

#if LINUX_BACKEND
        if (OperatingSystem.IsLinux() && TryGetPlatformHandle() is { } handle)
        {
            RoeSnip.Platform.Linux.X11FrameWindow.SetOverrideRedirect(handle.Handle);
        }
#endif
    }

    // ---------- Linux/macOS: pointer events on the band (and the held inner) ----------

    private void UpdateLinuxInputShape()
    {
#if LINUX_BACKEND
        // The shape is window-relative: a move keeps it, only a new size or a modifier change needs
        // one (each call opens an X connection, too slow for every drag step).
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var shape = (_selectionPx.Width, _selectionPx.Height, _modifierHeld);
        if (shape == _shaped || TryGetPlatformHandle() is not { } handle)
        {
            return;
        }
        int w = _selectionPx.Width + _bandPx * 2, h = _selectionPx.Height + _bandPx * 2;
        bool ok = _modifierHeld
            ? RoeSnip.Platform.Linux.X11FrameWindow.SetFullInputShape(handle.Handle, w, h)
            : RoeSnip.Platform.Linux.X11FrameWindow.SetBandInputShape(handle.Handle, w, h, _bandPx);
        if (ok)
        {
            _shaped = shape;
        }
#endif
    }

    private (int, int, bool) _shaped = (-1, -1, false);

    /// <summary>Screen pixel of a pointer event: the window origin this class last set plus the
    /// event's window-relative position.</summary>
    private (int X, int Y) ScreenPx(PointerEventArgs e)
    {
        double scale = Math.Max(1.0, RenderScaling);
        var p = e.GetPosition(this);
        var b = _monitor.BoundsPx;
        return (b.Left + _selectionPx.Left - _bandPx + (int)Math.Round(p.X * scale),
            b.Top + _selectionPx.Top - _bandPx + (int)Math.Round(p.Y * scale));
    }

    private void OnPointerPressedNonWindows(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        var (x, y) = ScreenPx(e);
        var kind = DragKind.None;
        if (props.IsLeftButtonPressed)
        {
            kind = ZoneAt(x, y, _modifierHeld);
        }
        else if (props.IsRightButtonPressed && OperatingSystem.IsLinux() && ZoneAt(x, y, false) != DragKind.None)
        {
            kind = DragKind.Move; // Wayland stand-in for Shift/Ctrl-drag (see class doc)
        }
        if (kind == DragKind.None)
        {
            return;
        }
        _drag = kind;
        _dragStartCursorX = x;
        _dragStartCursorY = y;
        _dragStartSel = _selectionPx;
        _element.Cursor = StandardCursors.Of(CursorTypeFor(kind));
        e.Pointer.Capture(_element);
        e.Handled = true;
    }

    private void OnPointerMovedNonWindows(object? sender, PointerEventArgs e)
    {
        var (x, y) = ScreenPx(e);
        if (_drag == DragKind.None)
        {
            _element.Cursor = StandardCursors.Of(CursorTypeFor(ZoneAt(x, y, _modifierHeld)));
            return;
        }
        ApplyDragTo(ApplyDrag(_drag, _dragStartSel, x - _dragStartCursorX, y - _dragStartCursorY));
    }

    private void OnPointerReleasedNonWindows(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag != DragKind.None)
        {
            _drag = DragKind.None;
            e.Pointer.Capture(null);
        }
    }

    private void ApplyDragTo(RectPhysical next)
    {
        if (next == _selectionPx)
        {
            return;
        }
        _selectionPx = next;
        _element.Selection = next;
        _element.InvalidateVisual();
        MoveWindowToSelection();
        RegionChanged?.Invoke(next);
    }

    /// <summary>Setup vs capturing. In Setup the band resizes and a Shift/Ctrl-held inner shows the
    /// visible move tint; once capturing (size locked) the band moves and a held inner paints only
    /// the imperceptible hit fill.</summary>
    public void SetInteractionMode(bool allowResize)
    {
        _allowResize = allowResize;
        _element.Setup = allowResize;
        _element.InvalidateVisual();
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        MoveWindowToSelection();

        _poll = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(OperatingSystem.IsWindows() ? 16 : 20) };
        if (OperatingSystem.IsWindows())
        {
            ApplyTransparent(true); // starts fully click-through; the poll corrects it the instant the cursor is over the band
            _poll.Tick += OnPollTick;
        }
        else
        {
            PointerPressed += OnPointerPressedNonWindows;
            PointerMoved += OnPointerMovedNonWindows;
            PointerReleased += OnPointerReleasedNonWindows;
#if LINUX_BACKEND
            if (OperatingSystem.IsLinux())
            {
                _x11Modifiers = RoeSnip.Platform.Linux.X11ModifierProbe.TryOpen();
            }
#endif
            _poll.Tick += (_, _) => PollModifierNonWindows();
        }
        _poll.Start();
    }

    // Named method-group handler (not an inline lambda) so the platform-compat analyzer can see this
    // is only ever wired up inside OnOpened's own OperatingSystem.IsWindows() guard above.
    [SupportedOSPlatform("windows")]
    private void OnPollTick(object? sender, EventArgs e) => PollWindows();

    /// <summary>Linux/macOS: Shift/Ctrl paints (macOS) or shapes (Linux) the inner so it takes the
    /// move drag; released, the inner is click-through again. A live drag keeps its capture.</summary>
    private void PollModifierNonWindows()
    {
        bool held = false;
#if LINUX_BACKEND
        if (OperatingSystem.IsLinux())
        {
            held = _x11Modifiers?.ShiftOrControlHeld() ?? false;
            if (!held)
            {
                _modifierSeenReleased = true;
            }
            else if (!_modifierSeenReleased)
            {
                if (!_staleModifierLogged)
                {
                    _staleModifierLogged = true;
                    RoeSnip.Core.Diagnostics.FileLog.Write("RoeSnip: recording frame: Shift/Ctrl reads as held since the frame opened; ignored until released");
                }
                held = false;
            }
        }
#endif
        if (OperatingSystem.IsMacOS())
        {
            held = MacModifiers.ShiftOrControlHeld();
        }
        if (held == _modifierHeld)
        {
            return;
        }
        _modifierHeld = held;
        _element.InnerHeld = held;
        _element.InvalidateVisual();
        UpdateLinuxInputShape();
    }

    private void MoveWindowToSelection()
    {
        // DIP size on the monitor holding most of the region (the window takes that one's scale).
        var b = _monitor.BoundsPx;
        var abs = RectPhysical.FromSize(b.Left + _selectionPx.Left, b.Top + _selectionPx.Top, _selectionPx.Width, _selectionPx.Height);
        double scale = (MultiMonitorRecording.FindOwningMonitor(abs, _monitors) ?? _monitor).DpiX / 96.0;
        int outerW = _selectionPx.Width + _bandPx * 2;
        int outerH = _selectionPx.Height + _bandPx * 2;
        Position = new PixelPoint(b.Left + _selectionPx.Left - _bandPx, b.Top + _selectionPx.Top - _bandPx);
        Width = outerW / scale;
        Height = outerH / scale;
        UpdateLinuxInputShape();
    }

    // ---------- Windows-only poll: zone classification, WS_EX_TRANSPARENT toggle, drag state machine ----------

    [SupportedOSPlatform("windows")]
    private void PollWindows()
    {
        if (!Native.GetCursorPos(out var cur))
        {
            return;
        }
        bool leftDown = (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0;
        bool modifier = (Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0
            || (Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0;
        if (modifier != _element.InnerHeld)
        {
            _element.InnerHeld = modifier; // the Setup move tint, as in WPF
            _element.InvalidateVisual();
        }

        if (_drag != DragKind.None)
        {
            if (!leftDown)
            {
                _drag = DragKind.None; // button released mid-poll - end the drag
            }
            else
            {
                ApplyDragTo(ApplyDrag(_drag, _dragStartSel, cur.X - _dragStartCursorX, cur.Y - _dragStartCursorY));
            }
            _wasLeftDown = leftDown;
            return; // stay non-transparent for the whole drag regardless of zone
        }

        var kind = ZoneAt(cur.X, cur.Y, modifier);
        bool wantTransparent = kind == DragKind.None;
        if (wantTransparent != _wasTransparent)
        {
            ApplyTransparent(wantTransparent);
        }
        _element.Cursor = StandardCursors.Of(CursorTypeFor(kind));

        if (!wantTransparent && leftDown && !_wasLeftDown)
        {
            // Fresh button-down over an interactive zone - begin a drag.
            _drag = kind;
            _dragStartCursorX = cur.X;
            _dragStartCursorY = cur.Y;
            _dragStartSel = _selectionPx;
        }
        _wasLeftDown = leftDown;
    }

    [SupportedOSPlatform("windows")]
    private void ApplyTransparent(bool transparent)
    {
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero)
        {
            return;
        }
        IntPtr hwnd = handle.Handle;
        long exStyle = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        exStyle |= Native.WS_EX_TOOLWINDOW;
        exStyle = transparent ? (exStyle | Native.WS_EX_TRANSPARENT) : (exStyle & ~Native.WS_EX_TRANSPARENT);
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(exStyle));
        _wasTransparent = transparent;
    }

    /// <summary>Classifies a screen point (physical pixels, virtual-desktop-absolute - the same
    /// convention GetCursorPos itself uses) into a drag zone given the current mode. Ported verbatim
    /// from the WPF reference's ZoneAt, minus the modifier read (passed in).</summary>
    private DragKind ZoneAt(int screenX, int screenY, bool modifierHeld)
    {
        var b = _monitor.BoundsPx;
        int selLeft = b.Left + _selectionPx.Left, selTop = b.Top + _selectionPx.Top;
        int rx = screenX - (selLeft - _bandPx);
        int ry = screenY - (selTop - _bandPx);
        int outerW = _selectionPx.Width + _bandPx * 2;
        int outerH = _selectionPx.Height + _bandPx * 2;
        if (rx < 0 || ry < 0 || rx >= outerW || ry >= outerH)
        {
            return DragKind.None;
        }

        bool nearLeft = rx < _bandPx;
        bool nearRight = rx >= _bandPx + _selectionPx.Width;
        bool nearTop = ry < _bandPx;
        bool nearBottom = ry >= _bandPx + _selectionPx.Height;
        bool onBand = nearLeft || nearRight || nearTop || nearBottom;

        if (onBand)
        {
            if (!_allowResize)
            {
                return DragKind.Move;
            }
            if (nearTop && nearLeft) return DragKind.TopLeft;
            if (nearTop && nearRight) return DragKind.TopRight;
            if (nearBottom && nearLeft) return DragKind.BottomLeft;
            if (nearBottom && nearRight) return DragKind.BottomRight;
            if (nearLeft) return DragKind.Left;
            if (nearRight) return DragKind.Right;
            if (nearTop) return DragKind.Top;
            return DragKind.Bottom;
        }

        return modifierHeld ? DragKind.Move : DragKind.None;
    }

    private static StandardCursorType CursorTypeFor(DragKind kind) => kind switch
    {
        DragKind.Left or DragKind.Right => StandardCursorType.SizeWestEast,
        DragKind.Top or DragKind.Bottom => StandardCursorType.SizeNorthSouth,
        // Avalonia's StandardCursorType has no generic diagonal-resize glyph - reuse the nearest
        // corner cursor instead of a dedicated SizeNWSE/SizeNESW.
        DragKind.TopLeft or DragKind.BottomRight => StandardCursorType.TopLeftCorner,
        DragKind.TopRight or DragKind.BottomLeft => StandardCursorType.TopRightCorner,
        DragKind.Move => StandardCursorType.SizeAll,
        _ => StandardCursorType.Arrow,
    };

    /// <summary>Computes the new selection for a drag of <paramref name="kind"/> by (dx,dy) from the
    /// selection captured at drag start. Moves translate; resizes move the grabbed edge(s) while the
    /// opposite edge stays put. Clamped to <see cref="_bounds"/> (every monitor's bounding box, as in
    /// the WPF reference - the session hands the take over or spans), kept at/above the minimum, and
    /// forced to even width/height (the H.264/GIF encoders need even dimensions).</summary>
    private RectPhysical ApplyDrag(DragKind kind, RectPhysical s, int dx, int dy)
    {
        var u = _bounds;

        if (kind == DragKind.Move)
        {
            int nl = Math.Clamp(s.Left + dx, u.Left, Math.Max(u.Left, u.Right - s.Width));
            int nt = Math.Clamp(s.Top + dy, u.Top, Math.Max(u.Top, u.Bottom - s.Height));
            return RectPhysical.FromSize(nl, nt, s.Width, s.Height);
        }

        int left = s.Left, top = s.Top, right = s.Right, bottom = s.Bottom;

        if (kind is DragKind.Left or DragKind.TopLeft or DragKind.BottomLeft)
            left = Math.Clamp(s.Left + dx, u.Left, right - MinSizePx);
        if (kind is DragKind.Right or DragKind.TopRight or DragKind.BottomRight)
            right = Math.Clamp(s.Right + dx, left + MinSizePx, u.Right);
        if (kind is DragKind.Top or DragKind.TopLeft or DragKind.TopRight)
            top = Math.Clamp(s.Top + dy, u.Top, bottom - MinSizePx);
        if (kind is DragKind.Bottom or DragKind.BottomLeft or DragKind.BottomRight)
            bottom = Math.Clamp(s.Bottom + dy, top + MinSizePx, u.Bottom);

        int w = (right - left) & ~1;
        int h = (bottom - top) & ~1;
        if (kind is DragKind.Left or DragKind.TopLeft or DragKind.BottomLeft) left = right - w;
        if (kind is DragKind.Top or DragKind.TopLeft or DragKind.TopRight) top = bottom - h;
        return RectPhysical.FromSize(left, top, Math.Max(MinSizePx, w), Math.Max(MinSizePx, h));
    }

    /// <summary>Automation hook (AppShell/AutomationServer.cs `select` command while a recording is
    /// active): applies a new MONITOR-RELATIVE selection exactly like a finished band drag would.
    /// While size-locked (<see cref="_allowResize"/> false) this is MOVE-ONLY, like a real band drag
    /// in that state - the incoming width/height are ignored.</summary>
    public void SetSelectionForAutomation(RectPhysical monitorRelativeRect)
    {
        var r = monitorRelativeRect.Normalized();
        var u = _bounds;
        int w = _allowResize ? Math.Max(MinSizePx, r.Width & ~1) : _selectionPx.Width;
        int h = _allowResize ? Math.Max(MinSizePx, r.Height & ~1) : _selectionPx.Height;
        int left = Math.Clamp(r.Left, u.Left, Math.Max(u.Left, u.Right - w));
        int top = Math.Clamp(r.Top, u.Top, Math.Max(u.Top, u.Bottom - h));
        var next = RectPhysical.FromSize(left, top, w, h);

        _selectionPx = next;
        _element.Selection = next;
        _element.InvalidateVisual();
        MoveWindowToSelection();
        RegionChanged?.Invoke(next);
    }

    /// <summary>Keeps the region on one monitor (an MP4 take whose encoder records one display).</summary>
    public void ConfineTo(MonitorInfo monitor) => _bounds = MultiMonitorRecording.ToMonitorRelative(monitor.BoundsPx, _monitor);

    /// <summary>The session moved the region itself (a handoff clamps it onto the new monitor):
    /// follow it without raising <see cref="RegionChanged"/>. A drag in progress continues from it.</summary>
    public void SyncExternalSelection(RectPhysical selectionPx)
    {
        if (selectionPx == _selectionPx)
        {
            return;
        }
        if (_drag != DragKind.None)
        {
            // Rebase the drag so the next pointer move does not jump back across the seam.
            _dragStartSel = RectPhysical.FromSize(
                _dragStartSel.Left + selectionPx.Left - _selectionPx.Left, _dragStartSel.Top + selectionPx.Top - _selectionPx.Top,
                _dragStartSel.Width, _dragStartSel.Height);
        }
        _selectionPx = selectionPx;
        _element.Selection = selectionPx;
        _element.InvalidateVisual();
        MoveWindowToSelection();
    }

    public void CloseOutline()
    {
        try { Close(); }
        catch (InvalidOperationException) { /* already closing */ }
    }

    /// <summary>The band's hit fill, the inner fill while Shift/Ctrl is held, and the snip overlay's
    /// selection frame (Core SelectionFrame) in the band, outside the recorded pixels.</summary>
    private sealed class OutlineElement : Control
    {
        // macOS needs a visible-enough alpha for the window server to route clicks to the band.
        private static readonly IBrush s_hitFill = SelectionFrameRenderer.Brush(
            OperatingSystem.IsMacOS() ? SelectionFrame.MacHitFillArgb : SelectionFrame.HitFillArgb);
        private static readonly IBrush s_moveTint = SelectionFrameRenderer.Brush(SelectionFrame.MoveTintArgb);

        public RectPhysical Selection { get; set; }
        public int BandPx { get; set; }
        public bool Setup { get; set; }
        /// <summary>Shift/Ctrl held: paint the inner (move tint in Setup, hit fill during a take).</summary>
        public bool InnerHeld { get; set; }

        public override void Render(DrawingContext dc)
        {
            double scale = Math.Max(1.0, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
            double band = BandPx / scale;
            double innerW = Selection.Width / scale, innerH = Selection.Height / scale;
            double outerW = (Selection.Width + BandPx * 2) / scale, outerH = (Selection.Height + BandPx * 2) / scale;

            var full = new RectangleGeometry(new Rect(0, 0, outerW, outerH));
            var hole = new RectangleGeometry(new Rect(band, band, innerW, innerH));
            dc.DrawGeometry(s_hitFill, null, new CombinedGeometry(GeometryCombineMode.Exclude, full, hole));
            // Linux hit-tests by input shape, so during a take nothing is painted over recorded pixels.
            if (InnerHeld && (Setup || !OperatingSystem.IsLinux()))
            {
                dc.DrawRectangle(Setup ? s_moveTint : s_hitFill, null, new Rect(band, band, innerW, innerH));
            }

            var local = RectPhysical.FromSize(BandPx, BandPx, Selection.Width, Selection.Height);
            SelectionFrameRenderer.Draw(dc, SelectionFrame.Compute(local, scale), scale, scale);
        }
    }

    /// <summary>Global Shift/Ctrl state on macOS without keyboard focus.</summary>
    private static class MacModifiers
    {
        private const ulong FlagShift = 0x00020000;
        private const ulong FlagControl = 0x00040000;
        private const int CombinedSessionState = 0;

        [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
        private static extern ulong CGEventSourceFlagsState(int stateId);

        public static bool ShiftOrControlHeld()
        {
            try
            {
                return (CGEventSourceFlagsState(CombinedSessionState) & (FlagShift | FlagControl)) != 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static class Native
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TOOLWINDOW = 0x00000080;
        public const long WS_EX_TRANSPARENT = 0x00000020;
        public const int VK_LBUTTON = 0x01, VK_SHIFT = 0x10, VK_CONTROL = 0x11;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] public static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")] public static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] public static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll", EntryPoint = "SetWindowLong")] public static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        public static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

        public static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
            IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }
}
