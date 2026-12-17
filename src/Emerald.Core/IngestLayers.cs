namespace Emerald.Core;

/// <summary>An ingest placement and the layer of the timeline it is on: 0 is the bottom layer, V1.</summary>
public readonly record struct LayeredItem(IngestItem Item, int Layer);

/// <summary>
/// What goes to air for part of a placement once the layers are flattened.
/// </summary>
/// <param name="Item">The plan that plays, with an id of its own: the placement's, for its first part.</param>
/// <param name="SourceId">The placement it is part of, for its level and its name.</param>
public readonly record struct AirPiece(IngestItem Item, string SourceId);

/// <summary>
/// Ingest layers: placements stacked on the timeline, the higher layer over the lower one.
///
/// Air plays one thing at a time, so the layers are flattened into one list for it - and for the
/// big screen - before anything is played: where an item on a higher layer covers part of one on a
/// lower layer, the lower one plays up to it and carries on after it, from where it had got to.
/// Picture and sound go together: the higher item replaces both for as long as it runs.
///
/// <b>Only laid-over items stack.</b> An insert lengthens the whole timeline, so it stays on the
/// bottom layer (<see cref="CanStack"/>, <see cref="ForLayer"/>). A higher item may cover one all the
/// same: there it is inserted in the inserted item's place (see <see cref="Flatten"/>), anchored to
/// it by <see cref="IngestPlan.IntoInserts"/>. A cut or a deleted scene is about the recording itself
/// and is never covered. Flattening moves nothing on the ruler: only what plays changes.
/// </summary>
public static class IngestLayers
{
    /// <summary>Most ingest layers a timeline may have.</summary>
    public const int MaxLayers = 8;

    /// <summary>Laid over the recording - overlay, fit to fill, replace - with media: the kind a higher layer can cover.</summary>
    public static bool LaidOver(IngestPlan plan) =>
        !plan.HasNoMedia && plan.Mode is IngestMode.Overlay or IngestMode.FitToFill or IngestMode.Replace;

    /// <summary>
    /// Can go on a layer above V1: laid over, with a picture. Sound alone above another item would
    /// take its picture away as well, so it stays on V1.
    /// </summary>
    public static bool CanStack(IngestPlan plan) => LaidOver(plan) && plan.HasVideo;

    /// <summary>
    /// A plan as it goes on <paramref name="layer"/>. On V1 it is as it was, anchored to the recording
    /// rather than to inserted media (that is for higher layers). Above V1 an insert is laid
    /// over instead - same place, same media, same length - since an insert lengthens the timeline
    /// under every layer: there it covers what is below rather than pushing it along.
    /// </summary>
    public static IngestPlan ForLayer(IngestPlan plan, int layer) =>
        layer <= 0 ? plan with { IntoInserts = null }
        : plan.Mode != IngestMode.Insert
            ? plan
            : plan with
            {
                Mode = plan.Stretched ? IngestMode.FitToFill : IngestMode.Overlay,
                Covers = plan.Frames,
                ShiftsAfterBy = 0,
            };

    /// <summary>
    /// The placements as air plays them: in the order given, with each lower item a higher one covers
    /// cut around it. The bottom layer alone comes back as it was given.
    ///
    /// Worked on the ruler, as the operator sees the layers. Where a higher item lies over the
    /// recording, or over media laid over it, that part of it is laid over the recording, and what
    /// it covers below is cut round it. Where it lies over inserted media, there are no frames of
    /// the recording to cover, so that part of it is inserted instead, in the inserted item's place:
    /// the item below plays up to it, it plays, and the item below carries on after it, all at the
    /// one point of the recording. Nothing moves on the ruler either way: only what plays changes.
    /// </summary>
    public static IReadOnlyList<AirPiece> Flatten(IReadOnlyList<LayeredItem> items)
    {
        var pieces = items.Select(i => (Piece: new AirPiece(i.Item, i.Item.Id ?? i.Item.Path), i.Layer)).ToList();

        if (items.Count == 0 || items.All(i => i.Layer == items[0].Layer)) return pieces.Select(p => p.Piece).ToList();

        // Where each higher item is on the ruler, asked of the timeline as it is drawn.
        List<IngestItem> all = items.Select(i => i.Item).ToList();

        foreach (int layer in items.Select(i => i.Layer).Distinct().Order().Skip(1))
        {
            var tops = items.Where(i => i.Layer == layer && CanStack(i.Item.Plan))
                            .Select(i => (Top: i, From: IngestTimeline.RulerStart(i.Item, all)))
                            .OrderBy(t => t.From)
                            .ToList();

            foreach ((LayeredItem top, long from) in tops)
            {
                // It is replaced by the parts it plays as.
                int self = pieces.FindIndex(p => p.Layer == layer && Same(p.Piece.Item, top.Item));
                if (self >= 0) pieces.RemoveAt(self);

                Lay(pieces, top, from);
            }
        }

        return pieces.Select(p => p.Piece).ToList();
    }

    private static bool Same(IngestItem a, IngestItem b) =>
        a.Id is not null ? a.Id == b.Id : ReferenceEquals(a.Path, b.Path) && a.Plan == b.Plan;

