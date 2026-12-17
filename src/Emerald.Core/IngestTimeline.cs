namespace Emerald.Core;

/// <summary>
/// A piece of ingest media and how it was placed. <paramref name="Id"/> tells apart two items that
/// are otherwise the same - the same file inserted twice, back to back at one point of the
/// recording - so each is found at its own place on the ruler.
/// </summary>
public readonly record struct IngestItem(string Path, IngestPlan Plan, string? Id = null);

/// <summary>
/// What should be playing at one frame of the timeline.
/// </summary>
/// <param name="Path">
/// The ingest file to play, or null when the captured recording is what plays here.
/// </param>
/// <param name="Offset">
/// How far into <paramref name="Path"/> to be, in frames of that file at its own rate. Only
/// meaningful when <paramref name="Path"/> is set.
/// </param>
/// <param name="Speed">What to multiply the file's rate by. 1 unless a fit-to-fill is stretching it.</param>
/// <param name="CapturedFrame">
/// Which frame of the captured recording this timeline frame corresponds to.
///
/// The two differ once anything has been <see cref="IngestMode.Insert"/>ed: an insert adds its
/// own length to the timeline, so everything after it shows captured material from earlier than
/// its position on the ruler would suggest. This is the number the recording is looked up by.
/// </param>
/// <param name="Id">
/// Which item plays here (<see cref="IngestItem.Id"/>). Two pieces of one file - the same media on
/// two layers, or one item played round another - have one path and are still two things to play.
/// </param>
public readonly record struct TimelineAt(string? Path, long Offset, double Speed, long CapturedFrame, string? Id = null)
{
    /// <summary>True when an ingest item is covering the recording here.</summary>
    public bool OnIngest => Path is not null;
}

/// <summary>
/// Turns a frame of the timeline into what plays there.
///
/// This is what makes the four placement modes mean something rather than being a label on a
/// block. All four come down to two questions at any given frame — is an ingest item covering
/// this moment, and how much has the timeline been lengthened by inserts before it — and both
/// are answered here, once, so the player and the position readout cannot disagree.
///
/// <b>Coordinates.</b> A plan's StartFrame is in captured frames, which is what the operator
/// pointed at when they dropped it. An insert pushes everything after it along, so a placement's
/// position on the ruler is its planned start plus the length of every insert that finished
/// before it. That accumulation is why this walks the list in order rather than testing each
/// placement independently.
/// </summary>
public static class IngestTimeline
{
    /// <summary>
    /// What plays at <paramref name="frame"/> of the timeline.
    ///
    /// Placements are taken in start order. Overlapping ones are resolved in favour of the first
    /// that covers the frame, which is the one laid down earliest — two items over the same
    /// moment is a mistake, and picking consistently is better than picking by whichever
    /// happened to sort last.
    /// </summary>
    public static TimelineAt At(long frame, IReadOnlyList<IngestItem> items)
    {
        long shift = 0;

        foreach (IngestItem item in Ordered(items))
        {
            IngestPlan plan = item.Plan;

            // Laid over inserted media on a higher layer: not where its recording frame says, and
            // never what plays from this list - the layers flattened say that (IngestLayers).
            if (plan.IntoInserts is not null) continue;

            // Where this placement actually sits on the ruler, once the inserts and cuts before
            // it have moved it.
            long start = plan.StartFrame + shift;

            if (frame < start) break;              // ordered, so nothing later can cover it

            // A blank has no media and moves nothing: the recording is still what runs here, and
            // it is the player's business to show it as black. See BlankAt.
            if (plan.Mode == IngestMode.Blank) continue;

            // A cut takes no time on the ruler: from its point on, the recording carries on from
            // the far side of the range it took out.
            if (plan.Mode == IngestMode.Cut)
            {
                shift -= plan.Covers;
                continue;
            }

            if (frame < start + plan.Frames)
            {
                long into = frame - start;

                // Frames into the file itself. A stretched item covers Frames of timeline with
                // Frames * Speed of its own material, so the offset runs faster than the ruler.
                long offset = plan.SourceOffset + (long)Math.Round(into * plan.Speed);

                return new TimelineAt(item.Path, offset, plan.Speed, frame - shift, item.Id);
            }

            // Past it. An insert has lengthened the timeline, so everything from here on shows
            // captured material from earlier than the ruler says.
            if (plan.Mode == IngestMode.Insert) shift += plan.Frames;
        }

        return new TimelineAt(null, 0, 1, frame - shift);
    }

