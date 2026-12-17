using Emerald.Core;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>
/// The four ways a dropped item sits against the recording.
///
/// These rules are the whole substance of the feature and they differ in ways that are easy to
/// confuse: three lay over the recording and one lengthens it, two take their span from the
/// marked range and two from where the pointer was, and exactly one changes the speed. Getting
/// any of it wrong is a transmission that runs to the wrong length, which is why each rule is
/// pinned separately here rather than being read off the implementation.
/// </summary>
public sealed class IngestPlacementTests
{
    private const int Rate = 25;

    private static IngestPlan Plan(IngestMode mode, long ingest, long drop = 1000,
                                   long? markIn = null, long? markOut = null)
    {
        Assert.True(IngestPlacement.TryPlan(mode, ingest, drop, markIn, markOut,
                                            out IngestPlan plan, out string? problem),
                    problem);
        return plan;
    }

    private static string Refuse(IngestMode mode, long ingest, long drop = 1000,
                                 long? markIn = null, long? markOut = null)
    {
        Assert.False(IngestPlacement.TryPlan(mode, ingest, drop, markIn, markOut, out _,
                                             out string? problem));
        Assert.NotNull(problem);
        return problem!;
    }

    // ------------------------------------------------------------------ overlay

    [Fact]
    public void Overlay_sits_where_it_was_dropped_for_its_own_length()
    {
        IngestPlan plan = Plan(IngestMode.Overlay, ingest: 500, drop: 1000);

        Assert.Equal(1000, plan.StartFrame);
        Assert.Equal(500, plan.Frames);
        Assert.Equal(500, plan.Covers);
        Assert.Equal(1, plan.Speed);
        Assert.False(plan.Stretched);
    }

    [Fact]
    public void Overlay_does_not_move_what_follows_it()
    {
        Assert.Equal(0, Plan(IngestMode.Overlay, 500).ShiftsAfterBy);
    }

    [Fact]
    public void Overlay_needs_no_marked_range()
    {
        Assert.True(IngestPlacement.TryPlan(IngestMode.Overlay, 500, 1000, null, null,
                                            out _, out _));
    }

    [Theory]
    [InlineData(IngestMode.Overlay)]
    [InlineData(IngestMode.Insert)]
    public void The_other_two_modes_stay_where_they_were_dropped_even_with_marks_set(IngestMode mode)
    {
        // Only Fit to fill and Replace are defined by the marked range. Marks get set for all
        // sorts of reasons, and a drop while they happen to be set is not a request to use
        // them - these two go where the pointer was and leave the range alone.
        IngestPlan plan = Plan(mode, ingest: 300, drop: 7_000, markIn: 2000, markOut: 2400);

        Assert.Equal(7_000, plan.StartFrame);
        Assert.Equal(300, plan.Frames);
        Assert.Equal(1, plan.Speed);
    }

    // ------------------------------------------------------------------ fit to fill

    [Fact]
    public void Fit_to_fill_covers_the_marked_range_exactly()
    {
        IngestPlan plan = Plan(IngestMode.FitToFill, ingest: 500, markIn: 2000, markOut: 2250);

        Assert.Equal(2000, plan.StartFrame);
        Assert.Equal(250, plan.Frames);
        Assert.Equal(2250, plan.EndFrame);
    }

    [Fact]
    public void Fit_to_fill_speeds_up_material_longer_than_the_range()
    {
        // 500 frames of media into 250 frames of room: twice as fast.
        IngestPlan plan = Plan(IngestMode.FitToFill, ingest: 500, markIn: 2000, markOut: 2250);

        Assert.Equal(2.0, plan.Speed, 4);
        Assert.True(plan.Stretched);
    }

    [Fact]
    public void Fit_to_fill_slows_material_shorter_than_the_range()
    {
        // 250 frames of media into 500 frames of room: half speed.
        IngestPlan plan = Plan(IngestMode.FitToFill, ingest: 250, markIn: 2000, markOut: 2500);

        Assert.Equal(0.5, plan.Speed, 4);
        Assert.True(plan.Stretched);
    }

    [Fact]
    public void Fit_to_fill_at_an_exact_length_changes_no_speed()
    {
        IngestPlan plan = Plan(IngestMode.FitToFill, ingest: 500, markIn: 2000, markOut: 2500);

        Assert.Equal(1.0, plan.Speed, 4);
        Assert.False(plan.Stretched);
    }

