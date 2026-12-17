using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Settings;
using ColorFormatCatalog = RoeSnip.Core.Color.ColorFormatCatalog;
using ColorFormatEntry = RoeSnip.Core.Color.ColorFormatEntry;
using ColorFormatTemplate = RoeSnip.Core.Color.ColorFormatTemplate;

namespace RoeSnip.App.Overlay;

/// <summary>Zoom loupe near the cursor with a nits readout (sampled from the raw CapturedFrame via
/// <see cref="CapturedFrame.ReadPixelNits"/>) - RoeSnip's signature feature: it can reveal an HDR
/// highlight even when the hex value reads as plain white - plus the ordered, user-managed
/// <see cref="Formats"/> value lines (item 22, finishing this class's own item-06 deferral: it
/// used to render a hard-coded hex/RGB/nits triplet instead of the real ColorFormats list). Click
/// anywhere on the loupe widget to copy the current hex string to the clipboard as plain text -
/// the SAME gesture WPF's Magnifier uses (its OnMouseLeftButtonDown). Ported from the frozen WPF
/// app's src/RoeSnip/Overlay/Magnifier.cs.</summary>
public sealed class Magnifier : Control
{
    private const double LoupeDip = 154.0;       // fixed on-screen loupe size (the historical 11x14 DIP footprint)
    private const double WidgetMarginDip = 24.0; // offset from the cursor, in DIPs

    /// <summary>Clamp range for <see cref="SampleRadius"/>: 1 =&gt; 3x3 source pixels at ~51 DIPs
    /// each (tightest zoom), 15 =&gt; 31x31 at ~5 DIPs each (widest context). 5 (11x11) is the
    /// historical fixed sampling and remains the settings default.</summary>
    public const int MinSampleRadius = 1;
    public const int MaxSampleRadius = 15;

    private int _sampleRadius = MaxSampleRadius;

    /// <summary>How many source pixels the loupe shows: a (2r+1)x(2r+1) block around the cursor,
    /// rendered inside the FIXED-size loupe (the widget never changes size - the per-pixel swatch
    /// size scales instead, so a smaller radius means fewer, bigger pixels: zoomed in).
    /// Wheel-adjustable per session (OverlayWindow's wheel handler); every session opens at
    /// <see cref="MaxSampleRadius"/> (widest, normal pointer speed).</summary>
    public int SampleRadius
    {
        get => _sampleRadius;
        set
        {
            int clamped = Math.Clamp(value, MinSampleRadius, MaxSampleRadius);
            if (clamped != _sampleRadius)
            {
                _sampleRadius = clamped;
                InvalidateVisual();
            }
        }
    }

    /// <summary>When false the loupe shows ONLY the zoomed pixel grid, with no hex/RGB/nits lines
    /// below it - used by the Pixelate tool, which wants the same precise-placement loupe as the
    /// initial selection but no color readout (there is no color being picked). The widget then
    /// hugs just the grid.</summary>
    public bool ShowColorReadout { get; set; } = true;

    private SdrImage? _preview;
    private CapturedFrame? _frame;
    private int _sampleX = -1, _sampleY = -1;
    private Point _cursorDip;

    public double DeviceScaleX { get; set; } = 1.0;
    public double DeviceScaleY { get; set; } = 1.0;

    /// <summary>Which value lines the loupe shows below the pixel grid - the same ordered
    /// ColorFormats list the eyedropper's gear popover manages, so configuring the formats once
    /// configures both readouts. Set once from OverlayWindow's constructor (mirrors WPF's own
    /// MagnifierControl.Formats = settings); the widget sizes itself to exactly the enabled lines.</summary>
    public RoeSnipSettings Formats { get; set; } = RoeSnipSettings.Default;

    // The enabled+in-loupe subset of Formats' color-format list, derived lazily and cached by
    // settings reference - Render runs per pointer move, so it must not re-run the catalog merge
    // every time.
    private RoeSnipSettings? _activeFormatsSource;
    private List<ColorFormatEntry> _activeFormats = new();

    private List<ColorFormatEntry> ActiveFormats
    {
        get
        {
            if (!ReferenceEquals(_activeFormatsSource, Formats))
            {
                _activeFormatsSource = Formats;
                _activeFormats = ColorFormatCatalog.EffectiveFormats(Formats)
                    .FindAll(e => e.Enabled && e.InLoupe);
            }
            return _activeFormats;
        }
    }

    public string CurrentHex { get; private set; } = string.Empty;

