namespace Emerald.Core;

/// <summary>How a piece of ingest media is laid against the recording it is dropped on.</summary>
public enum IngestMode
{
    /// <summary>
    /// Plays over the captured media, replacing its video and audio, for as long as the ingest
    /// media runs. The recording underneath is not moved and nothing is sped up — the item
    /// simply covers part of it.
    /// </summary>
    Overlay,

    /// <summary>
    /// Fills the marked range exactly, changing speed to do it. Longer material is sped up,
    /// shorter material slowed down, so the range is covered end to end with no gap and no
    /// overrun. The one mode that alters the media's own rate.
    /// </summary>
    FitToFill,

    /// <summary>
    /// Covers the marked range at the media's own speed, starting at its own first frame. A
    /// shorter range cuts it off early; a longer range leaves the rest of the recording playing
    /// after it finishes.
    /// </summary>
    Replace,

    /// <summary>
    /// Goes in before the recording rather than over it: the item plays, then the captured media
    /// resumes. Everything after the insertion point moves later by the item's length, so the
    /// timeline — and the delay — grows.
    /// </summary>
    Insert,

    /// <summary>
    /// A scene taken out: the marked range of the recording does not go to air at all, and the
    /// recording after it follows straight on. The opposite of an insert - it takes no time on
    /// the timeline, and everything after it moves <i>earlier</i> by the range's length, so the
    /// delay shrinks by that much. No media: the placement's path is empty.
    /// </summary>
    Cut,

    /// <summary>
    /// A scene deleted from air without being taken out of time: the marked range goes out as
    /// black picture and silence, for exactly as long as it runs. The recording goes by unseen
    /// underneath, a frame for every frame of black, so nothing after it moves, the timeline keeps
    /// its length, and the delay is not touched. No media: the placement's path is empty.
    ///
    /// This is what Delete makes. It is an instruction in the EDL, not a change to the recording:
    /// the captured files are never touched, and shortening or removing the instruction puts the
    /// original frames back on air.
    /// </summary>
    Blank,
}

/// <summary>
/// Which of an ingest item's tracks go to air.
///
/// Its picture and sound together is the ordinary case. Video only leaves the sound to whatever
/// would have been there - the recording's, under a mode that lays over it, and silence under an
/// insert, where the recording is waiting. Audio only is the same the other way round: the
/// recording's picture under a mode that lays over it, black under an insert. An insert of either
/// still takes its full length, so the delay grows exactly as it does for one with both.
/// </summary>
public enum IngestTracks
{
    Both,
    VideoOnly,
    AudioOnly,
}

/// <summary>
/// Where a dropped item lands and what it does to the recording.
///
/// <paramref name="Frames"/> is how long the item occupies the timeline, which is not always its
/// own length: fit-to-fill stretches it and replace can cut it short.
/// </summary>
/// <param name="Covers">
/// The stretch of recording this placement governs. The same as <paramref name="Frames"/> except
/// under <see cref="IngestMode.Replace"/> with a range longer than the media, where the rest of
/// the range is the original playing on.
/// </param>
/// <param name="Speed">
/// What the media's own rate is multiplied by. 1 everywhere but fit-to-fill. Above 1 is faster
/// than recorded, below 1 slower.
/// </param>
/// <param name="ShiftsAfterBy">
/// How many frames everything after this placement moves later. Zero for the three modes that
/// lay over the recording, and the item's length for an insert.
/// </param>
/// <param name="Tracks">Which of the item's tracks go to air: picture and sound, or one of them.</param>
/// <param name="SourceOffset">
/// How far into its own file the item starts, in frames of the file at the timeline's rate. 0 for a
/// file played from its top; more for the rest of an item another was dropped on top of.
/// </param>
/// <param name="IntoInserts">
/// For an item on a layer above V1 laid over inserted media rather than the recording: how far,
/// in ruler frames, into the inserts at <paramref name="StartFrame"/> it starts. An inserted item
/// has no frames of the recording of its own - every frame of it is at the one point of the
/// recording it went in at - so the recording's frame alone cannot say where on it something
/// starts. Null for everything else: it starts on the recording's own frame StartFrame, after
/// whatever is inserted there.
/// </param>
public readonly record struct IngestPlan(
    IngestMode Mode,
    long StartFrame,
    long Frames,
    long Covers,
    double Speed,
    long ShiftsAfterBy,
    IngestTracks Tracks = IngestTracks.Both,
    long SourceOffset = 0,
    long? IntoInserts = null)
{
    public long EndFrame => StartFrame + Frames;

    /// <summary>The item's picture goes to air. Not for a cut or a blank, which have no media.</summary>
    public bool HasVideo => !HasNoMedia && Tracks != IngestTracks.AudioOnly;

    /// <summary>The item's sound goes to air. Not for a cut or a blank, which have no media.</summary>
    public bool HasAudio => !HasNoMedia && Tracks != IngestTracks.VideoOnly;

    /// <summary>An instruction about the recording rather than a piece of media: a cut or a blank.</summary>
    public bool HasNoMedia => Mode is IngestMode.Cut or IngestMode.Blank;

    /// <summary>True when the media is not playing at its recorded rate.</summary>
    public bool Stretched => Math.Abs(Speed - 1) > 0.0001;
}

