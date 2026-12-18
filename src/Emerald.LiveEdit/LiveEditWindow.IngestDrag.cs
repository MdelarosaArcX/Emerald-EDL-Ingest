using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>
/// Ingest media on the timeline taken hold of with the pointer, as a graphic is: the middle moves
/// it, an edge makes it longer or shorter. A new length plays the same media in it, slowed down or
/// sped up - a fit to fill (see <see cref="IngestPlacement.Retimed"/>).
///
/// An item stops against its neighbours rather than running over them, so dragging one up to the
/// next closes the gap exactly, and near another edit's edge, a mark or the playhead it goes onto
/// it. Nothing that air has reached, or is about to, can be moved: the whole item plays at the new
/// speed, so even its end cannot be stretched once it has started.
/// </summary>
public partial class LiveEditWindow
{
    /// <summary>How near an item's end, in pixels, the pointer stretches it rather than moving it.</summary>
    private const double IngestEdgePixels = 6;

    /// <summary>How far, in pixels, the pointer has to move before a click on an item becomes a drag.</summary>
    private const double IngestDragStartPixels = 3;

    private enum IngestGrip { Body, Start, End }

    private sealed record IngestDrag(
        Overlay Item, IngestGrip Grip, IngestPlan Original, int OriginalLayer, long RulerStart, double DownX, double DownY,
        long PrevEnd, long NextStart, string Key);

    private IngestDrag? _ingestDrag;
    private bool _ingestDragMoved;
    private int _ingestDragSerial;

    /// <summary>
    /// The ingest media item drawn under a point of the ingest lane: on the layer the point is in, and
    /// which part of it. The item is one block - picture and sound - so anywhere on it is the item.
    /// </summary>
    private (Overlay Item, IngestGrip Grip)? IngestUnder(double x, double y)
    {
        double width = IngestCanvas.ActualWidth;
        if (width <= 1) return null;

        int layer = LayerAt(y);
        List<IngestItem> items = IngestItems();

        foreach (Overlay overlay in _overlays.Where(o => o.IsMedia && o.Layer == layer))
        {
            (long from, long to) = RulerSpan(overlay, items);

            double x0 = (from - ViewStart) / (double)ViewSpan * width;
            double x1 = (to - ViewStart) / (double)ViewSpan * width;

            if (x < x0 - 2 || x > x1 + 2) continue;

            // A narrow block is all body: there would be no middle left to move it by.
            bool roomy = x1 - x0 > IngestEdgePixels * 3;

            IngestGrip grip = roomy && x - x0 <= IngestEdgePixels ? IngestGrip.Start
                            : roomy && x1 - x <= IngestEdgePixels ? IngestGrip.End
                            : IngestGrip.Body;

            return (overlay, grip);
        }

        return null;
    }

