using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using RoeSnip.Capture;
using RoeSnip.Interop;

namespace RoeSnip.Recording;

// Same WPF/WinForms name-collision aliases as the sibling Overlay/* files.
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using WCursors = System.Windows.Input.Cursors;
using WCursor = System.Windows.Input.Cursor;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

/// <summary>The "this is being recorded" frame AND the handle for resizing / moving the recorded
/// region. A thin topmost window showing the snip overlay's selection frame (Core SelectionFrame:
/// same colours, dashes and corner brackets) in its band, touching but never crossing the recorded
/// rect's edge, and whose grab band lets the user reshape or reposition it:
///   - Setup (before Start): drag an EDGE or CORNER of the band to RESIZE; hold Shift or Ctrl and
///     drag anywhere inside to MOVE. A plain click inside does nothing (passes through).
///   - Capturing / Reviewing (a take exists, so the size is locked to the encoder): dragging any
///     edge/corner MOVES the region, no modifier needed; a drag slides the recorder's crop live.
///
/// Layered-window input note (this is what a first version got wrong): a WPF AllowsTransparency
/// window is WS_EX_LAYERED, and the OS routes the mouse by the per-pixel ALPHA - fully transparent
/// (alpha 0) pixels are click-through and never even raise WM_NCHITTEST. So the interactive areas
/// must be painted with alpha >= 1: the band always carries a faint fill. The INNER is the
/// opposite case: it sits exactly over the app being recorded, and returning HTTRANSPARENT from
/// WM_NCHITTEST only forwards the hit to windows of THIS THREAD - over another process's window it
/// silently swallows the click (that shipped as "clicks don't reach the recorded app" twice). The
/// only cross-process click-through is real alpha 0, so the inner is normally NOT painted at all,
/// in every state; a 20 ms poll (backstopped by a WM_NCHITTEST re-check) paints it (the Setup
/// tint, or a near-invisible alpha-0x01 fill while capturing) only while Shift/Ctrl is held, which
/// is exactly when it must hit-test for the modifier-move - an active drag needs no fill because
/// SetCapture delivers its mouse messages regardless of alpha.
/// The band sits outside the captured rect so it never lands in a
/// recorded frame; the modifier-held ghost fill sits over the captured rect and is kept
/// imperceptible rather than capture-excluded (this window is not WDA_EXCLUDEFROMCAPTURE - only
/// RecordingChrome is). The band's own fill is dropped to alpha 0x01 (not 0) so it stays
/// hit-testable while reading as visually blank; the only thing the user actually sees is the
/// frame drawn just outside the recorded rect.</summary>
internal sealed class RegionOutline : Window
{
    /// <summary>Physical pixels of grab band around the region (also the resize/move hit zone and
    /// the room for the selection frame, Core SelectionFrame.BandPx at the largest monitor scale).</summary>
    private readonly int _bandPx;
    private const int MinSizePx = 32;

    private enum DragKind { None, Move, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

    // Union of every enumerated monitor's own bounds (MultiMonitorRecording.UnionBounds), computed
    // once at construction - the drag-clamp limit for BOTH ApplyDrag and SetSelectionForAutomation.
    // Multi-monitor recording, phase 1 (PLAN-MULTIMON-RECORDING.md sec 4): this window's own coordinate
    // convention is virtual-desktop-absolute physical pixels now, not "relative to one monitor" -
    // the outline itself can freely span/cross monitor boundaries (DWM composites a WS_EX_LAYERED
    // window across monitors with no special-casing needed), it's ONLY RecordingSession's recorder
    // handoff (OnRegionMoved) that still snaps to a single monitor once a take exists.
    private readonly RectPhysical _unionBounds;
    private RectPhysical _selectionPx; // slides/reshapes on drag - virtual-desktop-absolute
    private readonly OutlineElement _element;

    private bool _allowResize = true; // true in Setup; false once capturing (size locked)
    private DragKind _drag = DragKind.None;
    private Native.POINT _dragStartCursor;
    private RectPhysical _dragStartSel;
    private System.Windows.Threading.DispatcherTimer? _modifierPoll;

    /// <summary>Raised on the UI thread whenever a drag changes the region (move or resize), with the
    /// new virtual-desktop-absolute selection.</summary>
    public event Action<RectPhysical>? RegionChanged;

    public RegionOutline(IReadOnlyList<MonitorInfo> monitors, RectPhysical selectionPx)
    {
        _unionBounds = MultiMonitorRecording.UnionBounds(monitors);
        _selectionPx = selectionPx;
        int maxDpi = 96;
        foreach (var m in monitors)
        {
            maxDpi = Math.Max(maxDpi, m.DpiX);
        }
        _bandPx = RoeSnip.Core.Overlay.SelectionFrame.BandPx(maxDpi / 96.0);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;

        _element = new OutlineElement { Selection = selectionPx, BandPx = _bandPx, ShowInnerTint = true };
        Content = _element;
    }