/// <summary>
/// Working out what a dropped ingest item does.
///
/// Pure, and separate from the dropping, because these four rules are the whole substance of the
/// feature and the differences between them are easy to get subtly wrong — three of them cover
/// the recording and one lengthens it; two take their span from the marks and two from where the
/// pointer was; exactly one changes the speed. A mistake in any of that is a transmission that
/// runs to the wrong length.
/// </summary>
public static class IngestPlacement
{
    /// <summary>
    /// Plans a placement, or says why it cannot be made.
    ///
    /// <paramref name="dropFrame"/> is where the pointer was, used by the modes that start
    /// there. <paramref name="markIn"/> and <paramref name="markOut"/> are the marked range,
    /// required by the two modes defined in terms of it.
    /// </summary>
    public static bool TryPlan(IngestMode mode, long ingestFrames, long dropFrame,
                              long? markIn, long? markOut,
                              out IngestPlan plan, out string? problem,
                              IngestTracks tracks = IngestTracks.Both)
    {
        plan = default;
        problem = null;

        if (ingestFrames <= 0)
        {
            problem = "The length of that file could not be read, so it cannot be placed.";
            return false;
        }

        if (dropFrame < 0) dropFrame = 0;

        long range = 0;

        // The two modes that are defined by the marked range cannot be planned without one, and
        // saying so is better than quietly falling back to the drop point - which would put
        // material on air at a time nobody chose.
        if (mode is IngestMode.FitToFill or IngestMode.Replace)
        {
            if (markIn is not { } from || markOut is not { } to || to <= from)
            {
                problem = mode == IngestMode.FitToFill
                    ? "Fit-to-fill needs a marked range to fill. Mark in and out first."
                    : "Replace needs a marked range to replace. Mark in and out first.";
                return false;
            }

            range = to - from;
        }

        plan = mode switch
        {
            IngestMode.Overlay => new IngestPlan(
                mode, dropFrame, ingestFrames, ingestFrames, 1, 0),

            // The range is covered exactly, and the speed is whatever makes that true. More
            // material than room means faster than recorded.
            IngestMode.FitToFill => new IngestPlan(
                mode, markIn!.Value, range, range, ingestFrames / (double)range, 0),

            // Its own speed, cut off by the end of the range. What it does not cover of the
            // range is the original carrying on, which is why Covers and Frames differ here.
            IngestMode.Replace => new IngestPlan(
                mode, markIn!.Value, Math.Min(ingestFrames, range), range, 1, 0),

            // Laid in rather than over, so everything after it moves later by its length.
            IngestMode.Insert => new IngestPlan(
                mode, dropFrame, ingestFrames, ingestFrames, 1, ingestFrames),

            _ => default,
        };

        // Which tracks go out changes nothing about where the item sits or how long it runs: an
        // audio-only insert lengthens the delay exactly as one with its picture does.
        plan = plan with { Tracks = tracks };
        return true;
    }