    /// <summary>
    /// Lays <paramref name="top"/>, which starts at <paramref name="from"/> on the ruler, over what
    /// is below it in <paramref name="pieces"/>: inserted in the place of each inserted item it
    /// covers, and laid over the recording in between.
    /// </summary>
    private static void Lay(List<(AirPiece Piece, int Layer)> pieces, LayeredItem top, long from)
    {
        IngestPlan plan = top.Item.Plan;
        long to = from + plan.Frames;
        string source = top.Item.Id ?? top.Item.Path;
        int parts = 0;

        // The ruler as it stands: what is below, and the parts of this layer already laid - its own included.
        List<IngestItem> Below() => pieces.Where(p => p.Layer <= top.Layer).Select(p => p.Piece.Item).ToList();

        // Its own part from ruler frame a for n frames: its id for the first, a new one for the rest.
        IngestItem Part(long a, IngestPlan part) => top.Item with
        {
            Plan = part with
            {
                IntoInserts = null,
                SourceOffset = plan.SourceOffset + (long)Math.Round((a - from) * plan.Speed),
            },
            Id = parts++ == 0 ? top.Item.Id : $"{top.Item.Id ?? top.Item.Path}#{parts}",
        };

        long at = from;

        while (at < to)
        {
            List<IngestItem> below = Below();

            // The inserted item under this frame, if any, and where it is.
            (int Index, long Start)? under = null;

            for (int n = 0; n < pieces.Count && under is null; n++)
            {
                (AirPiece piece, int pieceLayer) = pieces[n];

                if (pieceLayer >= top.Layer || piece.Item.Plan.Mode != IngestMode.Insert) continue;

                long start = IngestTimeline.RulerStart(piece.Item, below);
                if (at >= start && at < start + piece.Item.Plan.Frames) under = (n, start);
            }

            if (under is { } u)
            {
                (AirPiece piece, int pieceLayer) = pieces[u.Index];
                IngestPlan insert = piece.Item.Plan;

                long into = at - u.Start;
                long frames = Math.Min(to, u.Start + insert.Frames) - at;

                var replacing = new List<(AirPiece, int)>();

                if (into > 0)
                    replacing.Add((piece with { Item = piece.Item with { Plan = IngestPlacement.Piece(insert, 0, into) } }, pieceLayer));

                replacing.Add((new AirPiece(Part(at, plan with
                {
                    Mode = IngestMode.Insert,
                    StartFrame = insert.StartFrame,
                    Frames = frames,
                    Covers = frames,
                    ShiftsAfterBy = frames,
                }), source), top.Layer));

                long rest = insert.Frames - into - frames;

                if (rest > 0)
                    replacing.Add((new AirPiece(
                        piece.Item with
                        {
                            Plan = IngestPlacement.Piece(insert, into + frames, rest),
                            Id = $"{piece.Item.Id ?? piece.Item.Path}|{source}",
                        },
                        piece.SourceId), pieceLayer));

                pieces.RemoveAt(u.Index);
                pieces.InsertRange(u.Index, replacing);

                at += frames;
                continue;
            }

            // The recording here, up to the next inserted item or the end of the top one.
            long next = to;

            foreach (IngestItem item in below)
            {
                if (item.Plan.Mode != IngestMode.Insert) continue;

                long start = IngestTimeline.RulerStart(item, below);
                if (start > at && start < next) next = start;
            }

            long captured = IngestTimeline.At(at, below).CapturedFrame;
            long length = next - at;

            CutRound(pieces, top.Layer, captured, captured + length, source);

            IngestPlan over = plan with
            {
                Mode = plan.Mode == IngestMode.Replace ? (plan.Stretched ? IngestMode.FitToFill : IngestMode.Overlay) : plan.Mode,
                StartFrame = captured,
                Frames = length,
                Covers = length,
                ShiftsAfterBy = 0,
            };

            // After everything at or before its frame of the recording: the inserts there go in
            // before that frame, so it plays after them.
            int place = pieces.FindLastIndex(p => p.Piece.Item.Plan.StartFrame <= captured) + 1;
            pieces.Insert(place, (new AirPiece(Part(at, over), source), top.Layer));

            at = next;
        }
    }

    /// <summary>
    /// Cuts every lower item laid over the recording round <c>[from, to)</c> of it: the part before
    /// keeps its place, the part after carries on from where it had got to.
    /// </summary>
    private static void CutRound(List<(AirPiece Piece, int Layer)> pieces, int layer, long from, long to, string by)
    {
        for (int n = pieces.Count - 1; n >= 0; n--)
        {
            (AirPiece piece, int pieceLayer) = pieces[n];
            IngestPlan under = piece.Item.Plan;

            if (pieceLayer >= layer || !LaidOver(under) || under.IntoInserts is not null) continue;

            long start = under.StartFrame, end = start + under.Frames;
            if (to <= start || from >= end) continue;

            var parts = new List<(AirPiece, int)>();

            if (from > start)
                parts.Add((piece with { Item = piece.Item with { Plan = IngestPlacement.Piece(under, 0, from - start) } }, pieceLayer));

            if (to < end)
                parts.Add((new AirPiece(
                    piece.Item with
                    {
                        Plan = IngestPlacement.Piece(under, to - start, end - to),
                        Id = $"{piece.Item.Id}|{by}",
                    },
                    piece.SourceId), pieceLayer));

            pieces.RemoveAt(n);
            pieces.InsertRange(n, parts);
        }
    }