    /// <summary>
    /// A click on the ingest lane: on an item it is selected - the whole item, picture and sound - and the playhead goes there as before, and it is held,
    /// ready to be dragged: along, or up and down onto another layer. Elsewhere it seeks and scrubs.
    /// </summary>
    private void Ingest_Click(object sender, MouseButtonEventArgs e)
    {
        Point at = e.GetPosition(IngestCanvas);
        double x = at.X;

        if (IngestUnder(x, at.Y) is not { } hit)
        {
            PickIngest(x, IngestCanvas.ActualWidth, sound: false);
            return;
        }

        LeaveRecordingView();

        long frame = TimelineZoom.FrameAt(x, ViewStart, ViewSpan, IngestCanvas.ActualWidth, _dayFrames - 1);

        if (InNoTouchZone(frame))
        {
            Refuse("NO EDIT ZONE - the next ten seconds of air cannot be selected or changed.");
            return;
        }

        _audioPiece = null;
        _selected = hit.Item;
        _selectedSound = false;

        Pause();
        Seek(frame);
        ShowLayer();
        Focus();

        (long from, long to) = RulerSpan(hit.Item, IngestItems());

        // What it may not run into on its own layer: the nearest items either side of it.
        (long prevEnd, long nextStart) = NeighboursOn(hit.Item.Layer, hit.Item, from, to);

        _ingestDrag = new IngestDrag(hit.Item, hit.Grip, hit.Item.Plan!.Value, hit.Item.Layer, from, x, at.Y, prevEnd, nextStart,
                                     $"ingest-drag-{hit.Item.Id}-{++_ingestDragSerial}");
        _ingestDragMoved = false;

        IngestCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void Ingest_Move(object sender, MouseEventArgs e)
    {
        Point point = e.GetPosition(IngestCanvas);
        double x = point.X;

        if (_ingestDrag is not { } drag)
        {
            if (_panning || _scrubOn is not null) return;

            Cursor? want = IngestUnder(x, point.Y) switch
            {
                { Grip: IngestGrip.Body } => Cursors.SizeAll,
                { } => Cursors.SizeWE,
                null => null,
            };
            if (!ReferenceEquals(IngestCanvas.Cursor, want)) IngestCanvas.Cursor = want;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) { EndIngestDrag(); return; }

        if (!_ingestDragMoved && Math.Abs(x - drag.DownX) < IngestDragStartPixels &&
            Math.Abs(point.Y - drag.DownY) < IngestDragStartPixels * 2)
            return;

        double width = IngestCanvas.ActualWidth;
        if (width <= 1) return;

        long delta = (long)Math.Round((x - drag.DownX) / width * ViewSpan);

        // Up or down onto another layer by the middle of it; an edge only makes it longer or shorter.
        int layer = drag.Grip == IngestGrip.Body ? LayerAt(point.Y) : drag.OriginalLayer;

        // Any item goes on any layer: an insert taken above V1 is laid over there instead, and
        // brought back down in the same drag it is an insert again.
        IngestPlan o = IngestLayers.ForLayer(drag.Original, layer);
        long from = drag.RulerStart, to = drag.RulerStart + o.Frames;

        switch (drag.Grip)
        {
            case IngestGrip.Body:
            {
                long start = from + delta;

                // Its start or its end onto a nearby edge, whichever is nearer one.
                long? s = SnapIngest(start, drag.Item), t = SnapIngest(start + o.Frames, drag.Item);
                if (s is { } ss && (t is not { } tt || Math.Abs(ss - start) <= Math.Abs(tt - (start + o.Frames)))) start = ss;
                else if (t is { } te) start = te - o.Frames;

                // Stops against what is on that layer; where there is no room there, it stays where it was -
                // but brought down onto V1 where V1 has media of its own, it goes in between, as an insert.
                if (FitOn(layer, drag.Item, Math.Max(0, start), o.Frames) is { } fits)
                    from = fits;
                else if (layer == 0 && o.Mode != IngestMode.Insert && EdgeOnV1(drag.Item, Math.Max(0, start), o.Frames) is { } edge)
                {
                    o = o with { Mode = IngestMode.Insert, Covers = o.Frames, ShiftsAfterBy = o.Frames, IntoInserts = null };
                    from = edge;
                }
                else return;

                to = from + o.Frames;
                break;
            }

            case IngestGrip.Start:
            {
                long start = SnapIngest(from + delta, drag.Item) ?? from + delta;
                from = Math.Clamp(start, drag.PrevEnd, to - 1);
                break;
            }

            default:
            {
                long end = SnapIngest(to + delta, drag.Item) ?? to + delta;

                // An insert pushes what follows along rather than running into it.
                long most = o.Mode == IngestMode.Insert ? _dayFrames : drag.NextStart;
                to = Math.Clamp(end, from + 1, Math.Max(from + 1, most));
                break;
            }
        }

        // Where the rest of the timeline puts that ruler frame in the recording, which is what a
        // plan is in. Asked of the other items alone: this one is what is being placed.
        List<IngestItem> others = _overlays
            .Where(v => v.Plan is not null && !ReferenceEquals(v, drag.Item))
            .Select(v => new IngestItem(v.Path, v.Plan!.Value, v.Id))
            .OrderBy(i => i.Plan.StartFrame)
            .ToList();

        // Above V1 it may lie over inserted media, which has no frames of the recording of its own:
        // anchored there by how far into the inserts it starts.
        (long captured, long? into) = layer > 0
            ? IngestTimeline.Anchor(from, others)
            : (IngestTimeline.At(from, others).CapturedFrame, null);

        IngestPlan after = IngestPlacement.Retimed(o, captured, to - from) with { IntoInserts = into };

        if (drag.Item.Plan is { } now && now == after && drag.Item.Layer == layer) return;

        bool quiet = _ingestDragMoved;   // said once per drag, not on every pixel

        if (!Editable(drag.RulerStart) || !Editable(from))
        {
            if (!quiet)
                Refuse($"NO EDIT ZONE - {drag.Item.Name} has gone to air or is about to, so it cannot be moved or " +
                       "stretched: a new length changes the speed of all of it.");
            _ingestDragMoved = true;
            return;
        }

        if (StackProblem(drag.Item, after, layer, from, to) is { } problem)
        {
            if (!quiet || layer != drag.Item.Layer) Refuse(problem);
            _ingestDragMoved = true;
            return;
        }

        // What it adds to the delay: its new length, less what it added already as an insert.
        long grows = after.Mode == IngestMode.Insert
            ? after.Frames - (drag.Item.Plan is { Mode: IngestMode.Insert } was ? was.Frames : 0)
            : 0;

        if (grows > 0 && !InsertFits(grows, out string? tooLong))
        {
            if (!quiet) Refuse(tooLong!);
            _ingestDragMoved = true;
            return;
        }

        if (!_ingestDragMoved) Freeze(true, "dragging ingest media");
        _ingestDragMoved = true;

        Remember(drag.Grip == IngestGrip.Body ? $"moving {drag.Item.Name}" : $"stretching {drag.Item.Name}", drag.Key);

        drag.Item.Plan = after;
        drag.Item.StartFrame = after.StartFrame;
        drag.Item.Layer = layer;

        // Inserts at one point of the recording play in the order listed: in the list where it comes
        // out at the place it was dragged to.
        if (after.Mode == IngestMode.Insert && RulerSpan(drag.Item, IngestItems()).From != from)
        {
            _overlays.Remove(drag.Item);
            PlaceAtRuler(drag.Item, from);
        }

        Draw();
        ShowLayer();
        e.Handled = true;
    }

    /// <summary>
    /// Where an item <paramref name="frames"/> long, wanted at <paramref name="start"/>, goes on a layer
    /// without running over anything on it: there, or against the nearer edge of what is in the way.
    /// Null when there is no room near it.
    /// </summary>
    private long? FitOn(int layer, Overlay except, long start, long frames)
    {
        List<IngestItem> items = IngestItems();
        List<(long From, long To)> taken = _overlays
            .Where(o => o.IsMedia && o.Layer == layer && !ReferenceEquals(o, except))
            .Select(o => RulerSpan(o, items))
            .ToList();

        bool Free(long at) => at >= 0 && at + frames <= _dayFrames && !taken.Any(t => at < t.To && at + frames > t.From);

        if (Free(start)) return start;

        List<long> tries = taken.SelectMany(t => new[] { t.To, t.From - frames })
                                .Where(Free)
                                .OrderBy(at => Math.Abs(at - start))
                                .ToList();

        return tries.Count > 0 && Math.Abs(tries[0] - start) <= Math.Max(frames, FramesPerPixel() * 40) ? tries[0] : null;
    }

    /// <summary>
    /// Where on V1 an item <paramref name="frames"/> long, wanted at <paramref name="start"/>, goes
    /// in as an insert when V1 has media of its own there: the nearer edge of the item it lands on.
    /// Null when it lands on none.
    /// </summary>
    private long? EdgeOnV1(Overlay except, long start, long frames)
    {
        List<IngestItem> items = IngestItems().Where(i => i.Id != except.Id).ToList();

        (long From, long To)? on = _overlays
            .Where(o => o.IsMedia && o.Layer == 0 && !ReferenceEquals(o, except))
            .Select(o => RulerSpan(o, items))
            .Where(s => start < s.To && start + frames > s.From)
            .OrderBy(s => Math.Abs(s.From - start))
            .Select(s => ((long From, long To)?)s)
            .FirstOrDefault();

        return on is { } s ? (start - s.From <= s.To - start ? s.From : s.To) : null;
    }

    private void Ingest_Up(object sender, MouseButtonEventArgs e)
    {
        if (_ingestDrag is null) return;

        EndIngestDrag();
        e.Handled = true;
    }

    private void Ingest_LostCapture(object sender, MouseEventArgs e) => EndIngestDrag();

    private void EndIngestDrag()
    {
        if (_ingestDrag is not { } drag) return;

        _ingestDrag = null;
        IngestCanvas.ReleaseMouseCapture();
        IngestCanvas.Cursor = null;

        bool layered = drag.Item.Layer != drag.OriginalLayer;
        bool changed = _ingestDragMoved && (layered || (drag.Item.Plan is { } now && now != drag.Original));
        _ingestDragMoved = false;

        if (!changed) return;

        IngestPlan plan = drag.Item.Plan!.Value;
        long at = IngestTimeline.RulerStart(new IngestItem(drag.Item.Path, plan, drag.Item.Id), IngestItems());

        string what = plan.Frames != drag.Original.Frames ? "stretched"
                    : layered && drag.Original.Mode == IngestMode.Insert && plan.Mode != IngestMode.Insert
                        ? $"moved to V{drag.Item.Layer + 1} (laid over there, no longer an insert)"
                    : layered && drag.Original.Mode != IngestMode.Insert && plan.Mode == IngestMode.Insert
                        ? $"moved to V{drag.Item.Layer + 1} (inserted there, between the media V{drag.Item.Layer + 1} has at that point)"
                    : layered ? $"moved to V{drag.Item.Layer + 1}"
                    : "moved";

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"EDL  {drag.Item.Name} {what} at {Stamp(at)} - " +
            $"{Stamp(at + plan.Frames)}: {IngestPlacement.Describe(plan, _rate)}.",
            @event: "liveedit.ingestmoved", correlation: drag.Item.Id, file: drag.Item.Path);

        PushCues(plan.Frames != drag.Original.Frames ? "ingest media stretched"
                 : layered ? "ingest media moved to another layer" : "ingest media moved");
        Draw();
        DrawOnAir();
        ShowLayer();
        Focus();
    }

