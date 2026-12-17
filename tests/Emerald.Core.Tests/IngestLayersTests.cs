using Emerald.Core;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>
/// Ingest layers flattened for air: a higher layer's item plays over what is below it, and the
/// lower item carries on afterwards from where it had got to.
/// </summary>
public sealed class IngestLayersTests
{
    private static IngestPlan Over(long start, long frames, IngestTracks tracks = IngestTracks.Both) =>
        new(IngestMode.Overlay, start, frames, frames, 1.0, 0, tracks);

    private static LayeredItem On(int layer, string id, IngestPlan plan) =>
        new(new IngestItem($"{id}.mov", plan, id), layer);

    [Fact]
    public void One_layer_comes_back_as_it_was_given()
    {
        var items = new[] { On(0, "a", Over(100, 50)), On(0, "b", Over(300, 50)) };

        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(items);

        Assert.Equal(items.Select(i => i.Item), air.Select(p => p.Item));
        Assert.Equal(new[] { "a", "b" }, air.Select(p => p.SourceId));
    }

    [Fact]
    public void A_higher_item_in_the_middle_splits_the_lower_one_round_it()
    {
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", Over(100, 100)),
            On(1, "b", Over(130, 20)),
        });

        AirPiece head = air.Single(p => p.Item.Id == "a");
        AirPiece tail = air.Single(p => p.Item.Id == "a|b");
        AirPiece top = air.Single(p => p.Item.Id == "b");

        Assert.Equal((100L, 30L, 0L), (head.Item.Plan.StartFrame, head.Item.Plan.Frames, head.Item.Plan.SourceOffset));
        // The tail carries on from where the file had got to, not from its top.
        Assert.Equal((150L, 50L, 50L), (tail.Item.Plan.StartFrame, tail.Item.Plan.Frames, tail.Item.Plan.SourceOffset));
        Assert.Equal("a", tail.SourceId);
        Assert.Equal("a.mov", tail.Item.Path);
        Assert.Equal(Over(130, 20), top.Item.Plan);
        Assert.Equal(3, air.Count);
    }

    [Fact]
    public void A_higher_item_covering_the_whole_lower_one_takes_it_off_air()
    {
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", Over(100, 50)),
            On(1, "b", Over(90, 80)),
        });

        Assert.Equal(new[] { "b" }, air.Select(p => p.Item.Id));
    }

    [Fact]
    public void Covering_the_start_leaves_only_the_end_and_covering_the_end_only_the_start()
    {
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", Over(100, 100)),
            On(1, "b", Over(80, 40)),
            On(1, "c", Over(180, 40)),
        });

        AirPiece a = air.Single(p => p.SourceId == "a");

        Assert.Equal((120L, 60L, 20L), (a.Item.Plan.StartFrame, a.Item.Plan.Frames, a.Item.Plan.SourceOffset));
    }

    [Fact]
    public void A_replace_underneath_keeps_its_speed_and_its_place()
    {
        var stretched = new IngestPlan(IngestMode.Replace, 100, 100, 100, 2.0, 0);

        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", stretched),
            On(1, "b", Over(120, 10)),
        });

        IngestPlan tail = air.Single(p => p.Item.Id == "a|b").Item.Plan;

        Assert.Equal(130, tail.StartFrame);
        Assert.Equal(70, tail.Frames);
        Assert.Equal(60, tail.SourceOffset);   // 30 frames in, at twice the speed
        Assert.Equal(0, tail.ShiftsAfterBy);
    }

    [Fact]
    public void Three_layers_each_cover_everything_below()
    {
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", Over(0, 300)),
            On(1, "b", Over(100, 100)),
            On(2, "c", Over(140, 20)),
        });

        var spans = air.Select(p => (p.SourceId, p.Item.Plan.StartFrame, p.Item.Plan.EndFrame))
                       .OrderBy(s => s.StartFrame).ToList();

        Assert.Equal(new[]
        {
            ("a", 0L, 100L), ("b", 100L, 140L), ("c", 140L, 160L), ("b", 160L, 200L), ("a", 200L, 300L),
        }, spans);

        // Nothing plays twice at once.
        for (int n = 1; n < spans.Count; n++) Assert.True(spans[n].StartFrame >= spans[n - 1].EndFrame);
    }

    [Fact]
    public void Cuts_and_deleted_scenes_are_never_split()
    {
        Assert.True(IngestPlacement.TryPlanCut(600, 650, out IngestPlan cut, out _));
        Assert.True(IngestPlacement.TryPlanBlank(700, 750, out IngestPlan blank, out _));

        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "c", cut), On(0, "d", blank),
            On(1, "b", Over(490, 300)),
        });

        Assert.Equal(cut, air.Single(p => p.SourceId == "c").Item.Plan);
        Assert.Equal(blank, air.Single(p => p.SourceId == "d").Item.Plan);
    }

    private static IngestPlan Inserted(long at, long frames, long offset = 0) =>
        new(IngestMode.Insert, at, frames, frames, 1.0, frames, SourceOffset: offset);

    /// <summary>Where each piece air is given sits on the ruler, in the order air plays them.</summary>
    private static List<(string? Id, IngestMode Mode, long Ruler, long Frames, long Source)> Laid(IReadOnlyList<AirPiece> air)
    {
        List<IngestItem> items = air.Select(p => p.Item).ToList();
        return items.Select(i => (i.Id, i.Plan.Mode, IngestTimeline.RulerStart(i, items), i.Plan.Frames, i.Plan.SourceOffset))
                    .OrderBy(p => p.Item3)
                    .ToList();
    }

    [Fact]
    public void A_higher_item_over_an_insert_is_inserted_in_its_place_and_the_insert_plays_round_it()
    {
        // V1: 100 frames inserted at 500 - ruler 500 to 600. V2: 40 frames from 30 into it.
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "i", Inserted(500, 100)),
            On(1, "b", Over(500, 40) with { IntoInserts = 30 }),
        });

        Assert.Equal(new[] { "i", "b", "i|b" }, air.Select(p => p.Item.Id));
        Assert.All(air, p => Assert.Equal(IngestMode.Insert, p.Item.Plan.Mode));
        Assert.All(air, p => Assert.Equal(500, p.Item.Plan.StartFrame));

        Assert.Equal(new (string?, IngestMode, long, long, long)[]
        {
            ("i", IngestMode.Insert, 500, 30, 0),
            ("b", IngestMode.Insert, 530, 40, 0),
            ("i|b", IngestMode.Insert, 570, 30, 70),
        }, Laid(air));

        // The timeline is exactly as long as it was.
        Assert.Equal(100, IngestTimeline.AddedFrames(air.Select(p => p.Item.Plan).Select(p => new IngestItem("x", p)).ToList()));
    }

    [Fact]
    public void A_higher_item_running_off_the_end_of_an_insert_is_laid_over_the_recording_after_it()
    {
        // From 80 into the 100 inserted frames for 50: 20 over the insert, then 30 of the recording.
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "i", Inserted(500, 100)),
            On(1, "b", Over(500, 50) with { IntoInserts = 80 }),
        });

        Assert.Equal(new (string?, IngestMode, long, long, long)[]
        {
            ("i", IngestMode.Insert, 500, 80, 0),
            ("b", IngestMode.Insert, 580, 20, 0),
            ("b#2", IngestMode.Overlay, 600, 30, 20),
        }, Laid(air));

        // Laid over the recording's frame 500 - after what is inserted there, as air plays it.
        AirPiece over = air.Single(p => p.Item.Id == "b#2");
        Assert.Equal(500, over.Item.Plan.StartFrame);
        Assert.Null(over.Item.Plan.IntoInserts);
        Assert.Equal("b", over.SourceId);
    }

    [Fact]
    public void A_higher_item_from_the_recording_into_an_insert_covers_both()
    {
        // From the recording's frame 480 for 60: 20 over the recording, then 40 of the insert.
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "i", Inserted(500, 100)),
            On(1, "b", Over(480, 60)),
        });

        Assert.Equal(new (string?, IngestMode, long, long, long)[]
        {
            ("b", IngestMode.Overlay, 480, 20, 0),
            ("b#2", IngestMode.Insert, 500, 40, 20),
            ("i|b", IngestMode.Insert, 540, 60, 40),
        }, Laid(air));
    }

    [Fact]
    public void Over_inserted_media_the_anchor_is_how_far_into_the_inserts_and_an_overlay_there_comes_after_them()
    {
        var items = new List<IngestItem>
        {
            new("o.mov", Over(500, 20), "o"),             // listed first, but laid over frame 500 itself
            new("i.mov", Inserted(500, 100), "i"),
            new("j.mov", Inserted(500, 50), "j"),
        };

        Assert.Equal(500, IngestTimeline.RulerStart(items[1], items));
        Assert.Equal(600, IngestTimeline.RulerStart(items[2], items));
        Assert.Equal(650, IngestTimeline.RulerStart(items[0], items));

        Assert.Equal((500L, (long?)30), IngestTimeline.Anchor(530, items));
        Assert.Equal((500L, (long?)120), IngestTimeline.Anchor(620, items));
        Assert.Equal((500L, (long?)null), IngestTimeline.Anchor(650, items));
        Assert.Equal((490L, (long?)null), IngestTimeline.Anchor(490, items));

        // Anchored that way, it is drawn there - and stays on the inserts if they get shorter.
        var over = new IngestItem("b.mov", Over(500, 10) with { IntoInserts = 120 }, "b");
        Assert.Equal(620, IngestTimeline.RulerStart(over, items.Append(over).ToList()));
        Assert.Equal(550, IngestTimeline.RulerStart(over, new List<IngestItem> { items[2], over }));
    }

    [Fact]
    public void Sound_alone_cannot_stack_and_does_not_cover_anything()
    {
        Assert.False(IngestLayers.CanStack(Over(0, 10, IngestTracks.AudioOnly)));
        Assert.True(IngestLayers.CanStack(Over(0, 10)));
        Assert.False(IngestLayers.CanStack(new IngestPlan(IngestMode.Insert, 0, 10, 0, 1.0, 10)));

        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", Over(100, 100)),
            On(1, "s", Over(120, 20, IngestTracks.AudioOnly)),
        });

        Assert.Equal(Over(100, 100), air.Single(p => p.SourceId == "a").Item.Plan);
    }

    [Fact]
    public void An_insert_taken_above_V1_is_laid_over_in_the_same_place_for_the_same_length()
    {
        var insert = new IngestPlan(IngestMode.Insert, 500, 50, 0, 1.0, 50, IngestTracks.Both, 12);

        IngestPlan up = IngestLayers.ForLayer(insert, 1);

        Assert.Equal(IngestMode.Overlay, up.Mode);
        Assert.Equal((500L, 50L, 50L, 0L, 12L), (up.StartFrame, up.Frames, up.Covers, up.ShiftsAfterBy, up.SourceOffset));
        Assert.True(IngestLayers.CanStack(up));

        // On V1 it stays an insert, and anything else is unchanged on any layer.
        Assert.Equal(insert, IngestLayers.ForLayer(insert, 0));
        Assert.Equal(Over(10, 20), IngestLayers.ForLayer(Over(10, 20), 3));

        // A stretched insert keeps its speed: a fit to fill.
        var stretched = insert with { Speed = 1.5 };
        Assert.Equal(IngestMode.FitToFill, IngestLayers.ForLayer(stretched, 2).Mode);
        Assert.Equal(1.5, IngestLayers.ForLayer(stretched, 2).Speed);
    }

    [Fact]
    public void Items_side_by_side_on_a_higher_layer_split_the_lower_one_into_three()
    {
        IReadOnlyList<AirPiece> air = IngestLayers.Flatten(new[]
        {
            On(0, "a", Over(0, 100)),
            On(1, "b", Over(20, 10)),
            On(1, "c", Over(60, 10)),
        });

        Assert.Equal(new[] { (0L, 20L), (30L, 60L), (70L, 100L) },
                     air.Where(p => p.SourceId == "a")
                        .Select(p => (p.Item.Plan.StartFrame, p.Item.Plan.EndFrame))
                        .OrderBy(s => s.StartFrame));
        Assert.Equal(3, air.Where(p => p.SourceId == "a").Select(p => p.Item.Id).Distinct().Count());
    }

    // ------------------------------------------------------------------ deleting a marked range

    private static IngestPlan? Head(RangeRemoval removal, int index) => removal.Changes.Single(c => c.Index == index).Head;
    private static IngestPlan? Tail(RangeRemoval removal, int index) => removal.Changes.Single(c => c.Index == index).Tail;

    [Fact]
    public void Deleting_a_range_inside_laid_over_media_cuts_it_round_the_range_and_leaves_the_recording_under_it()
    {
        RangeRemoval removal = IngestLayers.RemoveRange(new[] { On(0, "a", Over(100, 100)) }, 130, 150);

        Assert.Equal((100L, 30L, 0L), (Head(removal, 0)!.Value.StartFrame, Head(removal, 0)!.Value.Frames, Head(removal, 0)!.Value.SourceOffset));
        // The rest plays on from where the file would have got to.
        Assert.Equal((150L, 50L, 50L), (Tail(removal, 0)!.Value.StartFrame, Tail(removal, 0)!.Value.Frames, Tail(removal, 0)!.Value.SourceOffset));
        Assert.Equal((130L, 150L, 0L), (removal.CapturedFrom, removal.CapturedTo, removal.InsertedFrames));
    }

    [Fact]
    public void Deleting_a_range_inside_an_insert_takes_that_much_out_of_it_and_no_recording()
    {
        // 100 inserted at 500: ruler 500 to 600. Delete 520 to 560.
        RangeRemoval removal = IngestLayers.RemoveRange(new[] { On(0, "i", Inserted(500, 100)) }, 520, 560);

        Assert.Equal(Inserted(500, 20), Head(removal, 0));
        Assert.Equal(Inserted(500, 40, offset: 60), Tail(removal, 0));
        Assert.Equal(40, removal.InsertedFrames);
        Assert.Equal(0, removal.RecordingFrames);
    }

    [Fact]
    public void Deleting_from_inside_an_insert_into_the_recording_takes_both()
    {
        // Ruler 500 to 600 is the insert; 600 on is the recording from 500. Delete 580 to 650.
        RangeRemoval removal = IngestLayers.RemoveRange(new[] { On(0, "i", Inserted(500, 100)) }, 580, 650);

        Assert.Equal(Inserted(500, 80), Head(removal, 0));
        Assert.Null(Tail(removal, 0));
        Assert.Equal(20, removal.InsertedFrames);
        Assert.Equal((500L, 550L), (removal.CapturedFrom, removal.CapturedTo));
    }

    [Fact]
    public void A_whole_item_inside_the_range_goes()
    {
        RangeRemoval removal = IngestLayers.RemoveRange(new[] { On(0, "a", Over(100, 20)), On(0, "b", Over(300, 20)) }, 90, 200);

        Assert.Equal(new RangeChange(0, null, null), removal.Changes.Single());
    }

    [Fact]
    public void Media_over_inserts_after_the_range_keeps_to_the_same_media()
    {
        // V1: 100 inserted at 500. V2: 10 frames 80 into it - ruler 580. Delete 510 to 530 of the insert.
        var items = new[]
        {
            On(0, "i", Inserted(500, 100)),
            On(1, "t", Over(500, 10) with { IntoInserts = 80 }),
        };

        RangeRemoval removal = IngestLayers.RemoveRange(items, 510, 530);

        // 20 frames of the insert went before it: it is 60 frames in now, over the same frame of the insert.
        Assert.Equal(60, Head(removal, 1)!.Value.IntoInserts);
        Assert.Equal(Inserted(500, 70, offset: 30), Tail(removal, 0));
    }

    [Fact]
    public void The_rest_of_a_higher_item_running_into_inserts_is_anchored_as_far_in_as_is_left()
    {
        // V1: 100 inserted at 500 (ruler 500 to 600). V2: from the recording at 480 into the insert, 60 frames.
        // Delete 490 to 510: 10 of recording, 10 of the insert.
        var items = new[]
        {
            On(0, "i", Inserted(500, 100)),
            On(1, "t", Over(480, 60)),
        };

        RangeRemoval removal = IngestLayers.RemoveRange(items, 490, 510);

        IngestPlan rest = Tail(removal, 1)!.Value;
        Assert.Equal((500L, 0L, 30L, 30L), (rest.StartFrame, rest.IntoInserts!.Value, rest.Frames, rest.SourceOffset));
        Assert.Equal((490L, 500L, 10L), (removal.CapturedFrom, removal.CapturedTo, removal.InsertedFrames));
    }

    // ------------------------------------------------------------------ what a range plays, for export

    [Fact]
    public void Spans_are_the_recording_and_the_media_in_ruler_order_the_top_layer_where_they_overlap()
    {
        var air = IngestLayers.Flatten(new[]
        {
            On(0, "x", Over(100, 100)),
            On(1, "y", Over(130, 20)),
            On(0, "i", Inserted(300, 50)),
        }).Select(p => p.Item).ToList();

        var spans = IngestTimeline.Spans(0, 450, 0, 10_000, air)
            .Select(s => (s.Item?.Id, s.RulerFrom, s.Frames, s.CapturedFrom, s.SourceOffset))
            .ToList();

        Assert.Equal(new (string?, long, long, long, long)[]
        {
            (null, 0, 100, 0, 0),
            ("x", 100, 30, 100, 0),
            ("y", 130, 20, 130, 0),
            ("x|y", 150, 50, 150, 50),
            (null, 200, 100, 200, 0),
            ("i", 300, 50, 300, 0),
            (null, 350, 100, 300, 0),
        }, spans);
    }

    [Fact]
    public void Spans_leave_out_deleted_scenes_and_what_is_not_recorded()
    {
        var items = new List<IngestItem>
        {
            new("", new IngestPlan(IngestMode.Blank, 200, 50, 50, 1, 0), "d"),
        };

        var spans = IngestTimeline.Spans(0, 400, 100, 350, items).Select(s => (s.RulerFrom, s.Frames, s.CapturedFrom)).ToList();

        Assert.Equal(new (long, long, long)[] { (100, 100, 100), (250, 100, 250) }, spans);
    }

    [Fact]
    public void What_plays_says_which_piece_so_one_file_twice_is_told_apart()
    {
        var air = IngestLayers.Flatten(new[]
        {
            new LayeredItem(new IngestItem("same.mov", Over(100, 100), "a"), 0),
            new LayeredItem(new IngestItem("same.mov", Over(130, 20), "b"), 1),
        }).Select(p => p.Item).ToList();

        Assert.Equal("a", IngestTimeline.At(120, air).Id);
        Assert.Equal("b", IngestTimeline.At(140, air).Id);
        Assert.Equal("a|b", IngestTimeline.At(160, air).Id);
        Assert.Null(IngestTimeline.At(90, air).Id);
    }
}
