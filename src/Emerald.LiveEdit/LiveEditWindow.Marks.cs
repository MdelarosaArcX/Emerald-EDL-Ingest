using System.Windows;
using System.Windows.Input;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>
/// Mark in and mark out as lines down the whole timeline - ruler, graphics, ingest, segments and
/// sound - as long as the playhead's, with MARK IN and MARK OUT written at the top. The marks are
/// for everything on the timeline, not the recording's lane alone, so they are drawn across all of
/// it, and either is taken hold of anywhere along its line, or by its name, and dragged.
/// </summary>
public partial class LiveEditWindow
{
    /// <summary>Half the width of the strip that takes hold of a mark's line.</summary>
    private const double MarkLineHalf = 5.5;

    /// <summary>Puts each mark's line and name where its frame is, or hides it when it is off the view or not set.</summary>
    private void PlaceMarkLines(long start, long span, double width)
    {
        Place(_markIn, MarkInLine, MarkInTag, inPoint: true);
        Place(_markOut, MarkOutLine, MarkOutTag, inPoint: false);

        void Place(long? mark, FrameworkElement line, FrameworkElement tag, bool inPoint)
        {
            double? x = mark is { } frame && width > 1 ? TimelineZoom.XOf(frame, start, span, width) : null;

            if (x is not { } at)
            {
                line.Visibility = Visibility.Collapsed;
                tag.Visibility = Visibility.Collapsed;
                return;
            }

            line.Margin = new Thickness(at - MarkLineHalf + 1, 0, 0, 0);
            line.Visibility = Visibility.Visible;

            // Outside the range: in to the left of its line, out to the right, so the two never
            // cover each other however close they are. Kept on screen at either edge.
            tag.Visibility = Visibility.Visible;
            tag.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            // DesiredSize counts the tag's own margin, which is where it was last put: left in,
            // the width grew with its last place, so the name jumped across its line or to the
            // left edge - most of all zoomed out, where a mark moves far between draws.
            double tagWidth = tag.DesiredSize.Width - tag.Margin.Left - tag.Margin.Right;
            double left = inPoint ? at - tagWidth + 1 : at + 1;

            if (left < 0) left = at + 1;
            if (left + tagWidth > width) left = at - tagWidth + 1;

            tag.Margin = new Thickness(Math.Max(0, left), 3, 0, 0);
        }
    }

    private bool IsMarkIn(object sender) => ReferenceEquals(sender, MarkInLine) || ReferenceEquals(sender, MarkInTag);

    /// <summary>Takes hold of a mark by its line or its name, to drag it.</summary>
    private void MarkLine_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement grabbed) return;

        LeaveRecordingView();
        Pause();
        HideDetails();

        _markDrag = IsMarkIn(sender);
        _markDragMoved = false;

        grabbed.CaptureMouse();
        e.Handled = true;
    }

    private void MarkLine_Move(object sender, MouseEventArgs e)
    {
        if (_markDrag is not { } inPoint) return;

        if (e.LeftButton != MouseButtonState.Pressed) { EndMarkDrag(); return; }

        DragMarkTo(inPoint, e.GetPosition(TrackCanvas).X);
        e.Handled = true;
    }

    private void MarkLine_Up(object sender, MouseButtonEventArgs e)
    {
        if (_markDrag is null) return;

        EndMarkDrag();
        e.Handled = true;
    }

    private void MarkLine_LostCapture(object sender, MouseEventArgs e) => EndMarkDrag();
}
