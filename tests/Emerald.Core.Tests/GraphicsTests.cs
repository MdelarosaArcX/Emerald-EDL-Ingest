using Emerald.Core;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>
/// Graphics from Live Edit's Graphics lane: when one shows, how opaque it is through its fades,
/// that it follows the picture it was laid over, and that playback takes an end lengthened while
/// it is on air but nothing that changes what has gone out.
/// </summary>
public sealed class GraphicsTests
{
    private static GraphicSpan Span(string id, long from, long to, long fadeIn = 0, long fadeOut = 0,
                                    string? cue = null, long imageOffset = 0, long? imageFrames = null, int layer = 0) =>
        new(id, $@"C:\g\{id}.png", layer, cue, from, to, 1, imageOffset, imageFrames ?? to - from + imageOffset,
            fadeIn, fadeOut, 100, 50, 400, 200);

    [Fact]
    public void A_graphic_fades_up_and_away_over_its_fades_and_is_whole_between()
    {
        Assert.Equal(0, Graphics.Opacity(-1, 100, 10, 10));
        Assert.Equal(0.05, Graphics.Opacity(0, 100, 10, 10), 3);       // the first frame is half a frame in
        Assert.Equal(1, Graphics.Opacity(50, 100, 10, 10));
        Assert.Equal(0.05, Graphics.Opacity(99, 100, 10, 10), 3);
        Assert.Equal(0, Graphics.Opacity(100, 100, 10, 10));

        // No fades: a cut, whole from its first frame to its last.
        Assert.Equal(1, Graphics.Opacity(0, 100, 0, 0));
        Assert.Equal(1, Graphics.Opacity(99, 100, 0, 0));
    }

    [Fact]
    public void A_graphic_over_the_recording_shows_on_its_frames_and_not_in_an_item_s_picture()
    {
        GraphicSpan[] spans = [Span("a", 1000, 1250)];

        Assert.Empty(Graphics.At(spans, GraphicPosition.Recording(999)));
        Assert.Equal(0, Assert.Single(Graphics.At(spans, GraphicPosition.Recording(1000))).ImageFrame);
        Assert.Equal(249, Assert.Single(Graphics.At(spans, GraphicPosition.Recording(1249))).ImageFrame);
        Assert.Empty(Graphics.At(spans, GraphicPosition.Recording(1250)));

        // Air in an insert's picture is not on the recording, whatever frame it is held at.
        Assert.Empty(Graphics.At(spans, GraphicPosition.InCue("insert", 1100)));
    }

    [Fact]
    public void A_graphic_laid_over_an_item_follows_that_item_and_keeps_its_own_time_across_spans()
    {
        // One graphic of 200 frames: 100 over the recording, then 100 over an insert's media.
        GraphicSpan[] spans =
        [
            Span("g", 500, 600, fadeOut: 20, imageFrames: 200),
            Span("g", 0, 100, fadeOut: 20, cue: "insert", imageOffset: 100, imageFrames: 200),
        ];

        GraphicShowing inItem = Assert.Single(Graphics.At(spans, GraphicPosition.InCue("insert", 90)));
        Assert.Equal(190, inItem.ImageFrame);
        Assert.True(inItem.Opacity < 1);                                 // fading out, at the end of the whole

        Assert.Equal(1, Assert.Single(Graphics.At(spans, GraphicPosition.Recording(590))).Opacity);
        Assert.Empty(Graphics.At(spans, GraphicPosition.InCue("another", 90)));
    }

    [Fact]
    public void The_higher_layer_is_drawn_last_so_it_is_on_top()
    {
        GraphicSpan[] spans = [Span("top", 0, 100, layer: 2), Span("bottom", 0, 100, layer: 0)];

        Assert.Equal(["bottom", "top"], Graphics.At(spans, GraphicPosition.Recording(50)).Select(s => s.Span.Id));
    }

    [Fact]
    public void Lengthening_a_graphic_changes_nothing_before_its_old_end()
    {
        GraphicSpan[] before = [Span("a", 1000, 1250)];
        GraphicSpan[] after = [Span("a", 1000, 1500)];

        Assert.Equal(1250, Graphics.FirstDifference(before, after));

        // With a fade out, from where the shorter one started fading.
        Assert.Equal(1240, Graphics.FirstDifference([Span("a", 1000, 1250, fadeOut: 10)], [Span("a", 1000, 1500, fadeOut: 10)]));

        // Moved or resized: from its start.
        Assert.Equal(1000, Graphics.FirstDifference(before, [before[0] with { X = 0 }]));
        Assert.Equal(900, Graphics.FirstDifference(before, [Span("a", 900, 1250)]));

        Assert.Null(Graphics.FirstDifference(before, [Span("a", 1000, 1250)]));
        Assert.Equal(2000, Graphics.FirstDifference(before, [.. before, Span("b", 2000, 2100)]));
    }

