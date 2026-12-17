using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>
/// A right click on the timeline's timecode ruler opens a menu where it was clicked, drawn like the
/// Windows 11 desktop's:
///
/// <b>Select</b> picks up the ingest media at that time, to drag left or right.
/// <b>Del1</b> deletes the marked range and cuts the delay: the range is taken out of air, and
/// air jumps ahead past it, so the delay is that much shorter from there on.
/// <b>Del2</b> deletes the marked range to black, as Delete Scene does: black and silence for its
/// whole length, nothing moves and the delay stays as it is.
///
/// Del1 and Del2 need a mark in and a mark out; without both they are greyed out.
/// </summary>
public partial class LiveEditWindow
{
    /// <summary>
    /// The least the delay may be left at by a cut while live: the ten seconds of the no edit zone,
    /// and a few more, so air always has recording ahead of it to jump to.
    /// </summary>
    private const int CutLeavesSeconds = 15;

    private void Ruler_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;

        double width = RulerCanvas.ActualWidth;
        if (width <= 1) return;

        long frame = TimelineZoom.FrameAt(e.GetPosition(RulerCanvas).X, ViewStart, ViewSpan, width, _dayFrames - 1);

        Overlay? item = IngestAt(frame);
        bool marked = _markIn is { } a && _markOut is { } b && b > a;

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DesktopMenu"),
            PlacementTarget = RulerCanvas,
            Placement = PlacementMode.MousePoint,
        };

        menu.Items.Add(Row("Select", "", item is null ? "no ingest media here" : "move left and right",
                           item is not null, () => SelectIngest(item!, frame)));

        menu.Items.Add(new Separator { Style = (Style)FindResource("DesktopMenuSeparator") });

        menu.Items.Add(Row("Del1", "", "delete and cut the delay", marked, CutScene));
        menu.Items.Add(Row("Del2", "", "delete to black", marked, DeleteScene));

        menu.IsOpen = true;
    }

    /// <summary>One row of the menu: an icon, its name, and what it does in grey on the right.</summary>
    private MenuItem Row(string name, string glyph, string what, bool enabled, Action act)
    {
        var row = new MenuItem
        {
            Style = (Style)FindResource("DesktopMenuItem"),
            Header = name,
            InputGestureText = what,
            IsEnabled = enabled,
            Icon = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
            },
        };

        row.Click += (_, _) => act();
        return row;
    }

    /// <summary>
    /// Picks up the ingest media at <paramref name="frame"/>, as a click on it in the ingest lane
    /// does, so it can be dragged left and right there.
    /// </summary>
    private void SelectIngest(Overlay item, long frame)
    {
        LeaveRecordingView();

        if (InNoTouchZone(frame) || !Editable(RulerSpan(item, IngestItems()).From))
        {
            Refuse($"{item.Name} has gone to air, or is about to, so it cannot be moved.");
            return;
        }

        _selected = item;
        _selectedSound = false;
        _audioPiece = null;

        LayerText.Text = $"{item.Name} selected - drag it left or right on the ingest lane to move it. Del removes it.";
        LayerText.Foreground = Brush("Text");

        Draw();
        Focus();
    }

    /// <summary>
    /// Del1: takes the marked range out of air. Air jumps from mark in to mark out, so nothing of the
    /// range goes out and the delay is that much shorter from there on - the opposite of an insert.
    /// The recording itself is untouched; only the EDL says to skip it.
    /// </summary>
    private void CutScene()
    {
        if (_markIn is not { } from || _markOut is not { } to || to <= from) return;

        List<IngestItem> items = IngestItems();

        if (!Editable(from))
        {
            Refuse("NO EDIT ZONE - a scene can only be cut out ahead of the next ten seconds of air.");
            return;
        }

        // A deleted scene or another cut is about the recording itself, and past a cut the ruler is
        // not the recording it was marked on.
        if (CutInside(from, to, items) ||
            _overlays.Any(o => o.IsBlank && RulerSpan(o, items) is var span && span.From < to && span.To > from))
        {
            Refuse("The marked range runs into a deleted scene or a cut. Mark either side of it.");
            return;
        }

        // The ingest media in the range goes with it, on every layer: inserted media comes out, and
        // what is laid over the recording is cut out with the recording under it.
        if (PlanRangeDelete(from, to, out string? onAir) is not { } ingest)
        {
            Refuse(onAir!);
            return;
        }

        RangeRemoval removal = ingest.Removal;

        // Only the recording's part is taken from the delay air already holds: inserted media
        // that has not played was never in it.
        long length = removal.RecordingFrames;

        // While live, air has to have recording ahead of it to jump to.
        if (length > 0 && LiveAir.Shared.Active && DelayCounterFrames() is { } delay && delay - length < CutLeavesSeconds * (long)_rate)
        {
            Refuse($"That cut is {new Timecode(length, _rate)} long and the delay is {new Timecode(delay, _rate)}: " +
                   $"air would run out of recording. A cut can take out at most {new Timecode(Math.Max(0, delay - CutLeavesSeconds * (long)_rate), _rate)} now. " +
                   "Del2 deletes to black without changing the delay.");
            return;
        }

        // All of it inserted media: nothing of the recording to skip, only the media to take out.
        if (length == 0)
        {
            if (removal.Changes.Count == 0) return;

            Remember($"deleting the marked range at {Stamp(from)}");
            ApplyRangeDelete(ingest, from, to);

            _markIn = _markOut = null;
            AfterRangeDelete("inserted media deleted");
            return;
        }

        if (!IngestPlacement.TryPlanCut(removal.CapturedFrom, removal.CapturedTo, out IngestPlan plan, out string? problem))
        {
            Refuse(problem!);
            return;
        }

        var cut = new Overlay
        {
            Path = "",
            StartFrame = plan.StartFrame,
            Plan = plan,
        };

        Remember($"cutting out the scene at {Stamp(from)}");
        ApplyRangeDelete(ingest, from, to);

        _overlays.Add(cut);
        _selected = cut;
        _selectedSound = false;
        _audioPiece = null;
        _markIn = _markOut = null;

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"EDL  scene cut out at {Stamp(from)} - {new Timecode(length, _rate)} taken out of air; the delay is that much shorter from there.",
            @event: "liveedit.scenecut", correlation: cut.Id);

        PushCues("scene cut out");
        FollowAudioLevel(force: true);
        Draw();
        DrawOnAir();
        ShowPosition();
        ShowLayer();
    }
}