    [Fact]
    public void Fit_to_fill_ignores_where_the_pointer_was()
    {
        // It is defined by the range, so the drop point must not leak into it.
        Assert.Equal(2000, Plan(IngestMode.FitToFill, 500, drop: 99_999,
                                markIn: 2000, markOut: 2250).StartFrame);
    }

    [Theory]
    [InlineData(IngestMode.FitToFill)]
    [InlineData(IngestMode.Replace)]
    public void Both_range_modes_land_on_the_marks_wherever_the_file_was_dropped(IngestMode mode)
    {
        // The behaviour an operator expects after marking in and out: the item goes in the
        // marks, not under the pointer. True of these two whatever the drop point - before the
        // range, inside it, miles past it.
        foreach (long drop in new long[] { 0, 1_000, 2_100, 50_000 })
        {
            IngestPlan plan = Plan(mode, ingest: 300, drop: drop, markIn: 2000, markOut: 2400);

            Assert.Equal(2000, plan.StartFrame);

            // And it governs the whole of the marked range, whether it fills it with its own
            // material or hands the tail back to the recording.
            Assert.Equal(400, plan.Covers);
        }
    }

    // ------------------------------------------------------------------ replace

    [Fact]
    public void Replace_keeps_its_own_speed()
    {
        IngestPlan plan = Plan(IngestMode.Replace, ingest: 500, markIn: 2000, markOut: 2500);

        Assert.Equal(1, plan.Speed);
        Assert.False(plan.Stretched);
    }

    [Fact]
    public void Replace_is_cut_short_by_a_range_shorter_than_the_media()
    {
        IngestPlan plan = Plan(IngestMode.Replace, ingest: 500, markIn: 2000, markOut: 2200);

        Assert.Equal(200, plan.Frames);     // only what fits goes out
        Assert.Equal(200, plan.Covers);
    }

    [Fact]
    public void Replace_leaves_the_rest_of_the_range_to_the_original()
    {
        // 300 frames of media in a 500-frame range: it occupies 300 and the original plays the
        // remaining 200. Covers is the range; Frames is the item.
        IngestPlan plan = Plan(IngestMode.Replace, ingest: 300, markIn: 2000, markOut: 2500);

        Assert.Equal(300, plan.Frames);
        Assert.Equal(500, plan.Covers);
        Assert.Equal(200, plan.Covers - plan.Frames);
    }

    [Fact]
    public void Replace_does_not_move_what_follows_it()
    {
        Assert.Equal(0, Plan(IngestMode.Replace, 300, markIn: 2000, markOut: 2500).ShiftsAfterBy);
    }

    // ------------------------------------------------------------------ insert

    [Fact]
    public void Insert_goes_in_at_the_drop_point_and_pushes_everything_later()
    {
        IngestPlan plan = Plan(IngestMode.Insert, ingest: 500, drop: 1000);

        Assert.Equal(1000, plan.StartFrame);
        Assert.Equal(500, plan.Frames);
        Assert.Equal(500, plan.ShiftsAfterBy);
    }

    [Fact]
    public void Insert_is_the_only_mode_that_lengthens_the_timeline()
    {
        Assert.Equal(0, Plan(IngestMode.Overlay, 500).ShiftsAfterBy);
        Assert.Equal(0, Plan(IngestMode.FitToFill, 500, markIn: 0, markOut: 250).ShiftsAfterBy);
        Assert.Equal(0, Plan(IngestMode.Replace, 500, markIn: 0, markOut: 250).ShiftsAfterBy);
        Assert.Equal(500, Plan(IngestMode.Insert, 500).ShiftsAfterBy);
    }

    // ------------------------------------------------------------------ refusals

    [Fact]
    public void The_range_modes_are_refused_without_a_range()
    {
        Assert.Contains("marked range", Refuse(IngestMode.FitToFill, 500));
        Assert.Contains("marked range", Refuse(IngestMode.Replace, 500));

        // One mark alone is not a range.
        Assert.Contains("marked range", Refuse(IngestMode.FitToFill, 500, markIn: 100));
        Assert.Contains("marked range", Refuse(IngestMode.Replace, 500, markOut: 100));
    }

    [Fact]
    public void An_inverted_or_empty_range_is_refused_rather_than_dividing_by_zero()
    {
        Assert.Contains("marked range", Refuse(IngestMode.FitToFill, 500, markIn: 500, markOut: 500));
        Assert.Contains("marked range", Refuse(IngestMode.FitToFill, 500, markIn: 500, markOut: 400));
    }