    [Fact]
    public void A_new_fade_out_changes_nothing_before_the_earlier_fade_starts()
    {
        // 3 December: a fade out set on an XML item already on air was counted from its start, so
        // playback refused it - and every revision after it - and air kept the item as it was.
        GraphicSpan[] before = [Span("a", 1000, 1250)];

        Assert.Equal(1225, Graphics.FirstDifference(before, [Span("a", 1000, 1250, fadeOut: 25)]));
        Assert.Equal(1200, Graphics.FirstDifference([Span("a", 1000, 1250, fadeOut: 50)], [Span("a", 1000, 1250, fadeOut: 10)]));

        // Shorter and with a fade at once: from where the new, shorter one starts fading.
        Assert.Equal(1100, Graphics.FirstDifference(before, [Span("a", 1000, 1125, fadeOut: 25)]));

        // A fade in is still a change from the start.
        Assert.Equal(1000, Graphics.FirstDifference(before, [Span("a", 1000, 1250, fadeIn: 25)]));
    }

    [Fact]
    public void Playback_takes_an_end_lengthened_on_air_but_refuses_a_graphic_moved_under_air()
    {
        LiveAir air = OnAir();

        Assert.Equal(EdlVerdict.Accepted, air.Submit(Revision(1, Span("a", 1000, 1250))).Verdict);
        air.SetPosition(new LiveAirPosition(1100, null, 0), 750);

        Assert.Equal(EdlVerdict.Accepted, air.Submit(Revision(2, Span("a", 1000, 1500))).Verdict);
        Assert.Equal(1500, Assert.Single(air.Graphics).To);

        Assert.Equal(EdlVerdict.TooLate, air.Submit(Revision(3, Span("a", 1000, 1500) with { X = 0 })).Verdict);
        Assert.Equal(EdlVerdict.TooLate, air.Submit(Revision(4, Span("a", 1050, 1500))).Verdict);

        air.Stop("done");
        Assert.Empty(air.Graphics);
    }

    [Theory]
    [InlineData("logo.png", true)]
    [InlineData("SPIN.GIF", true)]
    [InlineData("photo.jpg", false)]
    [InlineData("clip.mp4", false)]
    public void Only_png_and_gif_are_taken(string name, bool taken) => Assert.Equal(taken, Graphics.IsImage(name));

    // ------------------------------------------------------------------ helpers

    private sealed class Line : IDelayLine
    {
        public int Width => 1920;
        public int Height => 1080;
        public int FrameRate => 25;
        public long FramesWritten => 0;
        public long TargetFrames => 0;
        public bool IsSealed => false;
        public long SealedAt => 0;
        public string Path => "test";
    }

    private static LiveAir OnAir()
    {
        var air = new LiveAir();
        air.Arm(TimeSpan.FromSeconds(30), TimeSpan.Zero, 0, new[] { 1 });
        air.RecordingRolled(new Line(), DateTime.Today);
        air.WentToAir();
        return air;
    }

    [Fact]
    public void An_items_own_opacity_is_multiplied_into_its_fades()
    {
        // Half see-through, fading in over 10 frames: half way up the fade it is a quarter.
        GraphicSpan span = Span("logo", 0, 100, fadeIn: 10) with { Opacity = 0.5 };

        GraphicShowing steady = Assert.Single(Graphics.At([span], GraphicPosition.Recording(50)));
        Assert.Equal(0.5, steady.Opacity, 3);

        GraphicShowing fading = Assert.Single(Graphics.At([span], GraphicPosition.Recording(4)));
        Assert.Equal(0.5 * 4.5 / 10, fading.Opacity, 3);
    }

    [Fact]
    public void An_item_at_no_opacity_shows_nothing()
    {
        GraphicSpan span = Span("logo", 0, 100) with { Opacity = 0 };

        Assert.Empty(Graphics.At([span], GraphicPosition.Recording(50)));
    }

    private static EdlRevision Revision(long version, params GraphicSpan[] graphics) =>
        new(version, Guid.NewGuid().ToString("N"), EdlSubmissionKind.Update, Array.Empty<LiveCue>(),
            Array.Empty<AudioEdit>(), DateTime.UtcNow, Array.Empty<string>(), graphics);
}