    /// <summary>Live selection rect (physical pixels), fed from OverlayWindow.SetSelection -
    /// mirrors exactly what SelectionAdorner.SelectionPx receives (same call site, single source of
    /// truth), so the loupe's border preview always agrees with the real on-screen crop edge.
    /// Capture-fidelity spec item 3. Null (or <see cref="ShowSelectionPreview"/> false) draws
    /// nothing extra.</summary>
    public RectPhysical? SelectionPx { get; set; }

    /// <summary>Gates whether <see cref="SelectionPx"/> is actually drawn inside the loupe - true
    /// only during a LIVE NewSelection drag (see OverlayWindow's pointer-moved handler, which sets
    /// this AFTER its drag-mode switch settles for the frame, not folded into the earlier
    /// <see cref="Update"/> call - doing it there would read one frame stale). False during the
    /// pending-click phase (SelectionPx may still hold an unrelated previous selection), during
    /// Resize/Move of an existing selection, and while placing the Pixelate tool's region (that
    /// state's SelectionPx is the confirmed crop rect, not the region being placed) - see
    /// docs/architecture.md "Overlay" for the full gating rationale.</summary>
    public bool ShowSelectionPreview { get; set; }

    // Render runs per pointer move: shared brushes/pens/typeface instead of new ones each time.
    private static Typeface? s_monoFace;
    private static readonly IBrush s_amber = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));
    private static readonly IBrush s_widgetBrush = new ImmutableSolidColorBrush(Color.FromArgb(0xEC, 0x14, 0x14, 0x16));
    private static readonly IPen s_widgetPen = new Pen(Brushes.DimGray, 1.0);
    private static readonly IPen s_crossPen = new Pen(Brushes.White, 1.0);

    private bool HasSample => _sampleX >= 0 && _sampleY >= 0 && _preview is not null && _frame is not null;

    public Magnifier()
    {
    }

    /// <summary>Updates the sample point. <paramref name="cursorDip"/> is the mouse position in
    /// this window's DIPs (used only to position the loupe widget on screen);
    /// <paramref name="cursorPx"/> is the same point already converted to physical pixels (used
    /// for the actual sampling, per the mixed-DPI contract - DIPs never cross into sampling math).</summary>
    public void Update(SdrImage preview, CapturedFrame frame, Point cursorDip, Point cursorPx)
    {
        _preview = preview;
        _frame = frame;
        _cursorDip = cursorDip;
        _sampleX = Math.Clamp((int)cursorPx.X, 0, preview.Width - 1);
        _sampleY = Math.Clamp((int)cursorPx.Y, 0, preview.Height - 1);
        InvalidateVisual();
    }

    public void Hide()
    {
        _preview = null;
        _frame = null;
        _sampleX = _sampleY = -1;
        CurrentHex = string.Empty;
        InvalidateVisual();
    }

    public override void Render(DrawingContext dc)
    {
        if (!HasSample)
        {
            CurrentHex = string.Empty;
            return;
        }

        var preview = _preview!;
        var frame = _frame!;
        int cx = _sampleX, cy = _sampleY;

        var (r, g, b) = ReadPreviewPixel(preview, cx, cy);
        double nits = frame.ReadPixelNits(
            Math.Clamp(cx, 0, frame.Width - 1),
            Math.Clamp(cy, 0, frame.Height - 1));
        CurrentHex = string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");

        // Fixed-footprint loupe: the pixel grid never resizes with zoom - the per-pixel swatch size
        // is derived from how many pixels have to fit, so wheel-zooming only changes magnification.
        double loupeSize = LoupeDip;
        double swatchDip = LoupeDip / (_sampleRadius * 2 + 1);

        // Value lines below the pixel grid - the loupe-enabled subset of the same ordered,
        // user-managed format list the eyedropper shows (see ActiveFormats), each expanded by
        // ColorFormatTemplate. ONE consistent style for every line (same face, size, and color);
        // the single deliberate exception is a STATE signal, not a styling one: a nits-bearing
        // line turns amber when the pixel is brighter than a typical SDR white. Suppressed
        // entirely (ShowColorReadout=false) by the Pixelate tool, which wants the same placement
        // loupe with no color being "picked".
        var monoFace = s_monoFace ??= new Typeface(OverlayFonts.Mono, FontStyle.Normal, FontWeight.SemiBold);
        const double LineFontSize = 12.0;
        bool isHighlight = nits > 250.0;
        var amber = s_amber;
        var lines = new List<FormattedText>();
        if (ShowColorReadout)
        {
            foreach (var entry in ActiveFormats)
            {
                string value = ColorFormatTemplate.Format(entry.Format, r, g, b, nits);
                bool isNitsLine = entry.Format.Contains("%Nt", StringComparison.Ordinal);
                lines.Add(new FormattedText(
                    value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, monoFace, LineFontSize,
                    isNitsLine && isHighlight ? amber : Brushes.White));
            }
        }

        // Fixed-footprint loupe: the widget's total size hugs exactly the enabled value lines
        // (compact: no reserved space for hidden formats), growing wider only if a long line
        // (cmyk) needs it.
        const double PadDip = 6.0, LineGapDip = 2.0;
        double textBlockHeight = 0;
        double maxLineWidth = 0;
        foreach (var line in lines)
        {
            textBlockHeight += line.Height + LineGapDip;
            maxLineWidth = Math.Max(maxLineWidth, line.Width);
        }
        double widgetWidth = Math.Max(loupeSize + PadDip * 2, maxLineWidth + PadDip * 2 + 4);
        double widgetHeight = PadDip + loupeSize + (textBlockHeight > 0 ? 5.0 + textBlockHeight : 0) + PadDip;

        double actualWidth = Bounds.Width;
        double actualHeight = Bounds.Height;
        double x = _cursorDip.X + WidgetMarginDip;
        double y = _cursorDip.Y + WidgetMarginDip;
        if (actualWidth > 0 && x + widgetWidth > actualWidth) x = _cursorDip.X - WidgetMarginDip - widgetWidth;
        if (actualHeight > 0 && y + widgetHeight > actualHeight) y = _cursorDip.Y - WidgetMarginDip - widgetHeight;
        x = Math.Max(0, x);
        y = Math.Max(0, y);

        var widgetRect = new Rect(x, y, widgetWidth, widgetHeight);
        dc.DrawRectangle(s_widgetBrush, s_widgetPen, widgetRect, 6.0, 6.0);

        // Pixelated loupe: the sampled block as one small bitmap scaled up nearest-neighbour. One
        // draw per pointer move; a rectangle + brush per pixel (961 at radius 15) made drags lag.
        double loupeLeft = x + (widgetWidth - loupeSize) / 2;
        double loupeTop = y + PadDip;
        using (var grid = BuildSampleGrid(preview, cx, cy, _sampleRadius))
        using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            dc.DrawImage(grid, new Rect(0, 0, grid.PixelSize.Width, grid.PixelSize.Height),
                new Rect(loupeLeft, loupeTop, loupeSize, loupeSize));
        }

        // Selection-border preview: while dragging out a new crop selection, show the SAME edge
        // the real on-screen SelectionAdorner draws, mapped into the loupe's zoomed space, so an
        // edge can be aligned to the exact pixel. Must render AFTER the swatch grid (an occluding
        // border reads better on top of flat color) but BEFORE the crosshair block below, which is
        // the pixel-precision indicator and must stay the topmost/last-drawn element always.
        if (ShowSelectionPreview && SelectionPx is { } selectionPx)
        {
            var mapped = MapSelectionToLoupeRect(selectionPx, cx, cy, _sampleRadius, loupeLeft, loupeTop, swatchDip);
            using (dc.PushClip(new Rect(loupeLeft, loupeTop, loupeSize, loupeSize)))
            {
                dc.DrawRectangle(null, SelectionAdorner.BorderUnderPen, mapped);
                dc.DrawRectangle(null, SelectionAdorner.BorderDashPen, mapped);
            }
        }

        // Crosshair over the center (sampled) pixel.
        double centerX = loupeLeft + loupeSize / 2;
        double centerY = loupeTop + loupeSize / 2;
        dc.DrawRectangle(null, s_crossPen, new Rect(centerX - swatchDip / 2, centerY - swatchDip / 2, swatchDip, swatchDip));

        double textX = x + PadDip + 2;
        double textY = loupeTop + loupeSize + 5.0;
        foreach (var line in lines)
        {
            dc.DrawText(line, new Point(textX, textY));
            textY += line.Height + LineGapDip;
        }
    }

    /// <summary>Maps a physical-pixel selection rectangle into the loupe's own on-screen DIP square,
    /// using the exact same per-axis affine the swatch grid uses (<c>swatchX</c>/<c>swatchY</c> in
    /// <see cref="Render"/>): each source pixel coordinate is offset by <paramref name="sampleRadius"/>
    /// pixels relative to the sampled center (<paramref name="centerX"/>/<paramref name="centerY"/>),
    /// then scaled by <paramref name="swatchDip"/> and placed at <paramref name="loupeLeft"/>/
    /// <paramref name="loupeTop"/>. Pulled out as a pure static function (no <c>this</c>, no Avalonia
    /// rendering) so the mapping arithmetic is unit-testable without a live Control/DrawingContext -
    /// mirrors the WPF app's identically-named, identically-shaped helper
    /// (src/RoeSnip/Overlay/Magnifier.cs). <paramref name="selection"/> is normalized first since
    /// <c>RectPhysical.Right</c>/<c>Bottom</c> are one-past-last-pixel boundaries (see
    /// <see cref="RectPhysical"/>'s own doc comment) and this formula relies on Left &lt;= Right,
    /// Top &lt;= Bottom to produce a non-inverted <see cref="Rect"/>. Callers are expected to clip
    /// the result to the loupe's own square themselves (see the <c>PushClip</c> call in
    /// <see cref="Render"/>) - off-loupe edges are not bounds-checked here.</summary>
    public static Rect MapSelectionToLoupeRect(
        RectPhysical selection, int centerX, int centerY, int sampleRadius,
        double loupeLeft, double loupeTop, double swatchDip)
    {
        var n = selection.Normalized();
        double left = loupeLeft + (n.Left - centerX + sampleRadius) * swatchDip;
        double top = loupeTop + (n.Top - centerY + sampleRadius) * swatchDip;
        double right = loupeLeft + (n.Right - centerX + sampleRadius) * swatchDip;
        double bottom = loupeTop + (n.Bottom - centerY + sampleRadius) * swatchDip;
        return new Rect(new Point(left, top), new Point(right, bottom));
    }

    /// <summary>Click anywhere on the loupe copies the current hex to the clipboard - mirrors WPF's
    /// Magnifier.OnMouseLeftButtonDown exactly, including its reachability: OverlayWindow's own
    /// tunnel-routed pointer-pressed handler (AddHandler(..., RoutingStrategies.Tunnel), same as
    /// WPF's Preview* events) marks most clicks Handled before they ever reach this control's own
    /// bubble-phase handler, same as WPF - this exists for the cases that DON'T get pre-handled
    /// (and for a future standalone eyedropper window, item 22, that has no such outer handler).</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || string.IsNullOrEmpty(CurrentHex))
        {
            return;
        }
        _ = TryCopyHexToClipboardAsync(this);
        e.Handled = true;
    }

    private async Task TryCopyHexToClipboardAsync(Visual owner)
    {
        string hex = CurrentHex;
        if (string.IsNullOrEmpty(hex))
        {
            return;
        }
        try
        {
            await ClipboardService.TryCopyTextAsync(owner, hex);
        }
        catch (Exception)
        {
            // Click-to-copy is a convenience, not part of the critical Copy/Save path - swallow and
            // let the user retry (same tolerance as ShowColorInfo's own copy attempt).
        }
    }

    /// <summary>The (2r+1)^2 block around (cx, cy) as an opaque BGRA bitmap, edges clamped.</summary>
    private static Bitmap BuildSampleGrid(SdrImage preview, int cx, int cy, int radius)
    {
        int side = radius * 2 + 1;
        var pixels = new byte[side * side * 4];
        var src = preview.Pixels;
        for (int dy = -radius; dy <= radius; dy++)
        {
            int sy = Math.Clamp(cy + dy, 0, preview.Height - 1);
            for (int dx = -radius; dx <= radius; dx++)
            {
                int sx = Math.Clamp(cx + dx, 0, preview.Width - 1);
                int s = sy * preview.Stride + sx * 4;
                int d = ((dy + radius) * side + dx + radius) * 4;
                pixels[d] = src[s];
                pixels[d + 1] = src[s + 1];
                pixels[d + 2] = src[s + 2];
                pixels[d + 3] = 0xFF;
            }
        }
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, handle.AddrOfPinnedObject(),
                new PixelSize(side, side), new Vector(96, 96), side * 4);
        }
        finally
        {
            handle.Free();
        }
    }

    private static (byte R, byte G, byte B) ReadPreviewPixel(SdrImage preview, int x, int y)
    {
        int o = y * preview.Stride + x * 4;
        var pixels = preview.Pixels;
        return (pixels[o + 2], pixels[o + 1], pixels[o + 0]); // BGRA8 -> R,G,B
    }
}