    [Fact]
    public void Media_of_unknown_length_is_refused_in_every_mode()
    {
        foreach (IngestMode mode in Enum.GetValues<IngestMode>())
            Assert.Contains("could not be read",
                            Refuse(mode, ingest: 0, markIn: 0, markOut: 250));
    }

    [Fact]
    public void A_drop_before_the_start_of_the_day_is_pulled_back_to_it()
    {
        Assert.Equal(0, Plan(IngestMode.Overlay, 500, drop: -50).StartFrame);
    }

    // ------------------------------------------------------------------ what it says

    [Fact]
    public void A_stretched_plan_says_its_speed_rather_than_only_its_mode()
    {
        string said = IngestPlacement.Describe(
            Plan(IngestMode.FitToFill, 500, markIn: 2000, markOut: 2250), Rate);

        Assert.Contains("sped up", said);
        Assert.Contains("2x", said);

        string slowed = IngestPlacement.Describe(
            Plan(IngestMode.FitToFill, 250, markIn: 2000, markOut: 2500), Rate);

        Assert.Contains("slowed", slowed);
    }

    [Fact]
    public void A_replace_that_does_not_fill_the_range_says_what_the_original_keeps()
    {
        string said = IngestPlacement.Describe(
            Plan(IngestMode.Replace, 300, markIn: 2000, markOut: 2500), Rate);

        Assert.Contains("original", said);
        Assert.Contains("200", said);
    }

    [Fact]
    public void An_insert_says_how_far_it_moves_what_follows()
    {
        string said = IngestPlacement.Describe(Plan(IngestMode.Insert, 500), Rate);

        Assert.Contains("moves", said);
        Assert.Contains("500", said);
    }

    // ------------------------------------------------------------------ dragged on the timeline

    private static IngestPlan Overlay(long ingest, long at)
    {
        Assert.True(IngestPlacement.TryPlan(IngestMode.Overlay, ingest, at, null, null, out IngestPlan plan, out string? problem), problem);
        return plan;
    }

    [Fact]
    public void Moved_without_a_new_length_only_its_start_changes()
    {
        IngestPlan before = Overlay(250, 1000);

        IngestPlan after = IngestPlacement.Retimed(before, 1300, 250);

        Assert.Equal(before with { StartFrame = 1300 }, after);
        Assert.Equal(IngestMode.Overlay, after.Mode);
    }

    [Fact]
    public void Stretched_longer_it_becomes_a_fit_to_fill_slowed_down()
    {
        IngestPlan after = IngestPlacement.Retimed(Overlay(250, 1000), 1000, 500);

        Assert.Equal(IngestMode.FitToFill, after.Mode);
        Assert.Equal(500, after.Frames);
        Assert.Equal(500, after.Covers);
        Assert.Equal(0.5, after.Speed, 6);
        Assert.Equal(0, after.ShiftsAfterBy);
    }

    [Fact]
    public void Shortened_it_is_sped_up_and_still_plays_all_the_media_it_did()
    {
        IngestPlan after = IngestPlacement.Retimed(Overlay(250, 1000), 1100, 125);

        Assert.Equal(1100, after.StartFrame);
        Assert.Equal(2.0, after.Speed, 6);
        Assert.Equal(250, after.Frames * after.Speed, 6);
    }

    [Fact]
    public void Stretched_again_a_fit_to_fill_keeps_the_same_media()
    {
        IngestPlan once = IngestPlacement.Retimed(Overlay(250, 1000), 1000, 500);
        IngestPlan twice = IngestPlacement.Retimed(once, 1000, 200);

        Assert.Equal(250, twice.Frames * twice.Speed, 6);
    }

    [Fact]
    public void A_stretched_insert_stays_an_insert_and_grows_the_delay_by_its_new_length()
    {
        Assert.True(IngestPlacement.TryPlan(IngestMode.Insert, 250, 1000, null, null, out IngestPlan insert, out _));

        IngestPlan after = IngestPlacement.Retimed(insert, 1000, 300);

        Assert.Equal(IngestMode.Insert, after.Mode);
        Assert.Equal(300, after.ShiftsAfterBy);
        Assert.Equal(300, after.Covers);
        Assert.Equal(250.0 / 300, after.Speed, 6);
    }