    // ------------------------------------------------------------------ deleting a marked range

    /// <summary>
    /// What deleting <paramref name="from"/>..<paramref name="to"/> of the ruler does to the ingest
    /// media there, on every layer: the part of each item inside the range goes, and what is left
    /// either side of it stays where it was, playing what it played.
    ///
    /// Inserted media has no recording under it, so its part in the range simply comes out: the
    /// insert is that much shorter, and so is the delay it adds. Media laid over the recording loses
    /// its part in the range, and the recording under it is the caller's to delete with it (to
    /// black, or cut out). Anything laid on a higher layer over inserted media after the range keeps
    /// to the same media, as far into what is left of the inserts there.
    ///
    /// Deleted scenes and cuts are left as they are: the caller refuses a range that runs into them.
    /// </summary>
    /// <returns>
    /// Each item changed, by its index in <paramref name="items"/>, and the stretch of the recording
    /// the range shows outside inserted media - empty when the range is all inserted media.
    /// </returns>
    public static RangeRemoval RemoveRange(IReadOnlyList<LayeredItem> items, long from, long to)
    {
        List<IngestItem> raw = items.Select(i => i.Item).ToList();
        var changes = new List<RangeChange>();
        long inserted = 0;

        long capturedFrom = IngestTimeline.Anchor(from, raw).CapturedFrame;
        long capturedTo = IngestTimeline.Anchor(to, raw).CapturedFrame;

        // How much of the inserts at one point of the recording the range takes.
        long TakenAt(long captured)
        {
            long runStart = IngestTimeline.RunStart(captured, raw);
            long runEnd = runStart + IngestTimeline.InsertedAt(captured, raw);

            return Math.Max(0, Math.Min(to, runEnd) - Math.Max(from, runStart));
        }

        for (int i = 0; i < items.Count; i++)
        {
            (IngestItem item, int layer) = items[i];
            IngestPlan plan = item.Plan;

            if (plan.HasNoMedia) continue;

            long start = IngestTimeline.RulerStart(item, raw);
            long end = start + plan.Frames;

            if (end <= from || start >= to)
            {
                // After the range, over inserts it takes some of: as far into what is left of them.
                if (start >= to && plan.IntoInserts is { } into && TakenAt(plan.StartFrame) is > 0 and var taken)
                    changes.Add(new RangeChange(i, plan with { IntoInserts = Math.Max(0, into - taken) }, null));

                continue;
            }

            if (plan.Mode == IngestMode.Insert) inserted += Math.Min(end, to) - Math.Max(start, from);

            IngestPlan? head = start < from ? IngestPlacement.Piece(plan, 0, from - start) : null;
            IngestPlan? tail = null;

            if (end > to)
            {
                tail = IngestPlacement.Piece(plan, to - start, end - to);

                // An insert's rest stays at its point of the recording. Anything else carries on from
                // what is at the end of the range: the recording there, or - on a higher layer -
                // inserted media, as far into it as is left once the range has gone.
                if (plan.Mode != IngestMode.Insert)
                {
                    (long captured, long? into) = IngestTimeline.Anchor(to, raw);

                    tail = tail.Value with
                    {
                        StartFrame = captured,
                        IntoInserts = into is { } n && layer > 0 ? Math.Max(0, n - TakenAt(captured)) : null,
                    };
                }
            }

            changes.Add(new RangeChange(i, head, tail));
        }

        return new RangeRemoval(changes, capturedFrom, Math.Max(capturedFrom, capturedTo), inserted);
    }
}

/// <summary>
/// One item a deleted range changes: <paramref name="Head"/> is what it becomes - the part before
/// the range, or its new anchor when it lies after it - and <paramref name="Tail"/> the part after
/// the range, a new item of its own. Both null: the item was wholly inside the range, and goes.
/// </summary>
public readonly record struct RangeChange(int Index, IngestPlan? Head, IngestPlan? Tail);

/// <summary>What deleting a marked range does (see <see cref="IngestLayers.RemoveRange"/>).</summary>
/// <param name="Changes">The items changed.</param>
/// <param name="CapturedFrom">Where the recording the range shows begins.</param>
/// <param name="CapturedTo">Where it ends; the same as <paramref name="CapturedFrom"/> when the range is all inserted media.</param>
/// <param name="InsertedFrames">How much inserted media comes out: how much shorter the delay is.</param>
public sealed record RangeRemoval(IReadOnlyList<RangeChange> Changes, long CapturedFrom, long CapturedTo, long InsertedFrames)
{
    /// <summary>The length of recording the range shows.</summary>
    public long RecordingFrames => CapturedTo - CapturedFrom;
}