    /// <summary>
    /// How much longer the timeline is than the recording, which is how much the delay grows -
    /// negative when more has been cut out than inserted.
    ///
    /// Inserts add their length and cuts take theirs away; the other three modes cover the
    /// recording rather than changing its length.
    /// </summary>
    public static long AddedFrames(IReadOnlyList<IngestItem> items) =>
        items.Sum(i => i.Plan.Mode switch
        {
            IngestMode.Insert => i.Plan.Frames,
            IngestMode.Cut => -i.Plan.Covers,
            _ => 0L,
        });

    /// <summary>
    /// Where a frame of the captured recording appears on the ruler.
    ///
    /// The inverse of <see cref="TimelineAt.CapturedFrame"/>, and needed for drawing: the blocks
    /// are laid out from the recording's own frames, and an insert pushes everything at or after
    /// it along the ruler while a cut pulls it back. A frame inside a cut is not on the ruler at
    /// all; it is given the point the cut sits at, which is where the recording resumes. With
    /// neither this is the identity, so it costs nothing in the ordinary case.
    /// </summary>
    public static long RulerFrameOf(long capturedFrame, IReadOnlyList<IngestItem> items)
    {
        long shift = 0;

        foreach (IngestItem item in Ordered(items))
        {
            IngestPlan plan = item.Plan;

            if (plan.StartFrame > capturedFrame) break;

            // At or before this frame: the insert plays first, so the captured frame is after it.
            if (plan.Mode == IngestMode.Insert) shift += plan.Frames;

            if (plan.Mode == IngestMode.Cut)
                shift -= Math.Min(plan.Covers, capturedFrame - plan.StartFrame);
        }

        return capturedFrame + shift;
    }

    /// <summary>
    /// Where a placement sits on the ruler, which is not its planned start once inserts and cuts
    /// are in play. For drawing.
    /// </summary>
    public static long RulerStart(IngestItem item, IReadOnlyList<IngestItem> items)
    {
        long at = item.Plan.StartFrame;

        // Laid over inserted media: that far into the inserts at its point of the recording -
        // and no further than their end, should they have become shorter since.
        if (item.Plan.IntoInserts is { } into && item.Plan.Mode != IngestMode.Insert)
            return RunStart(at, items) + Math.Clamp(into, 0, InsertedAt(at, items));

        bool insert = item.Plan.Mode == IngestMode.Insert;
        long shift = 0;

        foreach (IngestItem other in Ordered(items))
        {
            // Inserts at its own point of the recording go in before that frame, so anything else
            // there - laid over the recording, a cut, a deleted scene - comes after all of them.
            if (!insert && other.Plan.Mode == IngestMode.Insert && other.Plan.StartFrame == at)
            {
                shift += other.Plan.Frames;
                continue;
            }

            if (ReferenceEquals(other.Path, item.Path) &&
                other.Plan.StartFrame == item.Plan.StartFrame &&
                (item.Id is null || other.Id == item.Id))
                break;

            if (other.Plan.StartFrame > item.Plan.StartFrame) break;

            // At the same point of the recording, the ones listed first play first - as At walks
            // them, and as the transmitter fires them. Without an Id the item cannot be found among
            // them, so it is taken to be the first, as it always was.
            if (other.Plan.StartFrame == item.Plan.StartFrame && (item.Id is null || other == item)) break;

            if (other.Plan.Mode == IngestMode.Insert) shift += other.Plan.Frames;
            if (other.Plan.Mode == IngestMode.Cut) shift -= other.Plan.Covers;
        }

        return item.Plan.StartFrame + shift;
    }

    /// <summary>
    /// Where on the ruler the inserts at <paramref name="capturedFrame"/> of the recording begin:
    /// the frame itself when nothing is inserted there.
    /// </summary>
    public static long RunStart(long capturedFrame, IReadOnlyList<IngestItem> items) =>
        RulerFrameOf(capturedFrame, items) - InsertedAt(capturedFrame, items);