    /// <summary>
    /// The edge within <see cref="MarkSnapPixels"/> of <paramref name="frame"/> that a dragged item
    /// goes onto: another edit's start or end, a mark, or the playhead. Null when none is near.
    /// </summary>
    private long? SnapIngest(long frame, Overlay dragged)
    {
        double width = IngestCanvas.ActualWidth;
        if (width <= 1) return null;

        long window = (long)Math.Floor(MarkSnapPixels * ViewSpan / width);
        if (window < 1) return null;

        var edges = new List<long> { _at };
        if (_markIn is { } mi) edges.Add(mi);
        if (_markOut is { } mo) edges.Add(mo);

        List<IngestItem> items = IngestItems();

        foreach (Overlay other in _overlays.Where(o => o.Plan is not null && !ReferenceEquals(o, dragged)))
        {
            (long from, long to) = RulerSpan(other, items);
            edges.Add(from);
            if (to != from) edges.Add(to);
        }

        long? best = null;

        foreach (long edge in edges)
            if (Math.Abs(edge - frame) <= window && (best is not { } b || Math.Abs(edge - frame) < Math.Abs(b - frame)))
                best = edge;

        return best;
    }

    // ------------------------------------------------------------------ dropping on top of an item

    /// <summary>
    /// The ingest item a drop starting at <paramref name="rulerStart"/> lands inside, to be laid on
    /// top of. Laid over, only a picture on a picture: an audio-only drop, or one on an audio-only
    /// item, goes where it always did. Inserted, any item it lands strictly inside - one at an
    /// item's first frame goes in before it. Only items on <paramref name="layer"/> count: on a
    /// higher layer the drop covers what is below without cutting it.
    /// </summary>
    private Overlay? UnderDrop(long rulerStart, IngestPlan dropped, int layer)
    {
        List<IngestItem> items = IngestItems();

        foreach (Overlay overlay in _overlays)
        {
            if (overlay.Plan is not { HasNoMedia: false } plan || overlay.Layer != layer) continue;

            bool inserting = dropped.Mode == IngestMode.Insert;
            if (!inserting && !(plan.HasVideo && dropped.HasVideo)) continue;

            (long from, long to) = RulerSpan(overlay, items);

            if (inserting ? rulerStart > from && rulerStart < to : rulerStart >= from && rulerStart < to)
                return overlay;
        }

        return null;
    }