    /// <summary>
    /// Plans taking a scene out: the marked range of the recording, in recording frames, will not
    /// go to air. Zero length on the timeline, and it pulls everything after it earlier by the
    /// range - so <see cref="IngestPlan.ShiftsAfterBy"/> is negative.
    /// </summary>
    public static bool TryPlanCut(long? markIn, long? markOut, out IngestPlan plan, out string? problem)
    {
        plan = default;
        problem = null;

        if (markIn is not { } from || markOut is not { } to || to <= from)
        {
            problem = "Deleting a scene needs a marked range. Mark in and out first.";
            return false;
        }

        plan = new IngestPlan(IngestMode.Cut, Math.Max(0, from), 0, to - Math.Max(0, from), 1,
                              -(to - Math.Max(0, from)));
        return true;
    }

    /// <summary>
    /// Plans deleting a scene by blanking it: the marked range, in ruler frames, goes to air as
    /// black and silence for its whole length. Unlike a cut it covers the range rather than taking
    /// it out, so <see cref="IngestPlan.ShiftsAfterBy"/> is zero and nothing after it moves.
    /// </summary>
    public static bool TryPlanBlank(long? markIn, long? markOut, out IngestPlan plan, out string? problem)
    {
        plan = default;
        problem = null;

        if (markIn is not { } from || markOut is not { } to || to <= from)
        {
            problem = "Deleting a scene needs a marked range. Mark in and out first.";
            return false;
        }

        from = Math.Max(0, from);

        if (to <= from)
        {
            problem = "The marked range is before the start of the day.";
            return false;
        }

        plan = new IngestPlan(IngestMode.Blank, from, to - from, to - from, 1, 0);
        return true;
    }

    /// <summary>
    /// A placement moved to <paramref name="start"/> and made <paramref name="frames"/> long, by
    /// dragging it on the timeline.
    ///
    /// The same length is a move: everything about it but where it starts is kept. A new length
    /// plays the same media in it - the frames of the file it was using, no more and no fewer - so
    /// the speed is whatever makes them fit: longer is slowed down, shorter sped up. That is a fit
    /// to fill, and anything laid over the recording becomes one. An insert stays an insert,
    /// lengthening the delay by its new length.
    /// </summary>
    public static IngestPlan Retimed(IngestPlan plan, long start, long frames)
    {
        start = Math.Max(0, start);

        if (frames == plan.Frames || plan.HasNoMedia || frames <= 0) return plan with { StartFrame = start };

        double used = plan.Frames * plan.Speed;
        double speed = used / frames;

        return plan.Mode == IngestMode.Insert
            ? plan with { StartFrame = start, Frames = frames, Covers = frames, Speed = speed, ShiftsAfterBy = frames }
            : plan with { Mode = IngestMode.FitToFill, StartFrame = start, Frames = frames, Covers = frames, Speed = speed, ShiftsAfterBy = 0 };
    }

    /// <summary>
    /// An item dropped on top of one already on the timeline, <paramref name="into"/> ruler frames
    /// into it: the plans that take the old one's place, in the order they play. The old item up
    /// to the drop, the new one, and the rest of the old one after it - started that far into its
    /// file. Laid over (overlay, fit to fill, replace), the new one hides that much of the old one
    /// and the whole still runs as long as it did; inserted, it hides nothing and pushes the rest
    /// along by its length.
    ///
    /// Over an insert there are no recording frames to cover, so the new item is an insert for as
    /// far as the old one ran, and laid over the recording after that: the timeline keeps the
    /// length it had, and what runs past the old item's end covers the recording as it would have.
    /// </summary>
    /// <returns>Each plan, and whether it is the dropped item's (else the old one's).</returns>
    public static IReadOnlyList<(IngestPlan Plan, bool Dropped)> LayOver(IngestPlan under, long into, IngestPlan dropped)
    {
        var plans = new List<(IngestPlan Plan, bool Dropped)>();

        into = Math.Clamp(into, 0, Math.Max(0, under.Frames - 1));

        bool underCovers = under.Mode != IngestMode.Insert;
        long hidden = dropped.Mode == IngestMode.Insert ? 0 : Math.Min(dropped.Frames, under.Frames - into);
        long start = underCovers ? under.StartFrame + into : under.StartFrame;

        if (into > 0) plans.Add((Piece(under, 0, into), false));

        if (dropped.Mode == IngestMode.Insert || underCovers)
        {
            plans.Add((dropped with { StartFrame = start }, true));
        }
        else
        {
            long first = Math.Min(dropped.Frames, under.Frames - into);

            plans.Add((dropped with
            {
                Mode = IngestMode.Insert, StartFrame = start, Frames = first, Covers = first, ShiftsAfterBy = first,
            }, true));

            if (dropped.Frames > first)
                plans.Add((dropped with
                {
                    Mode = dropped.Stretched ? IngestMode.FitToFill : IngestMode.Overlay,
                    StartFrame = start,
                    Frames = dropped.Frames - first,
                    Covers = dropped.Frames - first,
                    ShiftsAfterBy = 0,
                    SourceOffset = dropped.SourceOffset + (long)Math.Round(first * dropped.Speed),
                }, true));
        }

        long rest = under.Frames - into - hidden;
        if (rest > 0) plans.Add((Piece(under, into + hidden, rest), false));

        return plans;
    }

