using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Emerald.LiveEdit;

/// <summary>
/// A colour picker: a square of saturation (across) and brightness (up), a hue bar under it, and a
/// row of common colours. Drag in the square or the bar; a click on a common colour takes it.
///
/// <see cref="ColorChanged"/> is raised as the operator changes it, with <c>final</c> false while
/// a drag is still going and true when it ends, so a listener can make a whole drag one change.
/// Setting <see cref="Color"/> from code raises nothing.
/// </summary>
public sealed class ColorPicker : Border
{
    private const double SquareWidth = 204, SquareHeight = 132, BarHeight = 14;

    private static readonly Color[] Common =
    [
        Colors.White, Color.FromRgb(0xD0, 0xD0, 0xD0), Color.FromRgb(0x80, 0x80, 0x80), Colors.Black,
        Color.FromRgb(0xE5, 0x39, 0x35), Color.FromRgb(0xFB, 0x8C, 0x00), Color.FromRgb(0xFD, 0xD8, 0x35),
        Color.FromRgb(0x43, 0xA0, 0x47), Color.FromRgb(0x1E, 0x88, 0xE5), Color.FromRgb(0x8E, 0x24, 0xAA),
    ];

    private readonly Grid _square = new() { Width = SquareWidth, Height = SquareHeight, Cursor = Cursors.Cross, ClipToBounds = true };
    private readonly Rectangle _hueFill = new();
    private readonly Ellipse _squareMark = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly Canvas _squareMarks = new() { IsHitTestVisible = false };
    private readonly Grid _bar = new() { Width = SquareWidth, Height = BarHeight, Cursor = Cursors.Hand, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Canvas _barMarks = new() { IsHitTestVisible = false };
    private readonly Rectangle _barMark = new() { Width = 4, Height = BarHeight + 4, Stroke = Brushes.White, StrokeThickness = 1.5, Fill = Brushes.Transparent, IsHitTestVisible = false };

    private double _hue, _saturation, _value = 1;
    private Color _color = Colors.White;
    private UIElement? _dragging;

    /// <summary>Raised as the operator changes the colour: <c>final</c> is true when a drag ends or a common colour is clicked.</summary>
    public event Action<Color, bool>? ColorChanged;

    /// <summary>True while the operator is dragging in it.</summary>
    public bool Dragging => _dragging is not null;

    public Color Color
    {
        get => _color;
        set
        {
            if (value == _color) return;

            _color = value;
            (double h, double s, double v) = ToHsv(value);

            // Grey has no hue, and black no saturation either: keep the ones in hand, so the marks
            // do not jump while the operator drags through them.
            if (s > 0 && v > 0) _hue = h;
            if (v > 0) _saturation = s;
            _value = v;

            ShowMarks();
        }
    }

    public ColorPicker()
    {
        Padding = new Thickness(10);
        CornerRadius = new CornerRadius(6);
        Background = new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x22));
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x30, 0x38, 0x44));
        BorderThickness = new Thickness(1);

        // The square: the hue, whitened to the left and darkened to the bottom.
        _square.Children.Add(_hueFill);
        _square.Children.Add(new Rectangle
        {
            Fill = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0),
        });
        _square.Children.Add(new Rectangle
        {
            Fill = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90),
        });
        _squareMarks.Children.Add(_squareMark);
        _square.Children.Add(_squareMarks);

        var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++) rainbow.GradientStops.Add(new GradientStop(FromHsv(i * 60 % 360, 1, 1), i / 6.0));

        _bar.Children.Add(new Border { Background = rainbow, CornerRadius = new CornerRadius(3) });
        _barMarks.Children.Add(_barMark);
        _bar.Children.Add(_barMarks);

        var common = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), Width = SquareWidth };
        foreach (Color c in Common)
        {
            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 3.5, 0),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(c),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x50, 0x58, 0x64)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}",
            };
            swatch.MouseLeftButtonDown += (_, e) =>
            {
                Color = c;
                ColorChanged?.Invoke(c, true);
                e.Handled = true;
            };
            common.Children.Add(swatch);
        }

        Child = new StackPanel { Children = { _square, _bar, common } };

        foreach (FrameworkElement area in new FrameworkElement[] { _square, _bar })
        {
            area.MouseLeftButtonDown += Area_Down;
            area.MouseMove += Area_Move;
            area.MouseLeftButtonUp += Area_Up;
            area.LostMouseCapture += (_, _) => EndDrag();
        }

        ShowMarks();
    }

    private void Area_Down(object sender, MouseButtonEventArgs e)
    {
        _dragging = (UIElement)sender;
        _dragging.CaptureMouse();
        Take(e.GetPosition(_dragging), final: false);
        e.Handled = true;
    }

    private void Area_Move(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(_dragging, sender)) return;

        if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }

        Take(e.GetPosition(_dragging), final: false);
    }

    private void Area_Up(object sender, MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(_dragging, sender)) return;

        Take(e.GetPosition(_dragging), final: true);
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (_dragging is not { } was) return;

        _dragging = null;
        was.ReleaseMouseCapture();
    }

    private void Take(Point p, bool final)
    {
        if (ReferenceEquals(_dragging, _square))
        {
            _saturation = Math.Clamp(p.X / SquareWidth, 0, 1);
            _value = Math.Clamp(1 - p.Y / SquareHeight, 0, 1);
        }
        else
        {
            _hue = Math.Clamp(p.X / SquareWidth, 0, 0.9999) * 360;
        }

        _color = FromHsv(_hue, _saturation, _value);
        ShowMarks();
        ColorChanged?.Invoke(_color, final);
    }

    private void ShowMarks()
    {
        _hueFill.Fill = new SolidColorBrush(FromHsv(_hue, 1, 1));

        Canvas.SetLeft(_squareMark, _saturation * SquareWidth - 6);
        Canvas.SetTop(_squareMark, (1 - _value) * SquareHeight - 6);
        _squareMark.Stroke = _value > 0.6 && _saturation < 0.4 ? Brushes.Black : Brushes.White;

        Canvas.SetLeft(_barMark, _hue / 360 * SquareWidth - 2);
        Canvas.SetTop(_barMark, -2);
    }

    internal static Color FromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;

        (double r, double g, double b) = (int)(h / 60) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        static byte B(double d) => (byte)Math.Round(Math.Clamp(d, 0, 1) * 255);

        return Color.FromRgb(B(r + m), B(g + m), B(b + m));
    }

    internal static (double H, double S, double V) ToHsv(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;

        double h = d == 0 ? 0
            : max == r ? 60 * ((g - b) / d % 6)
            : max == g ? 60 * ((b - r) / d + 2)
            : 60 * ((r - g) / d + 4);

        if (h < 0) h += 360;

        return (h, max == 0 ? 0 : d / max, max);
    }
}
