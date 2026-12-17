using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RoeSnip.App;
using RoeSnip.Capture;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Imaging;
using RoeSnip.Interop;

namespace RoeSnip.Overlay;

// RoeSnip.csproj enables both UseWPF and UseWindowsForms, so System.Windows.Forms/System.Drawing
// are in scope alongside System.Windows/System.Windows.Media/.Input/.Controls - alias the
// colliding names to WPF's. (Declared after the namespace line - see AnnotationLayer.cs for why:
// RoeSnip.Color, a sibling WP-A namespace, would otherwise shadow an outer-scope alias for "Color".)
using OverlayShortcuts = RoeSnip.Core.Settings.OverlayShortcuts;
using SelectionNudge = RoeSnip.Core.Overlay.SelectionNudge;
using Point = System.Windows.Point;
using Color = System.Windows.Media.Color;
using TextBox = System.Windows.Controls.TextBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brushes = System.Windows.Media.Brushes;
using Orientation = System.Windows.Controls.Orientation;
using Size = System.Windows.Size;
using FontFamily = System.Windows.Media.FontFamily;
using Cursors = System.Windows.Input.Cursors;
using Cursor = System.Windows.Input.Cursor;

/// <summary>One per monitor. Shows the frozen tone-mapped preview, dims everything outside the
/// current selection, handles drag-to-select / resize / move, hosts the magnifier and (once a
/// selection exists) the annotation toolbar, and renders the final annotated crop on confirm.
/// All selection/annotation/crop math is physical pixels; DIPs from WPF mouse events are converted
/// via <see cref="_scaleX"/>/<see cref="_scaleY"/> (from CompositionTarget.TransformToDevice) at
/// the point of use, per the mixed-DPI contract in docs/architecture.md.</summary>
public partial class OverlayWindow : Window
{
    // SelectedMove/SelectedResize/SelectedEndpoint (Feature B, additive) are the Select-tool drags
    // on a picked annotation itself - distinct from NewSelection/Resize/Move (the CROP selection)
    // and from Annotation (drawing a brand-new shape with a tool active). SelectedEndpoint (item 2
    // of the second editing round) is Line/Arrow's analogue of SelectedResize: there's no rect to
    // grow/shrink, so dragging repositions one endpoint (see _dragEndpointIndex) instead.
    // SpanningResize/SpanningMove (cross-monitor selection, resize-after-place): the spanning-aware
    // twins of Resize/Move - used only while IsSpanningSelection is true, and unlike Resize/Move
    // they never touch _dragStartRect/SetSelection directly. Every candidate they compute is a
    // VIRTUAL-desktop rect fed through _onSpanningCandidate, the exact same distribute primitive a
    // NewSelection drag uses - see OnPreviewMouseLeftButtonDown's spanning branch and
    // docs/architecture.md.
    private enum DragMode
    {
        None, NewSelection, Resize, Move, Annotation, SelectedMove, SelectedResize, SelectedEndpoint,
        SpanningResize, SpanningMove,
        // Dragging the whole toolbar panel to a new spot by an empty part of its chrome (see
        // OnPreviewMouseLeftButtonDown's toolbar branch). Not an area/selected drag - it changes
        // neither the selection nor any annotation, only Canvas.Left/Top of the toolbar.
        ToolbarMove,
    }

    // r5-latency overlay pool (D1/D2): these were `readonly`, set once by the (previously only)
    // constructor. A pooled/parked window (see the MonitorInfo-only constructor and Initialize()
    // below) constructs with placeholder content and inert no-op callbacks, then receives its real
    // session content later - so they can no longer be readonly. The full (fallback) constructor
    // still sets them exactly once, up front, exactly as before; only the parked path defers the
    // "real" set to Initialize().
    private CapturedFrame _frame;
    private SdrImage _preview;
    private RoeSnipSettings _settings;
    private Action<OverlayWindow> _onActivatedByMouse;
    private Action<OverlayWindow> _onSelectionStarted;
    // Cross-monitor selection: the two callbacks every SPANNING drag uses instead of calling
    // SetSelection directly - see OverlaySession.OnSpanningCandidate/FinalizeNewSelectionDrag in
    // OverlayController.cs for what they do. Originally (v1) only NewSelection routed through these;
    // SpanningResize/SpanningMove (resize-after-place) now do too, for exactly the same reason -
    // see docs/architecture.md. The plain single-monitor Move/Resize/annotation drag
    // modes are untouched and still call SetSelection locally; they never run while
    // IsSpanningSelection is true (see OnPreviewMouseLeftButtonDown's spanning branch). The trailing
    // bool is preserveSize: true only for a SpanningMove candidate, so OnSpanningCandidate can slide
    // the rect back into the virtual desktop's bounds instead of clamping each edge independently
    // (which would shrink it) - see SpanningSelectionMath.SlideToBounds's own doc comment. NewSelection
    // and SpanningResize both pass false: only one or two edges move per gesture there, so stopping
    // just that edge at the boundary (the existing per-edge clamp) is the correct, expected result.
    private Action<OverlayWindow, RectPhysical, bool> _onSpanningCandidate;
    private Action<OverlayWindow> _onFinalizeNewSelection;
    private Action<OverlayCommand> _onCommand;
    private Action<PickedColorInfo> _onColorPicked;
    // Sharing/* subsystem (senior-review fix): the dropdown's per-provider picker needs a payload
    // (which provider was clicked) that OverlayCommand's own parameterless enum can't carry - same
    // reason onColorPicked exists as its own callback instead of another OverlayCommand member.
    private Action<string> _onShareToProvider;
    private bool _pickOnlyMode;

    // Mutable working copy of settings for changes made live during the session (custom colors from
    // the toolbar's "+" swatch) - persisted immediately via App.SettingsStore so they survive even
    // though the immutable _settings snapshot handed in at session start does not change in place.
    private RoeSnipSettings _liveSettings;

    /// <summary>Sharing/* subsystem (senior-review fix, doc-honesty finding): the SAME settings
    /// snapshot ShowToolbar's own SetShareProviders call populates the provider picker from -
    /// exposed so OverlaySession.ShareCurrentSelection/ShareToSpecificProvider resolve an actual
    /// upload target from this identical source instead of the session's own separately-snapshotted
    /// _settings field. Before this fix the two could diverge (a provider toggled off via a
    /// PaletteReplaceRequested-style in-session edit - hypothetically, nothing today actually edits
    /// ShareProviders live - would show one picture in the dropdown and another in what a plain
    /// Share click resolved to); unifying to one source makes that impossible by construction.</summary>
    internal RoeSnipSettings LiveSettings => _liveSettings;

    /// <summary>True for a window built by the MonitorInfo-only (parked-pool) constructor - see
    /// OverlayWindowPool. False for one built by the normal full constructor (the always-available
    /// fallback path). Read by OnFirstContentRendered (to skip its on-screen move for a pool
    /// window's own first, placeholder-content render - see that method) and by Initialize (to
    /// refuse being called on a non-pooled window).</summary>
    internal bool IsPooled { get; }

    /// <summary>Armed by the full constructor immediately, or by Initialize() once a pooled window
    /// has received real session content - see IsTextInputFocused's sibling doc comments for the
    /// general pattern. Belt-and-braces guard (D2) at the top of every Preview* input handler: a
    /// parked pool window is never on-screen/activated and so should never receive real input, but
    /// this makes that invariant explicit rather than assumed.</summary>
    private bool _initialized;

    /// <summary>The throwaway placeholder CapturedFrame a parked (IsPooled) window builds for
    /// itself so every field this class touches during construction/first-render stays non-null -
    /// nothing else references it, so this window itself owns disposing it, either when Initialize
    /// swaps in the session's real frame or, if this window is closed while still parked (pool
    /// teardown/rebuild), from OnClosed. Null for a non-pooled window and for a pooled window that
    /// has already been Initialize()'d.</summary>
    private CapturedFrame? _ownedPlaceholderFrame;

    private double _scaleX = 1.0, _scaleY = 1.0;
    private RectPhysical? _selectionPx;

    /// <summary>A mouse-down that would start a new selection is treated as a *click* (color pick)
    /// until the cursor has travelled at least this many physical pixels - only then does it become
    /// a selection drag.</summary>
    private const double ClickDragThresholdPx = 4.0;

    private DragMode _dragMode = DragMode.None;
    private SelectionHandle _activeHandle = SelectionHandle.None;
    private Point _dragAnchorPx;
    private Point _dragAnchorDip;
    private bool _newSelectionPending;
    private RectPhysical _dragStartRect;

    // Cross-monitor selection (resize-after-place): the shared virtual rect at the moment a
    // SpanningResize/SpanningMove drag started, in virtual-desktop physical pixels - the frame of
    // reference EVERY subsequent mouse-move of that drag computes its candidate against (see
    // ApplyResize's own doc comment on why a plain delta/handle-replace works identically whether
    // "start" is a window-local rect or a virtual one). Meaningless outside those two drag modes.
    private RectPhysical _dragStartVirtualRect;

    // Feature B: the selected Pixelate's own rect at the start of a SelectedResize drag - the
    // ApplyResize/ClampToFrame math below is reused verbatim from the crop-selection resize, just
    // fed this rect instead of _dragStartRect.
    private RectPhysical _dragStartShapeRect;

    // Item 2 (second editing round): which endpoint (0 = P0, 1 = P1) a DragMode.SelectedEndpoint
    // drag is repositioning - set once at mouse-down from AnnotationLayer.HitTestSelectedEndpoint,
    // read on every subsequent mouse-move until mouse-up ends the gesture.
    private int _dragEndpointIndex;

    // Feature B item 4: the ORIGINAL shape being re-edited via double-click, so
    // CommitActiveTextEditor knows to Replace it instead of adding a new shape, and
    // CancelActiveTextEditor knows to leave it untouched. Null for a brand-new text placement.
    private AnnotationShape? _textEditReplacing;

    private AnnotationTool _currentTool = AnnotationTool.None;
    private Color _currentColor = Colors.Red;
    private double _currentStrokeWidth = 4.0;

    // Last-used text-annotation style (item 4 / DESIGN addendum), seeded from settings and updated
    // live from the toolbar's text-style group; applies to new text annotations and to an
    // in-progress edit.
    private string _textFontFamily;
    private double _textFontSize;
    private bool _textBold;
    private bool _textItalic;

    // Transient scroll-wheel size indicator (item 3): a single reusable element, re-triggered on
    // each wheel tick rather than stacking overlapping fade animations.
    private System.Windows.Controls.Border? _sizeIndicator;
    private DispatcherTimer? _sizeIndicatorTimer;

    private ToolbarControl? _toolbar;
    // Drag-to-move the toolbar (DragMode.ToolbarMove): the pointer position (window DIP) and the
    // toolbar's Canvas Left/Top captured at drag start, so each move applies an absolute delta. Once
    // the user has dragged it, _toolbarManuallyPlaced pins the panel at _manualToolbarLeft/Top so
    // UpdateToolbarPlacement stops auto-anchoring it to the selection (still re-clamped into view);
    // reset when the selection is cleared or a brand-new selection drag begins.
    private Point _toolbarDragStartDip;
    private double _toolbarDragOriginLeft;
    private double _toolbarDragOriginTop;
    private bool _toolbarManuallyPlaced;
    private double _manualToolbarLeft;
    private double _manualToolbarTop;
    private TextBox? _activeTextEditor;
    private Point _activeTextEditorOriginPx;

    // Tool-indicating cursor (item 1, UX round 3) - one small custom cursor bitmap per
    // (tool, color, strokeWidth) combination, cached and disposed for this window's lifetime.
    private readonly ToolCursorCache _toolCursorCache = new();

    internal MonitorInfo Monitor => _frame.Monitor;
    internal CapturedFrame Frame => _frame;
    internal RectPhysical? SelectionPx => _selectionPx;

    /// <summary>Cross-monitor selection (multimon-selection): the already-tone-mapped preview,
    /// exposed so OverlaySession.RenderSpanningSelection can crop it directly - the SAME per-monitor
    /// bytes the local (non-spanning) render path (RenderSelectionWithAnnotations) already crops
    /// from, never a re-tone-map.</summary>
    internal SdrImage Preview => _preview;

    /// <summary>Cross-monitor selection: true while the CURRENT selection (this window's own local
    /// slice included) touches more than one monitor - set only by SetSpanningLocalSelection, never
    /// by the plain SetSelection path Move/Resize/annotation drags still use. Read by
    /// OnPreviewMouseLeftButtonDown to refuse starting a Resize/Move drag against a spanning
    /// selection (see docs/architecture.md) and by UpdateToolbarPlacement/ShowToolbar
    /// to hide annotation tools.</summary>
    internal bool IsSpanningSelection => _isSpanningSelection;

    private bool _isSpanningSelection;
    private bool _isSpanningPrimary;

    // A SpanningResize/SpanningMove (or NewSelection) drag redistributes its candidate to EVERY
    // window on EVERY mouse-move (see OverlaySession.OnSpanningCandidate) - including windows that
    // are not the drag owner and so have _dragMode == None throughout. UpdateToolbarPlacement's
    // mid-drag suppression was keyed only on the local _dragMode, which correctly hides the toolbar
    // on the owner but does nothing for a non-owner window whose candidate slice just appeared (or
    // changed) via SetSpanningLocalSelection - that window would call ShowToolbar() on every
    // mouse-move and the toolbar would visibly slide around under the live drag. This flag is set
    // whenever SetSpanningLocalSelection runs as part of an in-progress drag (regardless of which
    // window owns it) and cleared only by NotifySpanningDragEnded, which OverlaySession calls on
    // every window once FinalizeNewSelectionDrag has settled the drag for good.
    private bool _suppressToolbarForSpanningDrag;

    /// <summary>Cross-monitor selection (resize-after-place): the shared virtual-desktop rect from
    /// the most recent SetSpanningLocalSelection call, or null when not spanning. Every window gets
    /// the SAME value (OverlaySession.OnSpanningCandidate passes it to every window, not just the
    /// primary - see that method), so a SpanningResize/SpanningMove drag can start from ANY window
    /// whose own local slice offers a real handle/body, not just the primary one; whichever window
    /// the drag starts on becomes primary for its duration (and after - same rule a NewSelection
    /// drag already follows).</summary>
    private RectPhysical? _spanningVirtualRectPx;

    /// <summary>True while this window has anything worth cancelling short of closing the whole
    /// overlay - used by OverlayController's two-stage Esc (stage: clear snip, stay open).</summary>
    internal bool HasSnipInProgress =>
        _selectionPx is not null || Annotations.HasAnnotations || _dragMode != DragMode.None
        || Annotations.SelectedShape is not null;

    /// <summary>True while a placed Pixelate/Text annotation is selected via the Select tool
    /// (Feature B) - read by SessionKeyboardHook so it only treats Delete/Back as a session key
    /// (swallowed globally, dispatched to ProcessKeyCommand) when there's actually something for
    /// them to delete; otherwise they must pass through untouched to whatever app really has focus,
    /// exactly like every other non-session key.</summary>
    internal bool HasSelectedAnnotation => Annotations.SelectedShape is not null;

    /// <summary>True while an inline text annotation TextBox is being edited. Read by the
    /// session-scoped low-level keyboard hook (SessionKeyboardHook) to decide whether to swallow
    /// session keys globally (normal case) or let everything except Esc reach the real focused
    /// control through the normal WPF pipeline (text-editing case) - see OverlayInputInterop.cs.</summary>
    internal bool IsTextEditingActive => _activeTextEditor is not null;

    /// <summary>Volatile mirror of "the in-progress text editor holds WPF keyboard focus",
    /// maintained by the editor's Got/LostKeyboardFocus events. Read by the session hook from its
    /// own thread: only when this is true can the normal focus-dependent WPF pipeline be trusted
    /// to deliver typing; otherwise the hook forwards keys via TextEditKeyForwarder.</summary>
    internal bool TextEditorHasKeyboardFocus => _textEditorHasKeyboardFocus;

    private volatile bool _textEditorHasKeyboardFocus;

    /// <summary>The in-progress text annotation editor, if any - read by TextEditKeyForwarder (item
    /// 3b's guaranteed fallback tier) to apply keystrokes directly when the window doesn't hold real
    /// OS focus. Null whenever <see cref="IsTextEditingActive"/> is false.</summary>
    internal TextBox? ActiveTextEditor => _activeTextEditor;

