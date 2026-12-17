using System.IO;
using Emerald.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>
/// Live Edit's timeline kept in the database by recording, the XML feed's set-up kept once, and the
/// rules for which recording an edit belongs to.
/// </summary>
public sealed class EditStoreTests : IDisposable
{
    private const long Day = 25L * 86_400;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "emerald-editstore", Guid.NewGuid().ToString("N"));
    private readonly EditStore _store;

    public EditStoreTests() => _store = new EditStore(LogDatabase.PathIn(_folder));

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static RecordingEdits Sample(DateTime day) => new(
        day,
        [
            new SavedOverlay("a", @"F:\ingest\rec\high\clip.mov", 1000, -3,
                             new IngestPlan(IngestMode.Insert, 1000, 250, 0, 1, 250, IngestTracks.Both, 40)),
            new SavedOverlay("b", "", 2000, 0, new IngestPlan(IngestMode.Blank, 2000, 100, 100, 1, 0)),
        ],
        [new AudioEdit(500, 50, double.NegativeInfinity), new AudioEdit(600, 25, -6)],
        [700, 800],
        [new GraphicItem("g", @"D:\Emerald\graphics\logo.png", 900, 250, 10, 20, 300, 200, 25, 25, Layer: 1, Opacity: 0.5),
         new GraphicItem("t", "", 950, 100, 0, 0, 400, 100, Text: new GraphicText("Hello", Color: "#FF0000"))]);

    [Fact]
    public void A_recordings_edits_come_back_exactly_as_kept_mutes_included()
    {
        RecordingEdits kept = Sample(new DateTime(2026, 12, 14));

        _store.SaveRecording("2026-12-14_18-28-46", kept);
        RecordingEdits? read = _store.LoadRecording("2026-12-14_18-28-46");

        Assert.NotNull(read);
        Assert.Equal(kept.ToJson(), read!.ToJson());
        Assert.True(double.IsNegativeInfinity(read.Audio[0].GainDb));
        Assert.Equal(40, read.Overlays[0].Plan!.Value.SourceOffset);
        Assert.Equal("Hello", read.Graphics[1].Text!.Text);
    }

    [Fact]
    public void Layers_are_kept_with_the_recording_even_when_empty()
    {
        var day = new DateTime(2026, 12, 14);
        RecordingEdits kept = Sample(day) with
        {
            Overlays = [new SavedOverlay("v2", @"F:\ingest\rec\high\logo.mov", 1200, 0,
                                         new IngestPlan(IngestMode.Overlay, 1200, 50, 50, 1, 0), Layer: 1)],
            IngestLayers = 3,
        };

        _store.SaveRecording("rec", kept);
        RecordingEdits read = _store.LoadRecording("rec")!;

        Assert.Equal(1, read.Overlays[0].Layer);
        Assert.Equal(3, read.IngestLayers);

        // Layers added with nothing on them yet are still kept.
        RecordingEdits bare = RecordingEdits.Empty(day) with { IngestLayers = 2 };
        Assert.False(bare.IsEmpty);
        _store.SaveRecording("bare", bare);
        Assert.Equal(2, _store.LoadRecording("bare")!.IngestLayers);

        // Kept before there were layers: everything on V1.
        Assert.Equal(1, RecordingEdits.FromJson("""{"Day":"2026-12-14T00:00:00","Overlays":[],"Audio":[],"AudioCuts":[],"Graphics":[]}""")!.IngestLayers);
    }

    [Fact]
    public void Saving_again_replaces_and_saving_nothing_removes_the_row()
    {
        var day = new DateTime(2026, 12, 14);

        _store.SaveRecording("rec", Sample(day));
        _store.SaveRecording("rec", Sample(day) with { Overlays = [] });

        Assert.Empty(_store.LoadRecording("rec")!.Overlays);

        _store.SaveRecording("rec", RecordingEdits.Empty(day));

        Assert.Null(_store.LoadRecording("rec"));
        Assert.Empty(_store.Recordings());
    }

    [Fact]
    public void Each_recording_is_kept_on_its_own()
    {
        var day = new DateTime(2026, 12, 14);

        _store.SaveRecording("one", Sample(day));
        _store.SaveRecording("two", RecordingEdits.Empty(day) with { AudioCuts = [5] });

        Assert.Equal(2, _store.LoadRecording("one")!.Overlays.Count);
        Assert.Equal(new long[] { 5 }, _store.LoadRecording("two")!.AudioCuts);
        Assert.Null(_store.LoadRecording("three"));
    }

    [Fact]
    public void Kept_edits_survive_the_store_being_opened_again()
    {
        _store.SaveRecording("rec", Sample(new DateTime(2026, 12, 14)));

        using var again = new EditStore(_store.Path);

        Assert.Equal(2, again.LoadRecording("rec")!.Graphics.Count);
    }

    [Fact]
    public void Read_back_on_the_next_day_every_frame_is_a_day_earlier()
    {
        RecordingEdits kept = Sample(new DateTime(2026, 12, 14));
        RecordingEdits moved = kept.MovedTo(new DateTime(2026, 12, 15), Day);

        Assert.Equal(new DateTime(2026, 12, 15), moved.Day);
        Assert.Equal(1000 - Day, moved.Overlays[0].StartFrame);
        Assert.Equal(1000 - Day, moved.Overlays[0].Plan!.Value.StartFrame);
        Assert.Equal(500 - Day, moved.Audio[0].StartFrame);
        Assert.Equal(700 - Day, moved.AudioCuts[0]);
        Assert.Equal(900 - Day, moved.Graphics[0].StartFrame);

        Assert.Equal(kept.ToJson(), moved.MovedTo(new DateTime(2026, 12, 14), Day).ToJson());
    }

    [Fact]
    public void An_edit_belongs_to_the_recording_it_is_in_or_else_the_nearest()
    {
        var recordings = new List<(string, long, long)> { ("am", 1000, 500), ("pm", 5000, 500) };

        Assert.Equal("am", RecordingEdits.OwnerOf(1200, recordings));
        Assert.Equal("pm", RecordingEdits.OwnerOf(5000, recordings));

        // Just past the end of the morning's recording - an insert at its end - is still the morning's.
        Assert.Equal("am", RecordingEdits.OwnerOf(1600, recordings));
        Assert.Equal("pm", RecordingEdits.OwnerOf(4800, recordings));
        Assert.Equal("am", RecordingEdits.OwnerOf(0, recordings));

        Assert.Null(RecordingEdits.OwnerOf(10, []));
    }

    [Fact]
    public void A_moved_file_is_followed_in_every_recording_but_those_skipped()
    {
        var day = new DateTime(2026, 12, 14);

        _store.SaveRecording("one", Sample(day));
        _store.SaveRecording("two", Sample(day));

        int moved = _store.MovePath(@"F:\INGEST\rec\high\clip.mov", @"F:\ingest\Favorites\high\clip.mov", skip: ["two"]);

        Assert.Equal(1, moved);
        Assert.Equal(@"F:\ingest\Favorites\high\clip.mov", _store.LoadRecording("one")!.Overlays[0].Path);
        Assert.Equal(@"F:\ingest\rec\high\clip.mov", _store.LoadRecording("two")!.Overlays[0].Path);
        Assert.Equal("", _store.LoadRecording("one")!.Overlays[1].Path);
    }

    [Fact]
    public void The_xml_feed_is_kept_once_and_changed_in_place()
    {
        var settings = new AppSettings { XmlHotFolder = @"\\server\hot", XmlFileName = "now.xml", XmlX = 40, XmlColor = "#80FFFF00" };

        _store.SaveValue(XmlFeedSetup.Key, XmlFeedSetup.From(settings));
        _store.SaveValue(XmlFeedSetup.Key, XmlFeedSetup.From(settings) with { Y = 900 });

        var fresh = new AppSettings();
        _store.LoadValue<XmlFeedSetup>(XmlFeedSetup.Key)!.ApplyTo(fresh);

        Assert.Equal(@"\\server\hot", fresh.XmlHotFolder);
        Assert.Equal("now.xml", fresh.XmlFileName);
        Assert.Equal(40, fresh.XmlX);
        Assert.Equal(900, fresh.XmlY);
        Assert.Equal("#80FFFF00", fresh.XmlColor);
        Assert.Null(_store.LoadValue<XmlFeedSetup>("nothing"));
    }

    [Fact]
    public void Something_that_is_not_kept_edits_reads_as_none()
    {
        Assert.Null(RecordingEdits.FromJson("not json"));
    }
}