    /// <summary>Setup vs capturing. In Setup the band resizes and a Shift/Ctrl-held inner shows the
    /// visible move tint; once capturing (size locked) the band moves and a held inner paints only
    /// the imperceptible ghost fill. Either way an un-held inner is unpainted = click-through.</summary>
    public void SetInteractionMode(bool allowResize)
    {
        _allowResize = allowResize;
        _element.ShowInnerTint = allowResize;
        _element.InvalidateVisual();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(
            exStyle | NativeMethods.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        MoveWindowToSelection(hwnd);

        // Paints/unpaints the inner as Shift/Ctrl goes down/up (see the class doc). Polled because
        // this WS_EX_NOACTIVATE window never receives keyboard messages of its own; GetAsyncKeyState
        // is the physical key state, no focus needed. The poll is the only path that can paint the
        // fill ON (an unpainted inner raises no messages at all), so it runs every 20 ms at Normal
        // priority - Input priority can starve under encoder load (the f7aa9a3 lesson) and a stale
        // fill swallows clicks. State-change-only invalidation keeps the tick free of renders.
        _modifierPoll = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        _modifierPoll.Tick += (_, _) => UpdateInnerHitFill();
        _modifierPoll.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _modifierPoll?.Stop();
        _modifierPoll = null;
        base.OnClosed(e);
    }

    /// <summary>The inner is painted exactly while Shift/Ctrl is held - never for a drag: once a
    /// drag owns the mouse via SetCapture, its messages arrive regardless of pixel alpha, so a
    /// modifier released mid-drag can unpaint without dropping the drag, and a plain band resize
    /// never tints the region.</summary>
    private void UpdateInnerHitFill()
    {
        bool wanted =
            (Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0
            || (Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0;
        if (_element.InnerHitTestable != wanted)
        {
            _element.InnerHitTestable = wanted;
            _element.InvalidateVisual();
        }
    }

    private void MoveWindowToSelection(IntPtr hwnd)
    {
        int outerW = _selectionPx.Width + _bandPx * 2;
        int outerH = _selectionPx.Height + _bandPx * 2;
        // _selectionPx is already virtual-desktop-absolute - no monitor origin to fold in anymore
        // (used to be "b.Left + _selectionPx.Left"; see the class/ctor doc for the migration).
        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST,
            _selectionPx.Left - _bandPx, _selectionPx.Top - _bandPx,
            outerW, outerH, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_NCHITTEST:
            {
                // A hit against a stale still-painted inner (modifier just released, poll hasn't
                // ticked) would return HTTRANSPARENT and swallow the click cross-process; re-checking
                // here makes the very first mouse move over the region queue the alpha-0 repaint, so
                // the swallow window shrinks from a poll tick to about one render frame.
                UpdateInnerHitFill();
                int sx = (short)(lParam.ToInt64() & 0xFFFF);
                int sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var kind = ZoneAt(sx, sy);
                handled = true;
                return new IntPtr(kind == DragKind.None ? Native.HTTRANSPARENT : Native.HTCLIENT);
            }
            case Native.WM_LBUTTONDOWN:
            {
                Native.GetCursorPos(out _dragStartCursor);
                _drag = ZoneAt(_dragStartCursor.X, _dragStartCursor.Y);
                if (_drag != DragKind.None)
                {
                    _dragStartSel = _selectionPx;
                    _element.Cursor = WpfCursorFor(_drag);
                    Native.SetCapture(hwnd);
                    handled = true;
                }
                // _drag == None here means WM_NCHITTEST classified this point as HTTRANSPARENT (a
                // plain click inside the region, meant to fall through to the app being recorded -
                // see the class doc). Unconditionally setting handled = true regardless of _drag (the
                // bug this fixes) swallowed WM_LBUTTONDOWN itself even for a click-through point,
                // same as WM_MOUSEMOVE/WM_LBUTTONUP below already correctly avoid.
                break;
            }
            case Native.WM_MOUSEMOVE:
            {
                if (_drag != DragKind.None)
                {
                    Native.GetCursorPos(out var cur);
                    var next = ApplyDrag(_drag, _dragStartSel, cur.X - _dragStartCursor.X, cur.Y - _dragStartCursor.Y);
                    if (next != _selectionPx)
                    {
                        _selectionPx = next;
                        _element.Selection = next;
                        _element.InvalidateVisual();
                        MoveWindowToSelection(hwnd);
                        RegionChanged?.Invoke(next);
                    }
                    handled = true;
                }
                break;
            }
            case Native.WM_LBUTTONUP:
            {
                if (_drag != DragKind.None)
                {
                    _drag = DragKind.None;
                    Native.ReleaseCapture();
                    handled = true;
                }
                break;
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Classifies a screen point into a drag zone given the current mode. Band edges/corners
    /// resize (Setup) or move (Capturing); the inner is a modifier-gated move (Setup) or nothing.</summary>
    private DragKind ZoneAt(int screenX, int screenY)
    {
        int rx = screenX - (_selectionPx.Left - _bandPx);
        int ry = screenY - (_selectionPx.Top - _bandPx);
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
                return DragKind.Move; // size locked while capturing - edges move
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

        // Inside the region: a move only while Shift/Ctrl is held, else fall through to the app.
        bool modifier =
            (Native.GetKeyState(Native.VK_SHIFT) & 0x8000) != 0 ||
            (Native.GetKeyState(Native.VK_CONTROL) & 0x8000) != 0;
        return modifier ? DragKind.Move : DragKind.None;
    }

    // Cursor feedback goes through WPF (set on the element), NOT Win32 WM_SETCURSOR: WPF re-applies
    // the element's own cursor while processing each WM_MOUSEMOVE, which would immediately clobber a
    // cursor set from a WM_SETCURSOR hook (that was the "cursor only changes once I start dragging"
    // bug). Setting the element's Cursor makes WPF itself show the right one on hover. During a drag
    // this handler bails, so the grab cursor set at drag start persists.
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != DragKind.None)
        {
            return;
        }
        Native.GetCursorPos(out var c);
        _element.Cursor = WpfCursorFor(ZoneAt(c.X, c.Y));
    }

    private static WCursor WpfCursorFor(DragKind kind) => kind switch
    {
        DragKind.Left or DragKind.Right => WCursors.SizeWE,
        DragKind.Top or DragKind.Bottom => WCursors.SizeNS,
        DragKind.TopLeft or DragKind.BottomRight => WCursors.SizeNWSE,
        DragKind.TopRight or DragKind.BottomLeft => WCursors.SizeNESW,
        DragKind.Move => WCursors.SizeAll,
        _ => WCursors.Arrow,
    };

    /// <summary>Computes the new selection for a drag of <paramref name="kind"/> by (dx,dy) from the
    /// selection captured at drag start. Moves translate; resizes move the grabbed edge(s) while the
    /// opposite edge stays put. Clamped to the UNION of every monitor's bounds (not just one - see
    /// the ctor/class doc), kept at/above the minimum, and forced to even width/height (the H.264/
    /// GIF encoders need even dimensions).</summary>
    private RectPhysical ApplyDrag(DragKind kind, RectPhysical s, int dx, int dy)
    {
        var u = _unionBounds;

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

        int w = (right - left) & ~1; // even
        int h = (bottom - top) & ~1;
        // If a left/top edge is the one moving, keep the fixed (right/bottom) edge anchored after the
        // even-rounding by recomputing the moving edge from the fixed one.
        if (kind is DragKind.Left or DragKind.TopLeft or DragKind.BottomLeft) left = right - w;
        if (kind is DragKind.Top or DragKind.TopLeft or DragKind.TopRight) top = bottom - h;
        return RectPhysical.FromSize(left, top, Math.Max(MinSizePx, w), Math.Max(MinSizePx, h));
    }

    /// <summary>AutomationServer hook (dev-gated automation channel - App/AutomationServer.cs):
    /// applies a new selection exactly like a finished band drag would - the same field updates
    /// (_selectionPx / _element.Selection / MoveWindowToSelection) and the same RegionChanged
    /// event as WM_MOUSEMOVE's drag-apply branch above - without needing a live mouse-move stream.
    /// rect is virtual-desktop-absolute physical pixels, clamped to the union of every monitor's
    /// bounds (same limit ApplyDrag uses). Multi-monitor recording, phase 1: while size-locked
    /// (<see cref="_allowResize"/> false - a take is Capturing/Reviewing, see
    /// <see cref="SetInteractionMode"/>) this is a MOVE-ONLY call exactly like a real band drag
    /// would be in that state (<see cref="ZoneAt"/> only ever returns <see cref="DragKind.Move"/>
    /// then) - the incoming rect's width/height are ignored and the CURRENT selection's own
    /// width/height are kept, honoring the same "encoder canvas stays fixed for the whole take"
    /// invariant a real drag already has. This is what lets AutomationServer's `select` command
    /// drive the cross-monitor drag-handoff path headlessly (RecordingSession.
    /// SetSelectionForAutomation no longer phase-gates this away - see that method's own doc
    /// comment for why).</summary>
    internal void SetSelectionForAutomation(RectPhysical absoluteRect)
    {
        var r = absoluteRect.Normalized();
        var u = _unionBounds;
        int w = _allowResize ? Math.Max(MinSizePx, r.Width & ~1) : _selectionPx.Width;
        int h = _allowResize ? Math.Max(MinSizePx, r.Height & ~1) : _selectionPx.Height;
        int left = Math.Clamp(r.Left, u.Left, Math.Max(u.Left, u.Right - w));
        int top = Math.Clamp(r.Top, u.Top, Math.Max(u.Top, u.Bottom - h));
        var next = RectPhysical.FromSize(left, top, w, h);

        _selectionPx = next;
        _element.Selection = next;
        _element.InvalidateVisual();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            MoveWindowToSelection(hwnd);
        }
        RegionChanged?.Invoke(next);
    }

    /// <summary>RecordingSession-only hook (cross-monitor recording handoff, phase 1): re-syncs the
    /// outline's displayed/tracked selection to a rect the SESSION itself decided (typically
    /// HandoffToMonitor's monitor-clamped destination rect) WITHOUT raising
    /// <see cref="RegionChanged"/>. Unlike <see cref="SetSelectionForAutomation"/>, this is called
    /// FROM INSIDE a RegionChanged handler (RecordingSession.OnRegionMoved) - re-raising here would
    /// recurse straight back into that same handler.</summary>
    internal void SyncExternalSelection(RectPhysical absoluteRect)
    {
        _selectionPx = absoluteRect;
        _element.Selection = absoluteRect;
        _element.InvalidateVisual();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            MoveWindowToSelection(hwnd);
        }
    }

    /// <summary>Close, from RecordingSession (UI thread).</summary>
    public void CloseOutline() => Close();

    /// <summary>Draws the near-invisible fills that make the band - and, while Shift/Ctrl is held,
    /// the inner - hit-testable on this layered window, plus the snip overlay's selection frame
    /// (Core SelectionFrame) in the band, outside the recorded pixels.</summary>
    private sealed class OutlineElement : FrameworkElement
    {
        // Alpha 0x01: hit-testable on a layered window (needs alpha >= 1) but imperceptible, also in
        // a recording (this window is not capture-excluded).
        private static readonly Brush s_hitFill = RoeSnip.Overlay.SelectionFrameRenderer.BrushOf(RoeSnip.Core.Overlay.SelectionFrame.HitFillArgb);
        private static readonly Brush s_innerTint = RoeSnip.Overlay.SelectionFrameRenderer.BrushOf(RoeSnip.Core.Overlay.SelectionFrame.MoveTintArgb);

        public RectPhysical Selection { get; set; }
        public int BandPx { get; set; }
        public bool ShowInnerTint { get; set; }
        /// <summary>Paint the inner at all (Shift/Ctrl held). Off = alpha 0 = the OS routes inner
        /// clicks straight through to the app being recorded (see class doc).</summary>
        public bool InnerHitTestable { get; set; }

        protected override void OnRender(DrawingContext dc)
        {
            double scaleX = 1.0, scaleY = 1.0;
            if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            {
                scaleX = target.TransformToDevice.M11;
                scaleY = target.TransformToDevice.M22;
            }

            double innerX = BandPx / scaleX, innerY = BandPx / scaleY;
            double innerW = Selection.Width / scaleX, innerH = Selection.Height / scaleY;
            double outerW = (Selection.Width + BandPx * 2) / scaleX, outerH = (Selection.Height + BandPx * 2) / scaleY;

            // Band ring fill (outer rect minus inner rect), always present so the band hit-tests.
            var full = new RectangleGeometry(new Rect(0, 0, outerW, outerH));
            var hole = new RectangleGeometry(new Rect(innerX, innerY, innerW, innerH));
            dc.DrawGeometry(s_hitFill, null, new CombinedGeometry(GeometryCombineMode.Exclude, full, hole));

            // Inner fill only while Shift/Ctrl is held: painted, it hit-tests so the modifier-move
            // works (setup tint, or the imperceptible hit fill during a take); unpainted, its alpha-0
            // pixels are OS-level click-through - see the class doc.
            if (InnerHitTestable)
            {
                dc.DrawRectangle(ShowInnerTint ? s_innerTint : s_hitFill, null, new Rect(innerX, innerY, innerW, innerH));
            }

            var local = new RoeSnip.Core.Capture.RectPhysical(BandPx, BandPx, BandPx + Selection.Width, BandPx + Selection.Height);
            RoeSnip.Overlay.SelectionFrameRenderer.Draw(dc, RoeSnip.Core.Overlay.SelectionFrame.Compute(local, scaleX), scaleX, scaleY);
        }
    }

    /// <summary>Win32 bits used only for the drag/hit-test interaction, kept local to this window.</summary>
    private static class Native
    {
        public const int WM_NCHITTEST = 0x0084, WM_SETCURSOR = 0x0020,
            WM_LBUTTONDOWN = 0x0201, WM_MOUSEMOVE = 0x0200, WM_LBUTTONUP = 0x0202;
        public const int HTTRANSPARENT = -1, HTCLIENT = 1;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr SetCapture(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")] public static extern short GetKeyState(int vKey);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    }
}