    /// <summary>Volatile "some text input inside this window holds WPF keyboard focus" flag (UX
    /// round 5, item 2) - the generalization of <see cref="TextEditorHasKeyboardFocus"/> to ANY
    /// TextBoxBase in the window, today the toolbar size ComboBox's editable TextBox (and the
    /// annotation editor, which the more specific IsTextEditingActive machinery checks first).
    /// Maintained by window-level Got/LostKeyboardFocus class handlers; read by SessionKeyboardHook
    /// from its own thread to pass ALL keys through (Enter included - the ComboBox commits it
    /// locally) instead of swallowing them as session commands while the user is typing a size.</summary>
    internal bool IsTextInputFocused => _textInputFocused;

    private volatile bool _textInputFocused;

    /// <summary>True while the magnifier loupe (item 4, UX round 3; lifecycle fixed in UX round 4)
    /// should track the cursor: pick-only mode always shows it (it's the point of that mode);
    /// otherwise it's visible only while this window owns no selection AND no drag of any kind is
    /// in progress. The moment a drag starts - including a brand-new selection drag, still inside
    /// the click-threshold-pending phase - this goes false and the magnifier is hidden immediately
    /// (see the explicit MagnifierControl.Hide() calls at each drag-start site in
    /// OnPreviewMouseLeftButtonDown/BeginTextEditor), rather than staying visible until the drag
    /// finishes. Independently of this, MouseLeave/Deactivated always hide the magnifier outright
    /// (even in pick-only mode) so it can never freeze on a monitor the cursor has left - see
    /// OnMouseLeave/OnDeactivated.</summary>
    private bool IsMagnifierActive => _pickOnlyMode
        || (_selectionPx is null && _dragMode == DragMode.None)
        // Keep the loupe up WHILE dragging out the initial selection (zoom still works) so the
        // selection edges can be placed to the pixel, not just while hovering before the drag.
        || _dragMode == DragMode.NewSelection
        // The blur/pixelate tool shows the same placement loupe as the initial selection (but with
        // no colour readout - see the ShowColorReadout set at the Update site) so its region edges
        // can be placed to the pixel.
        || (_currentTool == AnnotationTool.Pixelate && _dragMode == DragMode.None);

    /// <summary>True while this window owns a NewSelection drag (the loupe is up during it).</summary>
    internal bool IsNewSelectionDrag => _dragMode == DragMode.NewSelection;

    internal int LoupeRadius => MagnifierControl.SampleRadius;

    /// <summary>Raised when the loupe zoom changes; the session mirrors it onto the other monitors'
    /// windows so the zoom (and the pointer speed tied to it) is one value per session.</summary>
    internal event Action<int>? LoupeRadiusChanged;

    /// <summary>Pointer speed multiplier for PointerScaleHook: 1.0 unless the loupe is up.
    /// UI thread only (reads plain fields; called from the hook callback).</summary>
    internal double PointerScale => _initialized && IsMagnifierActive
        ? RoeSnip.Core.Overlay.PointerScaling.FactorForRadius(MagnifierControl.SampleRadius, Magnifier.MaxSampleRadius)
        : 1.0;

    /// <summary>The one place the loupe zoom changes: the wheel and the automation `zoom` command
    /// both land here.</summary>
    internal void ApplyLoupeRadius(int radius)
    {
        int clamped = Math.Clamp(radius, Magnifier.MinSampleRadius, Magnifier.MaxSampleRadius);
        if (clamped == MagnifierControl.SampleRadius)
        {
            return;
        }
        MagnifierControl.SampleRadius = clamped;
        LoupeRadiusChanged?.Invoke(clamped);
    }

    /// <summary>Mirror of another window's zoom (no event, so the session does not echo).</summary>
    internal void SetLoupeRadiusSilently(int radius) => MagnifierControl.SampleRadius = radius;

    internal OverlayWindow(
        CapturedFrame frame,
        SdrImage preview,
        RoeSnipSettings settings,
        Action<OverlayWindow> onActivatedByMouse,
        Action<OverlayWindow> onSelectionStarted,
        Action<OverlayWindow, RectPhysical, bool> onSpanningCandidate,
        Action<OverlayWindow> onFinalizeNewSelection,
        Action<OverlayCommand> onCommand,
        Action<PickedColorInfo> onColorPicked,
        Action<string> onShareToProvider,
        bool pickOnlyMode)
    {
        InitializeComponent();
        AssignSessionFields(
            frame, preview, settings, onActivatedByMouse, onSelectionStarted, onSpanningCandidate,
            onFinalizeNewSelection, onCommand, onColorPicked, onShareToProvider, pickOnlyMode);
        WireInputHandlers();
        _initialized = true;
    }

    /// <summary>Parked-pool constructor (r5-latency, D1/D2 - see OverlayWindowPool): knows only its
    /// target MONITOR (bounds/DPI - everything OnSourceInitialized needs to park itself off-screen
    /// and compute _scaleX/_scaleY) plus a throwaway 1x1 placeholder frame/preview, so every field
    /// this class touches during construction/first-render stays non-null. The caller
    /// (OverlayWindowPool.EnsureBuilt) still Show()s this window and flushes its first render itself
    /// - exactly like the full constructor's caller does - so the pooled window's first paint (the
    /// expensive part this whole design exists to move off the hot path) happens at pool-build time,
    /// against the placeholder. Input/keyboard handlers stay inert (see _initialized) until a real
    /// session claims this window via Initialize().</summary>
    internal OverlayWindow(MonitorInfo monitor)
    {
        InitializeComponent();
        IsPooled = true;

        var placeholderFrame = new CapturedFrame(FrameFormat.Bgra8Srgb, 1, 1, 4, new byte[4], monitor);
        _ownedPlaceholderFrame = placeholderFrame;
        var placeholderPreview = new SdrImage(1, 1, new byte[4]);

        AssignSessionFields(
            placeholderFrame, placeholderPreview, RoeSnipSettings.Default,
            static _ => { }, static _ => { }, static (_, _, _) => { }, static _ => { }, static _ => { },
            static _ => { }, static _ => { }, pickOnlyMode: false);
        WireInputHandlers();
        // _initialized deliberately stays false - armed by Initialize() once a real session claims
        // this window (see that method).
    }