    /// <summary>How long, in all, the inserts at <paramref name="capturedFrame"/> of the recording are.</summary>
    public static long InsertedAt(long capturedFrame, IReadOnlyList<IngestItem> items)
    {
        long frames = 0;

        foreach (IngestItem item in items)
            if (item.Plan.Mode == IngestMode.Insert && item.Plan.StartFrame == capturedFrame)
                frames += item.Plan.Frames;

        return frames;
    }

    /// <summary>
    /// What an item laid over the timeline from <paramref name="rulerFrame"/> on is anchored to: the
    /// frame of the recording it starts on, or - where inserted media is what is on the ruler there -
    /// the point of the recording that media went in at and how far into it the frame is (see
    /// <see cref="IngestPlan.IntoInserts"/>). For a higher layer, which covers whatever is below it.
    /// </summary>
    public static (long CapturedFrame, long? IntoInserts) Anchor(long rulerFrame, IReadOnlyList<IngestItem> items)
    {
        foreach (IngestItem item in items)
        {
            if (item.Plan.Mode != IngestMode.Insert) continue;

            long start = RulerStart(item, items);

            if (rulerFrame >= start && rulerFrame < start + item.Plan.Frames)
                return (item.Plan.StartFrame, rulerFrame - RunStart(item.Plan.StartFrame, items));
        }

        return (At(rulerFrame, items).CapturedFrame, null);
    }

    /// <summary>
    /// The stretch of the ruler around <paramref name="rulerFrame"/> that the recording plays
    /// straight through: from the end of the last placement or cut at or before it, to the start
    /// of the next one after it (<see cref="long.MaxValue"/> when there is none).
    ///
    /// For following a player along the ruler. Inside the run, a frame further into the file is
    /// that much further along; at its end something else plays, which the player cannot know.
    /// </summary>
    public static (long From, long To) RunAround(long rulerFrame, IReadOnlyList<IngestItem> items)
    {
        long from = 0, to = long.MaxValue;

        foreach (IngestItem item in items)
        {
            long start = RulerStart(item, items);
            long end = item.Plan.Mode == IngestMode.Cut ? start : start + item.Plan.Frames;

            if (start > rulerFrame) to = Math.Min(to, start);
            if (end <= rulerFrame) from = Math.Max(from, end);
        }

        return (from, to);
    }

    /// <summary>
    /// The blank covering <paramref name="rulerFrame"/>, if any: the deleted scene that puts black
    /// and silence on air there in place of the recording.
    /// </summary>
    public static IngestItem? BlankAt(long rulerFrame, IReadOnlyList<IngestItem> items)
    {
        foreach (IngestItem item in items)
        {
            if (item.Plan.Mode != IngestMode.Blank) continue;

            long start = RulerStart(item, items);
            if (rulerFrame >= start && rulerFrame < start + item.Plan.Frames) return item;
        }

        return null;
    }

    /// <summary>One continuous run of a segment, after inserts and cuts have cut it up.</summary>
    /// <param name="CapturedStart">Where this piece starts in the recording.</param>
    /// <param name="Frames">How long it runs.</param>
    /// <param name="RulerStart">Where it is drawn and played.</param>
    public readonly record struct Piece(long CapturedStart, long Frames, long RulerStart)
    {
        public long RulerEnd => RulerStart + Frames;
    }