    /// <summary>
    /// Puts <paramref name="placed"/> on top of <paramref name="under"/>: the pieces
    /// <see cref="IngestPlacement.LayOver"/> made, in its place in the list. The old item keeps
    /// its first piece - its id, so air knows it - and its level goes with its other piece.
    /// </summary>
    private void LayOverItem(Overlay under, Overlay placed, IReadOnlyList<(IngestPlan Plan, bool Dropped)> pieces)
    {
        int at = Math.Max(0, _overlays.IndexOf(under));
        _overlays.Remove(under);

        bool underUsed = false, placedUsed = false;
        var laid = new List<Overlay>();

        foreach ((IngestPlan plan, bool dropped) in pieces)
        {
            Overlay piece;

            if (dropped)
            {
                piece = placedUsed ? new Overlay { Path = placed.Path, StartFrame = plan.StartFrame, GainDb = placed.GainDb, Layer = under.Layer } : placed;
                placedUsed = true;
            }
            else
            {
                piece = underUsed ? new Overlay { Path = under.Path, StartFrame = plan.StartFrame, GainDb = under.GainDb, Layer = under.Layer } : under;
                underUsed = true;
            }

            piece.StartFrame = plan.StartFrame;
            piece.Plan = plan;
            piece.Layer = under.Layer;
            laid.Add(piece);
        }

        _overlays.InsertRange(Math.Min(at, _overlays.Count), laid);

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"EDL  {placed.Name} laid on top of {under.Name}, which now runs in {laid.Count(o => o.Path == under.Path && !ReferenceEquals(o, placed))} piece(s) round it.",
            @event: "liveedit.layover", correlation: placed.Id);
    }

    /// <summary>
    /// Adds an item where it lands on the ruler at <paramref name="rulerStart"/>. Items at the same
    /// point of the recording - inserts back to back - play in the order they are listed, so the new
    /// one goes in the list where it comes out at the place it was dropped: after an insert when
    /// dropped at its end, before one when dropped at its start.
    /// </summary>
    private void PlaceAtRuler(Overlay placed, long rulerStart)
    {
        _overlays.Add(placed);

        if (RulerSpan(placed, IngestItems()).From == rulerStart) return;

        for (int i = 0; i < _overlays.Count; i++)
        {
            _overlays.Remove(placed);
            _overlays.Insert(i, placed);

            if (RulerSpan(placed, IngestItems()).From == rulerStart) return;
        }

        _overlays.Remove(placed);
        _overlays.Add(placed);
    }
}