    /// <summary>Common field-assignment shared by both constructors - see IsPooled's doc comment for
    /// why the fields it sets can no longer be readonly. Also reused by Initialize() (the parked-pool
    /// hot path), so this is the SINGLE place that maps (frame, preview, settings, callbacks,
    /// pickOnlyMode) onto this window's fields - the full constructor, the parked constructor, and
    /// Initialize can never disagree about what "assigning session content" means.
    /// [MemberNotNull] tells the nullable analyzer these fields are non-null after this call
    /// returns - without it, every non-readonly field set only through this indirection (rather
    /// than directly in the constructor body) would warn CS8618 at both constructors' closing
    /// brace, since flow analysis doesn't follow through an ordinary method call.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNull(
        nameof(_frame), nameof(_preview), nameof(_settings), nameof(_liveSettings),
        nameof(_onActivatedByMouse), nameof(_onSelectionStarted), nameof(_onSpanningCandidate),
        nameof(_onFinalizeNewSelection), nameof(_onCommand), nameof(_onColorPicked),
        nameof(_onShareToProvider), nameof(_textFontFamily))]
    private void AssignSessionFields(
        CapturedFrame frame,
        SdrImage preview,
        RoeSnipSettings settings,
        Action<OverlayWindow> onActivatedByMouse,
        Action<OverlayWindow> onSelectionStarted,
        Action<OverlayWindow, RectPhysical, bool> onSpanningCandidate,
        Action<OverlayWindow> onFinalizeNewSelection,
        Action<OverlayCommand> onCommand,
        Action<PickedColorInfo> onColorPicked,
        Action<string> onShareToProvider,
        bool pickOnlyMode)
    {
        _frame = frame;
        _preview = preview;
        _settings = settings;
        _liveSettings = settings;
        _onActivatedByMouse = onActivatedByMouse;
        _onSelectionStarted = onSelectionStarted;
        _onSpanningCandidate = onSpanningCandidate;
        _onFinalizeNewSelection = onFinalizeNewSelection;
        _onCommand = onCommand;
        _onColorPicked = onColorPicked;
        _onShareToProvider = onShareToProvider;
        _pickOnlyMode = pickOnlyMode;

        _textFontFamily = settings.TextFontFamily;
        _textFontSize = settings.TextFontSize;
        _textBold = settings.TextBold;
        _textItalic = settings.TextItalic;

        // Every session opens at max zoom out (the wheel zooms in; pointer speed follows the zoom).
        MagnifierControl.SampleRadius = Magnifier.MaxSampleRadius;
        // The loupe's value lines follow the same ColorFormatShow* toggles as the picker window.
        MagnifierControl.Formats = settings;
    }

    /// <summary>Event wiring shared by both constructors - extracted verbatim from the (formerly
    /// single) constructor so the parked-pool path wires the exact same handlers the full
    /// constructor always has, with no behavioral difference between the two beyond IsPooled/
    /// _initialized.</summary>
    private void WireInputHandlers()
    {
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        PreviewMouseWheel += OnPreviewMouseWheel;
        PreviewKeyDown += OnPreviewKeyDown;
        // Pressing/releasing Shift or Ctrl must refresh the cursor immediately (the modifier-grab
        // Hand appears over outline interiors while held) - a mouse-move alone would leave the
        // cursor stale until the pointer jitters.
        PreviewKeyUp += (_, ke) =>
        {
            if (!_initialized) return;
            if (ke.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl)
            {
                UpdateToolCursor();
            }
        };
        MouseEnter += OnMouseEnter;
        MouseLeave += OnMouseLeave;
        Deactivated += OnDeactivated;

        // Track whether ANY text input in this window holds keyboard focus (see IsTextInputFocused)
        // - handledEventsToo because TextBoxBase marks these focus events handled internally.
        AddHandler(Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnAnyKeyboardFocusChanged), handledEventsToo: true);
        AddHandler(Keyboard.LostKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnAnyKeyboardFocusChanged), handledEventsToo: true);
        SizeChanged += (_, _) =>
        {
            SyncChromeSizes();
            UpdateDimGeometry();
        };
    }

    /// <summary>Hands a parked pool window (see IsPooled) its real per-session content - the D1/D2
    /// hot-path replacement for the full constructor, called by OverlayController.OverlaySession
    /// instead of `new OverlayWindow(...)` whenever OverlayWindowPool has a matching parked window
    /// already built, Show()n and first-rendered for this exact monitor. Deliberately does NOT
    /// touch anything OnSourceInitialized already computed off the (unchanging, since the pool is
    /// keyed by exact monitor) monitor - _scaleX/_scaleY, the Annotations/Adorner/MagnifierControl
    /// DeviceScale*, or ActualWidth/Height-derived chrome sizing all stay exactly as they were set
    /// during pool-build. Only the content that differs per-session is refreshed here: the preview
    /// bitmap (PreviewImage/Background/Annotations.PreviewSource), the dim geometry (a fresh window
    /// starts with no selection), and the callback/settings/text-style fields AssignSessionFields
    /// sets. No selection/annotation/toolbar state exists to reset - this window has never been
    /// shown to a user or received real input (see _initialized), so there is nothing to clear
    /// (D1's "single-use, no state-reset path" design).</summary>
    internal void Initialize(
        CapturedFrame frame,
        SdrImage preview,
        RoeSnipSettings settings,
        Action<OverlayWindow> onActivatedByMouse,
        Action<OverlayWindow> onSelectionStarted,
        Action<OverlayWindow, RectPhysical, bool> onSpanningCandidate,
        Action<OverlayWindow> onFinalizeNewSelection,
        Action<OverlayCommand> onCommand,
        Action<PickedColorInfo> onColorPicked,
        Action<string> onShareToProvider,
        bool pickOnlyMode)
    {
        if (!IsPooled)
        {
            throw new InvalidOperationException("Initialize is only valid for a pooled (parked) overlay window.");
        }

        _ownedPlaceholderFrame?.Dispose();
        _ownedPlaceholderFrame = null;

        AssignSessionFields(
            frame, preview, settings, onActivatedByMouse, onSelectionStarted, onSpanningCandidate,
            onFinalizeNewSelection, onCommand, onColorPicked, onShareToProvider, pickOnlyMode);

        var previewBitmap = preview.ToBitmapSource();
        PreviewImage.Source = previewBitmap;
        Annotations.PreviewSource = previewBitmap;
        Background = new ImageBrush(previewBitmap) { Stretch = Stretch.Fill };
        UpdateDimGeometry();

        // Session-claimed pool windows should be behaviorally indistinguishable from a freshly
        // constructed one - clear the WS_EX_TOOLWINDOW style OverlayWindowPool applies to keep idle
        // parked windows out of Alt+Tab (see OnSourceInitialized), since a full-constructor window
        // never has it in the first place.
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(
                hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle & ~NativeMethods.WS_EX_TOOLWINDOW));
        }

        _initialized = true;
    }

    /// <summary>Moves an Initialize()'d pooled window onto its real monitor bounds - the pooled
    /// path's own equivalent of OnFirstContentRendered's on-screen move (see that method), called
    /// directly by OverlaySession once it has flushed Initialize's new content through a render
    /// pass, since ContentRendered itself already fired once for this window back at pool-build
    /// time (against the placeholder) and will never fire again.</summary>
    internal void MoveOnScreen() => MoveOnScreenCore();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var bounds = _frame.Monitor.BoundsPx;
        var hwnd = new WindowInteropHelper(this).Handle;

        // Mixed-DPI: the HWND gets the DPI of whichever monitor Windows created it on, and a parked
        // window (off every monitor) never changes it. Pin WM_DPICHANGED's rect to where the window
        // is going, then move the still-hidden window onto its monitor so it takes that monitor's
        // DPI before the first layout (the pin parks it again if the DPI changed). The move on
        // screen later re-pins in case Windows did not send it for a hidden window.
        _dpiHook = DpiRectPin.Attach(
            hwnd,
            () => DpiRectPin.Rect(_onScreen ? bounds.Left : OffScreenX, bounds.Top, bounds.Width, bounds.Height),
            "overlay window");
        NativeMethods.SetWindowPos(
            hwnd, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
        {
            _scaleX = target.TransformToDevice.M11;
            _scaleY = target.TransformToDevice.M22;
        }

        Annotations.DeviceScaleX = _scaleX;
        Annotations.DeviceScaleY = _scaleY;
        Adorner.DeviceScaleX = _scaleX;
        Adorner.DeviceScaleY = _scaleY;
        MagnifierControl.DeviceScaleX = _scaleX;
        MagnifierControl.DeviceScaleY = _scaleY;

        var previewBitmap = _preview.ToBitmapSource();
        PreviewImage.Source = previewBitmap;
        RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.NearestNeighbor);
        Annotations.PreviewSource = previewBitmap; // Pixelate tool mosaics these pixels

        // Paint the frozen preview into the window Background too, so even a background-only first
        // compositor frame already shows the correct pixels (not the XAML black) - kills the black
        // first-frame blink the luma sampler caught on cold captures.
        Background = new ImageBrush(previewBitmap) { Stretch = Stretch.Fill };

        UpdateDimGeometry();

        // D6 (overlay latency pool): exclude every overlay window from screen capture - belt-and-
        // braces for parked pool windows (already invisible to a per-monitor-bounds capture purely
        // by being off the virtual desktop - see OffScreenX below), and applied to every overlay
        // window rather than just parked ones because no code path in this app ever captures the
        // screen while ANY overlay window (pooled or on-demand) is on it: the main capture flow
        // (Program.cs's RunCaptureFlowAsync), pick-mode's re-capture (OverlayController.
        // RunPickModeCaptureAsync), and the startup warmup capture (TrayApp.WarmupCaptureSessions)
        // all run CaptureService.CaptureAll to completion strictly BEFORE any overlay window is ever
        // constructed or shown - there is no "overlay up, then capture again" path anywhere in this
        // codebase. Given that invariant, excluding every overlay window permanently is simpler and
        // safer than toggling the affinity on/off per window kind (there's no case where clearing it
        // would ever matter). Same API and same ROESNIP_DIAG_NOEXCLUDE=1 escape hatch as
        // FlashDimmer's own parked windows (see that class's PrepareHidden) so the existing external
        // luma sampler harness keeps working unmodified. Failure is logged but non-fatal.
        if (Environment.GetEnvironmentVariable("ROESNIP_DIAG_NOEXCLUDE") != "1"
            && !NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE))
        {
            FileLog.Write(
                "RoeSnip: SetWindowDisplayAffinity(EXCLUDEFROMCAPTURE) failed on an overlay window (non-fatal).");
        }

        if (IsPooled)
        {
            // Parked pool windows sit around for the app's whole idle lifetime (D4) exactly like
            // FlashDimmer's flash windows - WS_EX_TOOLWINDOW keeps them out of Alt+Tab the same way
            // (ShowInTaskbar=False alone only hides the taskbar entry, not Alt+Tab). Cleared again in
            // Initialize() once a session actually claims this window, so a live overlay behaves
            // exactly like one built by the full constructor (which never sets this style).
            long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(
                hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle | NativeMethods.WS_EX_TOOLWINDOW));
        }

        // Cold-start black-frame elimination (measured with a luma sampler): on the first capture
        // after launch, WPF clears the window's surface to black and DWM shows that for one frame
        // before the render thread produces the first composited frame - a visible black blink,
        // independent of Background or content-set ordering (both were tried and measured to not
        // help). Fix: show the window at its correct SIZE but positioned fully OFF the virtual
        // desktop, so that unavoidable cold black frame happens where nobody can see it, then move
        // it onto the target monitor in ContentRendered once it has genuinely painted. On warm
        // captures ContentRendered fires almost immediately, so the on-screen appearance is instant
        // and already-dimmed. For a pooled window this first ContentRendered fires against the
        // PLACEHOLDER content at pool-build time - OnFirstContentRendered below deliberately skips
        // its on-screen move in that case; the real move happens later, explicitly, via
        // MoveOnScreen() once a session has Initialize()'d this window with real content.
        ContentRendered += OnFirstContentRendered;
        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST,
            OffScreenX, bounds.Top, bounds.Width, bounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    // Right of every monitor (Windows clamps it to 32767); the window renders here invisibly, then
    // OnFirstContentRendered snaps it to its real monitor bounds already painted.
    private const int OffScreenX = 60000;

    private bool _onScreen;
    private HwndSourceHook? _dpiHook;

    /// <summary>The window moved onto a monitor with another scale: DpiRectPin kept its physical
    /// bounds, so only the DIP-to-pixel factors change.</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _scaleX = newDpi.DpiScaleX;
        _scaleY = newDpi.DpiScaleY;
        Annotations.DeviceScaleX = _scaleX;
        Annotations.DeviceScaleY = _scaleY;
        Adorner.DeviceScaleX = _scaleX;
        Adorner.DeviceScaleY = _scaleY;
        MagnifierControl.DeviceScaleX = _scaleX;
        MagnifierControl.DeviceScaleY = _scaleY;
        UpdateDimGeometry();
    }

    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstContentRendered;
        if (IsPooled && !_initialized)
        {
            // This is a parked pool window's OWN first render (see OverlayWindowPool.EnsureBuilt) -
            // its content right now is the throwaway placeholder, not anything a user should ever
            // see. Stay parked; the session that eventually claims this window (Initialize) moves it
            // on-screen explicitly via MoveOnScreen once it has real content, since this event -
            // having already fired once and unsubscribed itself above - will never fire again.
            return;
        }
        MoveOnScreenCore();
    }

    /// <summary>The actual on-screen SetWindowPos, shared by the fallback path's own first-render
    /// handoff (OnFirstContentRendered) and the pooled path's explicit MoveOnScreen - see both call
    /// sites' doc comments for why each is on-screen "for real" at the moment it calls this.</summary>
    private void MoveOnScreenCore()
    {
        var bounds = _frame.Monitor.BoundsPx;
        var hwnd = new WindowInteropHelper(this).Handle;
        _onScreen = true;
        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _toolCursorCache.Dispose();
        // Only ever non-null for a pooled window that was closed (pool teardown/rebuild - see
        // OverlayWindowPool) before a session ever claimed it via Initialize(); a claimed window
        // already disposed and nulled this in Initialize itself. CapturedFrame.Dispose() is a plain
        // idempotent field-null, so there is no double-dispose hazard either way.
        _ownedPlaceholderFrame?.Dispose();
        _ownedPlaceholderFrame = null;

        // Deterministic release of the session's big pixel buffers (idle-memory audit, 2026-07):
        // per monitor this window references the ~14.75 MB SdrImage preview AND the ~14.75 MB
        // frozen BitmapSource copy WPF made of it (BitmapSource.Create copies, it does not wrap -
        // see SdrImage.ToBitmapSource), and the magnifier may still reference both the preview and
        // the ~28 MB FP16 frame. A closed WPF window can stay reachable well past Close() (pending
        // dispatcher work, input state), so drop every heavy reference here instead of riding the
        // window graph's own collection. The frame's pixel buffer itself is disposed by the flow
        // that owns it (Program.cs / pick-mode finally) - nulling _frame here just decouples this
        // window from that object graph. Nothing reads Frame/Monitor after OnClosed (verified: the
        // controller reads them strictly before CloseOverlay; the pool only touches parked, never
        // closed, windows), so the null!-suppressions cannot surface as NREs.
        MagnifierControl.Hide();
        PreviewImage.Source = null;
        Annotations.PreviewSource = null;
        Background = null;
        _frame = null!;
        _preview = null!;
        _toolbar = null;
        _activeTextEditor = null;
        _sizeIndicator = null;
        // A still-running indicator timer is rooted by the Dispatcher and its Tick closure roots
        // this whole window (with everything above) for up to its 600 ms interval - stop it now.
        _sizeIndicatorTimer?.Stop();
        _sizeIndicatorTimer = null;
    }

    private void SyncChromeSizes()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return;
        }
        Annotations.Width = w;
        Annotations.Height = h;
        Adorner.Width = w;
        Adorner.Height = h;
        MagnifierControl.Width = w;
        MagnifierControl.Height = h;
    }

    // ---------- Mouse interaction ----------

    private Point ToPhysical(Point dip) => new(dip.X * _scaleX, dip.Y * _scaleY);

    /// <summary>Gates HitTestEditable to the active drawing tool: only shapes of the SAME tool are
    /// selectable/editable while a drawing tool is active (blur only grabs blurs, line only grabs
    /// lines, etc.). The Select tool (AnnotationTool.None) passes null through, so it still grabs
    /// any editable shape.</summary>
    private AnnotationShape? HitEditableForTool(Point px, bool interiorGrab = false) =>
        Annotations.HitTestEditable(px, interiorGrab,
            _currentTool == AnnotationTool.None ? null : _currentTool);

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        _onActivatedByMouse(this);
    }

    /// <summary>Lifecycle fix (UX round 4, item 1b): without this, a window that last rendered the
    /// magnifier at some position never gets another PreviewMouseMove once the cursor crosses onto a
    /// different monitor's window - so its magnifier visual just sits there frozen ("stuck") at the
    /// last sampled point instead of disappearing. Unconditional (ignores IsMagnifierActive/
    /// _pickOnlyMode): the cursor leaving this window is reason enough to hide regardless of mode.</summary>
    private void OnMouseLeave(object sender, MouseEventArgs e) => MagnifierControl.Hide();

    /// <summary>Belt-and-suspenders alongside OnMouseLeave: if this window loses activation (e.g.
    /// another monitor's window steals it, or the OS takes focus away entirely) while some other
    /// codepath managed to dodge MouseLeave, the magnifier still gets torn down rather than risking a
    /// stuck frame on a monitor the cursor may no longer even be over.</summary>
    private void OnDeactivated(object? sender, EventArgs e) => MagnifierControl.Hide();

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        if (IsWithinToolbar(e.OriginalSource as DependencyObject))
        {
            // Clicking any toolbar control OTHER than the size box while the size box holds
            // keyboard focus hands focus back to the window (every other toolbar control is
            // Focusable=false and would never take it) - otherwise the box would keep focus
            // forever and Enter would keep committing the size instead of confirming the snip.
            if (_textInputFocused && _activeTextEditor is null
                && _toolbar?.IsWithinSizeInput(e.OriginalSource as DependencyObject) != true)
            {
                Keyboard.Focus(this);
            }
            // Drag-to-move: a press on an empty part of the toolbar chrome (not a button/combo/
            // swatch) grabs the whole panel and moves it. Only while a selection exists (the toolbar
            // is only shown then) and only for chrome - IsDraggableChrome returns false for every
            // interactive control, so their own clicks are untouched.
            if (_selectionPx is not null && _toolbar is { } dragToolbar
                && dragToolbar.IsDraggableChrome(e.OriginalSource as DependencyObject))
            {
                _dragMode = DragMode.ToolbarMove;
                _toolbarDragStartDip = e.GetPosition(this);
                double curLeft = Canvas.GetLeft(dragToolbar);
                double curTop = Canvas.GetTop(dragToolbar);
                _toolbarDragOriginLeft = double.IsNaN(curLeft) ? 0 : curLeft;
                _toolbarDragOriginTop = double.IsNaN(curTop) ? 0 : curTop;
                CaptureMouse();
                e.Handled = true;
            }
            return; // let the toolbar's own controls handle their own click
        }

        // Same hand-back for clicks on the overlay itself (starting a drag/annotation while the
        // size box was still focused).
        if (_textInputFocused && _activeTextEditor is null)
        {
            Keyboard.Focus(this);
        }

        var dip = e.GetPosition(this);
        var px = ToPhysical(dip);

        if (_pickOnlyMode)
        {
            // Pick-only mode (ColorPickerWindow's "Pick" button): no selection/toolbar/annotation
            // concept at all - every click immediately picks the color under the cursor and closes
            // this ad-hoc overlay session. No drag-threshold gating (unlike normal mode's plain
            // click), since there's nothing else a click could mean here.
            _onActivatedByMouse(this);
            TriggerColorPick(px, dip);
            e.Handled = true;
            return;
        }

        if (_activeTextEditor is not null && !ReferenceEquals(e.OriginalSource, _activeTextEditor))
        {
            CommitActiveTextEditor();
        }

        _onActivatedByMouse(this);

        // Feature B item 4 (extended twice since: to the Text tool, then to EVERY tool once placed
        // shapes became always-clickable): double-clicking a placed TEXT annotation reopens its
        // inline editor, prefilled - and this must win over the confirm-snip double-click check
        // right below, or a double-click meant to re-edit text would just confirm the whole snip
        // instead. A SINGLE click on the same text is handled further down (selects + starts a
        // move drag); this ClickCount>=2 branch only ever fires on the second click of a
        // double-click, so it doesn't fight that gesture.
        if (e.ClickCount >= 2
            && HitEditableForTool(px) is { Tool: AnnotationTool.Text } textHit)
        {
            Annotations.Select(textHit);
            BeginTextReEdit(textHit, dip);
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2 && _selectionPx is { } existing && RectContains(existing, px))
        {
            _onCommand(OverlayCommand.ConfirmPlain);
            e.Handled = true;
            return;
        }

        // Modifier-grab: Shift/Ctrl + click is an explicit "grab whatever drawn object is under
        // the cursor" that beats every tool behavior. Crucially it hit-tests GENEROUSLY
        // (interiorGrab): the middle of a rectangle/ellipse counts, not just the stroke ring the
        // plain click rules use - so a box drawn around content can be repositioned from anywhere
        // inside it without hunting for its outline, while plain clicks keep falling through to
        // draw/select/color-pick as before. The grab is always a move; handles/endpoints still
        // resize via plain clicks once the shape is selected.
        if (IsGrabModifierHeld
            && HitEditableForTool(px, interiorGrab: true) is { } grabbed)
        {
            Annotations.Select(grabbed);
            _dragMode = DragMode.SelectedMove;
            _dragAnchorPx = px;
            Annotations.BeginDragSelected();
            CaptureMouse();
            MagnifierControl.Hide();
            UpdateToolCursor();
            e.Handled = true;
            return;
        }

        // With a drawing tool active, a click that lands on an ALREADY-PLACED shape of THAT SAME
        // TOOL (the selected one's resize handles or endpoints, or any same-tool shape's body - for
        // the outline/segment kinds "body" means near the stroke, see AnnotationLayer.HitsShapeBody)
        // edits that shape instead of starting a new one on top of it. Shapes of a DIFFERENT tool are
        // not selectable here - blur only grabs blurs, line only grabs lines, etc. (see
        // HitEditableForTool) - a press over another kind's shape just draws through it. Tool-scoping
        // also governs which STALE selection survives a tool switch (the ToolSelected deselect). A
        // press anywhere else still draws as before, so overlapping shapes stay reachable (outline
        // interiors / off-segment space don't hit-test at all; filled kinds by starting the drag
        // outside them).
        // Cross-monitor selection (resize-after-place): a spanning selection's handle/body hit-test
        // goes through the SAME Adorner every ordinary selection uses - Adorner.RealEdges (set per
        // window by OverlaySession.OnSpanningCandidate/SpanningSelectionMath.Distribute) already
        // refuses to report a handle on an edge that's merely this monitor's own screen boundary
        // clipping the true rect, so a handle is only ever offered here where dragging it actually
        // means something. Both branches below compute their candidate as a VIRTUAL-desktop rect and
        // hand it to _onSpanningCandidate - the exact same distribute primitive a NewSelection drag
        // uses - rather than ever treating this window's own local (possibly-clipped) rect as ground
        // truth; that "never trust a local slice as the true rect" rule is exactly what made v1's
        // naive (any-mouse-down-replaces-the-selection) version necessary, and is why this is safe
        // now that resize/move go through the shared distribute step instead. Annotations stay
        // deselected/disabled either way - see SetSpanningLocalSelection.
        if (_isSpanningSelection)
        {
            var spanningHandle = Adorner.HitTestHandle(px);
            if (spanningHandle != SelectionHandle.None && spanningHandle != SelectionHandle.Body
                && _spanningVirtualRectPx is { } resizeStart)
            {
                Annotations.Deselect();
                _dragMode = DragMode.SpanningResize;
                _activeHandle = spanningHandle;
                _dragAnchorPx = px;
                _dragStartVirtualRect = resizeStart;
                CaptureMouse();
                MagnifierControl.Hide();
                UpdateToolCursor();
                e.Handled = true;
                return;
            }
            if (spanningHandle == SelectionHandle.Body && _spanningVirtualRectPx is { } moveStart)
            {
                Annotations.Deselect();
                _dragMode = DragMode.SpanningMove;
                _dragAnchorPx = px;
                _dragStartVirtualRect = moveStart;
                CaptureMouse();
                MagnifierControl.Hide();
                UpdateToolCursor();
                e.Handled = true;
                return;
            }

            // Outside the current spanning selection (or nothing usable was hit - e.g.
            // _spanningVirtualRectPx was somehow null, which should never happen while
            // _isSpanningSelection is true, but this keeps the fallback total): replace it wholesale
            // with a brand-new drag, same as v1. This is still a perfectly good way to reshape a
            // spanning selection, just a different gesture than grabbing a handle.
            Annotations.Deselect();
            _dragMode = DragMode.NewSelection;
            _toolbarManuallyPlaced = false; // drawing a new region re-anchors the toolbar
            _newSelectionPending = true;
            _dragAnchorPx = px;
            _dragAnchorDip = dip;
            CaptureMouse();
            MagnifierControl.Hide();
            UpdateToolCursor();
            e.Handled = true;
            return;
        }

        bool editsExistingShape =
            Annotations.HitTestSelectedHandle(px) != SelectionHandle.None
            || Annotations.HitTestSelectedEndpoint(px) >= 0
            || HitEditableForTool(px) is not null;

        if (_currentTool != AnnotationTool.None && !editsExistingShape)
        {
            // Starting a drawing/text gesture is one of the "any other gesture" cases (Feature B
            // item 6) that deselects a leftover annotation selection.
            Annotations.Deselect();
            if (_currentTool == AnnotationTool.Text)
            {
                BeginTextEditor(px, dip);
            }
            else
            {
                _dragMode = DragMode.Annotation;
                Annotations.BeginShape(_currentTool, px, _currentColor, _currentStrokeWidth);
                CaptureMouse();
                MagnifierControl.Hide(); // item 1a: hide the instant this drag starts, not once it ends
            }
            e.Handled = true;
            return;
        }

        // Select tool (Feature B item 7's click priority): a selected annotation's own resize
        // handles/endpoints beat the crop selection's resize handles, which beat clicking an
        // (unselected or already-selected) annotation's body, which beats the crop selection's move
        // body, which beats starting a brand-new crop-selection drag.
        var selectedHandle = Annotations.SelectedShape is not null
            ? Annotations.HitTestSelectedHandle(px)
            : SelectionHandle.None;
        // Item 2 (second editing round): Line/Arrow's endpoint handles are this predicate's
        // Line/Arrow analogue - mutually exclusive with selectedHandle in practice (a selected
        // shape is one Tool, and only rect-resizable kinds ever produce a non-None selectedHandle),
        // but checked as its own branch, ABOVE the plain body-move hit test below, so grabbing an
        // endpoint always resizes rather than moving the whole segment.
        int selectedEndpoint = Annotations.SelectedShape is not null
            ? Annotations.HitTestSelectedEndpoint(px)
            : -1;

        if (selectedHandle != SelectionHandle.None)
        {
            var selectedRectPx = Annotations.SelectedShape!.PointsPx;
            _dragStartShapeRect = new RectPhysical(
                (int)selectedRectPx[0].X, (int)selectedRectPx[0].Y,
                (int)selectedRectPx[1].X, (int)selectedRectPx[1].Y).Normalized();
            _dragMode = DragMode.SelectedResize;
            _activeHandle = selectedHandle;
            _dragAnchorPx = px;
            Annotations.BeginDragSelected();
        }
        else if (selectedEndpoint >= 0)
        {
            _dragMode = DragMode.SelectedEndpoint;
            _dragEndpointIndex = selectedEndpoint;
            _dragAnchorPx = px;
            Annotations.BeginDragSelected();
        }
        else
        {
            var handle = Adorner.HitTestHandle(px);
            if (handle != SelectionHandle.None && handle != SelectionHandle.Body)
            {
                Annotations.Deselect();
                _dragMode = DragMode.Resize;
                _activeHandle = handle;
                _dragAnchorPx = px;
                _dragStartRect = _selectionPx!.Value;
            }
            else
            {
                var hitShape = HitEditableForTool(px);
                if (hitShape is not null)
                {
                    // Click-selects AND immediately starts a drag in the same gesture - the common
                    // "click and drag a shape" UX, rather than requiring a separate click to select
                    // before a drag can act on it. After selecting, re-run the handle/endpoint hit
                    // tests (they only answer for the CURRENT selection, which just changed): a
                    // first click landing exactly on what is now a corner handle or a segment
                    // endpoint starts that resize directly instead of degrading to a whole-shape
                    // move - without this, resizing a deselected shape always cost a throwaway
                    // select-click first.
                    Annotations.Select(hitShape);
                    var freshHandle = Annotations.HitTestSelectedHandle(px);
                    int freshEndpoint = freshHandle == SelectionHandle.None
                        ? Annotations.HitTestSelectedEndpoint(px)
                        : -1;
                    if (freshHandle != SelectionHandle.None)
                    {
                        var freshRectPx = hitShape.PointsPx;
                        _dragStartShapeRect = new RectPhysical(
                            (int)freshRectPx[0].X, (int)freshRectPx[0].Y,
                            (int)freshRectPx[1].X, (int)freshRectPx[1].Y).Normalized();
                        _dragMode = DragMode.SelectedResize;
                        _activeHandle = freshHandle;
                    }
                    else if (freshEndpoint >= 0)
                    {
                        _dragMode = DragMode.SelectedEndpoint;
                        _dragEndpointIndex = freshEndpoint;
                    }
                    else
                    {
                        _dragMode = DragMode.SelectedMove;
                    }
                    _dragAnchorPx = px;
                    Annotations.BeginDragSelected();
                }
                else if (handle == SelectionHandle.Body)
                {
                    Annotations.Deselect();
                    _dragMode = DragMode.Move;
                    _activeHandle = handle;
                    _dragAnchorPx = px;
                    _dragStartRect = _selectionPx!.Value;
                }
                else
                {
                    Annotations.Deselect();
                    // Don't start (or clear) any selection yet: below ClickDragThresholdPx of
                    // travel this is a color-inspection click, not a drag. The selection work
                    // happens in OnPreviewMouseMove once the threshold is crossed.
                    _dragMode = DragMode.NewSelection;
                    _toolbarManuallyPlaced = false; // drawing a new region re-anchors the toolbar
                    _newSelectionPending = true;
                    _dragAnchorPx = px;
                    _dragAnchorDip = dip;
                }
            }
        }

        CaptureMouse();
        // Item 1a: hide immediately on drag-start state entry - covers Move/Resize (which always
        // already own a selection, so IsMagnifierActive was already false) and, crucially,
        // NewSelection: previously the magnifier stayed visible for the entire drag and only hid
        // once the mouse was released. It still doesn't know yet whether this will resolve into a
        // real drag or a plain click-to-pick (see _newSelectionPending), but either way the preview
        // should disappear the moment the mouse goes down to start it.
        MagnifierControl.Hide();
        UpdateToolCursor();
        e.Handled = true;
    }

    /// <summary>Right-click exits (item 5, UX round 3): outside the current selection (or when
    /// there is no selection anywhere) it cancels the whole overlay session, exactly like Esc's
    /// final stage - never the staged CancelStage semantics, since a right-click is an explicit
    /// "get me out of here" gesture rather than "undo one step". Right-click *inside* the current
    /// selection is reserved (a no-op) rather than exiting. Suppressed while a text edit is active,
    /// where it instead cancels just the edit (mirroring Esc's innermost stage) - and it never opens
    /// the color-picker window, which is exclusively a left-click concern (TriggerColorPick), so
    /// there's nothing here that could conflict with it.</summary>
    private void OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        if (IsWithinToolbar(e.OriginalSource as DependencyObject))
        {
            return; // right-clicking a toolbar button is not an "exit the overlay" gesture
        }
        e.Handled = true;

        if (_activeTextEditor is not null)
        {
            CancelActiveTextEditor();
            return;
        }

        if (_pickOnlyMode)
        {
            // Deferred like TriggerColorPick's own Cancel dispatch - Cancel synchronously closes
            // every window in the session (including this one, from inside its own mouse-event
            // handler); BeginInvoke avoids touching a window that's already mid-teardown.
            Dispatcher.BeginInvoke(new Action(() => _onCommand(OverlayCommand.Cancel)));
            return;
        }

        var px = ToPhysical(e.GetPosition(this));
        if (_selectionPx is { } sel && RectContains(sel, px))
        {
            return; // inside the current selection - reserved, no-op
        }

        Dispatcher.BeginInvoke(new Action(() => _onCommand(OverlayCommand.Cancel)));
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        var dip = e.GetPosition(this);
        var px = ToPhysical(dip);

        if (_dragMode == DragMode.ToolbarMove)
        {
            if (_toolbar is { } toolbar)
            {
                double left = _toolbarDragOriginLeft + (dip.X - _toolbarDragStartDip.X);
                double top = _toolbarDragOriginTop + (dip.Y - _toolbarDragStartDip.Y);
                if (ActualWidth > 0)
                {
                    left = Math.Clamp(left, 0, Math.Max(0, ActualWidth - toolbar.ActualWidth));
                }
                if (ActualHeight > 0)
                {
                    top = Math.Clamp(top, 0, Math.Max(0, ActualHeight - toolbar.ActualHeight));
                }
                Canvas.SetLeft(toolbar, left);
                Canvas.SetTop(toolbar, top);
                _toolbarManuallyPlaced = true;
                _manualToolbarLeft = left;
                _manualToolbarTop = top;
            }
            return;
        }

        if (IsMagnifierActive)
        {
            // Colour codes only when the colour picker is enabled AND not the blur tool - otherwise
            // the loupe is a pure placement/zoom aid with no colour readout.
            MagnifierControl.ShowColorReadout = _liveSettings.ColorPickerEnabled && _currentTool != AnnotationTool.Pixelate;
            MagnifierControl.Update(_preview, _frame, dip, px);
        }

        // Select-tool cursor tracks hover (body/handle/elsewhere) and, while a Move/Resize/
        // NewSelection drag is in progress, the drag kind itself - see UpdateToolCursor. Every
        // drawing tool now needs the same per-move tracking too: any placed editable shape is
        // click-editable regardless of the active tool, so the cursor flips between the tool
        // brush and hand/arrows/SizeAll as it crosses shapes.
        UpdateToolCursor();

        switch (_dragMode)
        {
            case DragMode.NewSelection:
                if (_newSelectionPending)
                {
                    if ((px - _dragAnchorPx).LengthSquared < ClickDragThresholdPx * ClickDragThresholdPx)
                    {
                        break; // still a click candidate, not a drag - don't disturb any selection
                    }
                    _newSelectionPending = false;
                    _onSelectionStarted(this); // clears other monitors' selections, per docs/architecture.md
                }
                // Cross-monitor selection: _dragAnchorPx/px are THIS window's own local physical
                // pixels, deliberately never clamped to this window's frame during the drag (see
                // docs/architecture.md) - WPF keeps delivering these even once the
                // cursor has visually left this window, because CaptureMouse() is a Win32 SetCapture
                // (HWND-level, not client-area-level). Translate to virtual-desktop coordinates
                // (this window's own monitor origin folded in) before handing it to the session,
                // which distributes each monitor's own intersection back out via
                // SetSpanningLocalSelection - which is also what sets THIS window's own _selectionPx
                // now, replacing the old direct SetSelection call here.
                var localCandidate = RectPhysical.FromSize(
                    (int)Math.Min(_dragAnchorPx.X, px.X),
                    (int)Math.Min(_dragAnchorPx.Y, px.Y),
                    (int)Math.Abs(px.X - _dragAnchorPx.X),
                    (int)Math.Abs(px.Y - _dragAnchorPx.Y));
                var monitorOrigin = Monitor.BoundsPx;
                // false: the anchor is fixed; only the far corner moves, like a resize (see
                // _onSpanningCandidate's own doc comment for what this bool means).
                _onSpanningCandidate(this, new RectPhysical(
                    monitorOrigin.Left + localCandidate.Left, monitorOrigin.Top + localCandidate.Top,
                    monitorOrigin.Left + localCandidate.Right, monitorOrigin.Top + localCandidate.Bottom),
                    false);
                break;

            case DragMode.Move:
            {
                var delta = px - _dragAnchorPx;
                var moved = new RectPhysical(
                    (int)(_dragStartRect.Left + delta.X), (int)(_dragStartRect.Top + delta.Y),
                    (int)(_dragStartRect.Right + delta.X), (int)(_dragStartRect.Bottom + delta.Y));
                SetSelection(ClampToFrame(moved));
                break;
            }

            case DragMode.Resize:
                SetSelection(SpanningSelectionMath.ApplyResize(_dragStartRect, _activeHandle, px));
                break;

            case DragMode.SpanningResize:
            {
                // Same translation-to-virtual-coordinates the NewSelection case above uses: px is
                // THIS window's own local physical pixels (never clamped mid-drag, per SetCapture -
                // see that case's own doc comment), so folding in this window's monitor origin gives
                // the cursor's true virtual-desktop position even once it's visually left this
                // monitor. ApplyResize then replaces just the dragged handle's edge(s) on the
                // VIRTUAL start rect, and the result goes through the exact same distribute step a
                // NewSelection drag uses - never this window's own local rect.
                var spanningMonitorOrigin = Monitor.BoundsPx;
                var virtualPx = new Point(spanningMonitorOrigin.Left + px.X, spanningMonitorOrigin.Top + px.Y);
                // false: only the dragged handle's edge(s) move; stopping at the boundary is correct.
                _onSpanningCandidate(
                    this, SpanningSelectionMath.ApplyResize(_dragStartVirtualRect, _activeHandle, virtualPx), false);
                break;
            }

            case DragMode.SpanningMove:
            {
                // A plain pixel delta is monitor-independent (px and _dragAnchorPx are both THIS
                // window's own local pixels throughout the whole drag - mouse capture guarantees
                // that), so it can be applied directly to the virtual start rect with no origin
                // translation needed, unlike the resize case above (which needs px's ABSOLUTE
                // position, not just its delta).
                var delta = px - _dragAnchorPx;
                var movedVirtual = new RectPhysical(
                    (int)(_dragStartVirtualRect.Left + delta.X), (int)(_dragStartVirtualRect.Top + delta.Y),
                    (int)(_dragStartVirtualRect.Right + delta.X), (int)(_dragStartVirtualRect.Bottom + delta.Y));
                // true - both edges moved by the same delta, so if the result needs to be pulled back
                // into the virtual desktop's bounds, it must SLIDE (keep its size), not get clamped
                // edge-by-edge (which would shrink it) - see OnSpanningCandidate /
                // SpanningSelectionMath.SlideToBounds.
                _onSpanningCandidate(this, movedVirtual, true);
                break;
            }

            case DragMode.Annotation:
                Annotations.UpdateShape(px);
                break;

            case DragMode.SelectedMove:
                Annotations.TranslateSelected(px - _dragAnchorPx, new Size(_frame.Width, _frame.Height));
                break;

            case DragMode.SelectedResize:
            {
                // Byte-for-byte the same corner/edge math the crop selection's own resize uses.
                var resized = ClampToFrame(SpanningSelectionMath.ApplyResize(_dragStartShapeRect, _activeHandle, px));
                Annotations.SetSelectedRect(
                    new Point(resized.Left, resized.Top), new Point(resized.Right, resized.Bottom));
                break;
            }

            case DragMode.SelectedEndpoint:
            {
                // Item 2: reposition just the dragged endpoint, clamped into the frame the same way
                // every other selected-shape drag is (SelectedMove/SelectedResize both clamp too).
                var clamped = new Point(
                    Math.Clamp(px.X, 0, _frame.Width), Math.Clamp(px.Y, 0, _frame.Height));
                Annotations.SetSelectedEndpoint(_dragEndpointIndex, clamped);
                break;
            }
        }

        // Loupe selection-border preview: gate strictly to an in-progress NewSelection drag past
        // the click threshold (_newSelectionPending false means _selectionPx has actually been
        // replaced by this drag - see the NewSelection case above). Deliberately computed here,
        // AFTER the switch, rather than folded into the MagnifierControl.Update(...) call earlier
        // in this method: SetSelection() above may have just replaced MagnifierControl.SelectionPx
        // with a stale-vs-this-frame or not-yet-set value depending on drag kind, and OnRender only
        // actually runs on a later render pass, so reading the flag here is always correct for the
        // frame about to render. Excludes Move/Resize (magnifier already hidden for those drags,
        // see IsMagnifierActive) and blur/pixelate placement (DragMode.None there) by construction.
        MagnifierControl.ShowSelectionPreview = _dragMode == DragMode.NewSelection && !_newSelectionPending;
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        switch (_dragMode)
        {
            case DragMode.NewSelection:
                if (_newSelectionPending)
                {
                    // Mouse never travelled far enough to become a drag: this is a plain click -
                    // per the round-2 spec this now cancels the whole snip (like Esc) and opens the
                    // standalone ColorPickerWindow with the clicked pixel's color, replacing the old
                    // inline click panel.
                    _newSelectionPending = false;
                    // A plain click opens the colour picker only when it is enabled (Settings). With
                    // the colour picker off, a plain click does nothing - no pick, and it does not
                    // drop the snip, so a mis-click can't open a picker or cancel the capture.
                    if (_liveSettings.ColorPickerEnabled)
                    {
                        TriggerColorPick(_dragAnchorPx, _dragAnchorDip);
                    }
                }
                else
                {
                    // Cross-monitor selection: the too-small-cancel rule must be judged against the
                    // TRUE selection (the shared virtual rect while spanning), not just this window's
                    // own local slice - a spanning selection whose slice on THIS monitor happens to
                    // be a couple of pixels wide (e.g. the drag ended right at the seam) is not "too
                    // small" overall. See OverlaySession.FinalizeNewSelectionDrag.
                    _onFinalizeNewSelection(this);
                }
                break;

            case DragMode.Resize:
            case DragMode.Move:
                if (_selectionPx is { } sel2)
                {
                    SetSelection(ClampToFrame(sel2.Normalized()));
                }
                break;

            case DragMode.SpanningResize:
            case DragMode.SpanningMove:
                // Cross-monitor selection: every mouse-move of this drag already redistributed its
                // candidate through _onSpanningCandidate (see OnPreviewMouseMove), which is also what
                // set every window's own _selectionPx as it went - there's no window-local rect left
                // to clamp here. Just apply the same "<2px on either axis = cancel" rule
                // FinalizeNewSelectionDrag already applies to a NewSelection drag's result (judged
                // against the true virtual size, not this window's own local slice).
                _onFinalizeNewSelection(this);
                break;

            case DragMode.Annotation:
                // A just-placed click-editable shape (Pixelate/Rectangle/Ellipse/Line/Arrow) is
                // auto-selected: its chrome (and handles, where applicable) appears right away
                // (so move/resize/wheel-adjust are discoverable without the Select tool), and the
                // wheel immediately adjusts THIS shape (block size / stroke width) rather than the
                // next one's.
                var committed = Annotations.EndShape();
                if (committed is not null && AnnotationLayer.IsClickEditableTool(committed.Tool))
                {
                    Annotations.Select(committed);
                }
                break;

            case DragMode.SelectedMove:
            case DragMode.SelectedResize:
            case DragMode.SelectedEndpoint:
                Annotations.EndDragSelected();
                break;

            case DragMode.ToolbarMove:
                // Nothing to finalize: the toolbar was repositioned live in OnPreviewMouseMove and
                // _manualToolbarLeft/Top already hold its resting spot. Deliberately NOT an area
                // drag, so the wasAreaDrag re-placement below won't run and snap it back.
                break;
        }

        bool wasAreaDrag = _dragMode is DragMode.NewSelection or DragMode.Move or DragMode.Resize
            or DragMode.SpanningResize or DragMode.SpanningMove;
        bool wasSelectedDrag = _dragMode is DragMode.SelectedMove or DragMode.SelectedResize or DragMode.SelectedEndpoint;
        _dragMode = DragMode.None;
        _activeHandle = SelectionHandle.None;
        if (wasSelectedDrag)
        {
            // Mirrors the NewSelection-drag re-evaluation below: the release point may now sit over
            // a different handle (or the plain body) than the one that was being dragged.
            UpdateToolCursor();
        }
        if (wasAreaDrag)
        {
            // The NewSelection/Move/Resize finalize branches above call SetSelection() while _dragMode
            // still holds the drag value (so UpdateToolbarPlacement's suppression check fired and kept
            // the toolbar hidden) - now that the drag has genuinely ended, re-run placement so the
            // toolbar (re)appears at the final rect. If the selection was cleared/invalid instead (e.g.
            // the click-to-pick path, or a too-small drag), _selectionPx is null and this just routes to
            // HideToolbar() as usual - never a spurious flash. Gated to area drags: an Annotation
            // mouse-up never hid the toolbar, and re-running ShowToolbar() there would rebuild the
            // palette panel after every single stroke for nothing.
            UpdateToolbarPlacement();
            // The release point of a NewSelection drag is, by construction, a corner of the fresh
            // selection - re-evaluate now so the cursor shows that handle's resize arrow immediately
            // instead of keeping the drag's crosshair until the next pointer jitter.
            UpdateToolCursor();
        }
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
        if (!IsMagnifierActive)
        {
            // The NewSelection-finalize path above calls SetSelection while _dragMode is still
            // NewSelection (so its own IsMagnifierActive check didn't hide it) - re-check now that
            // _dragMode has actually settled to None.
            MagnifierControl.Hide();
        }
    }

    private static bool RectContains(RectPhysical r, Point p)
    {
        var n = r.Normalized();
        return p.X >= n.Left && p.X <= n.Right && p.Y >= n.Top && p.Y <= n.Bottom;
    }

    private RectPhysical ClampToFrame(RectPhysical r)
    {
        var n = r.Normalized();
        int w = Math.Min(n.Width, _frame.Width);
        int h = Math.Min(n.Height, _frame.Height);
        int left = Math.Clamp(n.Left, 0, Math.Max(0, _frame.Width - w));
        int top = Math.Clamp(n.Top, 0, Math.Max(0, _frame.Height - h));
        return RectPhysical.FromSize(left, top, w, h);
    }

    /// <summary>True when the event source belongs to the toolbar's UI - including content hosted
    /// in a Popup (the size/font ComboBox dropdowns, right-click context menus). Popup content
    /// renders in its own PopupRoot visual tree, so a pure visual-parent walk never reaches the
    /// toolbar from a dropdown row and its clicks/scrolls fell through to the overlay's own
    /// select/draw/resize handlers. Each step prefers the LOGICAL parent (the link that bridges a
    /// popup's subtree back to the ComboBox/element that owns it) and falls back to the visual
    /// parent for template-generated elements that have no logical parent. A walk that dead-ends
    /// without reaching this window is popup chrome by definition (nothing inside the overlay's
    /// own tree dead-ends before the window), so it counts as toolbar UI too - that covers
    /// popup-rooted elements with no logical bridge, e.g. context-menu internals.</summary>
    private bool IsWithinToolbar(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (_toolbar is not null && ReferenceEquals(current, _toolbar))
            {
                return true;
            }
            if (ReferenceEquals(current, this))
            {
                return false; // reached the overlay window itself - a genuine overlay-surface event
            }
            current = (current as FrameworkElement)?.Parent
                ?? (current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current));
        }
        return source is not null; // dead-ended outside the window's tree: popup chrome
    }

    // ---------- Keyboard ----------

    /// <summary>Single handler for both Got/LostKeyboardFocus at the window level: the flag simply
    /// mirrors "the element gaining focus is a text input". Focus leaving the window entirely
    /// (NewFocus null / another HWND) lands here via LostKeyboardFocus and clears the flag.</summary>
    private void OnAnyKeyboardFocusChanged(object sender, KeyboardFocusChangedEventArgs e) =>
        _textInputFocused = e.NewFocus is System.Windows.Controls.Primitives.TextBoxBase;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl)
        {
            UpdateToolCursor(); // modifier-grab affordance - see the PreviewKeyUp twin
        }
        if (_textInputFocused && _activeTextEditor is null)
        {
            // A toolbar text input (the size ComboBox) holds focus: every key - Enter included -
            // must tunnel on to it rather than be treated as a session command; the ComboBox's own
            // Enter/Esc handling commits/reverts and hands focus back (ToolbarControl). The
            // annotation editor case stays with ProcessKeyCommand, whose first branch implements
            // its Esc/Enter semantics.
            return;
        }
        // Alt combinations arrive as Key.System; the low-level hook path already sees the real key.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (ProcessKeyCommand(key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    /// <summary>`key` automation command: one press or release through the same code a real key
    /// reaches. The grab cursor reads the live keyboard (Keyboard.Modifiers), so a fed Shift alone
    /// does not show it here. Returns whether a press was consumed and the cursor afterwards.</summary>
    internal (bool Handled, string Cursor) ProcessKeyForAutomation(Key key, ModifierKeys modifiers, bool up)
    {
        bool handled = false;
        if (_initialized)
        {
            if (key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl)
            {
                UpdateToolCursor();
            }
            handled = !up && ProcessKeyCommand(key, modifiers);
        }
        string name = Cursor?.ToString() ?? "";
        return (handled, Cursor is null ? "default" : name.Length == 0 ? "tool" : name);
    }

    /// <summary>`palette` automation command: opens a swatch's Replace colour dialog, as its
    /// right-click menu does. Posted, since the dialog is modal and would hold the pipe.</summary>
    internal string? OpenPaletteReplaceForAutomation(int index)
    {
        if (_toolbar is not { IsVisible: true })
        {
            return "no toolbar on this monitor (select first)";
        }
        if (index >= CurrentEffectivePalette().Count)
        {
            return $"no palette swatch {index}";
        }
        Dispatcher.BeginInvoke(new Action(() => OnPaletteReplaceRequested(index)));
        return null;
    }

    /// <summary>The single implementation of what each session key means, shared by two callers:
    /// this window's own WPF PreviewKeyDown (used whenever the overlay genuinely has OS focus) and
    /// SessionKeyboardHook's low-level keyboard hook (used unconditionally, since a background tray
    /// process cannot reliably steal foreground focus - see OverlayInputInterop.cs for the full
    /// root-cause writeup). Keeping one implementation guarantees the two paths can never disagree.
    /// Returns whether the key was consumed.</summary>
    internal bool ProcessKeyCommand(Key key, ModifierKeys modifiers)
    {
        if (_activeTextEditor is not null)
        {
            if (key == Key.Escape)
            {
                CancelActiveTextEditor();
                return true;
            }
            if (key == Key.Enter)
            {
                CommitActiveTextEditor();
                return true;
            }
            // Everything else (typing, Ctrl+C/paste within the box, etc.) must reach the real
            // focused TextBox through the normal WPF pipeline - not handled here, and the
            // low-level hook deliberately doesn't swallow these while text-editing either.
            return false;
        }

        // Feature B items 5/6: Delete/Back removes a selected annotation; Esc deselects it. Both are
        // a new stage strictly INNER than the session's CancelStage escalation below - an active
        // text edit (the only other local stage) was already consumed above, and this must run
        // before it so Esc never eats a whole snip-clear just because a leftover selection happened
        // to still be checked.
        if ((key == Key.Delete || key == Key.Back) && Annotations.SelectedShape is not null)
        {
            Annotations.DeleteSelected();
            return true;
        }
        if (key == Key.Escape && Annotations.SelectedShape is not null)
        {
            Annotations.Deselect();
            return true;
        }

        bool ctrl = (modifiers & ModifierKeys.Control) != 0;

        if (key == Key.Escape)
        {
            // The session's cross-monitor two-stage Esc (clear an in-progress snip on whichever
            // monitor holds it, else close the whole overlay) needs the session's view, so it
            // always escalates to CancelStage - an active text edit and a selected annotation (the
            // only other local Esc stages) were already consumed above.
            _onCommand(OverlayCommand.CancelStage);
            return true;
        }
        if (key == Key.Enter)
        {
            _onCommand(OverlayCommand.ConfirmPlain);
            return true;
        }
        if (ShortcutCommandFor(key, modifiers) is { } shortcut)
        {
            _onCommand(shortcut);
            return true;
        }
        if (ctrl && key == Key.S)
        {
            _onCommand(OverlayCommand.Save);
            return true;
        }
        bool shift = (modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && key == Key.Z)
        {
            if (shift)
            {
                Annotations.Redo(); // Ctrl+Shift+Z, the other common redo binding
            }
            else
            {
                Annotations.Undo();
            }
            return true;
        }
        if (ctrl && key == Key.Y)
        {
            Annotations.Redo();
            return true;
        }
        if (ctrl && key == Key.A)
        {
            // Select the whole monitor this window covers (like Snipping Tool's fullscreen mode,
            // but staying in the session so it can still be annotated/adjusted before Copy/Save).
            // Starting a new selection deselects any selected annotation, same as every other
            // new-gesture entry point (mouse-drag selection, switching to a drawing tool).
            Annotations.Deselect();
            _onSelectionStarted(this); // selection lives on exactly one monitor - clear the others
            // Through the session's distribute step, as `select` does, so a spanning selection's
            // shared rect is dropped too (a plain SetSelection left it behind for Copy/Save).
            _onSpanningCandidate(this, Monitor.BoundsPx, false);
            _onFinalizeNewSelection(this);
            return true;
        }

        // Arrow keys fine-tune an existing selection without touching the mouse: move by 1 px
        // (Shift: 10 px), or with Ctrl held resize by moving the right/bottom edge instead.
        // Only when a selection exists and no drag owns the rect - mid-drag arrows would fight
        // the mouse's SetSelection stream. A spanning selection moves as one virtual rect.
        if (key is Key.Left or Key.Right or Key.Up or Key.Down && _dragMode == DragMode.None
            && (_isSpanningSelection ? _spanningVirtualRectPx : _selectionPx) is { } arrowSel)
        {
            var dir = key switch
            {
                Key.Left => SelectionNudge.Direction.Left,
                Key.Right => SelectionNudge.Direction.Right,
                Key.Up => SelectionNudge.Direction.Up,
                _ => SelectionNudge.Direction.Down,
            };
            var a = SelectionNudge.Apply(
                new RoeSnip.Core.Capture.RectPhysical(arrowSel.Left, arrowSel.Top, arrowSel.Right, arrowSel.Bottom),
                dir, shift, resize: ctrl);
            var adjusted = new RectPhysical(a.Left, a.Top, a.Right, a.Bottom);
            if (_isSpanningSelection)
            {
                _onSpanningCandidate(this, adjusted, !ctrl); // a move slides, a resize clamps
                _onFinalizeNewSelection(this);
            }
            else
            {
                SetSelection(ClampToFrame(adjusted));
            }
            return true;
        }

        return false;
    }

    /// <summary>The rebindable Copy/Upload shortcut this key press is, if any (see
    /// RoeSnip.Core.Settings.OverlayShortcuts). Checked ahead of the fixed Ctrl shortcuts; the
    /// settings window never lets either binding land on one of those.</summary>
    private OverlayCommand? ShortcutCommandFor(Key key, ModifierKeys modifiers)
    {
        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        uint mods = 0;
        if ((modifiers & ModifierKeys.Alt) != 0) mods |= OverlayShortcuts.ModAlt;
        if ((modifiers & ModifierKeys.Control) != 0) mods |= OverlayShortcuts.ModControl;
        if ((modifiers & ModifierKeys.Shift) != 0) mods |= OverlayShortcuts.ModShift;
        if ((modifiers & ModifierKeys.Windows) != 0) mods |= OverlayShortcuts.ModWin;

        if (OverlayShortcuts.Matches(_liveSettings.CopyShortcutModifiers, _liveSettings.CopyShortcutVirtualKey, mods, vk))
        {
            return OverlayCommand.Copy;
        }
        if (OverlayShortcuts.Matches(_liveSettings.UploadShortcutModifiers, _liveSettings.UploadShortcutVirtualKey, mods, vk))
        {
            return OverlayCommand.Share;
        }
        return null;
    }

    /// <summary>Whether SessionKeyboardHook should claim this key as a session key.</summary>
    internal bool IsOverlayShortcut(Key key, ModifierKeys modifiers) => ShortcutCommandFor(key, modifiers) is not null;

    // ---------- Selection / toolbar / dim mask ----------

    private void SetSelection(RectPhysical? rect)
    {
        _selectionPx = rect;
        Adorner.SelectionPx = rect;
        // Mirror to the loupe too: single source of truth for every call site (plain NewSelection,
        // spanning distribute, Move, Resize, clear-to-null) - see docs/architecture.md "Overlay".
        // Whether it actually DRAWS is gated separately by MagnifierControl.ShowSelectionPreview,
        // set at the end of OnPreviewMouseMove.
        MagnifierControl.SelectionPx = rect;
        Adorner.InvalidateVisual();
        UpdateDimGeometry();
        UpdateToolbarPlacement();
        if (!IsMagnifierActive)
        {
            MagnifierControl.Hide();
        }
    }

    /// <summary>Clears this window's selection/annotations - called by OverlayController when a
    /// new drag starts on a different monitor (selection lives on exactly one monitor at a time).</summary>
    internal void ClearSelection()
    {
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            _newSelectionPending = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }
        CancelActiveTextEditor();
        Annotations.Clear();
        _toolbarManuallyPlaced = false; // a fresh selection re-anchors the toolbar to the selection
        SetSpanningLocalSelection(null, isSpanning: false, isPrimary: false, virtualRectForLabel: null);
    }

    /// <summary>Cross-monitor selection (multimon-selection): the per-window half of
    /// OverlaySession.OnSpanningCandidate's distribute step - sets THIS window's own local slice of
    /// the current selection (monitor-relative physical pixels, or null if the shared virtual rect
    /// doesn't intersect this monitor at all) and the two flags that change how it renders/behaves:
    /// <paramref name="isSpanning"/> (the OVERALL selection, not just this window's slice, touches
    /// >=2 monitors) and <paramref name="isPrimary"/> (this is the one window that owns the toolbar/
    /// interaction - the window whose drag produced the current candidate). Reuses the existing
    /// SetSelection pipeline verbatim (dim mask, adorner, toolbar placement) - a spanning selection's
    /// per-window rendering is the SAME code path as an ordinary one, just fed a different rect; see
    /// docs/architecture.md. <paramref name="dragInProgress"/> is true only when this
    /// call came from OnSpanningCandidate mid-drag (every other call site is a "drag has ended /
    /// selection cleared" moment) - see _suppressToolbarForSpanningDrag's own doc comment for why a
    /// non-owner window needs this to suppress its toolbar too.</summary>
    internal void SetSpanningLocalSelection(
        RectPhysical? monitorRelativeRect, bool isSpanning, bool isPrimary, RectPhysical? virtualRectForLabel,
        SelectionEdges realEdges = SelectionEdges.All, bool dragInProgress = false)
    {
        // Every mouse move of a drag lands here on EVERY window (OnSpanningCandidate); a window
        // whose slice did not change (the other monitors) must not invalidate or rebuild the dim.
        bool unchanged = _selectionPx == monitorRelativeRect
            && _isSpanningSelection == isSpanning && _isSpanningPrimary == isPrimary
            && _spanningVirtualRectPx == virtualRectForLabel
            && _suppressToolbarForSpanningDrag == dragInProgress
            && Adorner.RealEdges == (isSpanning ? realEdges : SelectionEdges.All);
        _isSpanningSelection = isSpanning;
        _isSpanningPrimary = isPrimary;
        _spanningVirtualRectPx = virtualRectForLabel;
        _suppressToolbarForSpanningDrag = dragInProgress;
        Adorner.RealEdges = isSpanning ? realEdges : SelectionEdges.All;
        Adorner.SuppressBadge = isSpanning && !isPrimary;
        Adorner.OverrideSizeLabel = isSpanning && isPrimary && virtualRectForLabel is { } v
            ? string.Create(CultureInfo.InvariantCulture, $"{v.Width} x {v.Height}")
            : null;
        if (unchanged)
        {
            return;
        }
        if (isSpanning)
        {
            // Belt-and-braces (the toolbar already hides every drawing tool while spanning - see
            // ShowToolbar): no annotation shape can exist to select/edit on a spanning selection, so
            // there is nothing for the stitcher (RenderSpanningSelection) to burn in.
            _currentTool = AnnotationTool.None;
            Annotations.Deselect();
        }
        SetSelection(monitorRelativeRect);
    }

    /// <summary>Cross-monitor selection: called by OverlaySession on EVERY window once
    /// FinalizeNewSelectionDrag has settled a NewSelection/SpanningResize/SpanningMove drag for
    /// good (mouse-up, or the `select` automation command) - the counterpart to the
    /// dragInProgress:true SetSpanningLocalSelection calls that ran on every mouse-move of that
    /// drag. Only the drag-owning window gets its own belt-and-braces re-placement from
    /// OnPreviewMouseLeftButtonUp once _dragMode settles back to None; every OTHER window that took
    /// part in the distribute step (see _suppressToolbarForSpanningDrag) has no such hook of its
    /// own, so this is what lets a non-owner monitor's toolbar re-appear (or correctly stay hidden)
    /// once the drag is truly over instead of staying suppressed forever.</summary>
    internal void NotifySpanningDragEnded()
    {
        if (_suppressToolbarForSpanningDrag)
        {
            _suppressToolbarForSpanningDrag = false;
            UpdateToolbarPlacement();
        }
    }


    private void UpdateDimGeometry()
    {
        double w = ActualWidth > 0 ? ActualWidth : _frame.Width / Math.Max(_scaleX, 1e-6);
        double h = ActualHeight > 0 ? ActualHeight : _frame.Height / Math.Max(_scaleY, 1e-6);
        var outer = new Rect(0, 0, w, h);
        var hole = Rect.Empty; // adds nothing to the even-odd fill
        if (_selectionPx is { } sel)
        {
            var n = sel.Normalized();
            hole = new Rect(n.Left / _scaleX, n.Top / _scaleY, n.Width / _scaleX, n.Height / _scaleY);
        }

        if (DimPath.Data is not null && outer == _dimOuterDip && hole == _dimHoleDip)
        {
            return;
        }
        _dimOuterDip = outer;
        _dimHoleDip = hole;
        // Even-odd of two rects = the dim with a hole, without a boolean geometry op per move.
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry(outer));
        if (!hole.IsEmpty)
        {
            group.Children.Add(new RectangleGeometry(hole));
        }
        DimPath.Data = group;
    }

    private Rect _dimOuterDip;
    private Rect _dimHoleDip;

    private void UpdateToolbarPlacement()
    {
        if (_selectionPx is not { } sel)
        {
            HideToolbar();
            return;
        }

        // Cross-monitor selection: only the PRIMARY window of a spanning selection ever shows a
        // toolbar - a secondary window's own local slice is real selection state (for rendering/
        // hit-testing) but never gets its own toolbar instance. See docs/architecture.md.
        if (_isSpanningSelection && !_isSpanningPrimary)
        {
            HideToolbar();
            return;
        }

        // Suppress the toolbar for the duration of a drag that creates/moves/resizes the selection
        // area - SetSelection() runs on every mouse-move of such a drag, and showing the toolbar mid
        // -drag (then having it slide around under the cursor as the rect changes) is the bug this
        // guards against. Deliberately NOT HideToolbar(): that's the "selection cleared" teardown
        // (resets _currentTool + the toolbar's checked-tool state) - here the toolbar instance and
        // _currentTool must survive untouched, just visually collapsed until the drag ends (see the
        // extra UpdateToolbarPlacement() call in OnPreviewMouseLeftButtonUp once _dragMode settles
        // back to None). Annotation drags are deliberately excluded: they draw inside the selection
        // rather than changing it, so the toolbar should stay put. _dragMode alone only catches the
        // window that OWNS the drag (has mouse capture) - a SpanningResize/SpanningMove candidate is
        // redistributed to every OTHER window too (see OnSpanningCandidate), and one of those can
        // pick up a non-null local slice while its own _dragMode is still None; that window needs
        // _suppressToolbarForSpanningDrag (see its own doc comment) to stay suppressed too.
        if (_dragMode is DragMode.NewSelection or DragMode.Move or DragMode.Resize
            or DragMode.SpanningResize or DragMode.SpanningMove
            || _suppressToolbarForSpanningDrag)
        {
            if (_toolbar is not null)
            {
                _toolbar.Visibility = Visibility.Collapsed;
            }
            return;
        }

        ShowToolbar();
        if (_toolbar is not { } toolbar)
        {
            return;
        }

        double toolbarWidth = toolbar.ActualWidth;
        double toolbarHeight = toolbar.ActualHeight;
        if (toolbarWidth <= 0 || toolbarHeight <= 0)
        {
            // First-ever placement: ActualWidth/Height are still 0 because ShowToolbar() just
            // added the control to the tree and WPF layout hasn't run yet. Force a measure pass
            // so the clamp below uses the toolbar's real (palette-dependent) size instead of a
            // guess that can be narrower than the actual toolbar, which let it clip off-screen.
            toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            toolbarWidth = toolbar.DesiredSize.Width > 0 ? toolbar.DesiredSize.Width : 500.0;
            toolbarHeight = toolbar.DesiredSize.Height > 0 ? toolbar.DesiredSize.Height : 84.0;
        }

        double x, y;
        if (_toolbarManuallyPlaced)
        {
            // The user dragged the toolbar to a spot of their own (DragMode.ToolbarMove): keep it
            // there across selection resizes/nudges instead of re-anchoring to the selection. Still
            // runs through the same final clamp below so a later window/monitor change can't strand
            // it off-screen. Reset when the selection is cleared or a new selection drag begins.
            x = _manualToolbarLeft;
            y = _manualToolbarTop;
        }
        else
        {
            var n = sel.Normalized();
            x = n.Left / _scaleX;
            y = n.Bottom / _scaleY + 8.0;

            if (ActualHeight > 0 && y + toolbarHeight > ActualHeight)
            {
                y = n.Top / _scaleY - toolbarHeight - 8.0; // flip above if it would go off the bottom
            }
            if (ActualWidth > 0 && x + toolbarWidth > ActualWidth)
            {
                x = ActualWidth - toolbarWidth;
            }
        }

        // Final clamp: guarantee the panel is fully within the window bounds regardless of what
        // the flip/slide above produced. A full-monitor or edge-touching selection can leave no
        // room outside the selection in either axis, in which case the panel ends up overlapping
        // the selection rather than being pushed partly off-screen.
        if (ActualWidth > 0)
        {
            x = Math.Clamp(x, 0, Math.Max(0, ActualWidth - toolbarWidth));
        }
        if (ActualHeight > 0)
        {
            y = Math.Clamp(y, 0, Math.Max(0, ActualHeight - toolbarHeight));
        }

        Canvas.SetLeft(toolbar, x);
        Canvas.SetTop(toolbar, y);
    }

    private void ShowToolbar()
    {
        if (_toolbar is null)
        {
            _toolbar = new ToolbarControl();
            _toolbar.ToolSelected += tool =>
            {
                // Commit any still-open inline text editor FIRST, before evaluating the tool-scoped
                // deselect check below. A toolbar tool click never routes through the canvas's own
                // commit-on-click (OnPreviewMouseLeftButtonDown), so without this an editor left open
                // across a tool switch has nothing selected yet at switch time (the mismatch check is
                // a no-op against a null SelectedShape) and only gets auto-selected LATER when it
                // finally commits (Enter, or a canvas click) - by which point this handler has already
                // run and can't re-check it, leaking a tool-mismatched selection (S4 violation; e.g.
                // Delete would silently remove the text with a totally different tool's icon showing
                // as active). Committing here means the mismatch check that follows always sees the
                // FINAL post-commit selection.
                CommitActiveTextEditor();
                _currentTool = tool;
                // Item 4 (second editing round): selection is tool-scoped - switching to a
                // DIFFERENT drawing tool than the currently selected shape's own kind must drop
                // that selection (chrome/handles disappear, nothing stays grabbable), e.g. picking
                // Rectangle must not leave a selected Pixelate's handles live. Switching TO the
                // Select tool (None) is exempt - that's the tool selections are FOR, so it always
                // keeps whatever is selected. Deselect() commits any pending wheel gesture first
                // (CommitPendingDrag), so a mid-resize wheel tweak is never silently dropped by a
                // tool switch.
                if (tool != AnnotationTool.None
                    && Annotations.SelectedShape is { } selected && selected.Tool != tool)
                {
                    Annotations.Deselect();
                }
                UpdateToolCursor();
                // The text-style group appears/disappears with the Text tool, changing the
                // toolbar's width - re-clamp its placement once the new layout has measured
                // (ActualWidth is stale until then), so it can't hang off the screen edge.
                Dispatcher.BeginInvoke(new Action(UpdateToolbarPlacement),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            };
            _toolbar.ColorSelected += color => { _currentColor = color; UpdateToolCursor(); };
            _toolbar.StrokeWidthSelected += width => { _currentStrokeWidth = width; UpdateToolCursor(); };
            _toolbar.UndoClicked += () => Annotations.Undo();
            _toolbar.RedoClicked += () => Annotations.Redo();
            // Keeps Undo/Redo grayed exactly when they'd be no-ops, whatever mutated the history
            // (toolbar clicks, Ctrl+Z/Y via either keyboard path, ClearSelection).
            Annotations.HistoryChanged += () =>
                _toolbar?.SetHistoryState(Annotations.CanUndo, Annotations.CanRedo);
            _toolbar.CopyClicked += () => _onCommand(OverlayCommand.Copy);
            _toolbar.SaveClicked += () => _onCommand(OverlayCommand.Save);
            _toolbar.SaveHdrClicked += () => _onCommand(OverlayCommand.SaveHdr);
            _toolbar.RecordMp4Clicked += () => _onCommand(OverlayCommand.RecordMp4);
            _toolbar.RecordGifClicked += () => _onCommand(OverlayCommand.RecordGif);
            // Sharing/* subsystem: plain click is the default-provider upload, routed through
            // OverlayCommand.Share (payload-free, like every other command here). The dropdown's
            // per-provider picker needs a payload the enum can't carry, so it goes through its own
            // dedicated _onShareToProvider callback instead - same reason onColorPicked bypasses
            // OverlayCommand entirely. ManageProvidersRequested (raised only when the menu would
            // otherwise be empty - see ToolbarControl.SetShareProviders) has no reachable "open
            // Settings" entry point from inside an overlay session, so it is deliberately left
            // unwired: ToolbarControl now disables the chevron itself whenever there are zero
            // providers, which is exactly the case that would have raised this event, so it can
            // never fire from a live click - no clickable-but-dead UI results.
            _toolbar.ShareClicked += () => _onCommand(OverlayCommand.Share);
            _toolbar.ShareToProviderRequested += providerId => _onShareToProvider(providerId);
            // The toolbar's X button always closes the whole overlay outright - deliberately NOT
            // the staged CancelStage semantics Esc has.
            _toolbar.CancelClicked += () => _onCommand(OverlayCommand.Cancel);

            // Text-style group (item 4): live-applies to new annotations and to an in-progress edit.
            _toolbar.FontSizeSelected += size => SetTextFontSize(size, showIndicator: false);
            _toolbar.BoldToggled += bold =>
            {
                _textBold = bold;
                if (_activeTextEditor is not null)
                {
                    _activeTextEditor.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
                }
            };
            _toolbar.ItalicToggled += italic =>
            {
                _textItalic = italic;
                if (_activeTextEditor is not null)
                {
                    _activeTextEditor.FontStyle = italic ? FontStyles.Italic : FontStyles.Normal;
                }
            };
            _toolbar.FontFamilySelected += family =>
            {
                _textFontFamily = family;
                if (_activeTextEditor is not null)
                {
                    _activeTextEditor.FontFamily = new FontFamily(family);
                }
            };

            // Palette editing: each swatch's right-click menu recolors it in place. All mutations
            // persist immediately via SettingsStore.
            _toolbar.PaletteReplaceRequested += OnPaletteReplaceRequested;

            OverlayCanvas.Children.Add(_toolbar);
            // Keep the zoom loupe ABOVE the toolbar (it is added after the Magnifier, so it would
            // otherwise cover the loupe) - the loupe must stay visible, not hide behind the toolbar.
            System.Windows.Controls.Panel.SetZIndex(MagnifierControl, 1);
        }

        _toolbar.InitializeTextStyle(_textFontFamily, _textFontSize, _textBold, _textItalic);
        RefreshToolbarPalette();
        _toolbar.SetStrokeWidth(_currentStrokeWidth);
        _toolbar.SetHistoryState(Annotations.CanUndo, Annotations.CanRedo);
        // Sharing/* subsystem (doc fix, senior review): re-populated on every show (not just once)
        // - but the real reason is POOLED-WINDOW REUSE (OverlayWindowPool/Initialize), not a live
        // mid-session settings refresh. _liveSettings is a snapshot taken once, either at this
        // window's construction or the last in-session edit IT made (palette/audio toggles) - it is
        // never re-read from disk while the overlay stays open, so a share provider added or removed
        // via the tray's separate Settings window WHILE this overlay is up will NOT be reflected
        // here until the next capture starts a fresh session. What re-running this call on every
        // show DOES guarantee is that a window claimed from OverlayWindowPool (built and first-
        // rendered against an earlier session's settings, or none at all) picks up THIS session's
        // own settings instead of stale pool-build-time ones. OverlaySession.ShareCurrentSelection/
        // ShareToSpecificProvider (Overlay/OverlayController.cs) resolve the actual upload target
        // from this exact same _liveSettings (via the LiveSettings property below), not the
        // session's own separately-snapshotted _settings field, so the dropdown's own choices can
        // never disagree with what a click actually uploads to - even though neither one is disk-
        // fresh mid-session (contrast RecordingController.RequestShare's Reviewing-state Share
        // button, which deliberately DOES do a fresh SettingsStore.Load() on every click - see that
        // method's own doc comment for why a resumable in-progress take needs that guarantee and a
        // still-open overlay selection does not). Only ENABLED configs are offered - a built-in the
        // user has never filled in a credential for is seeded disabled
        // (ShareProviderCatalog.DefaultConfigFor) and must not appear as a clickable-but-broken
        // picker entry.
        _toolbar.SetShortcutHints(
            SettingsWindow.DescribeHotkey(_liveSettings.CopyShortcutModifiers, _liveSettings.CopyShortcutVirtualKey),
            SettingsWindow.DescribeHotkey(_liveSettings.UploadShortcutModifiers, _liveSettings.UploadShortcutVirtualKey));
        _toolbar.SetShareProviders(
            RoeSnip.Core.Sharing.ShareManager.EffectiveConfigs(_liveSettings.ShareProviders)
                .Where(c => c.Enabled)
                .Select(c => (c.Id, c.DisplayName))
                .ToList(),
            _liveSettings.DefaultShareProviderId);
        // Cross-monitor selection: re-evaluated on every show, not just once, so a reused toolbar
        // instance can never show stale drawing tools/Record after a spanning<->single-monitor
        // transition (a fresh drag replacing a spanning selection with a same-monitor one, or vice
        // versa) on the same session.
        _toolbar.SetSpanningMode(_isSpanningSelection);
        _toolbar.Visibility = Visibility.Visible;
    }

    /// <summary>Pushes the current effective palette (persisted PaletteColors, or the migration
    /// seed of defaults + legacy CustomColors on a pre-round-5 settings file) into the toolbar,
    /// first snapping <see cref="_currentColor"/> onto the palette if it isn't in it - the checked
    /// swatch must never lie about the actual draw color.</summary>
    private void RefreshToolbarPalette()
    {
        var palette = SwatchPalette.EffectivePalette(_liveSettings.PaletteColors, _liveSettings.CustomColors);
        if (palette.Count > 0 && !PaletteContains(palette, _currentColor) && TryParseHex(palette[0]) is { } first)
        {
            _currentColor = first;
            UpdateToolCursor();
        }
        _toolbar?.SetPaletteColors(palette, _currentColor);
    }

    private static bool PaletteContains(IReadOnlyList<string> palette, Color color)
    {
        string hex = ColorFormatting.HexWithHash(color.R, color.G, color.B);
        foreach (var entry in palette)
        {
            if (string.Equals(entry, hex, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void HideToolbar()
    {
        if (_toolbar is not null)
        {
            _toolbar.Visibility = Visibility.Collapsed;
            // Keep the visible checked state in sync with _currentTool being reset below - the
            // toolbar instance is reused the next time a selection is made.
            _toolbar.ResetToolSelection();
        }
        _currentTool = AnnotationTool.None;
        UpdateToolCursor();
    }

    /// <summary>Tool-indicating cursor (item 1, UX round 3): every drawing tool gets a small custom
    /// cursor rendered from the current tool/color/strokeWidth via <see cref="ToolCursorCache"/>.
    /// Called on every change to tool, color, or stroke width - including scroll-wheel width changes
    /// - so a toolbar click back to the Select tool lands here too.
    /// For the Select tool (AnnotationTool.None), the cursor instead reflects what's currently under
    /// (or being dragged from) the cursor - grab hand over the selection body, a directional resize
    /// cursor over a handle, crosshair everywhere else including a NewSelection drag - via
    /// <see cref="CursorForHandle"/>. Re-hit-tests the live mouse position (via Mouse.GetPosition)
    /// rather than assuming nothing is hovered, since this can run right after a toolbar click with
    /// no intervening mouse-move. Pick-only mode has no selection/handle concept at all, so it always
    /// keeps the plain crosshair.</summary>
    private void UpdateToolCursor()
    {
        if (_currentTool != AnnotationTool.None)
        {
            // Every drawing tool: an already-placed shape of THAT SAME TOOL is click-editable (see
            // the editsExistingShape branch in OnPreviewMouseLeftButtonDown and HitEditableForTool),
            // so the cursor must advertise that instead of showing the draw-a-new-one brush over it -
            // hidden affordances aren't affordances. Same hand/arrow/SizeAll vocabulary as the Select
            // tool. Shapes of a different tool are not editable here, so they get no Hand cursor.
            if (!_pickOnlyMode)
            {
                if (_dragMode == DragMode.SelectedMove)
                {
                    Cursor = Cursors.Hand;
                    return;
                }
                if (_dragMode == DragMode.SelectedResize)
                {
                    Cursor = CursorForHandle(_activeHandle);
                    return;
                }
                if (_dragMode == DragMode.SelectedEndpoint)
                {
                    Cursor = CursorForSegmentEndpoint(Annotations.SelectedShape);
                    return;
                }
                if (_dragMode == DragMode.None)
                {
                    var hoverPx = ToPhysical(Mouse.GetPosition(this));
                    var hoverHandle = Annotations.HitTestSelectedHandle(hoverPx);
                    if (hoverHandle != SelectionHandle.None)
                    {
                        Cursor = CursorForHandle(hoverHandle);
                        return;
                    }
                    if (Annotations.HitTestSelectedEndpoint(hoverPx) >= 0)
                    {
                        Cursor = CursorForSegmentEndpoint(Annotations.SelectedShape);
                        return;
                    }
                    if (HitEditableForTool(hoverPx, interiorGrab: IsGrabModifierHeld) is not null)
                    {
                        Cursor = Cursors.Hand;
                        return;
                    }
                }
            }
            if (_currentTool == AnnotationTool.Pixelate)
            {
                // The blur/pixelate tool drags out a region like the area selector, so its cursor is
                // a fixed crosshair - NOT the brush circle whose diameter tracks the size. Scrolling
                // the block size must not grow or shrink the crosshair (user-reported).
                Cursor = Cursors.Cross;
                return;
            }
            Cursor = _toolCursorCache.GetOrCreate(_currentTool, _currentColor, _currentStrokeWidth);
            return;
        }

        if (_pickOnlyMode)
        {
            Cursor = Cursors.Cross;
            return;
        }

        Cursor = _dragMode switch
        {
            DragMode.Move => Cursors.Hand,
            DragMode.Resize => CursorForHandle(_activeHandle),
            DragMode.NewSelection => Cursors.Cross,
            DragMode.SpanningMove => Cursors.Hand,
            DragMode.SpanningResize => CursorForHandle(_activeHandle),
            DragMode.SelectedMove => Cursors.Hand,
            DragMode.SelectedResize => CursorForHandle(_activeHandle),
            DragMode.SelectedEndpoint => CursorForSegmentEndpoint(Annotations.SelectedShape),
            _ => CursorForHover(ToPhysical(Mouse.GetPosition(this))),
        };
    }

    /// <summary>Directional resize cursor for a Line/Arrow endpoint, chosen by the segment's own
    /// angle - dragging an endpoint stretches ALONG the segment, so the pointer should say
    /// "resize this way" (a diagonal double-arrow on a diagonal line, WE/NS near the axes), not
    /// SizeAll's four-way move arrows, which read as "move the whole thing" - the grabbing hand
    /// already means that. Buckets at ~22.5 deg off each axis (tan 67.5 deg ~= 2.414); screen Y grows
    /// downward, so same-sign dx/dy is the NW-SE diagonal.</summary>
    private static Cursor CursorForSegmentEndpoint(AnnotationShape? shape)
    {
        if (shape is null || shape.PointsPx.Count < 2)
        {
            return Cursors.SizeNWSE;
        }
        var d = shape.PointsPx[1] - shape.PointsPx[0];
        double adx = Math.Abs(d.X), ady = Math.Abs(d.Y);
        if (adx >= ady * 2.414)
        {
            return Cursors.SizeWE;
        }
        if (ady >= adx * 2.414)
        {
            return Cursors.SizeNS;
        }
        return (d.X > 0) == (d.Y > 0) ? Cursors.SizeNWSE : Cursors.SizeNESW;
    }

    /// <summary>Maps a selection hit-test result to the matching WPF cursor for the Select tool:
    /// Hand over the body (grabbable/movable), the directional resize cursor over each handle, and
    /// Cross for None (no handle under the point, or nothing to hit-test at all).</summary>
    private static Cursor CursorForHandle(SelectionHandle handle) => handle switch
    {
        SelectionHandle.Body => Cursors.Hand,
        SelectionHandle.TopLeft or SelectionHandle.BottomRight => Cursors.SizeNWSE,
        SelectionHandle.TopRight or SelectionHandle.BottomLeft => Cursors.SizeNESW,
        SelectionHandle.Top or SelectionHandle.Bottom => Cursors.SizeNS,
        SelectionHandle.Left or SelectionHandle.Right => Cursors.SizeWE,
        _ => Cursors.Cross,
    };

    /// <summary>Static (non-drag) Select-tool hover cursor - mirrors the click priority in
    /// OnPreviewMouseLeftButtonDown (item 8): the selected annotation's own handles/endpoints beat
    /// the crop selection's handles, which beat hovering an editable annotation body (Hand - item
    /// "hovering an editable annotation body -> Hand"), which beat the crop's own body/handle
    /// mapping.</summary>
    private Cursor CursorForHover(Point px)
    {
        if (Annotations.SelectedShape is not null)
        {
            var selectedHandle = Annotations.HitTestSelectedHandle(px);
            if (selectedHandle != SelectionHandle.None)
            {
                return CursorForHandle(selectedHandle);
            }
            // Item 2: Line/Arrow's endpoint handles - a directional resize pointer along the
            // segment's own angle, distinct from the plain Hand a body hover gets a few lines
            // below (an endpoint drag stretches the segment; the hand means "move the whole thing").
            if (Annotations.HitTestSelectedEndpoint(px) >= 0)
            {
                return CursorForSegmentEndpoint(Annotations.SelectedShape);
            }
        }

        var cropHandle = Adorner.HitTestHandle(px);
        if (cropHandle != SelectionHandle.None && cropHandle != SelectionHandle.Body)
        {
            return CursorForHandle(cropHandle);
        }

        if (HitEditableForTool(px, interiorGrab: IsGrabModifierHeld) is not null)
        {
            return Cursors.Hand;
        }

        return CursorForHandle(cropHandle); // Body -> Hand, None -> Cross
    }

    /// <summary>True while Shift or Ctrl is down - the modifier-grab chord (see the mouse-down
    /// branch): a click grabs the drawn object under the cursor, hit-testing outline interiors
    /// too, regardless of the active tool.</summary>
    private static bool IsGrabModifierHeld =>
        (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;

    // ---------- Click-to-pick: standalone ColorPickerWindow (replaces the old inline click panel) ----------

    /// <summary>A plain click (normal mode) or any click (pick-only mode) samples the clicked
    /// pixel's color from the tone-mapped preview (what the user sees) and its HDR nits value from
    /// the raw FP16 CapturedFrame, auto-copies the hex to the clipboard (existing behavior, kept),
    /// hands the snapshot up to OverlayController's standalone ColorPickerWindow singleton, and
    /// cancels this session - the whole overlay closes, exactly like Esc. The Cancel is dispatched
    /// via BeginInvoke rather than called inline: Cancel synchronously closes every window in the
    /// session (including this one, from inside its own mouse-event handler), and deferring it to
    /// the next dispatcher cycle avoids touching a window that's already mid-teardown.</summary>
    private void TriggerColorPick(Point clickPx, Point clickDip)
    {
        int sx = Math.Clamp((int)clickPx.X, 0, _preview.Width - 1);
        int sy = Math.Clamp((int)clickPx.Y, 0, _preview.Height - 1);
        int o = sy * _preview.Stride + sx * 4;
        byte b = _preview.Pixels[o];
        byte g = _preview.Pixels[o + 1];
        byte r = _preview.Pixels[o + 2];
        double nits = _frame.ReadPixelNits(
            Math.Clamp(sx, 0, _frame.Width - 1),
            Math.Clamp(sy, 0, _frame.Height - 1));

        TryCopyTextToClipboard(string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}"));

        var screenPx = new Point(_frame.Monitor.BoundsPx.Left + clickPx.X, _frame.Monitor.BoundsPx.Top + clickPx.Y);
        var info = new PickedColorInfo(r, g, b, nits, screenPx, _frame.Monitor.DpiX, _frame.Monitor.DpiY);
        _onColorPicked(info);

        Dispatcher.BeginInvoke(new Action(() => _onCommand(OverlayCommand.Cancel)));
    }

    private static bool TryCopyTextToClipboard(string text)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            return true;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Clipboard transiently locked by another process - the panel reports the failure;
            // color inspection is a convenience, never worth crashing the overlay over.
            return false;
        }
    }

    // ---------- Inline text annotation ----------

    /// <summary>Feature B item 4: double-click on a placed Text annotation (Select tool) reopens
    /// this SAME inline editor at the shape's own position, prefilled with its text/styling - reuses
    /// BeginTextEditor's machinery wholesale rather than a second editor implementation. The original
    /// shape is suppressed from AnnotationLayer's normal render for the duration (see
    /// SuppressedFromRender) so the floating editor doesn't show doubled text.</summary>
    private void BeginTextReEdit(AnnotationShape shape, Point clickDip)
    {
        var originPx = shape.PointsPx[0];
        var originDip = new Point(originPx.X / _scaleX, originPx.Y / _scaleY);
        BeginTextEditor(originPx, originDip, shape);
    }

    private void BeginTextEditor(Point originPx, Point originDip, AnnotationShape? editingExisting = null)
    {
        CommitActiveTextEditor();
        MagnifierControl.Hide(); // item 1a: text placement is a drag-start-equivalent state entry

        _textEditReplacing = editingExisting;
        if (editingExisting is not null)
        {
            Annotations.SuppressedFromRender = editingExisting;
            Annotations.InvalidateVisual();
        }

        var editColor = editingExisting?.StrokeColor ?? _currentColor;
        var editor = new TextBox
        {
            MinWidth = 140,
            FontSize = editingExisting?.StrokeWidthPx ?? _textFontSize,
            FontFamily = new FontFamily(editingExisting?.TextFontFamily ?? _textFontFamily),
            FontWeight = (editingExisting?.TextBold ?? _textBold) ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = (editingExisting?.TextItalic ?? _textItalic) ? FontStyles.Italic : FontStyles.Normal,
            Foreground = new SolidColorBrush(editColor),
            Background = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(editColor),
            BorderThickness = new Thickness(1),
            AcceptsReturn = false,
            AcceptsTab = false,
            Text = editingExisting?.Text ?? string.Empty,
        };
        if (editingExisting is not null)
        {
            editor.CaretIndex = editor.Text.Length; // reopen with the caret at the end, not a full re-type
        }

        _activeTextEditor = editor;
        _activeTextEditorOriginPx = originPx;
        Canvas.SetLeft(editor, originDip.X);
        Canvas.SetTop(editor, originDip.Y);
        OverlayCanvas.Children.Add(editor);

        // The session hook consults this from its own (non-dispatcher) thread to decide whether
        // the normal WPF pipeline can be trusted with keys, so track it via focus events into a
        // volatile flag rather than reading Keyboard.FocusedElement cross-thread.
        editor.GotKeyboardFocus += (_, _) => _textEditorHasKeyboardFocus = true;
        editor.LostKeyboardFocus += (_, _) => _textEditorHasKeyboardFocus = false;

        editor.Focus();
        Keyboard.Focus(editor);

        // Reliability layer (b, item 3a of UX round 3): best-effort - a background tray process may
        // not hold the actual OS foreground grant (see OverlayInputInterop.cs), which normally
        // doesn't matter because the session-scoped WH_KEYBOARD_LL hook (layer a) handles
        // Esc/Enter/Ctrl+C/Ctrl+S/Ctrl+Z regardless of focus. Typing into this TextBox (and IME
        // composition) is different: it needs *real* keyboard/text-services focus, which the hook
        // deliberately does not fake there. So try hard via the full three-tier activation ladder -
        // but never let a failure be fatal: if every tier fails, TextEditKeyForwarder (item 3b, the
        // session hook's guaranteed fallback tier) still guarantees typing is never dead.
        ForegroundActivator.Activate(this, "text-edit");

        // Re-assert WPF keyboard focus AFTER the activation ladder settles: focus set before a
        // window becomes active can be lost during activation, which leaves keys routing to the
        // window instead of the editor even though everything "succeeded".
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (ReferenceEquals(_activeTextEditor, editor))
            {
                editor.Focus();
                Keyboard.Focus(editor);
            }
        }));
    }

    private void CommitActiveTextEditor()
    {
        if (_activeTextEditor is not { } editor)
        {
            return;
        }

        string text = editor.Text;
        double fontSize = editor.FontSize;
        var replacing = _textEditReplacing;
        OverlayCanvas.Children.Remove(editor);
        _activeTextEditor = null;
        _textEditReplacing = null;
        _textEditorHasKeyboardFocus = false;
        Annotations.SuppressedFromRender = null;

        if (replacing is not null)
        {
            // Feature B item 4: a re-edit commit REPLACES the original shape, never adds a new one -
            // an empty result is treated exactly like the new-text path's degenerate-text guard
            // below (silently no-op, leaving the original untouched) rather than deleting it; the
            // user asked to edit the text, not to remove the annotation.
            if (!string.IsNullOrWhiteSpace(text))
            {
                var replacement = new AnnotationShape
                {
                    Tool = AnnotationTool.Text,
                    StrokeColor = ((SolidColorBrush)editor.Foreground).Color,
                    StrokeWidthPx = fontSize,
                    Text = text,
                    TextFontFamily = editor.FontFamily.Source,
                    TextBold = editor.FontWeight == FontWeights.Bold,
                    TextItalic = editor.FontStyle == FontStyles.Italic,
                };
                replacement.PointsPx.Add(_activeTextEditorOriginPx);
                Annotations.ReplaceShape(replacing, replacement);
            }
            else
            {
                Annotations.InvalidateVisual(); // un-suppress the original so it renders again
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            // Item 1 (second editing round): auto-select the newly committed text exactly like a
            // just-placed Pixelate/Rectangle/etc - its chrome shows up immediately so it reads as
            // grabbable/editable like every other kind, without a trip through the Select tool.
            var committed = Annotations.CommitText(
                _activeTextEditorOriginPx, text, _currentColor, fontSize, _textFontFamily, _textBold, _textItalic);
            if (committed is not null)
            {
                Annotations.Select(committed);
            }
        }
    }

    private void CancelActiveTextEditor()
    {
        if (_activeTextEditor is not { } editor)
        {
            return;
        }
        OverlayCanvas.Children.Remove(editor);
        _activeTextEditor = null;
        _textEditReplacing = null;
        _textEditorHasKeyboardFocus = false;
        if (Annotations.SuppressedFromRender is not null)
        {
            Annotations.SuppressedFromRender = null;
            Annotations.InvalidateVisual();
        }
    }

    // ---------- Scroll-wheel sizing (item 3) ----------

    /// <summary>A live text editor (new placement OR a re-edit) owns the wheel first, ahead of
    /// everything else: it's the visible source of truth for the font the user sees, so the wheel
    /// must drive IT directly (SetTextFontSize, which live-updates the TextBox) rather than the
    /// selected shape underneath it - which, during a re-edit, is render-suppressed (see
    /// AnnotationLayer.SuppressedFromRender), so mutating its font instead would silently desync it
    /// from what's actually on screen. Otherwise: a selected rect-resizable/segment/text shape owns
    /// it - under the Select tool AND under the shape's own drawing tool (a just-placed shape is
    /// auto-selected, so "place, then scroll to tune it" works in one flow): Pixelate scrolls its
    /// mosaic block size, Rectangle/Ellipse/Line/Arrow their stroke width, Text its font size. This
    /// deliberately beats the drawing tool's default wheel action (next-shape stroke/font) while a
    /// shape is selected; deselect (click empty space / draw elsewhere) to get that back. With
    /// nothing selected: the Select tool does nothing (no zoom), and every drawing tool (Text
    /// included) resizes the NEXT shape's stroke/font. Either way, a transient cursor-follower
    /// indicator shows the new size for ~600ms.</summary>
    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_initialized) return; // D2 belt-and-braces - see _initialized's doc comment
        if (IsWithinToolbar(e.OriginalSource as DependencyObject))
        {
            return; // scrolling the toolbar or one of its dropdowns (size presets, font list) must
                    // scroll THAT list, never resize the active tool out from under the user
        }

        int notches = e.Delta / 120;
        if (notches == 0)
        {
            return;
        }

        var cursorDip = e.GetPosition(this);

        if (_activeTextEditor is not null)
        {
            double editorSize = SizeInput.ClampFont(_activeTextEditor.FontSize + notches * 2.0);
            SetTextFontSize(editorSize, showIndicator: true, cursorDip);
            e.Handled = true;
            return;
        }

        // A shape is half-drawn (mouse held, not yet released): the wheel resizes THAT shape's stroke
        // width in place rather than only the next one, and adopts the size as the current tool size
        // so it carries to the following shape. Pixelate is excluded - the blur tool's wheel zooms
        // its placement loupe instead (handled below).
        if (Annotations.InProgressTool is { } drawingTool && drawingTool != AnnotationTool.Pixelate)
        {
            double newSize = SizeInput.ClampStroke(_currentStrokeWidth + notches);
            Annotations.SetInProgressStrokeWidth(newSize);
            SetStrokeWidth(newSize, cursorDip);
            e.Handled = true;
            return;
        }

        // A selected rect-resizable/segment/text shape owns the wheel - under the Select tool AND
        // under the shape's own drawing tool (a just-placed shape is auto-selected, so "place, then
        // scroll to tune it" works in one flow): Pixelate scrolls its mosaic block size,
        // Rectangle/Ellipse/Line/Arrow their stroke width, Text its own font size (item 1 of the
        // second editing round moved Text in here from its own separate Select-tool-only branch -
        // it now works the same way under either the Select tool OR the Text tool, matching every
        // other click-editable kind).
        if (Annotations.SelectedShape is { } selectedShape
            && (_currentTool == AnnotationTool.None || _currentTool == selectedShape.Tool))
        {
            // Each branch ALSO adopts the dialed size as the CURRENT tool size (SetStrokeWidth /
            // SetTextFontSize instead of a bare indicator): the tool's brush cursor visibly grows
            // and shrinks with the wheel (it renders from _currentStrokeWidth, which a
            // selected-shape-only mutation left stale - user-reported), the toolbar's size box
            // stays honest, and the next shape drawn inherits the size just dialed in.
            if (selectedShape.Tool == AnnotationTool.Pixelate)
            {
                Annotations.BeginDragSelected(); // no-op if a gesture from an earlier notch is still open
                double newBlock = Math.Clamp(selectedShape.StrokeWidthPx + notches * 2.0, 3.0, SizeInput.MaxStrokePx);
                Annotations.SetSelectedPixelateBlock(newBlock);
                // Resize ONLY the selected blur's mosaic block - do NOT sync it to the current tool
                // size (no toolbar size-box change, no "Npx" indicator). A blur's coarseness is a
                // per-shape edit, not the tool default.
                e.Handled = true;
                return;
            }
            if (selectedShape.Tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse
                                   or AnnotationTool.Line or AnnotationTool.Arrow)
            {
                Annotations.BeginDragSelected();
                double newWidth = SizeInput.ClampStroke(selectedShape.StrokeWidthPx + notches);
                Annotations.SetSelectedStrokeWidth(newWidth);
                SetStrokeWidth(newWidth, cursorDip);
                e.Handled = true;
                return;
            }
            if (selectedShape.Tool == AnnotationTool.Text)
            {
                // _activeTextEditor is null here (handled and returned above already), so the
                // selected shape is the live, on-screen text - safe to mutate directly.
                Annotations.BeginDragSelected(); // no-op if a gesture from an earlier notch is still open
                double resizedFont = SizeInput.ClampFont(selectedShape.StrokeWidthPx + notches * 2.0);
                Annotations.SetSelectedFontSize(resizedFont);
                SetTextFontSize(resizedFont, showIndicator: true, cursorDip);
                e.Handled = true;
                return;
            }
        }

        if (_currentTool == AnnotationTool.Pixelate)
        {
            // Blur tool wheel = zoom the placement loupe (per session, never persisted),
            // NOT the mosaic block size, so no "Npx" size indicator shows. Block size is set from the
            // toolbar size box. A SELECTED blur is handled by the selected-shape branch above (still
            // resizes its block), so this only runs when nothing is selected.
            if (IsMagnifierActive)
            {
                ApplyLoupeRadius(MagnifierControl.SampleRadius - notches);
            }
            e.Handled = true;
            return;
        }

        if (_currentTool == AnnotationTool.None)
        {
            // Select tool, nothing selected: if the magnifier loupe is up (dimmed screen, no
            // selection/drag), the wheel zooms it (up = smaller sampled area = more zoom). Every
            // session opens at max zoom out (nothing persists).
            if (IsMagnifierActive)
            {
                ApplyLoupeRadius(MagnifierControl.SampleRadius - notches);
                e.Handled = true;
            }
            return; // otherwise: nothing selected (a selected shape was already handled+returned above)
        }

        if (_currentTool == AnnotationTool.Text)
        {
            double newSize = SizeInput.ClampFont(_textFontSize + notches * 2.0);
            SetTextFontSize(newSize, showIndicator: true, cursorDip);
        }
        else
        {
            double newWidth = SizeInput.ClampStroke(_currentStrokeWidth + notches);
            SetStrokeWidth(newWidth, cursorDip);
        }

        e.Handled = true;
    }

    private void SetTextFontSize(double size, bool showIndicator, Point cursorDip = default)
    {
        _textFontSize = size;
        _toolbar?.SetFontSize(size);
        if (_activeTextEditor is not null)
        {
            _activeTextEditor.FontSize = size;
        }
        if (showIndicator)
        {
            ShowSizeIndicator(cursorDip, string.Create(CultureInfo.InvariantCulture, $"{size:0}pt"), circleDiameterDip: null);
        }
    }

    private void SetStrokeWidth(double width, Point cursorDip)
    {
        _currentStrokeWidth = width;
        _toolbar?.SetStrokeWidth(width);
        UpdateToolCursor();
        ShowSizeIndicator(cursorDip, string.Create(CultureInfo.InvariantCulture, $"{width:0}px"), circleDiameterDip: width);
    }

    /// <summary>A single reusable indicator element, re-triggered (not stacked) on each wheel tick:
    /// updates content/position and restarts the same ~600ms fade-out timer rather than layering a
    /// new fading element per tick, which would otherwise flicker under a fast wheel.</summary>
    private void ShowSizeIndicator(Point cursorDip, string label, double? circleDiameterDip)
    {
        if (_sizeIndicator is null)
        {
            _sizeIndicator = new System.Windows.Controls.Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x14, 0x14, 0x16)),
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                IsHitTestVisible = false,
            };
            OverlayCanvas.Children.Add(_sizeIndicator);
        }
        else
        {
            _sizeIndicator.BeginAnimation(OpacityProperty, null); // cancel any in-flight fade
        }

        var content = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 5, 8, 5) };
        if (circleDiameterDip is { } d)
        {
            // Exact 1:1 with the brush at the low end - the dot IS the brush size preview (user
            // feedback: "it should always be the same size as whatever we'll be drawing"). Only
            // capped at 40 to keep the popup compact; the numeric label carries the truth there.
            double clamped = Math.Clamp(d, 1.0, 40.0);
            content.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = clamped,
                Height = clamped,
                Fill = Brushes.White,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        _sizeIndicator.Child = content;
        _sizeIndicator.Opacity = 1.0;
        _sizeIndicator.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        double x = cursorDip.X + 20.0;
        double y = cursorDip.Y + 20.0;
        Canvas.SetLeft(_sizeIndicator, x);
        Canvas.SetTop(_sizeIndicator, y);

        _sizeIndicatorTimer?.Stop();
        _sizeIndicatorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _sizeIndicatorTimer.Tick += (_, _) =>
        {
            _sizeIndicatorTimer?.Stop();
            var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            _sizeIndicator?.BeginAnimation(OpacityProperty, fade);
        };
        _sizeIndicatorTimer.Start();
    }

    // ---------- Editable palette (item 3, UX round 5; replaces the old CustomColors row) ----------

    /// <summary>Opens System.Windows.Forms.ColorDialog (FullOpen so the full custom-color editor is
    /// visible immediately) owned by this window's HWND so it stacks correctly above the topmost
    /// overlay - shared by the "+" swatch and every swatch's right-click "Replace...".</summary>
    private bool TryPickColorFromDialog(out Color color)
    {
        color = default;

        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
        };

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var owner = new Win32WindowHandle(hwnd);

        if (dialog.ShowDialog(owner) != System.Windows.Forms.DialogResult.OK)
        {
            return false;
        }

        color = Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B);
        return true;
    }

    /// <summary>The current palette as displayed: the persisted list, or (pre-round-5 settings
    /// file) the migration seed - every mutation below starts from this so the first edit
    /// materializes the migrated list into PaletteColors.</summary>
    private List<string> CurrentEffectivePalette() =>
        SwatchPalette.EffectivePalette(_liveSettings.PaletteColors, _liveSettings.CustomColors);

    /// <summary>Persists a palette mutation immediately (like the old custom-color flow) and
    /// refreshes the toolbar's swatch row from it.</summary>
    private void UpdatePalette(List<string> palette)
    {
        _liveSettings = _liveSettings with { PaletteColors = palette };
        TrySaveLiveSettings();
        RefreshToolbarPalette();
    }

    private static Color? TryParseHex(string hex)
    {
        try
        {
            return System.Windows.Media.ColorConverter.ConvertFromString(hex) as Color?;
        }
        catch (FormatException)
        {
            return null; // a hand-edited settings file can hold garbage; never crash over it
        }
    }

    /// <summary>Right-click "Replace...": a ColorDialog pick swaps that palette entry in place.
    /// If the replaced swatch was the active color, the replacement becomes active.</summary>
    private void OnPaletteReplaceRequested(int index)
    {
        var palette = CurrentEffectivePalette();
        if (index < 0 || index >= palette.Count || !TryPickColorFromDialog(out var picked))
        {
            return;
        }

        bool wasActive = string.Equals(
            palette[index], ColorFormatting.HexWithHash(_currentColor.R, _currentColor.G, _currentColor.B),
            StringComparison.OrdinalIgnoreCase);
        if (wasActive)
        {
            _currentColor = picked;
            UpdateToolCursor();
        }

        string hex = ColorFormatting.HexWithHash(picked.R, picked.G, picked.B);
        UpdatePalette(SwatchPalette.ReplaceAt(palette, index, hex));
    }

    private void TrySaveLiveSettings()
    {
        try
        {
            SettingsStore.Save(_liveSettings);
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: failed to save live overlay settings: {ex.Message}");
        }
    }

    /// <summary>Minimal System.Windows.Forms.IWin32Window adapter so ColorDialog.ShowDialog can be
    /// owned by this WPF window's HWND (WindowInteropHelper) instead of popping up unowned behind
    /// the topmost overlay.</summary>
    private sealed class Win32WindowHandle : System.Windows.Forms.IWin32Window
    {
        public Win32WindowHandle(IntPtr handle) => Handle = handle;
        public IntPtr Handle { get; }
    }

    // ---------- Export / feedback ----------

    /// <summary>Renders the current selection's crop with all committed annotations burned in, at
    /// 1:1 physical-pixel scale (96 DPI both axes - see SdrImage.ToBitmapSource's contract).</summary>
    internal SdrImage RenderSelectionWithAnnotations()
    {
        if (_selectionPx is not { } sel)
        {
            throw new InvalidOperationException("OverlayWindow has no active selection to render.");
        }

        var n = sel.Normalized();
        var cropped = _preview.Crop(n);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(cropped.ToBitmapSource(), new Rect(0, 0, n.Width, n.Height));
            Annotations.RenderForExport(dc, new Point(n.Left, n.Top));
        }

        var rtb = new RenderTargetBitmap(Math.Max(1, n.Width), Math.Max(1, n.Height), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var converted = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
        int stride = n.Width * 4;
        var pixels = new byte[stride * n.Height];
        converted.CopyPixels(pixels, stride, 0);

        return new SdrImage(n.Width, n.Height, pixels);
    }

    internal void ShowShutterFlash()
    {
        var flash = new System.Windows.Shapes.Rectangle
        {
            Fill = Brushes.White,
            IsHitTestVisible = false,
            Width = Math.Max(1.0, ActualWidth),
            Height = Math.Max(1.0, ActualHeight),
            Opacity = 0.85,
        };
        OverlayCanvas.Children.Add(flash);

        var animation = new DoubleAnimation(0.85, 0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        animation.Completed += (_, _) => OverlayCanvas.Children.Remove(flash);
        flash.BeginAnimation(OpacityProperty, animation);
    }

    /// <summary>Forwards to the toolbar's own busy/disabled state during a Share upload - see
    /// OverlaySession.ShareCurrentSelection's own doc comment for the full flow. A no-op if this
    /// window's toolbar was never created (Share cannot be clicked without one already existing,
    /// but a detached upload's completion callback can in principle race a session teardown that
    /// never got as far as ShowToolbar - see UploadShareAsync's own try/catch around this call for
    /// the belt-and-braces half of that same guard).</summary>
    internal void SetShareBusy(bool busy) => _toolbar?.SetShareBusy(busy);

    internal void CloseOverlay() => Close();
}