    /// <summary>
    /// A segment broken at every insert that lands inside it, and with every cut taken out of it.
    ///
    /// <b>Why a segment has to be cut at all.</b> An insert does not cover the recording, it goes
    /// in between — so a two-minute segment with something inserted fifteen seconds in is no
    /// longer one continuous block on the ruler. It is fifteen seconds, then the inserted item,
    /// then the remaining hundred and five. Drawn as a single block it would run straight under
    /// the inserted item and claim time that now belongs to something else. A cut is the other
    /// way round: the range it took out is not on the ruler at all, so it is left out.
    ///
    /// A segment with neither inside it comes back as one piece at its own position, so the
    /// ordinary case is unchanged and costs one list.
    /// </summary>
    public static IReadOnlyList<Piece> Split(long capturedStart, long frames,
                                             IReadOnlyList<IngestItem> items)
    {
        var pieces = new List<Piece>();

        if (frames <= 0) return pieces;

        long end = capturedStart + frames;

        List<(long From, long To)> cuts = items
            .Where(i => i.Plan.Mode == IngestMode.Cut &&
                        i.Plan.StartFrame < end && i.Plan.StartFrame + i.Plan.Covers > capturedStart)
            .Select(i => (i.Plan.StartFrame, i.Plan.StartFrame + i.Plan.Covers))
            .ToList();

        // Every place the segment changes: an insert strictly inside it (one exactly at the start
        // pushes the whole segment along rather than cutting it, which RulerFrameOf already
        // handles), and both ends of every cut that reaches into it.
        List<long> bounds = items
            .Where(i => i.Plan.Mode == IngestMode.Insert)
            .Select(i => i.Plan.StartFrame)
            .Concat(cuts.SelectMany(c => new[] { c.From, c.To }))
            .Where(at => at > capturedStart && at < end)
            .Append(capturedStart)
            .Append(end)
            .Distinct()
            .OrderBy(at => at)
            .ToList();

        for (int i = 0; i + 1 < bounds.Count; i++)
        {
            long from = bounds[i], to = bounds[i + 1];

            if (cuts.Any(c => from >= c.From && to <= c.To)) continue;

            pieces.Add(new Piece(from, to - from, RulerFrameOf(from, items)));
        }

        return pieces;
    }

    /// <summary>
    /// The recording's own frames that a stretch of the ruler shows, in the order it shows them:
    /// a run for each stretch the recording plays straight through.
    ///
    /// The ruler is not the recording once anything is inserted or cut. Marks are ruler frames, so
    /// taken as recording frames an export came from too early by every insert before it and too
    /// late by every deleted scene. Inside the range an inserted item has no recording frames, and
    /// a scene cut out is not on the ruler, so both are left out and the recording either side of
    /// them comes back as two runs. Media laid over the recording does not move it: the recording
    /// under it is still the recording's.
    /// </summary>
    /// <param name="recordingFrom">The first frame of the recording on this ruler.</param>
    /// <param name="recordingTo">One past its last frame.</param>
    public static IReadOnlyList<(long From, long To)> RecordingRuns(long rulerFrom, long rulerTo,
                                                                    long recordingFrom, long recordingTo,
                                                                    IReadOnlyList<IngestItem> items)
    {
        var runs = new List<(long From, long To)>();

        if (rulerTo <= rulerFrom || recordingTo <= recordingFrom) return runs;

        foreach (Piece piece in Split(recordingFrom, recordingTo - recordingFrom, items).OrderBy(p => p.RulerStart))
        {
            long from = Math.Max(rulerFrom, piece.RulerStart);
            long to = Math.Min(rulerTo, piece.RulerEnd);

            if (to <= from) continue;

            long capturedFrom = piece.CapturedStart + (from - piece.RulerStart);
            long capturedTo = capturedFrom + (to - from);

            // Carries straight on from the run before - two pieces split only by an item laid
            // over them, or where a segment boundary fell - so it is the same run.
            if (runs.Count > 0 && runs[^1].To == capturedFrom)
                runs[^1] = (runs[^1].From, capturedTo);
            else
                runs.Add((capturedFrom, capturedTo));
        }

        return runs;
    }