    [Fact]
    public void The_tracks_going_out_are_kept_when_stretched()
    {
        Assert.True(IngestPlacement.TryPlan(IngestMode.Overlay, 250, 1000, null, null, out IngestPlan plan, out _,
                                            IngestTracks.VideoOnly));

        Assert.Equal(IngestTracks.VideoOnly, IngestPlacement.Retimed(plan, 1000, 400).Tracks);
    }

    // ------------------------------------------------------------------ laid on top of another

    [Fact]
    public void Laid_over_an_overlay_it_hides_that_much_of_it_and_the_rest_plays_on_from_further_in()
    {
        var under = new IngestPlan(IngestMode.Overlay, 1000, 300, 300, 1, 0);
        var dropped = new IngestPlan(IngestMode.Overlay, 0, 50, 50, 1, 0);

        var pieces = IngestPlacement.LayOver(under, 100, dropped);

        Assert.Equal(3, pieces.Count);
        Assert.Equal((under with { Frames = 100, Covers = 100 }, false), pieces[0]);
        Assert.Equal((dropped with { StartFrame = 1100 }, true), pieces[1]);
        Assert.Equal((under with { StartFrame = 1150, Frames = 150, Covers = 150, SourceOffset = 150 }, false), pieces[2]);
    }

    [Fact]
    public void Inserted_into_an_insert_it_splits_it_and_the_whole_grows_by_its_length()
    {
        var under = new IngestPlan(IngestMode.Insert, 1000, 300, 300, 1, 300);
        var dropped = new IngestPlan(IngestMode.Insert, 0, 50, 50, 1, 50);

        var pieces = IngestPlacement.LayOver(under, 100, dropped);

        Assert.Equal(new[] { 100L, 50L, 200L }, pieces.Select(p => p.Plan.Frames));
        Assert.All(pieces, p => Assert.Equal(1000, p.Plan.StartFrame));
        Assert.All(pieces, p => Assert.Equal(IngestMode.Insert, p.Plan.Mode));
        Assert.Equal(100, pieces[2].Plan.SourceOffset);
        Assert.Equal(350, pieces.Sum(p => p.Plan.ShiftsAfterBy));
    }

    [Fact]
    public void Laid_over_an_insert_it_is_an_insert_as_far_as_the_insert_ran_and_the_length_is_kept()
    {
        var under = new IngestPlan(IngestMode.Insert, 1000, 300, 300, 1, 300);
        var dropped = new IngestPlan(IngestMode.Overlay, 0, 50, 50, 1, 0);

        var pieces = IngestPlacement.LayOver(under, 100, dropped);

        Assert.Equal(new[] { 100L, 50L, 150L }, pieces.Select(p => p.Plan.Frames));
        Assert.All(pieces, p => Assert.Equal(IngestMode.Insert, p.Plan.Mode));
        Assert.True(pieces[1].Dropped);
        Assert.Equal(150, pieces[2].Plan.SourceOffset);
        Assert.Equal(300, pieces.Sum(p => p.Plan.ShiftsAfterBy));
    }

    [Fact]
    public void Laid_over_the_end_of_an_insert_what_runs_past_it_covers_the_recording()
    {
        var under = new IngestPlan(IngestMode.Insert, 1000, 300, 300, 1, 300);
        var dropped = new IngestPlan(IngestMode.Overlay, 0, 100, 100, 1, 0);

        var pieces = IngestPlacement.LayOver(under, 250, dropped);

        Assert.Equal(3, pieces.Count);
        Assert.Equal((IngestMode.Insert, 250L), (pieces[0].Plan.Mode, pieces[0].Plan.Frames));
        Assert.Equal((IngestMode.Insert, 50L), (pieces[1].Plan.Mode, pieces[1].Plan.Frames));
        Assert.Equal((IngestMode.Overlay, 50L, 50L), (pieces[2].Plan.Mode, pieces[2].Plan.Frames, pieces[2].Plan.SourceOffset));
        Assert.Equal(1000, pieces[2].Plan.StartFrame);
        Assert.Equal(300, pieces.Sum(p => p.Plan.ShiftsAfterBy));
    }

    [Fact]
    public void Retimed_keeps_where_in_its_file_an_item_starts()
    {
        var rest = new IngestPlan(IngestMode.Overlay, 1000, 100, 100, 1, 0, SourceOffset: 40);

        Assert.Equal(40, IngestPlacement.Retimed(rest, 1000, 200).SourceOffset);
    }
}
