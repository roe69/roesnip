using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RoeSnip.Core.Color;

namespace RoeSnip.App.Overlay;

/// <summary>The toolbar palette's right-click "Replace..." picker, the cross-platform stand-in for
/// WPF's full System.Windows.Forms.ColorDialog (OverlayWindow.xaml.cs TryPickColorFromDialog): a
/// saturation/value square, a hue strip, a "#RRGGBB" box with a preview, and the ten
/// <see cref="SwatchPalette.DefaultColors"/> as quick picks, in a Flyout anchored to the
/// right-clicked swatch. Built in-repo: Avalonia's ColorView is a separate NuGet package. The
/// flyout is popup content, which OverlayWindow.IsWithin already keeps away from the overlay's
/// own pointer handlers.</summary>
internal static class ColorReplaceFlyout
{
    // Matches ToolbarControl.axaml's own ".swatch" rest-state border (RlBorderStrongBrush).
    private static readonly IBrush SwatchBorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));

    private const double PanelWidth = 176;
    private const double SquareHeight = 120;
    private const double HueHeight = 14;

    public static void Show(Control target, Color initial, Action<Color> onPicked)
    {
        Flyout? flyout = null;
        var (hue, sat, val) = ColorFormatting.RgbToHsv(initial.R, initial.G, initial.B);
        bool syncing = false;

        void Apply(Color color)
        {
            onPicked(color);
            flyout?.Hide();
        }

        // Saturation (x) / value (y) square: the hue, a white-to-clear wash across, clear-to-black down.
        var hueFill = new Border();
        var svMarker = new Ellipse
        {
            Width = 10,
            Height = 10,
            Stroke = Brushes.White,
            StrokeThickness = 2,
            IsHitTestVisible = false,
        };
        var svCanvas = new Canvas { IsHitTestVisible = false, Children = { svMarker } };
        var square = new Grid
        {
            Width = PanelWidth,
            Height = SquareHeight,
            Cursor = StandardCursors.Of(StandardCursorType.Cross),
            Children =
            {
                hueFill,
                new Border { Background = Gradient(horizontal: true, (Colors.White, 0), (Color.FromArgb(0, 255, 255, 255), 1)) },
                new Border { Background = Gradient(horizontal: false, (Color.FromArgb(0, 0, 0, 0), 0), (Colors.Black, 1)) },
                svCanvas,
            },
        };

        var hueMarker = new Border
        {
            Width = 4,
            Height = HueHeight + 4,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
        };
        var hueStrip = new Grid
        {
            Width = PanelWidth,
            Height = HueHeight + 4,
            Background = Brushes.Transparent, // the strip's 2 px margins still take the press
            Cursor = StandardCursors.Of(StandardCursorType.Hand),
            Children =
            {
                new Border
                {
                    Height = HueHeight,
                    CornerRadius = new CornerRadius(3),
                    Background = Gradient(horizontal: true,
                        (Color.FromRgb(255, 0, 0), 0), (Color.FromRgb(255, 255, 0), 1 / 6.0),
                        (Color.FromRgb(0, 255, 0), 2 / 6.0), (Color.FromRgb(0, 255, 255), 3 / 6.0),
                        (Color.FromRgb(0, 0, 255), 4 / 6.0), (Color.FromRgb(255, 0, 255), 5 / 6.0),
                        (Color.FromRgb(255, 0, 0), 1)),
                },
                new Canvas { IsHitTestVisible = false, Children = { hueMarker } },
            },
        };

        var preview = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(4),
            BorderBrush = SwatchBorderBrush,
            BorderThickness = new Thickness(1),
        };
        var hexBox = new TextBox
        {
            Width = PanelWidth - 32,
            PlaceholderText = "#RRGGBB",
        };

        Color Current()
        {
            var (r, g, b) = ColorFormatting.HsvToRgb(hue, sat, val);
            return Color.FromRgb(r, g, b);
        }

        void Refresh(bool writeHex)
        {
            var (hr, hg, hb) = ColorFormatting.HsvToRgb(hue, 1, 1);
            hueFill.Background = new SolidColorBrush(Color.FromRgb(hr, hg, hb));
            Canvas.SetLeft(svMarker, sat * PanelWidth - 5);
            Canvas.SetTop(svMarker, (1 - val) * SquareHeight - 5);
            svMarker.Stroke = val > 0.6 && sat < 0.4 ? Brushes.Black : Brushes.White;
            Canvas.SetLeft(hueMarker, hue / 360.0 * PanelWidth - 2);
            var current = Current();
            preview.Background = new SolidColorBrush(current);
            if (writeHex)
            {
                syncing = true;
                hexBox.Text = FormatHex(current);
                syncing = false;
            }
        }

        void Drag(Control surface, Action<Point> set)
        {
            surface.PointerPressed += (_, e) =>
            {
                e.Pointer.Capture(surface);
                set(e.GetPosition(surface));
                e.Handled = true;
            };
            surface.PointerMoved += (_, e) =>
            {
                if (ReferenceEquals(e.Pointer.Captured, surface))
                {
                    set(e.GetPosition(surface));
                    e.Handled = true;
                }
            };
            surface.PointerReleased += (_, e) =>
            {
                if (ReferenceEquals(e.Pointer.Captured, surface))
                {
                    e.Pointer.Capture(null);
                    e.Handled = true;
                }
            };
        }
        Drag(square, p =>
        {
            sat = Math.Clamp(p.X / PanelWidth, 0, 1);
            val = Math.Clamp(1 - p.Y / SquareHeight, 0, 1);
            Refresh(writeHex: true);
        });
        Drag(hueStrip, p =>
        {
            hue = Math.Clamp(p.X / PanelWidth, 0, 1) * 359.999;
            Refresh(writeHex: true);
        });

        bool TryParseHex(out Color parsed)
        {
            string text = (hexBox.Text ?? string.Empty).Trim();
            if (text.Length > 0 && text[0] != '#')
            {
                text = "#" + text;
            }
            return Color.TryParse(text, out parsed);
        }

        // A typed colour moves the square and strip to it; the text is left as typed.
        hexBox.TextChanged += (_, _) =>
        {
            if (!syncing && TryParseHex(out var typed))
            {
                (hue, sat, val) = ColorFormatting.RgbToHsv(typed.R, typed.G, typed.B);
                Refresh(writeHex: false);
            }
        };

        void Commit()
        {
            if (TryParseHex(out var parsed))
            {
                Apply(Color.FromRgb(parsed.R, parsed.G, parsed.B));
            }
        }
        hexBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Commit();
                e.Handled = true;
            }
        };

        var grid = new WrapPanel { Width = PanelWidth + 4 };
        foreach (var hex in SwatchPalette.DefaultColors)
        {
            if (!Color.TryParse(hex, out var color))
            {
                continue;
            }
            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                Margin = new Thickness(2),
                Padding = new Thickness(0),
                Background = new SolidColorBrush(color),
                BorderBrush = SwatchBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Focusable = false,
                [ToolTip.TipProperty] = SwatchPalette.NameFor(hex),
            };
            swatch.Click += (_, _) => Apply(color);
            grid.Children.Add(swatch);
        }

        var applyButton = new Button { Content = "Apply", HorizontalAlignment = HorizontalAlignment.Right };
        applyButton.Click += (_, _) => Commit();

        var hexRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { preview, hexBox },
        };

        var panel = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(10),
            Children = { square, hueStrip, hexRow, grid, applyButton },
        };

        Refresh(writeHex: true);
        flyout = new Flyout { Content = panel, Placement = PlacementMode.Bottom };
        flyout.ShowAt(target);
    }

    private static LinearGradientBrush Gradient(bool horizontal, params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = horizontal ? new RelativePoint(1, 0, RelativeUnit.Relative) : new RelativePoint(0, 1, RelativeUnit.Relative),
        };
        foreach (var (color, offset) in stops)
        {
            brush.GradientStops.Add(new GradientStop(color, offset));
        }
        return brush;
    }

    private static string FormatHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
