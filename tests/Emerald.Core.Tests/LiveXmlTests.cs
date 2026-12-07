using Emerald.Core;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>
/// The XML text's changes, kept with the time each was made, so air can show the text as it was
/// when the picture on air was recorded.
/// </summary>
public sealed class LiveXmlTests : IDisposable
{
    private static readonly DateTime Ten = new(2026, 12, 3, 10, 0, 0);

    public LiveXmlTests() => LiveXml.Clear();

    public void Dispose() => LiveXml.Clear();

    private static XmlPicture Text(string words) => new($"{words}.png", 0, 0, 100, 40, words);

    [Fact]
    public void The_text_at_a_time_is_the_newest_change_made_by_then()
    {
        LiveXml.Set(Text("first"), Ten);
        LiveXml.Set(Text("second"), Ten.AddSeconds(30));
        LiveXml.Set(null, Ten.AddSeconds(60));

        Assert.Null(LiveXml.At(Ten.AddSeconds(-1)));                     // before any file
        Assert.Equal("first", LiveXml.At(Ten)?.Text);
        Assert.Equal("first", LiveXml.At(Ten.AddSeconds(29.9))?.Text);
        Assert.Equal("second", LiveXml.At(Ten.AddSeconds(30))?.Text);
        Assert.Null(LiveXml.At(Ten.AddSeconds(90)));                     // a file with no text
        Assert.Null(LiveXml.Picture);
    }

    [Fact]
    public void With_nothing_live_a_change_is_on_air_at_once()
    {
        Assert.Equal(LiveAirState.Off, LiveAir.Shared.State);

        DateTime before = DateTime.UtcNow;
        LiveXml.Picture = Text("now");

        Assert.InRange(LiveXml.History[^1].At, before, DateTime.UtcNow);
        Assert.Equal("now", LiveXml.At(DateTime.UtcNow)?.Text);
        Assert.Equal(before, LiveXml.OnAirFrom(before));
    }

    [Fact]
    public void The_next_change_after_a_time_is_found_for_getting_it_ready()
    {
        LiveXml.Set(Text("first"), Ten);
        LiveXml.Set(Text("second"), Ten.AddSeconds(30));

        Assert.Equal("first", LiveXml.After(Ten.AddSeconds(-5))?.Picture?.Text);
        Assert.Equal("second", LiveXml.After(Ten)?.Picture?.Text);
        Assert.Null(LiveXml.After(Ten.AddSeconds(30)));
    }

    [Fact]
    public void The_same_text_again_is_not_a_change_and_time_never_runs_backwards()
    {
        LiveXml.Set(Text("first"), Ten);
        LiveXml.Set(Text("first"), Ten.AddSeconds(5));
        Assert.Single(LiveXml.History);

        // A clock put back: taken as no earlier than the last change.
        LiveXml.Set(Text("second"), Ten.AddSeconds(-30));
        Assert.Equal(Ten, LiveXml.History[^1].At);
        Assert.Equal("second", LiveXml.At(Ten)?.Text);
    }

    [Fact]
    public void Old_changes_go_but_what_showed_until_the_first_kept_one_stays()
    {
        LiveXml.Set(Text("old"), Ten);
        LiveXml.Set(Text("older still showing"), Ten.AddHours(1));
        LiveXml.Set(Text("new"), Ten.AddHours(1) + LiveXml.KeepFor + TimeSpan.FromMinutes(1));

        Assert.Equal(2, LiveXml.History.Count);
        Assert.Equal("older still showing", LiveXml.History[0].Picture?.Text);
    }
}