    /// <summary>
    /// Part of a placement: <paramref name="frames"/> of it from <paramref name="from"/> frames in, started that
    /// far into its file. A replace becomes what it is once cut - an overlay, or a fit to fill when stretched.
    /// </summary>
    public static IngestPlan Piece(IngestPlan of, long from, long frames) => of with
        {
            Mode = of.Mode == IngestMode.Replace ? (of.Stretched ? IngestMode.FitToFill : IngestMode.Overlay) : of.Mode,
            // Over inserted media every frame is at the one point of the recording: a later part of
            // it is further into the inserts there, not later in the recording.
            StartFrame = of.Mode == IngestMode.Insert || of.IntoInserts is not null ? of.StartFrame : of.StartFrame + from,
            IntoInserts = of.IntoInserts is { } into ? into + from : null,
            Frames = frames,
            Covers = frames,
            ShiftsAfterBy = of.Mode == IngestMode.Insert ? frames : 0,
            SourceOffset = of.SourceOffset + (long)Math.Round(from * of.Speed),
        };

    /// <summary>
    /// What a plan does, in a sentence, for the timeline block and the log.
    ///
    /// Written from the plan rather than from the mode, so it states what will actually happen
    /// to this item at this length — "sped up to 1.42x" is the fact an operator needs, and the
    /// mode's name alone does not carry it.
    /// </summary>
    public static string Describe(IngestPlan plan, int rate)
    {
        string length = $"{plan.Frames:N0} frames ({new Timecode(plan.Frames, rate)})";

        string tracks = plan.HasNoMedia ? "" : plan.Tracks switch
        {
            IngestTracks.VideoOnly => plan.Mode == IngestMode.Insert
                ? "video only, silent - "
                : "video only, the recording's sound carries on - ",
            IngestTracks.AudioOnly => plan.Mode == IngestMode.Insert
                ? "audio only, over black - "
                : "audio only, over the recording's picture - ",
            _ => "",
        };

        return tracks + plan.Mode switch
        {
            IngestMode.Overlay =>
                $"over the recording for {length}",

            IngestMode.FitToFill when plan.Speed > 1 =>
                $"filling {length}, sped up to {plan.Speed:0.###}x",

            IngestMode.FitToFill when plan.Speed < 1 =>
                $"filling {length}, slowed to {plan.Speed:0.###}x",

            IngestMode.FitToFill =>
                $"filling {length} at its own speed",

            IngestMode.Replace when plan.Covers > plan.Frames =>
                $"replacing {length} of a {plan.Covers:N0}-frame range; " +
                $"the last {plan.Covers - plan.Frames:N0} frames are the original",

            IngestMode.Replace =>
                $"replacing {length}",

            IngestMode.Insert =>
                $"inserted for {length}; everything after moves {plan.ShiftsAfterBy:N0} frames later",

            IngestMode.Cut =>
                $"{plan.Covers:N0} frames ({new Timecode(plan.Covers, rate)}) taken out; " +
                $"everything after moves {plan.Covers:N0} frames earlier",

            IngestMode.Blank =>
                $"{length} of black and silence in place of the recording; " +
                "the timeline and the delay are unchanged",

            _ => length,
        };
    }
}