    /// <summary>
    /// What a stretch of the ruler plays, in order: the recording, or a piece of ingest media, for
    /// each stretch where that does not change. For exporting what the timeline shows.
    ///
    /// <paramref name="items"/> are the items as air plays them - the layers flattened - so where a
    /// higher layer covers a lower item, it is the higher one that is here. A deleted scene is left
    /// out, and so is any recording outside <paramref name="recordingFrom"/>..<paramref name="recordingTo"/>:
    /// there is nothing there to export. A scene cut is not on the ruler at all.
    /// </summary>
    public static IReadOnlyList<TimelineSpan> Spans(long rulerFrom, long rulerTo, long recordingFrom, long recordingTo,
                                                    IReadOnlyList<IngestItem> items)
    {
        var spans = new List<TimelineSpan>();
        if (rulerTo <= rulerFrom) return spans;

        // Only where an item begins or ends can what plays change.
        var bounds = new SortedSet<long> { rulerFrom, rulerTo };

        foreach (IngestItem item in items)
        {
            long start = RulerStart(item, items);

            foreach (long edge in new[] { start, start + (item.Plan.Mode == IngestMode.Cut ? 0 : item.Plan.Frames) })
                if (edge > rulerFrom && edge < rulerTo) bounds.Add(edge);
        }

        List<long> edges = bounds.ToList();

        for (int i = 0; i + 1 < edges.Count; i++)
        {
            long from = edges[i], length = edges[i + 1] - from;
            TimelineAt at = At(from, items);

            if (at.OnIngest)
            {
                IngestItem item = items.FirstOrDefault(x => x.Id is not null && x.Id == at.Id && x.Path == at.Path);
                if (item.Path is null) item = items.First(x => x.Path == at.Path);

                if (spans.Count > 0 && spans[^1] is { Item: { } before } last && before.Id == item.Id && before.Path == item.Path &&
                    last.RulerFrom + last.Frames == from)
                    spans[^1] = last with { Frames = last.Frames + length };
                else
                    spans.Add(new TimelineSpan(from, length, at.CapturedFrame, item, at.Offset));

                continue;
            }

            if (BlankAt(from, items) is not null) continue;

            // The recording, as far as there is any.
            long captured = Math.Max(at.CapturedFrame, recordingFrom);
            long end = Math.Min(at.CapturedFrame + length, recordingTo);
            if (end <= captured) continue;

            long ruler = from + (captured - at.CapturedFrame);

            if (spans.Count > 0 && spans[^1] is { Item: null } run && run.CapturedFrom + run.Frames == captured &&
                run.RulerFrom + run.Frames == ruler)
                spans[^1] = run with { Frames = run.Frames + (end - captured) };
            else
                spans.Add(new TimelineSpan(ruler, end - captured, captured, null, 0));
        }

        return spans;
    }

    /// <summary>
    /// The items in start order. A list already in order - which is how Live Edit hands them over -
    /// is walked as it is: sorting it again was done several times every frame, once per segment
    /// on screen at every redraw. The same order either way, because the sort is a stable one.
    ///
    /// At one point of the recording the inserts come first, in the order listed: they go in before
    /// that frame, and anything else there - laid over the recording, a cut - is about the frame
    /// itself, so it comes after them. That is also the order air fires them in (LiveCues.Due).
    /// </summary>
    private static IEnumerable<IngestItem> Ordered(IReadOnlyList<IngestItem> items)
    {
        for (int i = 1; i < items.Count; i++)
            if (Before(items[i], items[i - 1]))
                return items.OrderBy(item => item.Plan.StartFrame).ThenBy(item => item.Plan.Mode == IngestMode.Insert ? 0 : 1);

        return items;
    }

    private static bool Before(IngestItem a, IngestItem b) =>
        a.Plan.StartFrame < b.Plan.StartFrame ||
        (a.Plan.StartFrame == b.Plan.StartFrame && a.Plan.Mode == IngestMode.Insert && b.Plan.Mode != IngestMode.Insert);
}

/// <summary>
/// A stretch of the ruler that plays one thing straight through (see <see cref="IngestTimeline.Spans"/>).
/// </summary>
/// <param name="RulerFrom">Where it starts on the ruler.</param>
/// <param name="Frames">How long it runs on the ruler.</param>
/// <param name="CapturedFrom">
/// The recording's frame at its start: the recording that plays, or for media laid over the
/// recording, the recording under it. For inserted media, the point it went in at.
/// </param>
/// <param name="Item">The ingest piece that plays, or null when it is the recording.</param>
/// <param name="SourceOffset">For a piece, how far into its file it is at the start.</param>
public readonly record struct TimelineSpan(long RulerFrom, long Frames, long CapturedFrom, IngestItem? Item, long SourceOffset);
