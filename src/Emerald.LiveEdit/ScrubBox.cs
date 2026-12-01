using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Emerald.LiveEdit;

/// <summary>
/// A number that is changed by dragging across it, as in a video editor: hold the mouse on it and
/// move left or right. Shift moves it ten times faster, Ctrl ten times finer. A click without a
/// drag puts the caret in it to type a value; Enter or leaving it takes the typed value, Esc puts
/// back what it was. The wheel steps it too.
/// </summary>
public sealed class ScrubBox : TextBox
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ScrubBox),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((ScrubBox)d).ShowValue()));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, Math.Clamp(value, Minimum, Maximum));
    }

    public double Minimum { get; set; } = double.MinValue;
    public double Maximum { get; set; } = double.MaxValue;

    /// <summary>How much one pixel of drag, or one wheel notch, changes it.</summary>
    public double Step { get; set; } = 1;

    /// <summary>Places shown after the point.</summary>
    public int Decimals { get; set; }

    /// <summary>Raised when the operator changes the value - by dragging, the wheel or typing - not when code sets it.</summary>
    public event RoutedEventHandler? ValueChanged;

    /// <summary>True while a drag is changing it, so a listener can make one undo step of the whole drag.</summary>
    public bool Scrubbing { get; private set; }

    private Point _downAt;
    private double _downValue;
    private bool _pressed;

    public ScrubBox()
    {
        Height = 24;
        Padding = new Thickness(4, 0, 4, 0);
        VerticalContentAlignment = VerticalAlignment.Center;
        HorizontalContentAlignment = HorizontalAlignment.Right;
        FontFamily = new FontFamily("Consolas");
        FontSize = 12;
        Cursor = Cursors.SizeWE;
        ToolTip = "Drag left or right to change. Shift: faster, Ctrl: finer. Click to type.";
        ShowValue();
    }

    private void ShowValue()
    {
        if (IsKeyboardFocusWithin && !Scrubbing) return;
        Text = Value.ToString("F" + Decimals, CultureInfo.InvariantCulture);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsKeyboardFocusWithin) { base.OnPreviewMouseLeftButtonDown(e); return; }

        _downAt = e.GetPosition(this);
        _downValue = Value;
        _pressed = true;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if (!_pressed) { base.OnPreviewMouseMove(e); return; }

        double dx = e.GetPosition(this).X - _downAt.X;

        if (!Scrubbing && Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance) return;

        Scrubbing = true;

        double scale = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10
                     : Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? 0.1 : 1;

        Change(_downValue + Math.Round(dx) * Step * scale);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_pressed) { base.OnPreviewMouseLeftButtonUp(e); return; }

        _pressed = false;
        ReleaseMouseCapture();

        if (Scrubbing)
        {
            Scrubbing = false;
            ValueChanged?.Invoke(this, new RoutedEventArgs());   // once more, as the drag ends
        }
        else
        {
            // A click: type a value.
            Cursor = Cursors.IBeam;
            Focus();
            SelectAll();
        }

        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _pressed = false;
        Scrubbing = false;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Change(Value + Math.Sign(e.Delta) * Step * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Take();
                Keyboard.ClearFocus();
                e.Handled = true;
                return;

            case Key.Escape:
                Keyboard.ClearFocus();
                e.Handled = true;
                return;

            case Key.Up:
                Change(Value + Step);
                e.Handled = true;
                return;

            case Key.Down:
                Change(Value - Step);
                e.Handled = true;
                return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        Take();
        Cursor = Cursors.SizeWE;
        ShowValue();
    }

    /// <summary>The typed text as the value, if it is a number.</summary>
    private void Take()
    {
        if (double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double typed) ||
            double.TryParse(Text, NumberStyles.Float, CultureInfo.CurrentCulture, out typed))
            Change(typed);

        ShowValue();
    }

    private void Change(double value)
    {
        value = Math.Clamp(Math.Round(value, Decimals), Minimum, Maximum);

        if (value.Equals(Value)) { ShowValue(); return; }

        Value = value;
        Text = Value.ToString("F" + Decimals, CultureInfo.InvariantCulture);
        ValueChanged?.Invoke(this, new RoutedEventArgs());
    }
}
