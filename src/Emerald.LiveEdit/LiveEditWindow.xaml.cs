using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Emerald.Core;
using Emerald.Media;
using Emerald.Video;

namespace Emerald.LiveEdit;

/// <summary>One captured segment, and where on the station day it sits.</summary>
internal sealed record Placed(CapturedClip Clip, long StartFrame, long Frames)
{
    public long EndFrame => StartFrame + Frames;

    public bool Holds(long dayFrame) => dayFrame >= StartFrame && dayFrame < EndFrame;

    /// <summary>How far into this clip a day frame is.</summary>
    public long OffsetOf(long dayFrame) => Math.Clamp(dayFrame - StartFrame, 0, Math.Max(0, Frames - 1));

    /// <summary>True while the recorder still has it open, so it cannot be played yet.</summary>
    public bool Pending => Clip.StillBeingWritten;

    /// <summary>
    /// The recording this segment belongs to - its per-recording folder - or null for a flat
    /// old-style file. Worked out once, because the frame readout asks it every frame.
    /// </summary>
    public string? Folder { get; } = MediaLibrary.RecordingFolder(Clip.Path);
}

/// <summary>
/// The editing workspace: a viewer, a transport, and a timeline that is the <b>station day</b>.
///
/// <b>The timeline is the clock, not the clip.</b> A segment that began at 11:34:52 is drawn at
/// 11:34:52, the next one begins where it ends, and the whole recording reads across the day as
/// one continuous thing made of many files. That is what makes the on-air marker meaningful: the
/// transmitter is carrying what the receiver produced a delay ago, so on air is a place on this
/// same ruler and can be pointed at rather than worked out.
///
/// Everything counts in frames of the day. A position is a frame from midnight; which file it
/// falls in is a lookup. That keeps one coordinate for the media, the playhead, the marks and
/// the transmitter, which is the only way they can be compared at all.
///
/// <b>Where a segment's start comes from.</b> Segments carry no timecode track — one encoder
/// writes them all, and a <c>-timecode</c> would stamp every one with the same start. So a
/// recording writes into a folder named for the moment it rolled, and its segments are numbered
/// inside it: a segment begins where the one before it ended, which is exact. Recordings made
/// before that scheme carry a timestamp in the filename instead, written to the second, and are
/// therefore up to a second out — they are still shown, because a plant's existing recordings do
/// not stop mattering when the naming changes.
///
/// Only <b>one</b> recording is laid out, and the CAPTURED MEDIA panel lists that one rather than
/// the whole store: the folder on air if there is one, and otherwise the newest. Two recordings
/// can cover the same minutes, and on a plant that restarts a capture while the delay is still
/// playing out the one before it they do — overlapping them on one ruler would have the marker
/// pointing into a pile rather than at a file, and the newest folder would be the wrong one.
///
/// The viewer plays the proxy: an H.264 file scrubs where the DNxHD master will not.
/// </summary>
public partial class LiveEditWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly TimecodeService _timecode = TimecodeLink.Service;

    private readonly int _rate;

    /// <summary>Frames in twenty-four hours, which is what a timecode wraps at.</summary>
    private readonly long _oneDay;

    /// <summary>
    /// How long this ruler is, in frames from the day's midnight. A day, unless a recording
    /// that rolled on it runs on past midnight - then as far as that recording goes, so it is
    /// one continuous run on one ruler rather than cut in two at 00:00 with the second half on
    /// another day. Set by <see cref="Place"/>.
    /// </summary>
    private long _dayFrames;

    /// <summary>
    /// Where a moment sits on this ruler: frames from the ruler day's midnight. Not wrapped,
    /// so ten past midnight the next day is a day's frames plus ten minutes, after 23:59.
    /// </summary>
    private long FrameOn(DateTime at) =>
        (long)Math.Round((at - _day.Date).TotalSeconds * _rate);

    private readonly IReadOnlyList<ZoomLevel> _ladder;

    /// <summary>The ladder narrowest first, sorted once rather than at every redraw.</summary>
    private ZoomLevel[]? _ladderBySpan;
    private int _zoom;

    /// <summary>Every segment of the day being shown, in order, with its place on the clock.</summary>
    private List<Placed> _placed = new();

    /// <summary>
    /// The recording folder everything that needs <i>one</i> recording is about: the player, the
    /// frame counts, the infinite view.
    ///
    /// The ruler shows every file of the day, but "how far into the recording am I" and "what is
    /// under the playhead" are questions about a single recording, and on a day with two
    /// overlapping captures there has to be an answer to which. It is the one on air when
    /// something is, and otherwise the newest.
    /// </summary>
    private string? _primaryFolder;

    /// <summary>Every recording on the ruler, by folder: where it starts and how many frames it holds.</summary>
    private Dictionary<string, (long Start, long Frames)> _recordings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What to do once the next listing has been laid out - set when the ruler moves to a new
    /// day mid-playback, so the playing (or the following of air) carries on on the new one.
    /// </summary>
    private Action? _afterPlaced;

    /// <summary>
    /// The segments of the recording in question, which is the subject of the counts. In start
    /// order, and made once per layout: it was a filter over every segment, run again on every
    /// tick by the lookups that use it.
    /// </summary>
    private IReadOnlyList<Placed> Primary => _primary;

    private List<Placed> _primary = new();

    /// <summary>The longest segment laid out, which bounds how far back a lookup has to look.</summary>
    private long _longestPlaced;

    /// <summary>The recording in question's end, total frames and whether it is still being written, per layout.</summary>
    private long _primaryEnd, _primaryFrames;

    private bool _primaryRecording;

    /// <summary>The day on the ruler. The store can hold several, and one ruler holds one.</summary>
    private DateTime _day = DateTime.Today;

    /// <summary>The clip loaded in the player, and where it sits. Null when the playhead is in a gap.</summary>
    private Placed? _loaded;

    /// <summary>The playhead, as a frame of the day. Everything else is drawn from it.</summary>
    private long _at;

    private long? _markIn, _markOut;
    private bool _playing;

    /// <summary>
    /// Where the visible window starts, in frames of the day.
    ///
    /// Held rather than derived from the playhead, because the operator can now scroll. It
    /// follows the playhead when the playhead would otherwise leave the window, and stays where
    /// it was put the rest of the time — a view that snapped back to centre every frame would
    /// make the scrollbar useless while anything was playing.
    /// </summary>
    private long _scroll;

    /// <summary>Frames into the loaded clip that the player has been asked to sit at.</summary>
    private long _wantOffset;

    /// <summary>
    /// True once the player has actually opened the current source.
    ///
    /// Setting <c>Position</c> before that does nothing at all: the media is not open, the value
    /// is discarded, and playback then starts from the beginning of the file — which is exactly
    /// the bug where clicking 18:31:23:24 and pressing space played from 18:30:00:00. The wanted
    /// offset is remembered and applied when the open arrives.
    /// </summary>
    private bool _open;

    /// <summary>The player on screen. Everything that plays, seeks or reads a position uses this.</summary>
    private MediaElement Player => _active;

    private MediaElement _active = null!;

    /// <summary>
    /// The other player: invisible, muted, and holding whatever the playhead reaches next,
    /// already open and parked on the frame it will start from. See <see cref="PreloadNext"/>.
    /// </summary>
    private MediaElement _standby = null!;

    /// <summary>What the standby has been given, and the offset into it, in frames.</summary>
    private Uri? _standbyUri;
    private long _standbyOffset;

    /// <summary>True once the standby has opened its source and been parked on its frame.</summary>
    private bool _standbyReady;

    private long Span => _ladder[_zoom].SpanFrames;

    /// <summary>
    /// The window actually on screen — the one every x-position is worked out from.
    ///
    /// Normally the zoom rung and the scroll position. In the infinite view it is the recording
    /// itself: first frame to last, fitted exactly to the canvas, so the whole of it is on screen
    /// and none of the screen is spent on hours of empty day either side. Zoom and scroll are
    /// left untouched underneath, so switching back returns to where the operator was.
    ///
    /// Everything that draws or hit-tests goes through this pair. They used to read _scroll and
    /// Span directly in a dozen places, which is exactly how a view ends up with the playhead
    /// computed against one window and the blocks against another.
    /// </summary>
    /// <summary>
    /// Where the transmitter sits across the window while the timeline is running: a fifth of
    /// the way in.
    ///
    /// Left of it is what has gone out, right of it is what is still in hand — so the operator
    /// sees a little of the past and most of the delay, which is the part they can still act on.
    /// </summary>
    private const double OnAirAnchor = 0.2;

    /// <summary>
    /// True when the timeline is held still and the marker moves across it.
    ///
    /// The running state is the other way round: the marker is pinned and the recording slides
    /// leftward underneath it, which is how a transmission is watched — the thing you are looking
    /// at stays where it is on the glass. Freezing is for working on a particular stretch, where
    /// a view that kept sliding out from under the pointer would be unusable.
    /// </summary>
    private bool _frozen;

    /// <summary>
    /// Whether the view is currently following the transmitter.
    ///
    /// Needs something to follow: with tidal lock off there is no on-air frame, so there is no
    /// anchor and the view falls back to the scroll position whatever the toggle says.
    /// </summary>
    private bool Following => !_frozen && OnAirFrame() is not null;

    /// <summary>
    /// Where the view starts relative to the on-air frame, once the timeline has been unfrozen
    /// somewhere other than the usual anchor; null for the usual anchor.
    ///
    /// Unfreezing used to snap the view to the transmitter - a delay behind the recorder, so
    /// usually the first segments of the recording - and lose the place being worked on. Pinning
    /// the view to the playhead instead kept the place but stopped the timeline: a paused
    /// playhead does not move, so neither did anything else. Held at a fixed distance from air,
    /// the view stays on the same stretch and still runs with the clock. Playing along with air
    /// puts it back on the usual anchor.
    /// </summary>
    private long? _airOffset;

    private long ViewStart
    {
        get
        {
            // Running with the transmitter: at the anchor, or wherever it was unfrozen. Deliberately
            // not clamped to the day: clamping would slide the marker off its anchor near midnight,
            // and the whole point is that it does not move.
            if (!_frozen && OnAirFrame() is { } onAir)
                return onAir + (_airOffset ?? -(long)(ViewSpan * OnAirAnchor));

            return _scroll;
        }
    }

    /// <summary>
    /// How much of the clock is on screen: the zoom rung - except in the single-bar view, where
    /// it is never more than the delay. That view is for watching the delay, so the widest it
    /// opens out to is exactly the stretch between air and the recorder.
    /// </summary>
    private long ViewSpan => !_infinite && BarCap is { } cap ? Math.Min(Span, cap) : Span;

    /// <summary>The widest the single-bar view may open, or null when nothing on air sets one.</summary>
    private long? BarCap => DelayCounterFrames() is { } delay && delay > 0 ? delay : null;

    /// <summary>Keeps the window somewhere sensible after a zoom, and never past the end of the day.</summary>
    private void ClampScroll() =>
        _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _dayFrames - ViewSpan));

    /// <summary>
    /// Brings the playhead into view if it is not, and otherwise leaves the window alone.
    ///
    /// Centring is for when it has gone off the edge, which is a jump the operator is expecting
    /// because they caused it. Nudging the view every frame while playing would fight the
    /// scrollbar.
    /// </summary>
    private void EnsureVisible(long at)
    {
        if (ViewSpan >= _dayFrames) { _scroll = 0; return; }

        if (at < _scroll || at >= _scroll + ViewSpan) _scroll = at - ViewSpan / 2;

        ClampScroll();
    }

    /// <summary>
    /// Shows the scrollbar when there is something to scroll, and hides it at the widest zoom
    /// where the whole day is already across the window.
    /// </summary>
    private void ShowScroll()
    {
        // Both views scroll: the clock is a day long in either, and the single bar only narrows
        // how much of it is on screen at once.
        bool needed = ViewSpan < _dayFrames;

        TimeScroll.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        if (!needed) return;

        // A fixed-size thumb that moves the view at a fixed speed, whatever the zoom.
        //
        // The scrollbar used to stand for the whole day, so at the closest zoom - twenty frames
        // on screen out of two million - one pixel of thumb travel jumped the view by over a
        // thousand frames and nothing could be found with it. Now its track stands for a fixed
        // number of screens either side of the view: the thumb is always one screen wide, the
        // same size at every zoom, and dragging it the whole track moves the same number of
        // screens at every zoom. When it is let go it re-centres around the new view, so it can
        // be dragged again in either direction. Near the start or end of the day the window is
        // held inside it, and the thumb goes to that end.
        //
        // Set together and in this order: Maximum before Value, or WPF clamps the value against
        // the old maximum and the thumb lands in the wrong place.
        //
        // Each only when it differs: this runs on every tick while following air, and setting a
        // scrollbar's properties lays it out again even to the same values.
        long span = ViewSpan;
        long reach = Math.Max(0, _dayFrames - span);
        long window = Math.Min(reach, ScrollScreens * span);

        if (!_scrollDragging)
            _scrollBase = Math.Clamp(ViewStart - window / 2, 0, reach - window);

        double maximum = window, viewport = span;
        double large = span, small = Math.Max(1, span / 20);

        if (TimeScroll.Maximum != maximum) TimeScroll.Maximum = maximum;
        if (TimeScroll.ViewportSize != viewport) TimeScroll.ViewportSize = viewport;
        if (TimeScroll.LargeChange != large) TimeScroll.LargeChange = large;
        if (TimeScroll.SmallChange != small) TimeScroll.SmallChange = small;

        // Where the view actually is, which while the timeline is running is the transmitter's
        // anchor rather than the stored scroll. A thumb parked somewhere the view is not would
        // be a control lying about its own state.
        double value = Math.Clamp(ViewStart - _scrollBase, TimeScroll.Minimum, TimeScroll.Maximum);
        if (TimeScroll.Value != value) TimeScroll.Value = value;
    }

    /// <summary>How many screens the scrollbar's track stands for - the thumb is one of them.</summary>
    private const long ScrollScreens = 10;

    /// <summary>The frame of the day at the left end of the scrollbar's track.</summary>
    private long _scrollBase;

    /// <summary>True while the thumb is held, so the track is not re-centred under the pointer.</summary>
    private bool _scrollDragging;

    private void TimeScroll_Scroll(object sender, System.Windows.Controls.Primitives.ScrollEventArgs e)
    {
        // Scrolling by hand means looking at a particular stretch, so the timeline stops
        // running - otherwise the view would be dragged straight back to the transmitter on the
        // next tick and the scrollbar would appear not to work.
        // The value is measured from the track as it was drawn, so its base is kept across the
        // freeze, which redraws the scrollbar.
        long trackBase = _scrollBase;

        _scrollDragging = e.ScrollEventType == System.Windows.Controls.Primitives.ScrollEventType.ThumbTrack;

        Freeze(true, "scrolling");

        _scrollBase = trackBase;
        _scroll = trackBase + (long)Math.Round(e.NewValue);
        ClampScroll();

        // Let go, or a click on the track or its arrows: centred again on where the view now is.
        if (!_scrollDragging) ShowScroll();

        // The playhead is not moved. Scrolling is looking somewhere else, not going there.
        Draw();
        DrawOnAir();
    }

    /// <summary>Redraws while playing, and moves the on-air marker whether playing or not.</summary>
    /// <summary>
    /// Moves the markers. <b>Normal</b> priority, not Render: at Render it outranks input and the
    /// media pipeline's own work, which is how a timer meant to draw a line ended up competing
    /// with the thing it was drawing a line about.
    /// </summary>
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Normal);

    public LiveEditWindow()
    {
        InitializeComponent();
        HookScrub();

        _active = PlayerA;
        _standby = PlayerB;

        _rate = _settings.CaptureFrameRate > 0 ? _settings.CaptureFrameRate : 25;
        _oneDay = TimelineZoom.DayFrames(_rate);
        _dayFrames = _oneDay;

        _ladder = TimelineZoom.Ladder(_rate);
        _zoom = TimelineZoom.DefaultIndex(_rate);

        _tick.Interval = TimeSpan.FromMilliseconds(1000.0 / _rate);
        _tick.Tick += (_, _) => OnTick();

        _monitorTick.Tick += (_, _) => OnMonitorTick();

        Loaded += (_, _) =>
        {
            LoadBookmarks();
            LoadClips();
            StartXml();
            ShowZoom();
            ShowPosition();
            ApplyLevel();
            ShowLayer();

            // The on-air marker has to move whether anything is playing or not, so the timer
            // runs for the life of the window rather than only during playback.
            _tick.Start();

            _watch.Tick += (_, _) => CheckStore();
            _watch.Start();

            // Ingest media: watched for new folders and dropped files, and low-res copies made
            // for anything without one.
            StartIngestWatch();
            TidyIngestFolders(IngestRoot());

            // A loss is marked the moment it happens rather than at the next refresh, because
            // the operator watching the timeline when it happens is the one it matters to.
            // Raised from the capture and transmitter threads, so it hops to the dispatcher.
            DropMarks.Shared.Changed += OnDropsChanged;

            _gauges = new[]
            {
                MemoryGauges.Register("LiveEdit", "segments on the timeline", () => _placed.Count, "count"),
                MemoryGauges.Register("LiveEdit", "waveforms kept", () => _waves.Count, "count"),
                MemoryGauges.Register("LiveEdit", "preview sound held", () => _preview?.Bytes ?? 0, "bytes"),
                MemoryGauges.Register("LiveEdit", "items placed", () => _overlays.Count, "count"),
                MemoryGauges.Register("LiveEdit", "media players with a file open", () => Volatile.Read(ref _playersOpen), "count"),
            };

            WireLive();
            ShowUndo();
            StartSavingEdits();

            Focus();
        };

        Closing += LiveEditWindow_Closing;

        // This window keeps its own copy of the settings: it follows the IP stream's, so a save from
        // here never puts back what the playback deck has since changed.
        WebStream.Shared.Configured += OnWebStreamConfigured;
        Closed += (_, _) => WebStream.Shared.Configured -= OnWebStreamConfigured;
    }


    // ------------------------------------------------------------------ keeping up with the store

    /// <summary>
    /// Looks for new segments. Every two seconds, and cheap: the fingerprint is read off this
    /// thread and only a change in it - a segment closing, which is a new file appearing -
    /// lists the store. With ten-second segments that puts each on the timeline within a couple
    /// of seconds of the recorder closing it.
    /// </summary>
    private readonly DispatcherTimer _watch =
        new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>
    /// The store as last read, kept rather than read again: a refresh opens only files that are
    /// new or have just closed. Made again only when the capture folder changes.
    /// </summary>
    private StoreIndex? _store;

    /// <summary>True while the store is being refreshed, so two never overlap.</summary>
    private bool _listing;

    /// <summary>
    /// The store as read, kept for the life of the program rather than of this window: opening Live
    /// Edit again reads only what has changed since, not every file again. Refreshed under its own
    /// lock, since a refresh started by a window that has since closed may still be running.
    /// </summary>
    private static StoreIndex? _kept;

    private StoreIndex Store()
    {
        StorePaths paths = MediaLibrary.PathsFor(_settings);

        lock (typeof(StoreIndex))
        {
            if (_kept is null || _kept.Paths != paths)
                _kept = new StoreIndex(paths, MediaProbe.LocateFfprobe(Ffmpeg.Locate(_settings.FfmpegPath)));

            _store = _kept;
        }

        return _store;
    }

    /// <summary>
    /// Set while the clip list is being rebound after a refresh.
    ///
    /// Restoring the selection raises SelectionChanged, and that handler moves the playhead to
    /// the clip's start — so without this a segment closing every two minutes would yank the
    /// playhead back to the top of whatever was selected, mid-playback.
    /// </summary>
    private bool _rebinding;

    /// <summary>False until the first listing has placed something, so the view can open on it.</summary>
    private bool _placedOnce;

    /// <summary>
    /// Notices a new segment and puts it on the timeline, without re-probing the store to find out.
    ///
    /// A full listing runs ffprobe once per file — on this plant's own store that is fifty-eight
    /// files and seconds of work — so doing it on a timer would keep a disk busy for no reason.
    /// The timer takes a <see cref="Signature"/> instead and only lists when that has moved.
    /// </summary>
    /// <summary>
    /// Whether the ruler should follow the real date over midnight.
    ///
    /// True until the operator navigates to a particular day themselves. A plant that starts a
    /// delay at 23:50 is still on air at 00:10, and the window opened on yesterday would quietly
    /// stop showing the recording and the marker with it — the media is on the next day's ruler
    /// and there is nothing on this one. So the day rolls under it, unless somebody has gone
    /// looking at a specific day, in which case moving the ruler out from under them would be
    /// worse than leaving it.
    /// </summary>
    private bool _followToday = true;

    /// <summary>
    /// Rolls the ruler onto the new day when midnight passes.
    ///
    /// On the store timer rather than the frame loop: it is a once-a-day event and checking it
    /// twenty-five times a second to catch it a fifth of a second sooner would be absurd.
    /// </summary>
    private void FollowTheDate()
    {
        // Air is followed whatever day was chosen. A ruler that was showing the on-air mark when
        // the delay carried it past midnight goes with it, even if the operator had gone to that
        // day by hand - they were looking at air, and air is now on the next day's folder.
        if (FollowAir()) return;

        if (!_followToday) return;

        DateTime today = DateTime.Today;

        if (_day.Date == today) return;

        // A recording running past midnight carries on into a folder of the new day, so the new
        // day's ruler is where it now is. Three things still hold the ruler back, briefly:
        //
        //  - the picture on air is still on this day. The delay plays out the last minutes before
        //    midnight after it, and the mark stays with them; following air moves the ruler over
        //    the moment the mark crosses (see Chase), and otherwise this does once it has.
        //  - something is playing this day by hand. The end of its last segment carries the
        //    playing over (see Player_Ended), rather than the ruler moving out from under it.
        //  - a segment on this ruler is still open, which only a recording from before the
        //    handover existed can do - it holds its whole run on this ruler instead.
        if (OnAirFrame() is not null) return;
        if (_playing && !_chasing) return;
        if (_placed.Any(p => p.Pending)) return;

        RollOver(today, chase: _chasing, playFrom: null);
    }

    /// <summary>The day the on-air mark was last seen on this ruler, until it leaves it.</summary>
    private DateTime? _airWasOn;

    /// <summary>
    /// Rolls the ruler on when the on-air mark has left it for a later day, and it was on this
    /// ruler the last time anyone looked. True when it rolled.
    ///
    /// Not while something is being played by hand: the end of its last segment carries the
    /// playing over (see Player_Ended), and the ruler moving out from under it would be worse.
    /// </summary>
    private bool FollowAir()
    {
        if (OnAirFrame() is not null)
        {
            _airWasOn = _day.Date;
            return false;
        }

        if (_airWasOn != _day.Date || AirDayPastRuler() is not { } airDay) return false;
        if (_playing && !_chasing) return false;
        if (_placed.Any(p => p.Pending)) return false;

        _airWasOn = null;

        // Now on the day air is on, which from here on is the one to follow.
        _followToday = airDay == DateTime.Today;

        RollOver(airDay, chase: _chasing, playFrom: null);
        return true;
    }

    /// <summary>
    /// The day the on-air mark is on when it is past the end of this ruler - the delay has
    /// carried it over midnight into the next day's folder - or null when it is not.
    /// </summary>
    private DateTime? AirDayPastRuler()
    {
        if (PipelineState.Shared.OnAirAt is { } airedAt && airedAt.Date > _day.Date)
            return airedAt.Date;

        // Live Edit's own transmission: still going, just past the end of this ruler's day.
        if (LiveAir.Shared.Active && LiveAir.Shared.Position is { RecordingFrame: >= 0 } live &&
            _liveStartedAt is not null && RecordingToDay(live.RecordingFrame) is var day && day >= _oneDay)
            return _day.Date.AddDays(day / _oneDay);

        return null;
    }

    /// <summary>
    /// Moves the ruler on to another day, carrying on whatever was going on: following air
    /// carries on following it, playing carries on playing from <paramref name="playFrom"/>, and
    /// otherwise the playhead goes to what is on air, or the day's first segment.
    /// </summary>
    private void RollOver(DateTime day, bool chase, long? playFrom)
    {
        ActivityLog.Shared.Info(LogSource.App,
            $"Live Edit rolled over midnight: the timeline is now {day:ddd d MMM yyyy}" +
            (chase ? ", still following air." : playFrom is not null ? ", still playing." : "."),
            @event: "liveedit.day");

        _afterPlaced = () =>
        {
            if (chase)
            {
                PlayOnAir();
                return;
            }

            if (playFrom is { } at)
            {
                Seek(at);
                if (_loaded is not null || _onIngest is not null) PlayPause();
                return;
            }

            Seek(OnAirFrame() ?? (_placed.Count > 0 ? _placed[0].StartFrame : 0));
        };

        GoToDay(day, byHand: false);
    }

    /// <summary>
    /// Takes up the capture deck's output path if it has changed since this window opened.
    ///
    /// The settings were read once, when the window was made, so a path set on the deck after
    /// that - a new store on the production machine, say - left this looking in the old folder,
    /// or in the default one beside the program, while the recording went somewhere else. The
    /// deck saves the path the moment it is set and again when a recording starts. True when it
    /// had changed.
    /// </summary>
    private bool FollowCaptureFolder()
    {
        if (AppSettings.SavedStoreFolders() is not { } saved ||
            (saved.Capture == _settings.CaptureFolder && saved.High == _settings.HighResFolder &&
             saved.Low == _settings.LowResFolder))
            return false;

        StorePaths was = MediaLibrary.PathsFor(_settings);

        _settings.CaptureFolder = saved.Capture;
        _settings.HighResFolder = saved.High;
        _settings.LowResFolder = saved.Low;

        StorePaths now = MediaLibrary.PathsFor(_settings);
        if (now == was) return false;

        ActivityLog.Shared.Info(LogSource.App,
            $"Live Edit now reads capture media from {now.Low} and masters from {now.High} " +
            $"(was {was.Low} and {was.High}), the capture deck's folders.",
            @event: "liveedit.capturefolder");

        return true;
    }

    private void CheckStore()
    {
        FollowTheDate();

        Volatile.Write(ref _playersOpen,
                       (Player.Source is null ? 0 : 1) + (_standby.Source is null ? 0 : 1) + (Monitor.Source is null ? 0 : 1));

        // A new output path is a new store: listed straight away.
        if (FollowCaptureFolder()) { LoadClips(); return; }

        // An export waiting for its master, checked against what the last refresh found.
        TryWaitingExport();

        LetIdlePlayersGo();
        TrimWaves();

        // Only what has changed is opened, and only a change is laid out again. A segment still
        // growing is not one: it is placed at the length it is going to be.
        LoadClips(onlyIfChanged: true);
    }


    /// <summary>The last moment anything was playing or following air, for letting idle players go.</summary>
    private DateTime _activeAt = DateTime.UtcNow;

    /// <summary>How long nothing has to happen before the players nobody is looking at are closed.</summary>
    private static readonly TimeSpan IdlePlayers = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Closes the next segment held ready behind the player, and the small monitor, once nothing
    /// has played or followed air for a while.
    ///
    /// Each is a decoder with a file open, and they stayed open for as long as the window did -
    /// days, on a plant that leaves Live Edit up - holding files the storage limit then could not
    /// delete. The big screen keeps its file, because it is showing the frame the operator left it
    /// on; the one held ready is opened again the next time it is needed, and the monitor by
    /// picking the file again.
    /// </summary>
    private void LetIdlePlayersGo()
    {
        DateTime now = DateTime.UtcNow;

        if (_playing || _monitorPlaying || Following) { _activeAt = now; return; }
        if (now - _activeAt < IdlePlayers) return;

        if (_standby.Source is not null) DropStandby();

        if (Monitor.Source is not null)
        {
            StopMonitor();
            MonitorPlaceholder.Text = "closed after five minutes idle - pick the file again to preview it";
            MonitorPlaceholder.Visibility = Visibility.Visible;
        }
    }

    // ------------------------------------------------------------------ the store

    private bool _listedOnce;

    private IDisposable[] _gauges = Array.Empty<IDisposable>();

    /// <summary>Players holding a file open, counted on this thread for the monitor to read from its own.</summary>
    private int _playersOpen;

    /// <summary>A listing was asked for while one was running: lay out whatever that one finds.</summary>
    private bool _placeWanted;

    /// <summary>
    /// Brings the store up to date and lays the day out from it.
    ///
    /// <paramref name="onlyIfChanged"/> is the two-second watch: it walks only the folders that
    /// could have changed and lays out again only when something did. Anything else - opening, a
    /// new day, Refresh - walks every folder and always lays out.
    /// </summary>
    /// <param name="restOfStore">
    /// The read of every folder that follows the newest recording's. Without it, the store still not
    /// read in full would ask for the newest recording again, and again - a loop that redrew the
    /// timeline without end and left the window unable to take a click.
    /// </param>
    private void LoadClips(bool onlyIfChanged = false, bool restOfStore = false)
    {
        if (_listing)
        {
            if (!onlyIfChanged) _placeWanted = true;
            return;
        }

        _listing = true;

        StoreIndex store = Store();
        string folder = store.Paths.Root ?? store.Paths.Low;

        // A store never read in full: the newest recording first - the one being recorded, which is
        // what the window was opened for - and every other folder straight after, behind it.
        bool quick = !onlyIfChanged && !restOfStore && !store.ListedInFull;

        if (!onlyIfChanged) StoreText.Text = quick ? $"reading the newest recording in {folder}..." : $"reading {folder}...";

        var listing = System.Diagnostics.Stopwatch.StartNew();

        // Off this thread: the first refresh of a store opens every file in it, and any refresh is
        // disk, which on this thread is a stall in playback whenever the recorder is busy.
        Task.Run(() =>
            {
                lock (store) return quick ? store.Refresh(newestOnly: true) : store.Refresh(full: !onlyIfChanged);
            })
            .ContinueWith(t =>
            {
                _listing = false;

                // Finished after the window closed: there is nothing left to lay it out on.
                if (_closed) return;

                bool wanted = !onlyIfChanged || _placeWanted;
                _placeWanted = false;

                if (!wanted && !t.IsFaulted && !t.Result) return;

                IReadOnlyList<CapturedClip> clips = t.IsFaulted ? Array.Empty<CapturedClip>() : store.Clips;

                // The selection is rebound with the list, so it is remembered across a refresh
                // rather than jumping back to nothing every time a segment closes.
                string? selected = (ClipList.SelectedItem as CapturedClip)?.Path;

                // Placed first, because Place decides which recording is being looked at and the
                // panel shows that one. Listing the whole store beside a timeline showing one
                // folder was two different answers to "what am I looking at".
                Place(clips);

                _rebinding = true;

                // The segment being recorded first, then the rest newest-first.
                //
                // The timeline is laid out on the clock and has to stay that way, but a list is
                // read from the top: what is being written now is what an operator is looking
                // for, and it was at the bottom of the list because it is last on the clock.
                ClipList.ItemsSource = _placed
                    .OrderByDescending(p => p.Pending)
                    .ThenByDescending(p => p.StartFrame)
                    .Select(p => p.Clip)
                    .ToList();

                if (selected is not null)
                    ClipList.SelectedItem = _placed
                        .Select(p => p.Clip)
                        .FirstOrDefault(c => string.Equals(c.Path, selected,
                                                           StringComparison.OrdinalIgnoreCase));

                _rebinding = false;

                StoreText.Text = clips.Count == 0
                    ? quick ? $"reading {folder}..." : $"No captures yet. Recordings land in {folder}."
                    : $"{clips.Count} clip{(clips.Count == 1 ? "" : "s")} in {folder}" + (quick ? " - reading older recordings..." : "");

                // The first, and any that was slow. Every ten seconds otherwise would be noise.
                if (!_listedOnce || listing.ElapsedMilliseconds > 1000)
                    ActivityLog.Shared.Info(LogSource.App,
                        $"Live Edit listed {clips.Count} clips and laid out {_placed.Count} in " +
                        $"{listing.ElapsedMilliseconds} ms" + (quick ? " (the newest recording first)." : "."),
                        @event: "liveedit.listed", file: folder);

                _listedOnce = true;

                if (t.IsFaulted)
                    ActivityLog.Shared.Warn(LogSource.App,
                        $"Live Edit could not read the store: {t.Exception?.GetBaseException().Message}",
                        @event: "liveedit.storefailed", file: folder);

                // And now the rest of the store - once, in full.
                if (quick && !t.IsFaulted) LoadClips(restOfStore: true);

            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// Lays the day's segments out on the clock.
    ///
    /// Only the day on the ruler. A store holding a week would otherwise pile last Tuesday's
    /// 11:34 on top of today's, and a marker pointing into that pile means nothing. A segment
    /// still being written has no duration to read, so it is given the recorder's segment length
    /// — it is going to be that long, and drawing it as a sliver would hide the very thing an
    /// operator is looking for while a recording is running.
    /// </summary>
    private void Place(IReadOnlyList<CapturedClip> clips)
    {
        long assumed = Math.Max(1, _settings.RecordingSegmentSeconds) * (long)_rate;

        // Every file of the day, from every recording folder - narrowed below to the one recording.
        //
        // The file view is a view of the store: what is on this machine, laid out on the clock.
        // It used to show one folder - the newest, or the one on air - to avoid drawing two
        // recordings on top of each other where they overlap in time, which they do on a plant
        // that restarts a capture while the delay is still playing out the one before it.
        //
        // Showing one folder solved the overlap by hiding media, which is the wrong trade for a
        // view whose job is to say what is there. The overlap is handled where it belongs
        // instead - in the drawing, where each recording gets a band of its own - and the
        // infinite view is the one that narrows to the recording going to air.
        //
        // And the rest of any recording that ran on past midnight. A recording is one thing
        // however long it runs, and its segments after 00:00 carry the next day's date: taking
        // only this day's dates cut it off at midnight, and the timeline simply stopped while the
        // recorder went on. So a recording with anything on this day brings all of its later
        // segments with it, and the ruler runs on past 24:00 to hold them.
        var dayFolders = new HashSet<string>(
            clips.Where(c => c.StartsAt is { } at && at.Date == _day.Date)
                 .Select(c => MediaLibrary.RecordingFolder(c.Path))
                 .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);

        List<CapturedClip> today = clips
            .Where(c => c.StartsAt is { } at &&
                        (at.Date == _day.Date ||
                         at.Date > _day.Date &&
                         MediaLibrary.RecordingFolder(c.Path) is { } folder && dayFolders.Contains(folder)))
            .ToList();

        // The folder that is on air, if any, and otherwise the newest.
        //
        // On air wins because that is the recording an operator is watching go out; the newest is
        // the same folder nine times in ten, and the tenth is the case that matters — a capture
        // restarted while the delay is still playing out the one before it. Then the newest folder
        // is not the one on the transmitter, and following the newest would show the wrong media
        // under the marker.
        string? onAirFolder = null;

        if (OnAirFrame() is { } onAir)
            onAirFolder = today
                .Where(c => c.StartsAt is { } s &&
                            FrameOn(s) <= onAir &&
                            onAir < FrameOn(s) +
                                (c.Info is { } i && i.Duration > TimeSpan.Zero
                                    ? (long)Math.Round(i.Duration.TotalSeconds * _rate)
                                    : assumed))
                .Select(c => MediaLibrary.RecordingFolder(c.Path))
                .FirstOrDefault(f => f is not null);

        string? latest = onAirFolder
            ?? today
                .Select(c => MediaLibrary.RecordingFolder(c.Path))
                .Where(f => f is not null)
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

        // Which recording the player, the infinite view and the frame counts are about. Not a
        // filter any more: everything is laid out, and this one is the subject.
        _primaryFolder = latest;

        // Only that recording, on the timeline and in the Capture Media list. Other recordings
        // of the day stay in the store; they are just not what is being worked on, and laid out
        // with it they were segments in the way of the one going to air.
        if (latest is not null)
            today = today
                .Where(c => string.Equals(MediaLibrary.RecordingFolder(c.Path), latest, StringComparison.OrdinalIgnoreCase))
                .ToList();

        RecordingText.Text = latest is null
            ? today.Count > 0 ? "recordings from before folders were used" : ""
            : onAirFolder is not null ? $"recording {latest}  (on air)" : $"recording {latest}";

        // Each clip already knows exactly when it starts: the store works it out folder by
        // folder, numbered segment after numbered segment from the moment the folder says the
        // recording rolled. Accumulating it a second time here would be two answers to one
        // question, and the one that drifted would be this one.
        _placed = today
            .Select(c => new Placed(
                c,
                FrameOn(c.StartsAt!.Value),
                c.Info is { } info && info.Duration > TimeSpan.Zero
                    ? (long)Math.Round(info.Runs.TotalSeconds * _rate)
                    : assumed))
            .OrderBy(p => p.StartFrame)
            .ToList();

        _primary = _primaryFolder is null
            ? _placed
            : _placed.Where(p => string.Equals(p.Folder, _primaryFolder, StringComparison.OrdinalIgnoreCase)).ToList();

        _longestPlaced = _placed.Count > 0 ? _placed.Max(p => p.Frames) : 0;
        _primaryEnd = _primary.Count > 0 ? _primary.Max(p => p.EndFrame) : 0;
        _primaryFrames = _primary.Sum(p => p.Frames);
        _primaryRecording = _primary.Any(p => p.Pending);

        TrimWaves();

        // A day, or as far as a recording on it has run past midnight.
        _dayFrames = Math.Max(_oneDay, _placed.Count > 0 ? _placed.Max(p => p.EndFrame) : 0);

        // Each recording's own start and length, for the frame readout.
        _recordings = _placed
            .GroupBy(p => p.Folder ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (g.Min(p => p.StartFrame), g.Sum(p => p.Frames)),
                          StringComparer.OrdinalIgnoreCase);

        // A recording seen for the first time this time has its kept edits put back.
        LoadSavedEdits();

        DayText.Text = _dayFrames > _oneDay
            ? $"{_day:ddd d MMM yyyy}  →  {_day.AddDays((_dayFrames - 1) / _oneDay):ddd d MMM}"
            : _day.ToString("ddd d MMM yyyy");

        // A refresh rebuilds every Placed, so the one the player is on is a different object
        // afterwards even though it is the same file. Re-bound by path rather than by identity,
        // or a segment closing while something is playing would look like the clip vanishing —
        // and the player would be reloaded from the start under the operator.
        if (_loaded is { } was)
            _loaded = _placed.FirstOrDefault(p =>
                string.Equals(p.Clip.Path, was.Clip.Path, StringComparison.OrdinalIgnoreCase));

        // The ruler has just moved to a new day under something that was going on - playing, or
        // following air. It carries on here, now that there is a day's media to carry on in.
        if (_afterPlaced is { } then)
        {
            _afterPlaced = null;
            _placedOnce = true;
            then();
            return;
        }

        // A fresh window opens where the recording is, not at midnight: an hour-wide view of
        // 00:00 on a store full of this afternoon is a blank timeline and a puzzle.
        if (!_placedOnce && _placed.Count > 0)
        {
            _placedOnce = true;
            Seek(OnAirFrame() ?? _placed[^1].StartFrame);
            return;
        }

        ShowScroll();
        Draw();
        ShowPosition();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        // The XML file read again now, whatever its time says.
        if (_showingXml)
        {
            _xmlStamp = null;
            _xmlDue = null;
            _xmlImmediate = true;
            _xmlError = null;
            PollXml();
            return;
        }

        if (_showingGraphics)
        {
            LoadGraphics();
            return;
        }

        // The list being looked at: on the Ingest tab that is the ingest media, not the capture store.
        if (_showingIngest)
        {
            LoadIngest();
            KickLowResMaker();
            return;
        }

        FollowCaptureFolder();
        LoadClips();
    }

    private void DayBack_Click(object sender, RoutedEventArgs e) => GoToDay(_day.AddDays(-1));
    private void DayForward_Click(object sender, RoutedEventArgs e) => GoToDay(_day.AddDays(1));

    /// <summary>
    /// Puts the ruler on a day.
    ///
    /// <paramref name="byHand"/> says whether the operator asked for this day in particular.
    /// When they have, the ruler stops following the real date — otherwise somebody looking at
    /// last Tuesday at one minute to midnight would be moved off it. Going back to today by hand
    /// resumes the following, because that is plainly what it means.
    /// </summary>
    private void GoToDay(DateTime day, bool byHand = true)
    {
        Pause();

        if (byHand) _followToday = day.Date == DateTime.Today;

        // Where air was seen belongs to the ruler being left. Kept, a day chosen by hand would be
        // rolled straight off again if air had been on it earlier and has since moved on.
        if (byHand) _airWasOn = null;

        // The bookmarks of the day being left, in case one was typed and not yet written.
        SaveBookmarks();

        // And the timeline's edits, while they are still counted from the day they were made on.
        SaveEdits(wait: true);

        // Everything placed on the timeline keeps its moment. Frames count from the ruler day's
        // midnight, so moving the day moves every placement by a day's worth the other way -
        // otherwise an insert dropped at 23:58 would sit at 23:58 of the new day, and go to air
        // twenty-four hours late, if at all.
        long shift = (long)Math.Round((_day.Date - day.Date).TotalDays) * _oneDay;

        if (shift != 0)
            foreach (Overlay overlay in _overlays)
            {
                overlay.StartFrame += shift;

                if (overlay.Plan is { } plan)
                    overlay.Plan = plan with { StartFrame = plan.StartFrame + shift };
            }

        ShiftGraphics(shift);

        // The sound's levels and cuts keep their moment the same way.
        if (shift != 0)
        {
            _audioEdits = _audioEdits.Select(a => a with { StartFrame = a.StartFrame + shift }).ToList();

            long[] cuts = _audioCuts.Select(c => c + shift).ToArray();
            _audioCuts.Clear();
            _audioCuts.UnionWith(cuts);
        }

        _audioPiece = null;

        if (shift != 0) ForgetFinishedEdits();

        // The states held for undo are in the old day's frames.
        ForgetEdits();

        _day = day;
        _loaded = null;
        Player.Source = null;
        DropStandby();
        _markIn = _markOut = null;
        _lastMarkOut = null;

        LoadBookmarks();
        LoadClips();
    }

    /// <summary>
    /// Lets go of placed items, deleted scenes and sound edits that ended before the day before the
    /// ruler's, in the new day's frames.
    ///
    /// They were only ever moved back a day at each midnight, never dropped, so a window left open
    /// for a week carried every edit of the week - and every lookup of the timeline, several a
    /// frame, walked and sorted all of them. The day before is kept, for reading back what went to
    /// air overnight; anything older aired long since and cannot come round again.
    /// </summary>
    private void ForgetFinishedEdits()
    {
        long before = -_oneDay;

        List<Overlay> finished = _overlays.Where(o => o.EndFrame <= before).ToList();
        int sounds = _audioEdits.Count(a => a.EndFrame <= before);
        int cuts = _audioCuts.Count(c => c < before);

        if (finished.Count == 0 && sounds == 0 && cuts == 0) return;

        KeepForgottenEdits(finished);

        foreach (Overlay overlay in finished)
        {
            _overlays.Remove(overlay);
            _cueStatus.Remove(overlay.Id);
        }

        _edl.Forget(finished.Select(o => o.Id));
        _audioEdits = _audioEdits.Where(a => a.EndFrame > before).ToList();
        _audioCuts.RemoveWhere(c => c < before);

        ActivityLog.Shared.Info(LogSource.App,
            $"Live Edit let go of {finished.Count} placed item(s), {sounds} sound edit(s) and {cuts} sound cut(s) " +
            "that ended before yesterday; they aired long ago.",
            @event: "liveedit.forgotten");
    }

    /// <summary>
    /// Picking a clip from the list previews it in the small monitor, and leaves the timeline
    /// exactly where it was.
    ///
    /// It used to move the playhead there, which meant "is this the right file" cost the operator
    /// whatever they had lined up — and loaded it into the big screen, which belongs to the
    /// timeline. Double-click is the gesture for "take me to it", below.
    /// </summary>
    private void ClipList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebinding) return;
        if (ClipList.SelectedItem is not CapturedClip clip) return;

        ShowInMonitor(clip.Path, clip.DisplayName);
    }

    /// <summary>
    /// Double-click takes the timeline to the clip, which is what single-click used to do.
    ///
    /// Kept, because jumping to a segment by name is genuinely useful on a day with thirty of
    /// them — it just should not be what happens when somebody is only looking.
    /// </summary>
    private void ClipList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ClipList.SelectedItem is not CapturedClip clip) return;

        if (clip.StartsAt is not { } at)
        {
            StoreText.Text = $"{clip.Name} has no timestamp, so it has no place on the day.";
            return;
        }

        // Already on this ruler - which includes the part of a recording past midnight - goes
        // straight to it. Only a clip from somewhere else moves the ruler to its own day first.
        if (_placed.FirstOrDefault(p => string.Equals(p.Clip.Path, clip.Path,
                                                      StringComparison.OrdinalIgnoreCase)) is { } here)
        {
            Pause();
            Seek(here.StartFrame);
            return;
        }

        if (at.Date != _day.Date) GoToDay(at.Date);

        Pause();
        Seek(FrameOn(at));
    }

    // ------------------------------------------------------------------ the player

    /// <summary>
    /// Which segment is under a frame of the day.
    ///
    /// The recording in question wins where two overlap. Without that, the player would load
    /// whichever happened to sort first — an older capture covering the same minutes — and the
    /// operator would be watching the wrong feed with no way to tell.
    /// </summary>
    private Placed? ClipAt(long dayFrame) =>
        Holding(_primary, dayFrame, _longestPlaced) ?? Holding(_placed, dayFrame, _longestPlaced);

    /// <summary>
    /// The first segment, in start order, holding a frame: found by halving rather than by walking
    /// the day, because it is asked several times a frame. <paramref name="longest"/> is how far
    /// back a segment holding the frame can start, so overlapping recordings are still found.
    /// </summary>
    private static Placed? Holding(List<Placed> sorted, long dayFrame, long longest)
    {
        int lo = 0, hi = sorted.Count;

        // The first starting after the frame; everything that can hold it is before that.
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (sorted[mid].StartFrame <= dayFrame) lo = mid + 1; else hi = mid;
        }

        int first = lo;

        for (int i = lo - 1; i >= 0 && sorted[i].StartFrame > dayFrame - longest - 1; i--)
            if (sorted[i].Holds(dayFrame)) first = i;

        return first < lo ? sorted[first] : null;
    }

    /// <summary>
    /// The segment that carries on from a frame: the one holding it, or the first to start within
    /// two seconds after it - a capture that dropped a frame leaves that much between two files.
    /// </summary>
    private Placed? NextSegmentFrom(long dayFrame) =>
        ClipAt(dayFrame)
        ?? _placed.Where(p => p.StartFrame > dayFrame && p.StartFrame <= dayFrame + 2L * _rate)
                  .OrderBy(p => p.StartFrame)
                  .FirstOrDefault();

    /// <summary>
    /// The closest segment that can actually be played, or none.
    ///
    /// Closest by the gap between the frame and the segment, so a playhead sitting in a hole
    /// between two recordings goes to whichever side it is nearer. The segment still being
    /// written is excluded: it has no index yet and will not open.
    /// </summary>
    private Placed? NearestPlayable(long dayFrame) => _placed
        .Where(p => !p.Pending)
        .OrderBy(p => p.Holds(dayFrame)
            ? 0
            : Math.Min(Math.Abs(p.StartFrame - dayFrame), Math.Abs(p.EndFrame - 1 - dayFrame)))
        .FirstOrDefault();

    /// <summary>
    /// Puts the playhead at a frame of the day, loading whichever segment is there.
    ///
    /// The seam between two files is crossed by loading the next one and starting it at the
    /// offset the day frame implies, so scrubbing across a segment boundary behaves as though
    /// the recording were one file — which, as far as the operator is concerned, it is.
    /// </summary>
    /// <summary>
    /// The ingest placements, as the timeline mapping wants them.
    ///
    /// Rebuilt from the overlay list on demand rather than kept in parallel, so there is one
    /// store of placements and no chance of the two drifting.
    /// </summary>
    private List<IngestItem> IngestItems() => _overlays
        .Where(o => o.Plan is not null)
        .Select(o => new IngestItem(o.Path, o.Plan!.Value, o.Id))
        .OrderBy(i => i.Plan.StartFrame)
        .ToList();

    /// <summary>
    /// The ingest items whose picture takes over the big screen, for playing the timeline.
    ///
    /// Audio only laid over the recording is left out: there the recording's picture carries on,
    /// as it does on air, and the item's sound comes from the sound player beside it (see
    /// FollowIngestSound). A deleted scene is left out too: the recording plays on under it, as it
    /// does on air, and FollowAudioLevel covers the picture and silences it. Neither is ever an
    /// insert or a cut, so leaving them out moves nothing on the ruler.
    ///
    /// The layers flattened, as air plays them: where a higher layer covers part of a lower item, the
    /// lower one plays round it (see <see cref="IngestLayers"/>).
    /// </summary>
    private List<IngestItem> PlayedItems() => AirPieces()
        .Select(p => p.Item)
        .Where(i => i.Plan is not { Mode: not (IngestMode.Insert or IngestMode.Cut), Tracks: IngestTracks.AudioOnly } &&
                    i.Plan.Mode != IngestMode.Blank)
        .OrderBy(i => i.Plan.StartFrame)
        .ToList();

    /// <summary>Audio only, laid over the recording rather than inserted into it.</summary>
    private static bool SoundOverRecording(Overlay overlay) =>
        overlay.Plan is { Mode: not (IngestMode.Insert or IngestMode.Cut), Tracks: IngestTracks.AudioOnly };

    /// <summary>What the player currently has loaded from the ingest lane, if anything.</summary>
    private string? _onIngest;

    /// <summary>
    /// Which piece of the ingest lane is playing (<see cref="TimelineAt.Id"/>). The file alone does not
    /// say: one file on two layers, or one item played round another, is several pieces of one path,
    /// each from its own place in the file.
    /// </summary>
    private string? _onIngestId;

    /// <summary>Whether <paramref name="at"/> is still the ingest piece the player has on.</summary>
    private bool StillPlaying(TimelineAt at) =>
        at.Path == _onIngest && at.OnIngest && (_onIngestId is null || at.Id == _onIngestId);

    /// <summary>
    /// Whether the next piece of the same file plays on from where the last one got to: the same file,
    /// at the same speed, from the frame <paramref name="ruler"/> frames on. Pieces of one item split
    /// round nothing in the file - a laid-over item running on into an insert below it - so no seek
    /// is needed, and one would only make the picture stutter.
    /// </summary>
    private static bool CarriesOn(TimelineAt from, TimelineAt next, long ruler) =>
        next.Path == from.Path && Math.Abs(next.Speed - from.Speed) < 0.0001 &&
        Math.Abs(next.Offset - (from.Offset + ruler * from.Speed)) <= 2;

    /// <summary>
    /// Whether a block covers a frame of the ruler, as drawn.
    ///
    /// An ingest placement's own StartFrame is in captured frames; where it appears is that plus
    /// the inserts before it.
    /// </summary>
    /// <summary>
    /// Whether any of a segment can be in the window. Wide rather than exact: from where its first
    /// frame is on the ruler to where its end is, which takes in every insert inside it.
    /// </summary>
    private static List<Placed> Visible(List<Placed> sorted, List<IngestItem> items, long start, long span, long longest)
    {
        // On the ruler a frame is never earlier than it is in the recording's own count, and later
        // frames stay later: so the segments that can be on screen are one run of the list, found
        // by halving at each end rather than by testing every segment of the day.
        int First(Func<Placed, bool> past)
        {
            int lo = 0, hi = sorted.Count;

            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (past(sorted[mid])) hi = mid; else lo = mid + 1;
            }

            return lo;
        }

        int from = First(p => IngestTimeline.RulerFrameOf(p.StartFrame + longest, items) >= start);
        int to = First(p => IngestTimeline.RulerFrameOf(p.StartFrame, items) > start + span);

        var visible = new List<Placed>(Math.Max(0, to - from));

        for (int i = from; i < to; i++)
            if (OnScreen(sorted[i], items, start, span)) visible.Add(sorted[i]);

        return visible;
    }

    private static bool OnScreen(Placed placed, List<IngestItem> items, long start, long span) =>
        IngestTimeline.RulerFrameOf(placed.EndFrame, items) >= start &&
        IngestTimeline.RulerFrameOf(placed.StartFrame, items) <= start + span;

    private bool HoldsOnRuler(Overlay overlay, long rulerFrame)
    {
        if (overlay.Plan is not { } plan) return false;

        long at = IngestTimeline.RulerStart(new IngestItem(overlay.Path, plan, overlay.Id), IngestItems());

        return rulerFrame >= at && rulerFrame < at + overlay.Frames;
    }

    private void Seek(long dayFrame)
    {
        LeaveJoin();
        _playedOf = null;
        _closing = null;

        _at = Math.Clamp(dayFrame, 0, _dayFrames - 1);

        // Does an ingest placement cover this frame? If so it plays instead of the recording,
        // which is what all four modes have in common - they replace the original video and
        // audio for as long as they run. The big screen is the output, so the item goes on it.
        TimelineAt on = IngestTimeline.At(_at, PlayedItems());

        if (on.OnIngest) { SeekIngest(on); return; }

        // Back on the recording: let go of whatever ingest item was loaded, and put the speed
        // back - a fit-to-fill leaves the player running fast otherwise.
        //
        // The item stays on screen until whatever replaces it is ready. Clearing the source here
        // is what put a black frame at the end of every ingest item: the recording it hands back
        // to is usually already open in the standby, and the swap below is the cut.
        bool leftIngest = _onIngest is not null;

        if (leftIngest)
        {
            _onIngest = null;
            _onIngestId = null;
            _loaded = null;
            _open = false;
            Player.SpeedRatio = 1;
        }

        // The captured frame, not the ruler frame. Past an insert the two differ by its length,
        // and looking the recording up by the ruler would show material from the wrong moment.
        Placed? want = ClipAt(on.CapturedFrame);

        // The segment the recorder still has open, shown from the delay line's frames where it
        // holds them - which always takes in whatever is on air.
        if (want is { Pending: true } && EnterHeld(on.CapturedFrame))
        {
            if (_loaded is not null || leftIngest) { Player.Stop(); Player.Source = null; _loaded = null; }
            _open = false;

            PreviewPlaceholder.Visibility = Visibility.Collapsed;

            EnsureVisible(_at);
            ShowScroll();

            Draw();
            DrawOnAir();
            ShowPosition();
            return;
        }

        if (want is null || want.Pending)
        {
            // Nothing playable here: a gap between recordings, or the segment the recorder still
            // has open. Said rather than left as a blank picture with no explanation.
            LeaveHeld();

            if (_loaded is not null || leftIngest) { Player.Stop(); Player.Source = null; _loaded = null; }

            PreviewPlaceholder.Text = want is null
                ? $"Nothing recorded at {Stamp(_at)}"
                : $"{want.Clip.Name}\n\nstill being recorded, and {WhyNotHeld(on.CapturedFrame)} - it can be played " +
                  $"once the recorder closes it, about every {RecordingProfile.Label(RecordingProfile.SegmentLengths, _settings.RecordingSegmentSeconds)}";

            PreviewPlaceholder.Visibility = Visibility.Visible;

            // The playhead on screen like any other seek: without this a window opened while a
            // recording ran sat on midnight, the recording off the edge of an empty lane.
            EnsureVisible(_at);
            ShowScroll();

            Draw();
            DrawOnAir();
            ShowPosition();
            return;
        }

        // Off the delay line and onto a file: the held picture covers the file opening.
        LeaveHeld(now: false);

        _wantOffset = want.OffsetOf(on.CapturedFrame);

        _seekedCaptured = on.CapturedFrame;
        _seekedAt = _seekSentAt = DateTime.UtcNow;
        _playFloor = on.CapturedFrame;

        bool swapped = false;

        if (!ReferenceEquals(_loaded, want))
        {
            _loaded = want;
            _open = false;

            // Before the file is in the player, which may be playing: of several tracks it is the
            // wrong one that would be heard.
            ApplyLevel();

            swapped = Show(new Uri(want.Clip.Path));
            Player.SpeedRatio = 1;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;

            ActivityLog.Shared.Info(LogSource.App,
                $"LOAD  {want.Clip.Name} - in Live Edit at {Stamp(want.StartFrame)}, " +
                $"{want.Clip.SizeText}, from {System.IO.Path.GetDirectoryName(want.Clip.Path)}.",
                @event: "liveedit.loaded", file: want.Clip.Path);
        }

        // Only if the media is actually open. Otherwise the offset waits for Player_Opened,
        // because a Position set against an unopened source is silently thrown away.
        Settle(swapped);

        AfterSeek();
    }

    /// <summary>
    /// Puts an ingest placement on the big screen at the right point and the right speed.
    ///
    /// The same screen the recording uses, because that is what "replaces the original video and
    /// audio" means — there is one output and this is covering it. The layer lanes below are a
    /// different thing: those lay something over the monitor feed and keep it.
    ///
    /// <b>Speed</b> is the player's own SpeedRatio, which carries the audio with it. Only
    /// fit-to-fill ever sets it to anything but 1, and it is put back the moment the playhead
    /// leaves the placement.
    /// </summary>
    private void SeekIngest(TimelineAt on)
    {
        LeaveHeld(now: false);

        _wantOffset = on.Offset;

        _seekedIngest = on.Offset;
        _seekedAt = DateTime.UtcNow;
        _onIngestId = on.Id;

        bool swapped = false;

        if (_onIngest != on.Path)
        {
            _onIngest = on.Path;
            _loaded = null;              // the recording is not what is loaded
            _open = false;

            // Through the playable copy beside it, not the export itself.
            //
            // An export is cut from the DNxHD masters, and Media Foundation has no DNxHD
            // decoder — but it does decode the AAC. So loading the export directly gave sound
            // and a black screen, which is the worst of both: it looks broken and it sounds
            // like it is working. The H.264 copy written beside every export is what plays.
            string? playable = RangeExport.PlayablePathFor(on.Path!);

            if (playable is null)
            {
                Player.Source = null;

                PreviewPlaceholder.Text =
                    $"{System.IO.Path.GetFileName(on.Path)}\n\n" +
                    "no playable copy beside it, so it cannot be previewed here - it is DNxHD, " +
                    "which this application cannot decode. Export the range again and one will " +
                    "be written.";

                PreviewPlaceholder.Visibility = Visibility.Visible;

                ActivityLog.Shared.Warn(LogSource.App,
                    $"INGEST {System.IO.Path.GetFileName(on.Path)} has no preview copy, so it " +
                    "cannot be shown on the viewer.",
                    @event: "liveedit.ingestnopreview", file: on.Path);
            }
            else
            {
                swapped = Show(new Uri(playable));
                PreviewPlaceholder.Visibility = Visibility.Collapsed;

                ActivityLog.Shared.Info(LogSource.App,
                    $"INGEST ON {System.IO.Path.GetFileName(on.Path)} - covering the recording at " +
                    $"{Stamp(_at)}" + (Math.Abs(on.Speed - 1) > 0.0001 ? $" at {on.Speed:0.###}x" : "") + ".",
                    @event: "liveedit.ingestplaying", file: on.Path);
            }
        }

        // Set every time rather than only on load: the ratio is the placement's, and a second
        // placement of the same file at a different speed must not inherit the first's.
        Player.SpeedRatio = on.Speed;

        Settle(swapped);

        AfterSeek();
    }

    // ------------------------------------------------------------------ the standby player

    /// <summary>
    /// How far ahead the standby looks for the next cut. Long enough for any file on this plant
    /// to open and park, short enough that a click elsewhere on the timeline has not wasted much.
    /// </summary>
    private const int PreloadSeconds = 8;

    /// <summary>
    /// Puts a source on screen - by swapping to the standby if it already holds it, and only
    /// otherwise by loading it into the player that is showing. True when it was a swap.
    ///
    /// A swap that the standby had not finished opening still goes ahead: it is part-way there,
    /// which is better than starting again, and its MediaOpened then arrives as the screen's own
    /// and is handled as one.
    /// </summary>
    /// <param name="later">Let go of the one leaving in a moment, not now, where it would hold up the picture.</param>
    private bool Show(Uri uri, bool later = false)
    {
        if (_standbyUri != uri || _standby.Source is null)
        {
            Player.Source = uri;

            // Parked, it is opened by being told to pause: the first click in a new window showed nothing.
            if (!_playing) Player.Pause();

            return false;
        }

        bool ready = _standbyReady;

        MediaElement leaving = _active;

        _active = _standby;
        _standby = leaving;

        _active.Opacity = 1;
        leaving.Opacity = 0;

        // Out of sight first, then stopped - so the stop's black frame is never on screen.
        if (!later) Release(leaving);

        _swappedAt = _standbyOffset;
        _standbyUri = null;
        _standbyReady = false;

        _open = ready;
        _seekRetries = 0;

        ApplyLevel();
        if (later) ReleaseLater(leaving);

        return true;
    }

    /// <summary>The frame the standby was parked on when it was swapped to the screen.</summary>
    private long _swappedAt;

    /// <summary>
    /// After a load: puts the player on the wanted frame, if it is open to be put anywhere.
    ///
    /// A swap to a player already parked on that frame needs no seek at all - and must not have
    /// one, because a seek on the frame of a cut is a stall on exactly the frame the standby was
    /// there to make seamless. It only needs to be started.
    ///
    /// "That frame" within a quarter of a second: the frame loop notices a crossing a tick or
    /// two late, and the playhead is read back from the player anyway, so starting from where
    /// the standby is parked loses nothing worth a stall.
    /// </summary>
    private void Settle(bool swapped)
    {
        if (!_open) return;

        // Playing, a frame or two either way is lost in the motion. Parked, it is the frame the
        // operator stepped to and is about to mark against, so it must be exactly that one - a
        // seek within a file that is already open, which holds the picture rather than going black.
        long slack = _playing ? Math.Max(1, _rate / 4) : 0;

        if (!swapped || Math.Abs(_wantOffset - _swappedAt) > slack) ApplyOffset();

        if (swapped && _playing) Player.Play();
    }

    private DateTime _preloadCheckedAt = DateTime.MinValue;

    /// <summary>
    /// While playing, opens whatever the playhead will reach next in the standby player.
    ///
    /// Four times a second rather than every frame: what comes next only changes when the
    /// playhead crosses something, and finding it reads the disk for an ingest item's copy.
    /// </summary>
    private void PreloadNext()
    {
        DateTime now = DateTime.UtcNow;

        if ((now - _preloadCheckedAt).TotalMilliseconds < 250) return;
        _preloadCheckedAt = now;

        Preload(Upcoming(+1));
    }

    /// <summary>
    /// After a step with the arrows: opens the file on the far side of the nearest cut in the
    /// direction of travel, so stepping off the start or end of a segment is a swap to a player
    /// already parked on that frame rather than a black screen while the next file opens.
    ///
    /// Every press rather than paced - a held arrow walks a frame at a time, and the call is
    /// nothing at all unless the playhead is within reach of a cut.
    /// </summary>
    private void PreloadToward(long direction)
    {
        if (direction != 0) Preload(Upcoming(Math.Sign(direction)));
    }

    private void Preload((Uri Uri, long Offset)? next)
    {
        if (next is not { } want) return;

        if (_standbyUri == want.Uri)
        {
            // Already there. Moved only if the frame wanted on the far side changed.
            if (_standbyReady && _standbyOffset != want.Offset) { _rolling = false; Park(want.Offset); }
            else _standbyOffset = want.Offset;
            return;
        }

        _rolling = false;
        _standbyUri = want.Uri;
        _standbyOffset = want.Offset;
        _standbyReady = false;

        _standby.IsMuted = true;
        _standby.SpeedRatio = 1;
        _standby.Source = want.Uri;

        // A recording's sound read ahead too, for the preview that plays it beside a silent player.
        if (_placed.FirstOrDefault(p => !p.Pending && new Uri(p.Clip.Path) == want.Uri) is { } segment && TracksOf(segment) > 1)
            _preview?.Prepare(segment.Clip.Path, TracksOf(segment), want.Offset / (double)_rate);

        // Windows opens nothing until it is told to play or pause. Without this the first file held
        // ready in a window's life was not, and the first join was a black screen while it opened.
        _standby.Pause();
    }

    /// <summary>
    /// The next source the playhead reaches inside the look-ahead, going forwards or backwards,
    /// and the frame into it it arrives at — or null when nothing changes before then.
    ///
    /// Only the places a source can change are tried: either end of every ingest placement, and
    /// either end of the segment loaded. Everything else is the same file carrying on. Going
    /// forwards the playhead arrives at the cut itself; going backwards, at the frame before it,
    /// which is the last frame of whatever comes before.
    /// </summary>
    private (Uri Uri, long Offset)? Upcoming(int direction)
    {
        List<IngestItem> items = PlayedItems();
        long reach = PreloadSeconds * (long)_rate;

        var cuts = new List<long>();

        foreach (IngestItem item in items)
        {
            long start = IngestTimeline.RulerStart(item, items);
            cuts.Add(start);
            cuts.Add(start + item.Plan.Frames);
        }

        if (_loaded is { } loaded)
        {
            cuts.Add(IngestTimeline.RulerFrameOf(loaded.StartFrame, items));
            cuts.Add(IngestTimeline.RulerFrameOf(loaded.EndFrame, items));

            // A capture that dropped a frame leaves one or two between its files, with nothing to open.
            if (NextSegmentFrom(loaded.EndFrame) is { } after && after.StartFrame > loaded.EndFrame)
                cuts.Add(IngestTimeline.RulerFrameOf(after.StartFrame, items));
        }

        IEnumerable<long> ahead = direction > 0
            ? cuts.Where(c => c > _at && c <= _at + reach).Distinct().OrderBy(c => c)
            : cuts.Where(c => c <= _at && c > _at - reach && c > 0).Distinct().OrderByDescending(c => c)
                  .Select(c => c - 1);

        foreach (long frame in ahead)
        {
            if (SourceAt(frame, items) is { } next && next.Uri != Player.Source) return next;
        }

        return null;
    }

    /// <summary>What plays at a frame of the ruler, as the file and the frame into it.</summary>
    private (Uri Uri, long Offset)? SourceAt(long rulerFrame, List<IngestItem> items)
    {
        TimelineAt on = IngestTimeline.At(rulerFrame, items);

        if (on.OnIngest)
            return RangeExport.PlayablePathFor(on.Path!) is { } playable
                ? (new Uri(playable), on.Offset)
                : null;

        return ClipAt(on.CapturedFrame) is { Pending: false } clip
            ? (new Uri(clip.Clip.Path), clip.OffsetOf(on.CapturedFrame))
            : null;
    }

    /// <summary>
    /// The standby has opened: parks it on its frame, decoded and held, so the swap shows a
    /// picture straight away rather than the black of a player that has not drawn anything yet.
    /// </summary>
    private void StandbyOpened()
    {
        if (_standbyUri is null) return;

        Park(_standbyOffset);
        _standbyReady = true;
    }

    private void Park(long offset)
    {
        _standbyOffset = offset;
        _standby.Position = TimeSpan.FromSeconds(offset / (double)_rate);
        _standby.Play();
        _standby.Pause();
    }

    /// <summary>Lets go of whatever the standby holds - a jump elsewhere, a new day, a failure.</summary>
    private void DropStandby()
    {
        _rolling = false;
        _standby.Stop();
        _standby.Source = null;
        _standbyUri = null;
        _standbyReady = false;
    }

    /// <summary>
    /// Puts the player at the offset the day frame asked for.
    ///
    /// The Play/Pause pair is what makes a paused player show the frame it is parked on — with
    /// ScrubbingEnabled it decodes and holds it rather than staying black. It is done after the
    /// seek, never before, or it starts from wherever the file happened to be.
    /// </summary>
    private void ApplyOffset()
    {
        TimeSpan want = TimeSpan.FromSeconds(_wantOffset / (double)_rate);

        Player.Position = want;

        if (!_playing) { Player.Play(); Player.Pause(); }

        // Checked afterwards, because a seek that did not take is the whole of the complaint
        // that clicking the timeline played from the start of a segment.
        //
        // Two separate things can swallow it. A position set from inside MediaOpened is applied
        // before the engine will accept one on some sources, and is dropped without a word. And
        // a player can only land on a keyframe, so even an accepted seek lands at the one at or
        // before the frame asked for - measured on this plant, a 120-second proxy held eleven
        // keyframes, so that is up to eleven seconds early on older media.
        //
        // The first is worth retrying and the second is not, so they are told apart by how far
        // out the landing is, on the next dispatcher pass once the engine has settled.
        VerifyOffset(want);
    }

    /// <summary>How many times the current seek has been re-applied, to stop a retry loop.</summary>
    private int _seekRetries;

    /// <summary>
    /// Confirms the player went where it was sent, and re-sends it once if it plainly did not.
    ///
    /// Scheduled rather than immediate: the position cannot be read back usefully in the same
    /// pass that set it. Background priority so it never competes with the frame loop.
    /// </summary>
    private void VerifyOffset(TimeSpan want) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_loaded is null || !_open) return;

            // Only while parked. Once it is playing the position has moved on by design, and by
            // the time a background callback runs it could legitimately be seconds past where
            // the seek put it - which would read as a failed seek and re-send it, jerking the
            // picture back mid-playback.
            if (_playing) return;

            TimeSpan at = Player.Position;
            double outBy = Math.Abs((at - want).TotalSeconds);

            // Within a GOP of where it was asked for: the engine took the seek and landed on the
            // nearest keyframe, which is as close as a player can get. Nothing to do.
            if (outBy < 1.5)
            {
                _seekRetries = 0;
                return;
            }

            // Further out than any GOP, and sitting at the top of the file: the seek was
            // discarded rather than rounded. Send it again, once.
            if (_seekRetries == 0 && at < TimeSpan.FromSeconds(1))
            {
                _seekRetries++;

                Player.Position = want;
                if (!_playing) { Player.Play(); Player.Pause(); }

                VerifyOffset(want);
                return;
            }

            _seekRetries = 0;

            // Still not there. Said out loud rather than left as a picture at the wrong time,
            // because the operator is about to mark an edit against what they can see.
            StoreText.Text =
                $"The player landed at {new Timecode((long)Math.Round(at.TotalSeconds * _rate), _rate)} " +
                $"into this segment, not {new Timecode(_wantOffset, _rate)} - it can only seek to a " +
                "keyframe, and this file has few. Recordings made from now on carry one every half second.";

        }, DispatcherPriority.Background);

    private void ViewerCell_SizeChanged(object sender, SizeChangedEventArgs e) => SizeViewer();

    /// <summary>
    /// Sizes the big screen to the picture: as large as the cell allows, in the video's own
    /// shape. Filling the cell instead left the picture letterboxed inside a frame of a
    /// different shape, with bars of empty screen around it. 16:9 until a file says otherwise.
    /// </summary>
    private void SizeViewer()
    {
        double aspect = _active is { NaturalVideoWidth: > 0, NaturalVideoHeight: > 0 } p
            ? p.NaturalVideoWidth / (double)p.NaturalVideoHeight
            : 16.0 / 9.0;

        double w = ViewerCell.ActualWidth, h = ViewerCell.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double width = Math.Min(w, h * aspect);

        ViewerFrame.Width = width;
        ViewerFrame.Height = width / aspect;
    }

    private void Player_Opened(object sender, RoutedEventArgs e)
    {
        // The two players share these handlers, and only the one on screen drives the transport.
        if (!ReferenceEquals(sender, _active))
        {
            if (ReferenceEquals(sender, _standby)) StandbyOpened();
            return;
        }

        // The first moment the position can be set on this source, and therefore the moment the
        // frame the operator clicked is actually reached rather than the start of the file.
        _open = true;
        _seekRetries = 0;

        SizeViewer();

        ApplyOffset();

        // It was opened in order to play, so it plays. Without this, crossing into a new segment
        // mid-playback would load the file and then sit there.
        if (_playing) Player.Play();

        Draw();
        ShowPosition();
    }

    /// <summary>The end of one segment is the start of the next, so playout runs straight on.</summary>
    private void Player_Ended(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _active)) return;
        // An ingest placement running out: the recording takes over from the end of the
        // placement, which is what every mode does once the item is spent. Without this the
        // transport simply stopped at the end of an inserted item.
        if (_onIngest is not null)
        {
            TimelineAt on = IngestTimeline.At(_at, PlayedItems());

            long after = on.OnIngest
                ? _at + Math.Max(1, (long)Math.Round(
                      (on.Speed <= 0 ? 1 : 1 / on.Speed)))   // nudge past it
                : _at + 1;

            // Walk to the first frame the piece no longer covers, so the handover is exact rather
            // than a guess that might land inside it again. The piece, not the file: the same file
            // can play on after it from somewhere else in it - the rest of an item another was laid
            // over - and that is not to be stepped over.
            while (StillPlaying(IngestTimeline.At(after, PlayedItems())) && after < _dayFrames - 1)
                after++;

            bool was = _playing;

            // What comes after already held ready: gone over as the join does it, not opened afresh.
            if (was && IntoReady(after)) return;

            Seek(after);

            if (was && (_loaded is not null || _onIngest is not null)) Player.Play();
            else Pause();

            return;
        }

        if (_loaded is not { } ended) { Pause(); return; }

        // Going over the join the way it always does, for the rare time it was not done before the end.
        if (EndedIntoNext()) return;

        // The end of one segment is the start of the next, mapped onto the ruler so an insert
        // before it does not send the playhead to the wrong place.
        // Two coordinates, and they must not be mixed: the next segment is found by the
        // recording's own frame, and the playhead is set by where that frame appears on the
        // ruler. With no inserts they are the same number, which is exactly why mixing them
        // would go unnoticed until somebody used insert.
        long nextCaptured = ended.EndFrame;
        long next = IngestTimeline.RulerFrameOf(nextCaptured, PlayedItems());

        // Playing along with air: wherever air is now, which is the one place this screen should
        // be. Worked out from the segment that ended, a small slip at every handover added up.
        if (_chasing && _playing && OnAirFrame() is { } air)
        {
            Seek(air);

            if (_held) return;
            if (_loaded is not null || _onIngest is not null) { Player.Play(); return; }
        }

        // An ingest item placed exactly at the join: it plays before the next segment does. The
        // next segment's first frame is mapped to the far side of an insert there, so going
        // straight to it played past the item.
        else if (IngestTimeline.RulerFrameOf(nextCaptured - 1, PlayedItems()) + 1 is var handover &&
                 IngestTimeline.At(handover, PlayedItems()).OnIngest)
        {
            Seek(handover);

            if (_playing && _onIngest is not null) Player.Play();
            return;
        }

        // The next segment, allowing for the frame or two a recording can leave between two
        // files when the capture drops a frame. Asking for the segment holding exactly the end
        // frame found nothing in that gap, and the transport stopped dead between two segments.
        else if (NextSegmentFrom(nextCaptured) is { } following)
        {
            long at = Math.Max(nextCaptured, following.StartFrame);

            Seek(IngestTimeline.RulerFrameOf(at, PlayedItems()));

            // Into the segment still being recorded: played on from the delay buffer's clock.
            if (_held) return;

            if (_loaded is not null || _onIngest is not null)
            {
                if (_playing) Player.Play();
                return;
            }
        }

        // The end of the day, and the recording carried on past midnight into the next day's
        // folder: so does the playing, from the same moment on the next day's ruler.
        if (_playing && next >= _oneDay && _day.Date < DateTime.Today)
        {
            RollOver(_day.AddDays(1), chase: _chasing, playFrom: next - _oneDay);
            return;
        }

        Pause();
        Seek(next);
    }

    private void Player_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        // The standby failing costs nothing yet: the cut will load the file the ordinary way,
        // and if it fails then, that is the failure worth saying.
        //
        // What it was given is kept, so the look-ahead does not try the same file again four
        // times a second; with no source behind it, the cut does not swap to it.
        if (!ReferenceEquals(sender, _active))
        {
            _standby.Source = null;
            _standbyReady = false;
            return;
        }

        Pause();

        PreviewPlaceholder.Text = $"{_loaded?.Clip.Name}\n\ncould not be played";
        PreviewPlaceholder.Visibility = Visibility.Visible;

        ActivityLog.Shared.Error(LogSource.App,
            $"Live Edit could not play {_loaded?.Clip.Name}: {e.ErrorException?.Message}",
            @event: "liveedit.playfailed", file: _loaded?.Clip.Path);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPause();

    private void PlayPause()
    {
        // Playing means the timeline again.
        LeaveRecordingView();

        if (_playing) { Pause(); return; }

        // Nothing under the playhead: go to the nearest thing that can be played and play that.
        //
        // This used to return silently, and after list selections stopped loading the big screen
        // that became the ordinary case - a fresh window has the playhead wherever it opened,
        // often in a gap, so the space bar did nothing at all and looked broken. Space means
        // "play", and the only honest answers are to play something or to say why not.
        if (_loaded is null && _onIngest is null && !_held)
        {
            if (NearestPlayable(_at) is not { } target)
            {
                StoreText.Text = _placed.Count == 0
                    ? "Nothing recorded on this day to play."
                    : "The only segment here is still being recorded - it cannot be played until " +
                      "the recorder closes it.";
                return;
            }

            Seek(target.Holds(_at) ? _at : target.StartFrame);

            // Seek loads the segment under the playhead. If it still could not, say so rather
            // than falling through and playing nothing.
            if (_loaded is null && _onIngest is null && !_held) return;
        }

        // Put the player on the playhead before starting it.
        //
        // This is the fix for pressing space after clicking the timeline and hearing it start
        // somewhere else. The position was set when the click was handled, but anything between
        // then and now could have moved it - the paused Play/Pause pair that shows the parked
        // frame, a verification retry, the end of a previous play. Re-applying costs nothing and
        // makes "space plays from the indicator" true by construction rather than by assuming
        // nothing interfered.
        //
        // A seek to the playhead, not the last seek's offset over again: that is where the operator
        // last clicked, so pausing and playing on went back there every time.
        if (_open && !_held)
        {
            Seek(_at);

            // Parked where nothing plays any more - the end of the last segment, say.
            if (_loaded is null && _onIngest is null && !_held) return;
        }

        // Set here, from where this run actually begins: an out mark behind the playhead is not
        // something this run can reach, so it is not a stop point for it.
        _stopAt = _markOut is { } outAt && _at < outAt ? outAt : null;

        // Held, the clock starts from here; there is no file in the player to start.
        if (_held) { _heldFrom = _at; _heldClock.Restart(); }
        else Player.Play();

        _playing = true;
        PlayButton.Content = "⏸";

        ActivityLog.Shared.Info(LogSource.App,
            $"PLAY  {(_onIngest is { } ingest ? System.IO.Path.GetFileName(ingest) : _loaded?.Clip.Name ?? "the segment still being recorded")}" +
            $" - from {Stamp(_at)} in Live Edit.",
            @event: "liveedit.play", file: _onIngest ?? _loaded?.Clip.Path);
    }

    /// <summary>
    /// Where this run of playback stops, decided when it started.
    ///
    /// <b>Decided once, not tested continuously.</b> The out mark used to be checked every frame
    /// as "is the playhead at or past it", which is true the moment the playhead is anywhere
    /// past the mark — so with the playhead there, pressing play started the player and the very
    /// next frame paused it and seeked back. The space bar looked jammed, and the only way out
    /// was to clear the mark.
    ///
    /// An out mark means "stop when you reach it". Reaching it is a crossing, so it only applies
    /// to a run that began before it; a run that began after it has nothing to reach and plays
    /// on, which is also what makes play-from-the-indicator true with marks set.
    /// </summary>
    private long? _stopAt;

    /// <summary>
    /// Stops at the out mark if this run of playback was going to reach it. True when it did.
    /// </summary>
    private bool StoppedAtMarkOut()
    {
        if (_stopAt is not { } stop || _at < stop) return false;

        Pause();
        Seek(stop);

        return true;
    }

    private void Pause()
    {
        StopChasing();

        if (!_playing) return;

        Player.Pause();
        _playing = false;
        LeaveJoin();
        _stopAt = null;
        PlayButton.Content = "▶";

        ActivityLog.Shared.Info(LogSource.App,
            $"PAUSE {_loaded?.Clip.Name} - at {Stamp(_at)} in Live Edit.",
            @event: "liveedit.pause", file: _loaded?.Clip.Path);
    }

    // ------------------------------------------------------------------ the clock

    /// <summary>
    /// Every frame: the playhead if something is playing, and the on-air marker always.
    ///
    /// <b>This must stay cheap.</b> It used to call <see cref="Draw"/>, which clears both canvases
    /// and rebuilds every ruler tick, label, clip block, name and frame count — twenty-five times
    /// a second, on the UI thread, at a dispatcher priority above input. That is what made
    /// playback stutter: the dispatcher had no time left for anything else, the player included.
    ///
    /// Nothing on the timeline moves while playing except two vertical lines, and both are drawn
    /// as a margin on a rectangle that already exists. So the frame loop moves two margins and
    /// writes one string, and the timeline itself is only rebuilt when its <i>shape</i> changes —
    /// a zoom, a scroll, a new clip, a mark.
    /// </summary>
    private void OnTick()
    {
        ShowGraphicsPreview();
        ShowRecordingView();
        SettleHeld();
        ShowCountdown();
        FollowTrack();
        FollowSound();
        FollowAudioLevel();
        FollowIngestSound();
        FollowEdl();

        // The segment still being recorded, playing from the delay line: the playhead runs on
        // its own clock, there being no player to read a position from.
        if (_held)
        {
            if (_playing && !AdvanceHeld()) return;
        }

        // The playhead is only moved from the player's position while the player has the source
        // open, and that guard is the whole of this comment's reason for existing.
        //
        // A source swap takes a moment: between setting Source and MediaOpened arriving, Position
        // reads either zero or - worse - whatever it was on the file before. Both branches below
        // compute the playhead from it, so a tick landing in that window produced a frame number
        // derived from the wrong media.
        //
        // At the end of an inserted item that was not a cosmetic glitch. Handing back to the
        // recording swaps the source; a tick arriving before the new one opened read the ingest
        // preview's own position, which put the playhead back inside the placement, and the
        // check for "has the playhead run into a placement" then faithfully re-entered the item
        // half way through. The item appeared to jump back to its middle instead of handing over.
        //
        // Skipping the update costs one frame of readout at a handover and nothing else: the
        // markers, the scroll and the layers below all still run.
        else if (_playing && !_open)
        {
            // Except for a placement that has nothing to play: an export whose preview copy is
            // missing never opens, so waiting for it would stall the transport on that item for
            // good. Stepped over instead, and the log already said why it could not be shown.
            if (_onIngest is not null && Player.Source is null)
            {
                long past = _at;

                while (StillPlaying(IngestTimeline.At(past, PlayedItems())) && past < _dayFrames - 1)
                    past++;

                Seek(past);

                if (_loaded is not null || _onIngest is not null) Player.Play();
                else Pause();

                return;
            }

            DrawMarkers();

            if (Following) { ScrollWithTheClock(); ShowScroll(); }
            return;
        }

        // Playing an ingest placement: the ruler advances at its own rate, not the file's, so
        // the position has to be divided back down by the speed. At double speed the file is
        // two frames on for every one frame of timeline.
        if (_playing && _onIngest is not null)
        {
            TimelineAt on = IngestTimeline.At(_at, PlayedItems());

            if (on.OnIngest)
            {
                // Just after the swap the player can still report where the last source was. Read
                // as the item's position, that put the playhead past the item's end and the
                // recording took over again - the item was skipped. Not believed until it arrives,
                // as for the recording below.
                if (_seekedIngest is { } wanted)
                {
                    double fileFrame = Player.Position.TotalSeconds * _rate;

                    if (Math.Abs(fileFrame - wanted) > _rate / 2 && (DateTime.UtcNow - _seekedAt).TotalMilliseconds < 1500)
                    {
                        DrawMarkers();
                        return;
                    }

                    _seekedIngest = null;
                }

                double into = Player.Position.TotalSeconds * _rate / Math.Max(0.0001, on.Speed);

                // Where the placement begins on the ruler, so the file's own offset maps back.
                long startedAt = _at - (long)Math.Round(on.Offset / Math.Max(0.0001, on.Speed));

                long was = _at;
                _at = startedAt + (long)Math.Round(into);

                if (StoppedAtMarkOut()) return;

                // Run off the end of the piece: whatever comes next is loaded, or sought to. The same
                // file again is a seek all the same unless it carries straight on - a higher layer's
                // item over this one, or this one's rest after it, is somewhere else in the file.
                TimelineAt next = IngestTimeline.At(_at, PlayedItems());

                if (next.Path == on.Path && next.Id != on.Id && CarriesOn(on, next, _at - was))
                    _onIngestId = next.Id;
                else if ((next.Path != on.Path || next.Id != on.Id) && !RunCutNow()) Seek(_at);
            }
            else Seek(_at);
        }
        else if (_playing && _loaded is { } loaded)
        {
            // Through the mapping, so an insert before the playhead is accounted for: the
            // player's position is in captured frames and the ruler is not.
            long captured = loaded.StartFrame + (long)Math.Round(PlayedSeconds() * _rate);

            // Just after a seek the player still reports where it was for a moment. Read as the
            // playhead, that put it back where it had come from - at a deleted scene, back in
            // front of the scene, which was then jumped again: the player went round in a loop
            // instead of playing on. So the position is not believed until it has arrived.
            if (_seekedCaptured is { } wanted)
            {
                double waited = (DateTime.UtcNow - _seekedAt).TotalSeconds;
                bool arrived = Math.Abs(captured - wanted) <= _rate / 2;

                // At the top of the file and only as far in as it has had time to play: the position
                // was dropped, as Windows does when it is set while a file is opening. Sent again,
                // for longer than a landing is waited for: believed, it put the playhead back at the
                // start of the segment.
                bool dropped = !arrived && captured < wanted && Player.Position.TotalSeconds <= waited + 0.5;

                if (dropped && waited < 5 && (DateTime.UtcNow - _seekSentAt).TotalMilliseconds > 400)
                {
                    _seekSentAt = DateTime.UtcNow;
                    Player.Position = TimeSpan.FromSeconds((wanted - loaded.StartFrame) / (double)_rate);
                }

                if (!arrived && waited < (dropped ? 5 : 1.5))
                {
                    DrawMarkers();
                    return;
                }

                // It landed somewhere else for good - media with few keyframes. The playhead is where
                // the picture is.
                if (!arrived) _playFloor = captured;

                _seekedCaptured = null;
            }

            // A player lands on the keyframe at or before where it was sent, so for up to half a second
            // it reads behind that. The playhead waits there rather than going back: playing only goes
            // forward.
            captured = Math.Max(captured, _playFloor);

            List<IngestItem> items = PlayedItems();

            // Where the file's frame is on the ruler: on from where the playhead was, by however
            // far the file has played, and never out of the run of recording it is in.
            //
            // Not the captured frame put through the mapping, which is what this was. The mapping
            // puts the frame an insert sits at on the far side of the insert - that is where it
            // plays on air, after it - so a playhead crossing an insert was put straight past it
            // and the item never played. And just after handing back from an item, a player that
            // reads a frame short of where it was sent was mapped to before the item, and the
            // playhead went back into the segments in front of it.
            TimelineAt here = IngestTimeline.At(_at, items);

            long at = here.OnIngest
                ? IngestTimeline.RulerFrameOf(captured, items)
                : _at + (captured - here.CapturedFrame);

            (long from, long to) = IngestTimeline.RunAround(_at, items);

            // Reached the end of the run: an ingest item to play, or a deleted scene to jump -
            // the same jump the transmitter makes on air. Seek is what swaps the source, and it
            // keeps playing because it was playing.
            if (at >= to)
            {
                if (RunCutNow()) return;

                Seek(to);

                if (_playing && (_loaded is not null || _onIngest is not null)) Player.Play();
                return;
            }

            _at = Math.Max(from, at);

            if (StoppedAtMarkOut()) return;

            // Only when the playhead would otherwise leave the window. Scrolling the view is a
            // rebuild, so it must not happen every frame. Not while following, where the view is
            // the transmitter's and the playhead is a passenger on it.
            if (!Following && (_at < _scroll || _at >= _scroll + ViewSpan))
            {
                EnsureVisible(_at);
                ShowScroll();
                Draw();
            }
        }

        if (Following) { ScrollWithTheClock(); ShowScroll(); }

        DrawMarkers();

        if (_chasing) { Chase(); AutoSync(); }

        // The next cut, opened before the playhead gets there, and the next segment set going.
        if (_playing) PreloadNext();

        FollowJoin();
        KeepMoving();
    }

    /// <summary>The view start the last redraw was built for, so the scroll can be paced.</summary>
    private long _drawnFor = long.MinValue;
    private DateTime _drawnAt = DateTime.MinValue;

    /// <summary>
    /// Redraws the timeline as it slides under the on-air marker.
    ///
    /// <b>Paced, not per frame.</b> A running timeline has to be rebuilt as it moves, and a full
    /// Draw clears both canvases and lays out every tick, block, label, mark and bookmark. Doing
    /// that twenty-five times a second on the dispatcher is exactly what made playback stutter
    /// before, so it is done only when the view has actually moved a whole pixel, and at most
    /// about twelve times a second.
    ///
    /// A pixel is the floor that matters: below that the redraw would produce an identical
    /// picture, and at a day-wide zoom the view moves a pixel every few seconds.
    /// </summary>
    private void ScrollWithTheClock()
    {
        long start = ViewStart;

        if (Math.Abs(start - _drawnFor) < FramesPerPixel()) return;

        DateTime now = DateTime.UtcNow;

        if ((now - _drawnAt).TotalMilliseconds < 80) return;

        _drawnFor = start;
        _drawnAt = now;

        Draw();
    }

    /// <summary>
    /// The two moving parts, and nothing else: where the playhead is, where the transmitter is,
    /// and the clock readout. No visuals are created and nothing is laid out again.
    /// </summary>
    private void DrawMarkers()
    {
        double width = TrackCanvas.ActualWidth;

        if (width > 1)
        {
            Playhead.Margin = new Thickness(
                TimelineZoom.XOf(_at, ViewStart, ViewSpan, width) ?? -10, 0, 0, 0);
        }

        PositionText.Text = Stamp(_at);
        ShowFrames();

        DrawOnAir();
    }

    /// <summary>
    /// The position as a frame count: where it is in the day, and where it is in the clip loaded
    /// under it. Both, because an edit is cut at a frame of a file and logged at a frame of the
    /// day, and doing that conversion by hand is how an edit lands one frame out.
    /// </summary>
    /// <summary>
    /// Where the recording in question starts, and how long it is in frames.
    ///
    /// The recording, not the ruler. With every folder of the day laid out, summing the lot would
    /// make "frame 400 of 90,000" mean nothing — two overlapping captures would add up to more
    /// frames than there were minutes.
    /// </summary>
    private long RecordingStartFrame =>
        Primary.Select(p => p.StartFrame).DefaultIfEmpty(0).Min();

    private long RecordingFrames => _primaryFrames;

    /// <summary>
    /// The position as a frame count, and the total <b>of this recording</b>.
    ///
    /// Counted from the start of the folder on the ruler rather than from midnight. A frame of the
    /// day is a seven-figure number that means nothing on its own — "frame 1,234,567" tells an
    /// operator only that it is the afternoon. What they are editing is one recording, so the
    /// count that helps is how far into it they are and how long it is.
    /// </summary>
    private void ShowFrames()
    {
        if (_placed.Count == 0)
        {
            FramesText.Text = "";
            return;
        }

        // Counted within the recording under the playhead, not across the day. A second recording
        // started half an hour after an eight-hour one is a recording of its own and counts from
        // its own first frame; adding it to the first, or counting it against the first's start,
        // made the total meaningless the moment there were two. In a gap, or on an ingest item,
        // the recording in question stands in.
        string key = _loaded?.Folder ?? _primaryFolder ?? "";

        (long start, long total) = _recordings.TryGetValue(key, out (long Start, long Frames) one)
            ? one
            : (RecordingStartFrame, RecordingFrames);

        long into = Math.Max(0, _at - start) + 1;

        FramesText.Text = _loaded is { } loaded
            ? $"f {into:N0}/{total:N0}   clip {loaded.OffsetOf(_at) + 1:N0}/{loaded.Frames:N0}"
            : $"f {into:N0}/{total:N0}";
    }

    /// <summary>
    /// Where the transmitter is, on this ruler.
    ///
    /// Only while tidal lock is actually carrying the receiver. The EDL's own playout is files
    /// cued against the clock rather than the recording running late, so there is no position on
    /// a timeline of captured media that would mean anything for it.
    /// </summary>
    /// <summary>The last answer, and when it was taken. See <see cref="OnAirFrame"/>.</summary>
    private long? _onAirCached;
    private DateTime _onAirCachedAt = DateTime.MinValue;

    /// <summary>
    /// Where the transmitter is, on this ruler — memoised for a frame at a time.
    ///
    /// <b>Why it is cached.</b> This is now read by the view window itself, which every draw,
    /// hit test and marker update goes through, so a single frame can ask for it a dozen times.
    /// Each answer costs a call into the timecode service, which takes a lock shared with the
    /// 500 ms poll and consumes its anti-backstep hold — the exact contention the deck's own
    /// sampler was built to avoid. Thirty milliseconds is under one frame at any broadcast rate,
    /// so nothing on screen can be stale by as much as a frame.
    /// </summary>
    private long? OnAirFrame()
    {
        DateTime now = DateTime.UtcNow;

        if ((now - _onAirCachedAt).TotalMilliseconds < 30) return _onAirCached;

        _onAirCachedAt = now;
        _onAirCached = ReadOnAirFrame();

        return _onAirCached;
    }

    private long? ReadOnAirFrame()
    {
        // Live Edit's own transmission, when it is the one going out. Its position is the
        // measured one - the frame of the recording or of a cue's media it has just sent - and
        // it is the only one that knows about inserts and cuts, so it wins over tidal lock's.
        if (LiveAir.Shared.Active) return LiveOnAirFrame();

        TidalLock tidal = TidalLock.Shared;

        if (tidal.State is not (TidalLockState.OnAir or TidalLockState.Draining)) return null;

        // Where the transmitter says it actually is, in preference to where the clock says it
        // ought to be.
        //
        // The clock answer - now minus the delay - is right only while nothing goes wrong. Every
        // frame the transmitter repeats because nothing new had arrived, and every frame it skips
        // to hold the delay, moves the real position away from the calculated one permanently.
        // After an hour of a struggling plant the marker can be seconds from the picture actually
        // going out, which is worse than no marker: it is a wrong answer that looks authoritative.
        //
        // Taken as a time of day from the one place the playback deck takes its ON AIR readout
        // from, so the two cannot disagree. Working it out here as this ruler's recording start
        // plus the transmitter's frame count is what let them drift: that count is in the
        // recording's frames, this ruler counts in its own, and wherever those two rates differ
        // every minute on air added to the gap.
        //
        // With its date, so a recording that has run on past midnight has its mark after 23:59
        // on this ruler rather than wrapped back to the start of it. Off this ruler altogether -
        // a ruler on another day - there is no mark to draw here.
        if (PipelineState.Shared.OnAirAt is { } airedAt)
        {
            long frame = FrameOn(airedAt);
            return frame >= 0 && frame < _dayFrames ? frame : null;
        }

        if (PipelineState.Shared.OnAirTimeOfDay is { } aired)
            return TimelineZoom.FrameOfDay(aired, _rate);

        // A position with no start published to put it against. Placed against this ruler's own
        // start for the recording instead, converted through time for the same reason as above.
        if (PipelineState.Shared.AiredFrame is { } seq && Primary.Any() && tidal.Line is { FrameRate: > 0 } line)
            return RecordingStartFrame + (long)Math.Round(seq * (double)_rate / line.FrameRate);

        if (!_timecode.TryGetCurrent(out Timecode now)) return null;

        // Nothing published - the delay is not running, or this is an EDL playout rather than
        // tidal lock. Fall back to the arithmetic, which is the best available then.
        //
        // Through seconds rather than frames, because the station clock can run at a different
        // rate from the one this deck counts in and frames are not comparable across rates.
        return TimelineZoom.OnAirFrame(TimeSpan.FromSeconds(now.TotalSeconds), tidal.Delay, _rate);
    }

    private void DrawOnAir()
    {
        double width = TrackCanvas.ActualWidth;

        ShowDelay();

        if (OnAirFrame() is not { } onAir || width <= 1)
        {
            OnAirMarker.Visibility = Visibility.Collapsed;
            NoTouchZone.Visibility = Visibility.Collapsed;

            if (LiveText() is { } live)
            {
                OnAirText.Text = live;
                OnAirText.Foreground = Brush("Warn");
                return;
            }

            // Said rather than left blank. An absent marker and a marker that has stopped look
            // identical, and the two reasons it can be absent are both things the operator can
            // act on - arm the lock, or fix the clock.
            OnAirText.Text = TidalLock.Shared.State switch
            {
                TidalLockState.Off => "no on-air mark - tidal lock is off",
                TidalLockState.Armed => "no on-air mark - armed, nothing recording yet",
                TidalLockState.CountingDown => "no on-air mark - the delay is still filling",
                _ when !_timecode.TryGetCurrent(out _) => "no on-air mark - no station clock",
                _ => "",
            };

            OnAirText.Foreground = Brush("Muted");
            return;
        }

        OnAirText.Foreground = Brush("Bad");

        // While playing along, how far the picture here is from the one going out - the number
        // that says whether the two screens can be trusted to show the same thing.
        OnAirText.Text = (LiveAir.Shared.State == LiveAirState.OnAir ? "LIVE " : "ON AIR ") +
                         (_chasing
                             ? $"{Stamp(onAir)}   PLAYING ALONG {Stamp(_at)} ({_at - onAir:+0;-0;0} f)"
                             : Stamp(onAir));

        DrawNoTouch(onAir, width);

        if (TimelineZoom.XOf(onAir, ViewStart, ViewSpan, width) is { } x)
        {
            OnAirMarker.Margin = new Thickness(x, 0, 0, 0);
            OnAirMarker.Visibility = Visibility.Visible;
        }
        else
        {
            // Off the window. The readout still says where it is, so the operator can zoom out
            // to it rather than wonder whether it has stopped.
            OnAirMarker.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Puts the playhead on the transmitter, which is the reason for the marker.</summary>
    private void GoToOnAir()
    {
        if (OnAirFrame() is not { } onAir) return;

        // Going to air is going back to the view that follows it.
        _airOffset = null;

        Pause();
        Seek(onAir);
    }

    // ------------------------------------------------------------------ playing along with air

    /// <summary>
    /// True while the player is locked to the on-air mark: playing what the transmitter is
    /// sending, so this screen and the playback deck's monitor can be watched side by side.
    ///
    /// Ended by anything that pauses - space, an arrow, a click on the ruler - because each of
    /// those is the operator taking the playhead back.
    /// </summary>
    private bool _chasing;

    /// <summary>The frame of the recording the last seek asked the player for, until it reports being there.</summary>
    private long? _seekedCaptured;

    /// <summary>The frame of the recording playing goes on from, and never back behind. Set by every seek.</summary>
    private long _playFloor;

    /// <summary>When the player was last told the position of the seek that is landing.</summary>
    private DateTime _seekSentAt = DateTime.MinValue;

    /// <summary>The frame into an ingest item the last seek asked the player for, until it reports being there.</summary>
    private long? _seekedIngest;
    private DateTime _seekedAt = DateTime.MinValue;

    /// <summary>
    /// How far the playhead may wander from the on-air mark before it is put back. Half a second:
    /// two players running off two clocks part by a frame now and then, and re-seeking for that
    /// would stall the picture far more often than it corrected anything visible.
    /// </summary>
    private long ChaseSlack => Math.Max(1, _rate / 2);

    private void PlayOnAir_Click(object sender, RoutedEventArgs e) => PlayOnAir();

    private void PlayOnAir()
    {
        LeaveRecordingView();

        if (_chasing) { Pause(); return; }

        if (OnAirFrame() is not { } onAir)
        {
            StoreText.Text = "Nothing is on air to play along with - tidal lock is not transmitting.";
            return;
        }

        Pause();
        Seek(onAir);

        if (_loaded is null && _onIngest is null && !_held)
        {
            StoreText.Text = "The frame on air is not in a segment that can be played yet.";
            return;
        }

        PlayPause();

        _chasing = _playing;

        // Locked to air, the view is the transmitter's again.
        if (_chasing) _airOffset = null;
        ShowChase();

        if (_chasing)
            ActivityLog.Shared.Info(LogSource.App,
                $"PLAY ON AIR  Live Edit locked to the on-air mark at {Stamp(onAir)}.",
                @event: "liveedit.playonair");
    }

    /// <summary>
    /// Every frame while locked: puts the playhead back on the mark if it has wandered.
    ///
    /// Not while a source is opening - the position reads nothing useful then, and the
    /// open itself lands the player where the last seek asked.
    /// </summary>
    private void Chase()
    {
        if (!_playing) { StopChasing(); return; }

        if (OnAirFrame() is not { } onAir)
        {
            // Still on air, just not on this ruler any more: the delay has carried the mark past
            // midnight into the new day's folder. Follow it there rather than stop.
            if (AirDayPastRuler() is { } airDay)
            {
                _airWasOn = null;
                RollOver(airDay, chase: true, playFrom: null);
                return;
            }

            Pause();
            StoreText.Text = "Tidal lock stopped transmitting - Live Edit stopped playing along.";
            return;
        }

        if (!_open && !_held) return;

        // Not while the last seek is still landing: the playhead reads behind until it does, and
        // seeking again for that was a picture that kept going black and starting over.
        if (_seekedCaptured is not null && (DateTime.UtcNow - _seekedAt).TotalMilliseconds < 1500) return;

        if (Math.Abs(_at - onAir) > ChaseSlack)
        {
            Seek(onAir);
            if (!_held) Player.Play();
        }
    }

    private void Sync_Click(object sender, RoutedEventArgs e) => SyncToAir();

    /// <summary>
    /// Puts the preview back on what is actually going out: the store read again, so every
    /// segment sits where it really starts, then played on from the on-air mark, locked to it.
    /// </summary>
    private void SyncToAir()
    {
        LeaveRecordingView();

        if (OnAirFrame() is not { } onAir)
        {
            StoreText.Text = "Nothing is on air to sync with.";
            return;
        }

        // Stopped first, so the play that follows the listing starts locking rather than stops it.
        Pause();

        _syncedAt = DateTime.UtcNow;
        _afterPlaced = PlayOnAir;

        ActivityLog.Shared.Info(LogSource.App,
            $"SYNC  Live Edit re-synced to air at {Stamp(onAir)} (was at {Stamp(_at)}).",
            @event: "liveedit.sync");

        LoadClips();
    }

    /// <summary>When the auto sync last looked, so it looks only every <see cref="AutoSyncEvery"/>.</summary>
    private DateTime _syncedAt = DateTime.MinValue;

    private static readonly TimeSpan AutoSyncEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Every half minute while locked to air: back onto the mark if the preview has drifted from it.
    ///
    /// Tighter than <see cref="Chase"/>, which lets the playhead wander half a second either way
    /// because it looks every frame and a re-seek stalls the picture. Looking twice a minute, a
    /// stall now and then costs little, and two frames is as close as two clocks can be held.
    /// </summary>
    private void AutoSync()
    {
        if (AutoSyncButton.IsChecked != true) return;

        DateTime now = DateTime.UtcNow;
        if (now - _syncedAt < AutoSyncEvery) return;

        if (!_open && !_held) return;
        if (_seekedCaptured is not null && (now - _seekedAt).TotalMilliseconds < 1500) return;

        _syncedAt = now;

        if (OnAirFrame() is not { } onAir) return;

        long off = _at - onAir;
        if (Math.Abs(off) <= 2) return;

        Seek(onAir);
        if (!_held) Player.Play();

        ActivityLog.Shared.Info(LogSource.App,
            $"AUTO SYNC  Live Edit was {Math.Abs(off)} frames {(off < 0 ? "behind" : "ahead of")} air; " +
            $"put back on the on-air mark at {Stamp(onAir)}.",
            @event: "liveedit.autosync");
    }

    private void StopChasing()
    {
        if (!_chasing) return;

        _chasing = false;
        ShowChase();
        DrawOnAir();
    }

    private void ShowChase()
    {
        PlayOnAirButton.Content = _chasing ? "■ ON AIR" : "▶ ON AIR";
        if (_chasing) PlayOnAirButton.Foreground = Brush("Bad");
        else PlayOnAirButton.ClearValue(ForegroundProperty);
    }


    // ------------------------------------------------------------------ level

    /// <summary>
    /// How loud this window plays, and whether it is silenced.
    ///
    /// <b>A monitor control and nothing more.</b> It moves
    /// <see cref="System.Windows.Controls.MediaElement.Volume"/>, which is what comes out of
    /// this PC's speakers — it changes nothing that was recorded, nothing embedded in a file,
    /// and nothing on the transmitter. Emerald has a second, entirely different kind of level:
    /// the EDL's per-track gain, which does go to air. Confusing the two is the mistake this
    /// comment exists to prevent, so the readout says "preview".
    ///
    /// Shown in decibels because that is what an operator reads a level in, and the slider is
    /// linear amplitude — 0.5 on the slider is -6 dB, not half as loud.
    /// </summary>
    private void Level_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LevelText is null) return;

        ApplyLevel();
    }

    private void Mute_Changed(object sender, RoutedEventArgs e) => ApplyLevel();

    private void ApplyLevel()
    {
        bool muted = MuteButton.IsChecked == true;
        double level = LevelSlider.Value;

        // Silent while the sound is played beside it (PlaysOwnSound).
        Player.IsMuted = muted || PlaysOwnSound;
        // At the level set on the sound under the playhead, so the preview sounds as air will.
        Player.Volume = Math.Clamp(level * _previewGain, 0, 1);

        LevelText.Text = muted ? "muted"
            : level <= 0.0001 ? "-inf dB"
            : $"{20 * Math.Log10(level):+0.0;-0.0;0.0} dB";

        LevelText.Foreground = Brush(muted ? "Muted" : "Tc");
    }

    private Brush Brush(string key) => (Brush)FindResource(key);



    // ------------------------------------------------------------------ the whole recording

    /// <summary>
    /// The infinite view: every segment as a block on the clock, zoomable out to the whole day.
    ///
    /// Off, the recording is one bar, and the view opens no wider than the delay (see
    /// <see cref="ViewSpan"/>). That is the view for running air: the stretch between the
    /// transmitter and the recorder is what can still be changed, and segment boundaries are a
    /// detail of how the recorder writes files rather than anything about the programme. The
    /// infinite view is for finding things across a long recording, where the blocks and their
    /// names are what is being looked for.
    /// </summary>
    private bool _infinite = true;

    private void Freeze_Changed(object sender, RoutedEventArgs e)
    {
        Freeze(FreezeButton.IsChecked == true, "the FREEZE button");
    }

    /// <summary>
    /// Holds the timeline still, or lets it run again.
    ///
    /// On unfreezing, the view runs on with air from the stretch that is on screen.
    /// It used to jump to the transmitter's anchor - a delay behind the recorder, so usually the
    /// first segments of the recording - and lose the place the operator was working on.
    /// </summary>
    private void Freeze(bool frozen, string why)
    {
        if (_frozen == frozen) return;

        _frozen = frozen;

        // Kept in step whichever way this was reached — the button, a drag, the scrollbar or a
        // zoom. A toggle that did not light up when a drag froze the timeline would leave the
        // operator with no way to know why it had stopped moving.
        FreezeButton.IsChecked = frozen;

        // Where the view actually is, so freezing leaves it exactly where it looked rather than
        // snapping back to wherever the scrollbar had been left.
        if (frozen) _scroll = ViewStart;

        // Running again from the stretch on screen, moving with air from there - not snapping
        // back to the transmitter's anchor.
        if (!frozen && OnAirFrame() is { } air) _airOffset = _chasing ? null : _scroll - air;

        _drawnFor = long.MinValue;

        ShowScroll();
        Draw();
        DrawOnAir();

        ActivityLog.Shared.Info(LogSource.App,
            frozen
                ? $"Live Edit timeline frozen by {why} - the on-air marker now moves across it."
                : $"Live Edit timeline running by {why} - the marker is pinned and the recording moves.",
            @event: "liveedit.freeze");
    }

    private void Infinite_Changed(object sender, RoutedEventArgs e)
    {
        _infinite = InfiniteButton.IsChecked == true;

        // Nothing to set up: the zoom and scroll are the same in both views, and only how much of
        // them shows (ViewSpan) and what is drawn (Draw) depend on this.

        ShowZoom();
        ShowScroll();
        Draw();
        DrawOnAir();

        ActivityLog.Shared.Info(LogSource.App,
            _infinite
                ? "Live Edit timeline set to infinite - a block per segment on the clock, zoomable to the whole day."
                : "Live Edit timeline set to one bar - the recording as one block, zoomed no wider than the delay.",
            @event: "liveedit.timeline");
    }

    /// <summary>
    /// The infinite view: one bar covering the recording, first segment to last.
    ///
    /// The span is the whole recording and it grows by itself — a new segment moves the end, and
    /// because the view is fitted to that span through <see cref="ViewSpan"/> the timeline
    /// stretches to take it in without the operator touching anything. While a capture is running
    /// that means the bar is always the whole of what has been recorded so far.
    ///
    /// The on-air point is shown <i>within</i> it rather than ending it: solid up to the
    /// transmitter, a dashed outline for what is recorded but still in hand. That gap is the
    /// delay, and its size is the thing worth seeing at this zoom. An earlier version ended the
    /// bar at the transmitter, which answered "how much has gone out" at the cost of hiding how
    /// much there was.
    /// </summary>
    private void DrawOneBar(double width, long start, long span, double height)
    {
        // Already in start order, and made once per layout.
        IReadOnlyList<Placed> of = _primary;

        if (of.Count == 0) return;

        List<IngestItem> items = IngestItems();

        // On the ruler, where inserts and deleted scenes have moved the recording to.
        long from = IngestTimeline.RulerFrameOf(of[0].StartFrame, items);

        // The end of the last segment, not the sum of their lengths. Those differ the moment
        // there is a gap - a capture stopped and restarted - and the sum would draw a bar that
        // ended before the media did.
        long recorded = IngestTimeline.RulerFrameOf(_primaryEnd, items);

        long? onAir = OnAirFrame();

        // Clamped into the recording: the transmitter can be before a capture that was restarted
        // under it, and a bar drawn backwards is not a thing.
        long to = onAir is { } air ? Math.Clamp(air, from, recorded) : recorded;

        double a = Math.Max(0, (from - start) / (double)span * width);
        double b = Math.Min(width, (to - start) / (double)span * width);

        bool recording = _primaryRecording;

        // What has gone out, drawn solid - orange once there is a transmitter to have sent it,
        // the same as the past segments in the other view.
        TrackCanvas.Children.Add(new Rectangle
        {
            Width = Math.Max(2, b - a),
            Height = height,
            RadiusX = 3,
            RadiusY = 3,
            Fill = onAir is null ? SegmentFill : AiredFill,
            Stroke = Brush(onAir is not null || recording ? "Warn" : "Accent"),
            StrokeThickness = 1,
            Margin = new Thickness(a, 0, 0, 0),
        });

        // And what is recorded but not yet transmitted - the delay - as the one segment that can
        // still be worked on. This is the gap the delay is holding, and seeing its size is the
        // point of the view.
        if (onAir is not null && recorded > to)
        {
            double c = Math.Min(width, (recorded - start) / (double)span * width);

            if (c > b)
                TrackCanvas.Children.Add(new Rectangle
                {
                    Width = c - b,
                    Height = height,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = SegmentFill,
                    Stroke = Brush(recording ? "Warn" : "Accent"),
                    StrokeThickness = 1,
                    Margin = new Thickness(b, 0, 0, 0),
                });
        }

        double end = Math.Min(width, (recorded - start) / (double)span * width);

        var label = new TextBlock
        {
            Text = onAir is null
                ? $"{of.Count} segment(s)   {RecordingFrames:N0} frames   " +
                  $"{Stamp(from)} - {Stamp(recorded)}   (nothing on air)"
                : $"{of.Count} segment(s)   on air {to - from:N0} of {RecordingFrames:N0} frames   " +
                  $"({recorded - to:N0} in hand)" + (recording ? "   (recording)" : ""),

            Foreground = Brush(recording ? "Warn" : "Text"),
            FontSize = 10.5,
            FontFamily = Mono,
        };

        Canvas.SetLeft(label, a + 6);
        Canvas.SetTop(label, 8);
        TrackCanvas.Children.Add(label);

        // The two files at the ends, named. At this zoom the bar is the whole recording and the
        // only two segments an operator can point at are where it begins and where it leaves off,
        // so those are the two worth naming - the thirty in between have no room and no claim.
        End(of[0], a, left: true);

        if (of.Count > 1) End(of[^1], end, left: false);

        void End(Placed segment, double x, bool left)
        {
            var name = new TextBlock
            {
                Text = segment.Pending ? $"{segment.Clip.DisplayName}  (recording)"
                                       : segment.Clip.DisplayName,
                Foreground = Brush(segment.Pending ? "Warn" : "Muted"),
                FontSize = 9.5,
                FontFamily = Mono,
                MaxWidth = Math.Max(60, width / 2 - 20),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            name.Measure(new Size(width, double.PositiveInfinity));

            Canvas.SetLeft(name, left
                ? x + 6
                : Math.Max(0, x - Math.Min(name.DesiredSize.Width, width / 2) - 6));

            Canvas.SetTop(name, Math.Max(26, height - 18));
            TrackCanvas.Children.Add(name);
        }
    }

    // ------------------------------------------------------------------ ingest items

    /// <summary>
    /// One thing laid into the recording from the Ingest list, or a scene taken out of it.
    ///
    /// <see cref="StartFrame"/> is in captured frames - what the operator pointed at - and where it
    /// is drawn is that plus the inserts before it. <see cref="GainDb"/> is the level its sound
    /// goes to air at.
    /// </summary>
    private sealed class Overlay
    {
        public required string Path { get; set; }
        public required long StartFrame { get; set; }

        /// <summary>
        /// How long it runs on the ruler: its plan's length - nothing for a cut, the whole marked
        /// range for a deleted scene. Read from the plan rather than kept beside it, so a deleted
        /// scene made longer or shorter is one value to change and one for undo to put back.
        /// </summary>
        public long Frames => Plan?.Frames ?? 0;

        public double GainDb { get; set; }

        /// <summary>Which ingest layer it is on: 0 is V1, at the bottom. The higher layer plays over the lower one.</summary>
        public int Layer { get; set; }

        /// <summary>How this item sits against the recording: the mode, its span, and which tracks go out.</summary>
        public IngestPlan? Plan { get; set; }

        /// <summary>
        /// Stable for the life of the placement, so the transmitter can tell a cue it has already
        /// played from a new one - the list it is handed is rebuilt whole on every edit.
        /// </summary>
        public string Id { get; init; } = Guid.NewGuid().ToString("N");

        public string Name => Plan switch
        {
            { Mode: IngestMode.Cut } => "scene cut",
            { Mode: IngestMode.Blank } => "deleted scene",
            _ => System.IO.Path.GetFileName(Path),
        };

        public long EndFrame => StartFrame + Frames;

        /// <summary>Media rather than a scene cut or a deleted scene.</summary>
        public bool IsMedia => Plan is { HasNoMedia: false };

        /// <summary>A deleted scene: black and silence on air in place of the recording.</summary>
        public bool IsBlank => Plan is { Mode: IngestMode.Blank };

        public bool HasVideo => Plan is { HasVideo: true };
        public bool HasAudio => Plan is { HasAudio: true };
    }

    private readonly List<Overlay> _overlays = new();
    private Overlay? _selected;

    /// <summary>The sound of the selected item was picked up, on the lower half of its block, rather than the item itself.</summary>
    private bool _selectedSound;

    /// <summary>The ingest media item under a frame of the ruler, if any.</summary>
    /// <remarks>
    /// The one that plays there: with the layers flattened, the item on top. Taken as the first in
    /// the list that held the frame, it was the item underneath wherever V1 was listed first - its
    /// level was what the preview played the top item's sound at.
    /// </remarks>
    private Overlay? IngestAt(long rulerFrame)
    {
        List<AirPiece> pieces = AirPieces().ToList();
        List<IngestItem> played = pieces.Select(p => p.Item).ToList();

        foreach (AirPiece piece in pieces)
        {
            if (piece.Item.Plan.HasNoMedia) continue;

            long start = IngestTimeline.RulerStart(piece.Item, played);

            if (rulerFrame >= start && rulerFrame < start + piece.Item.Plan.Frames && SourceOf(piece) is { } source)
                return source;
        }

        return null;
    }

    // ------------------------------------------------------------------ dropping a file

    private void Overlay_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = Dropped(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>
    /// The data format an ingest item is dragged in.
    ///
    /// Its own format rather than FileDrop, so a drag out of the Ingest list carries the item's
    /// path rather than relying on Explorer's. A file from Explorer is accepted too, and both go
    /// through the dialog that chooses how they sit against the recording.
    /// </summary>
    private const string IngestDragFormat = "EmeraldIngestMedia";

    /// <summary>Where the pointer went down in the ingest list, to tell a click from a drag.</summary>
    private Point _ingestDragFrom;

    private void IngestList_MouseDown(object sender, MouseButtonEventArgs e) =>
        _ingestDragFrom = e.GetPosition(IngestList);

    /// <summary>
    /// Starts a drag once the pointer has actually moved.
    ///
    /// Judged against the system's own drag threshold, so a click that wobbles a pixel still
    /// selects and previews rather than starting a drag nobody asked for.
    /// </summary>
    private void IngestList_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (IngestList.SelectedItem is not CapturedClip clip) return;

        Point now = e.GetPosition(IngestList);

        if (Math.Abs(now.X - _ingestDragFrom.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _ingestDragFrom.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var data = new DataObject();
        data.SetData(IngestDragFormat, clip.Path);

        DragDrop.DoDragDrop(IngestList, data, DragDropEffects.Copy);
    }

    /// <summary>The first file of a drop that Emerald can actually play, or null.</summary>
    private static string? Dropped(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(IngestDragFormat))
            return e.Data.GetData(IngestDragFormat) as string;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;

        return (e.Data.GetData(DataFormats.FileDrop) as string[] ?? Array.Empty<string>())
            .FirstOrDefault(MediaScanner.IsPlayable);
    }

    /// <summary>
    /// Places a dropped file on the timeline, at the time it was dropped, through the dialog that
    /// asks how it should sit against the recording.
    ///
    /// Its length is probed rather than assumed, because the block's width on the timeline is the
    /// only thing that says how much of the recording it covers — a block drawn at the wrong
    /// length is a worse lie than no block at all.
    /// </summary>
    private void Overlay_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (Dropped(e) is not { } dropped) return;

        // The ingest layer it was let go over; on the capture media it goes on V1.
        int layer = ReferenceEquals(sender, IngestCanvas) ? LayerAt(e.GetPosition(IngestCanvas).Y) : 0;

        // Ingest media is listed by its low-res copy; what is placed - and goes to air - is the
        // high-res beside it. The timeline and monitor still play the low-res (PlayablePathFor).
        string path = IngestLibrary.MasterFor(dropped) ?? dropped;

        // A mark in first, whatever the mode: the clip goes where the operator marked, not where
        // the pointer happened to be let go - a drop with the mouse is rarely frame accurate. The
        // dialog starts there, and PLACE AT can still be changed in it.
        if (_markIn is not { } start)
        {
            LayerText.Text = "Set a mark in on the timeline first (I), then drop the ingest clip - it goes in at the mark.";
            LayerText.Foreground = Brush("Warn");
            return;
        }

        long frames = 0;
        bool hasVideo = true, hasAudio = true;

        if (MediaProbe.LocateFfprobe(Ffmpeg.Locate(_settings.FfmpegPath)) is { } ffprobe &&
            MediaProbe.Probe(ffprobe, path, _rate) is { } info && info.Duration > TimeSpan.Zero)
        {
            frames = (long)Math.Round(info.Duration.TotalSeconds * _rate);
            hasVideo = info.Width > 0;
            hasAudio = info.HasAudio;
        }

        if (frames <= 0)
        {
            LayerText.Text = $"could not read the length of {System.IO.Path.GetFileName(path)}";
            LayerText.Foreground = Brush("Bad");

            ActivityLog.Shared.Warn(LogSource.App,
                $"Live Edit could not read the length of {System.IO.Path.GetFileName(path)}, " +
                "so it was not placed.",
                @event: "liveedit.dropfailed", file: path);
            return;
        }

        // Ask how it should sit against the recording before placing it.
        //
        // The four modes are not interchangeable - three cover the recording and one lengthens
        // it, and only one changes the speed - so there is no sensible default to assume on the
        // operator's behalf. Cancelling places nothing. A file dragged in from Explorer goes the
        // same way: there is no other kind of lane for it to land on.
        //
        // A mark in inside the no edit zone is not refused here: the dialog starts at mark in and
        // says why it cannot go there, and the operator can type a timecode that can.

        // The dialog speaks timeline timecode, which is what the operator reads off the ruler,
        // and plans in the recording's own frames. On the ruler an insert earlier on has pushed
        // everything along, so planning in ruler frames placed the item - and later played it
        // to air - that much late.
        List<IngestItem> before = IngestItems();
        long Captured(long ruler) => IngestTimeline.At(ruler, before).CapturedFrame;

        string? RefusedAt(long ruler) =>
            Editable(ruler)
                ? null
                : $"NO EDIT ZONE - {Stamp(ruler)} is in the next ten seconds of air, or before it." +
                  (EditableFrom is { } from ? $" The earliest it can start is {Stamp(from)}." : "");

        DateTime askedOn = _day;

        var ask = new IngestDropDialog(path, frames, start, _markIn, _markOut, _rate, _dayFrames, _day,
                                       Captured, RefusedAt, hasVideo, hasAudio)
        {
            Owner = this,
            Near = TimelinePointOnScreen(start),
        };

        if (ask.ShowDialog() != true) return;

        // The ruler can roll over midnight behind the dialog. Its frames count from the day it
        // was opened on, so taken as they are the item would go to air twenty-four hours late.
        if (_day.Date != askedOn.Date)
        {
            Refuse($"Nothing placed - the timeline moved to {_day:ddd d MMM} while that was open. Drop it again.");
            return;
        }

        IngestPlan plan = ask.Plan;

        // Where the operator typed, or mark in for the two modes that take their place from the
        // marks. Checked again because air has moved on while the dialog was open.
        long rulerStart = ask.RulerStart;

        if (!Editable(rulerStart))
        {
            Refuse("NO EDIT ZONE - the marked range starts in the next ten seconds of air, or before it.");
            return;
        }

        // An insert lengthens the whole timeline under every layer, so on a higher layer it is laid
        // over instead: same place, same length, covering what is below.
        string? movedDown = null;

        if (layer > 0 && plan.Mode == IngestMode.Insert)
        {
            plan = IngestLayers.ForLayer(plan, layer);
            movedDown = " Above V1 an insert is laid over what is below, so it went on as an overlay.";
        }

        // Above V1 it lies over whatever is on the ruler there - inserted media too, which has no
        // frames of the recording of its own: anchored by how far into the inserts it starts.
        (long Captured, long? Into)? anchor = layer > 0 ? IngestTimeline.Anchor(rulerStart, IngestItems()) : null;

        if (anchor is { } a)
            plan = plan with { StartFrame = a.Captured, IntoInserts = a.Into };

        if (StackProblem(new Overlay { Path = path, StartFrame = plan.StartFrame, Plan = plan }, plan, layer,
                         rulerStart, rulerStart + plan.Frames) is { } stackProblem)
        {
            Refuse(stackProblem);
            return;
        }

        // Dropped inside an ingest item already there on the same layer: on top of it, which splits it round the new one.
        Overlay? under = UnderDrop(rulerStart, plan, layer);
        List<IngestItem> laidItems = IngestItems();

        if (under is not null && !Editable(RulerSpan(under, laidItems).From))
        {
            Refuse($"{under.Name} has started going to air, so nothing can be laid on top of it now.");
            return;
        }

        IReadOnlyList<(IngestPlan Plan, bool Dropped)> pieces = under is { Plan: { } underPlan }
            ? IngestPlacement.LayOver(underPlan, rulerStart - RulerSpan(under, laidItems).From, plan)
            : [(plan, true)];

        // On a higher layer the dropped item starts where it was let go, whatever is below.
        if (anchor is { } at && under is not null)
            pieces = pieces.Select(p => p.Dropped ? (p.Plan with { StartFrame = at.Captured, IntoInserts = at.Into }, true) : p).ToList();

        long inserted = pieces.Where(p => p.Dropped && p.Plan.Mode == IngestMode.Insert).Sum(p => p.Plan.Frames);

        if (inserted > 0 && !InsertFits(inserted, out string? tooLong))
        {
            Refuse(tooLong!);
            return;
        }

        var placed = new Overlay
        {
            Path = path,
            StartFrame = pieces.First(p => p.Dropped).Plan.StartFrame,
            Plan = pieces.First(p => p.Dropped).Plan,
            Layer = layer,
        };

        Remember($"placing {placed.Name}");

        if (under is not null)
            LayOverItem(under, placed, pieces);
        else
            PlaceAtRuler(placed, rulerStart);
        _selected = placed;
        _selectedSound = false;
        _audioPiece = null;

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"EDL  {placed.Name} - {plan.Mode} at {Stamp(rulerStart)}, " +
            IngestPlacement.Describe(plan, _rate) +
            (LiveAir.Shared.State is not (LiveAirState.Off or LiveAirState.Failed)
                ? $"; goes to air in {(OnAirFrame() is { } air ? new Timecode(Math.Max(0, rulerStart - air), _rate).ToString() : "-")}."
                : "."),
            @event: "liveedit.ingestplaced", correlation: placed.Id, file: path);

        if (movedDown is not null || layer > 0)
        {
            LayerText.Text = $"{placed.Name} placed on V{layer + 1}.{movedDown}";
            LayerText.Foreground = Brush(movedDown is null ? "Tc" : "Warn");
        }

        PushCues("ingest media placed");
        Draw();
        DrawOnAir();
        ShowLayer();
    }


    private void PickIngest(double x, double width, bool sound)
    {
        LeaveRecordingView();

        long frame = TimelineZoom.FrameAt(x, ViewStart, ViewSpan, width, _dayFrames - 1);

        if (InNoTouchZone(frame))
        {
            Refuse("NO EDIT ZONE - the next ten seconds of air cannot be selected or changed.");
            return;
        }

        _audioPiece = null;
        _selected = _overlays.Where(o => (sound ? o.HasAudio : o.HasVideo) && HoldsOnRuler(o, frame))
                             .OrderByDescending(o => o.Layer).FirstOrDefault();
        _selectedSound = sound && _selected is not null;

        Pause();
        Seek(frame);

        ShowLayer();
        Focus();
        StartScrub(IngestCanvas, frame);
    }

    /// <summary>
    /// A deleted scene within a few pixels of a frame, for a click on the segments: it is a mark
    /// with no width, drawn across them at the join.
    /// </summary>
    private Overlay? CutNear(long rulerFrame)
    {
        long near = FramesPerPixel() * 5;
        List<IngestItem> items = IngestItems();

        return _overlays.FirstOrDefault(o => o.Plan is { Mode: IngestMode.Cut } plan &&
                   Math.Abs(IngestTimeline.RulerStart(new IngestItem(o.Path, plan, o.Id), items) - rulerFrame) <= near);
    }

    /// <summary>
    /// A click on the ruler seeks, like a click on any other part of the timeline.
    ///
    /// The ruler is the timecode, so it is the most obvious thing on screen to point at when you
    /// want a particular time, and it was the one strip that did nothing. Middle-dragging it
    /// still pans - that is a different button.
    /// </summary>
    private void Ruler_Click(object sender, MouseButtonEventArgs e)
    {
        LeaveRecordingView();

        Pause();

        long frame = TimelineZoom.FrameAt(e.GetPosition(RulerCanvas).X, ViewStart, ViewSpan,
                                          RulerCanvas.ActualWidth, _dayFrames - 1);
        Seek(frame);

        Focus();
        StartScrub(RulerCanvas, frame);
    }

    // ------------------------------------------------------------------ levels

    /// <summary>
    /// A decibel up or down on an ingest item's sound. What goes to air, so held to the no edit
    /// zone like every other edit.
    /// </summary>
    private void NudgeSelectedGain(double by)
    {
        if (_selected is not { HasAudio: true, Plan: { } plan } overlay) return;

        long at = IngestTimeline.RulerStart(new IngestItem(overlay.Path, plan, overlay.Id), IngestItems());

        if (!Editable(at))
        {
            Refuse($"NO EDIT ZONE - {overlay.Name} has gone to air or is about to, so its level cannot be changed.");
            return;
        }

        double level = Math.Clamp(overlay.GainDb + by, AudioEdits.MinDb, AudioEdits.MaxDb);
        if (level.Equals(overlay.GainDb)) return;

        Remember($"the level of {overlay.Name}", key: $"gain:{overlay.Id}");

        overlay.GainDb = level;

        PushCues("ingest level changed");
        FollowAudioLevel(force: true);
        Draw();
        ShowLayer();

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"AUDIO  {overlay.Name} set to {overlay.GainDb:+0.0;-0.0;0.0} dB.",
            @event: "liveedit.ingestlevel", correlation: overlay.Id, file: overlay.Path);
    }

    private void DeleteSelected()
    {
        if (SelectedGraphic is { } graphic)
        {
            DeleteGraphic(graphic);
            return;
        }

        if (_selected is not { Plan: { } placed } overlay) return;

        // What goes to air can only be changed ahead of the no touch zone. An item that has
        // started, or is about to, stays: its media is open and the transmitter is committed.
        long at = IngestTimeline.RulerStart(new IngestItem(overlay.Path, placed, overlay.Id), IngestItems());

        if (!Editable(at))
        {
            Refuse(overlay.IsBlank
                ? "NO EDIT ZONE - the start of that deleted scene has gone to air or been conformed, so it cannot be put " +
                  "back whole. To give back its end, move Mark Out earlier and press Delete Scene."
                : $"NO EDIT ZONE - {overlay.Name} has gone to air or is about to, so it cannot be deleted.");
            return;
        }

        Remember(placed.HasNoMedia ? "restoring a deleted scene" : $"removing {overlay.Name}");

        _overlays.Remove(overlay);
        _selected = null;
        _selectedSound = false;

        if (overlay.IsBlank) _markIn = _markOut = null;

        // A deleted scene going is logged by the EDL ledger, with the frames it gives back.
        if (!overlay.IsBlank)
            ActivityLog.Shared.Info(LogSource.LiveEdit,
                placed.Mode == IngestMode.Cut
                    ? $"EDL  deleted scene restored - {placed.Covers:N0} frames go back to air; the delay grows by that much."
                    : $"EDL  {overlay.Name} taken off the timeline" +
                      (placed.Mode == IngestMode.Insert ? $"; the delay shrinks by {new Timecode(placed.Frames, _rate)}." : "."),
                @event: "liveedit.ingestremoved", correlation: overlay.Id, file: overlay.Path);

        PushCues("removed from the timeline");
        Draw();
        DrawOnAir();
        ShowPosition();
        FollowAudioLevel(force: true);
        ShowLayer();
    }

    private void ShowLayer()
    {
        // A block or a piece of sound picked: the graphic lets go. Neither: a graphic picked says so.
        if (_selected is not null || _audioPiece is not null)
        {
            if (_selectedGraphicId is not null) SelectGraphic(null);
        }
        else if (SelectedGraphic is not null)
        {
            SelectGraphic(_selectedGraphicId);
            return;
        }

        if (_selected is null && _audioPiece is { } piece)
        {
            ShowAudioPiece(piece);
            return;
        }

        if (_selected is not { Plan: { } plan } overlay)
        {
            LayerText.Text = "";
            LayerText.Foreground = Brush("Muted");
            return;
        }

        if (_selectedSound)
        {
            LayerText.Text = $"AUDIO  {overlay.Name}  {overlay.GainDb:+0.0;-0.0;0.0} dB   [ ] level   Del removes the item";
            LayerText.Foreground = Brush("Warn");
            return;
        }

        if (overlay.IsBlank)
        {
            string standing = _edl.Edit(overlay.Id) switch
            {
                { Conform: EdlConformStatus.Conformed, ConformedVersion: { } v } => $"CONFORMED in EDL v{v}",
                { Conform: EdlConformStatus.Conforming, ConformVersion: { } v } => $"CONFORMING in EDL v{v}",
                { Conform: EdlConformStatus.Rejected } => "CONFORM REFUSED by playback",
                _ => "not yet conformed",
            };

            LayerText.Text = $"DELETED SCENE  {IngestPlacement.Describe(plan, _rate)} - {standing}" +
                             "   move a mark and press Delete Scene to change it, Del puts it back";
            LayerText.Foreground = Brush("Bad");
            return;
        }

        LayerText.Text = $"V{overlay.Layer + 1}  {overlay.Name}  {plan.Mode}: " +
                         IngestPlacement.Describe(plan, _rate) + "   Del removes";

        LayerText.Foreground = Brush("Accent");
    }

    // ------------------------------------------------------------------ transport

    private void StepBack_Click(object sender, RoutedEventArgs e) => Nudge(-1);
    private void StepForward_Click(object sender, RoutedEventArgs e) => Nudge(+1);

    /// <summary>
    /// One arrow-key press: one step of the current zoom — a minute at the hour view, a single
    /// frame at the bottom. Stepping by a frame across an hour-wide window would not move the
    /// playhead by a whole pixel.
    /// </summary>
    private void Nudge(int direction)
    {
        Pause();
        Seek(_at + direction * _ladder[_zoom].StepFrames);
        PreloadToward(direction);
    }

    // --------------------------------------------------------- picking a single frame

    /// <summary>
    /// One frame, whatever the zoom is. This is what the plain arrow keys do.
    ///
    /// A frame is the unit an edit is decided in, and it does not change because the view has
    /// been zoomed out — so neither does this. The zoom step is still reachable on shift for
    /// travelling, but it is no longer what an unmodified key means: at the hour view that made a
    /// press worth a minute, and there was no zoom level at which an operator could both see the
    /// shape of a recording and pick a frame out of it.
    ///
    /// The playhead can go off the edge of the window doing this, so the view is brought back to
    /// it the same way a seek would.
    /// </summary>
    private void NudgeFrame(long frames)
    {
        Pause();
        Seek(_at + frames);
        PreloadToward(frames);
    }

    /// <summary>
    /// Enter takes whatever is in the box and goes there; Escape puts the box back to where the
    /// playhead is and hands the keyboard back to the timeline.
    /// </summary>
    private void GoTo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ShowGoTo(force: true);
            Keyboard.ClearFocus();
            Focus();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;

        e.Handled = true;

        if (FramePick.TryParse(GoToBox.Text, _rate, _dayFrames, _at,
                               out long frame, out string? problem))
        {
            Pause();
            Seek(frame);

            // Not cleared: leaving the frame they just asked for in the box is how they see that
            // it was taken, and makes a second nudge from the same place one keystroke.
            ShowGoTo(force: true);
            GoToBox.SelectAll();
        }
        else
        {
            StoreText.Text = problem ?? "That is not a frame.";
        }
    }

    /// <summary>
    /// Leaving the box puts the playhead's own position back in it, so it never sits there
    /// showing a half-typed time that is not where anything is.
    /// </summary>
    private void GoTo_LostFocus(object sender, RoutedEventArgs e) => ShowGoTo();

    /// <summary>
    /// Writes the playhead into the go-to box.
    ///
    /// Called from the position readout, so the box tracks the playhead and is always a true
    /// statement of where things are rather than a blank field. It leaves the box alone while
    /// somebody is typing in it — overwriting a half-typed timecode twenty-five times a second
    /// during playback would make it impossible to use — so the two places that mean to replace
    /// what was typed say so.
    /// </summary>
    private void ShowGoTo(bool force = false)
    {
        if (!force && GoToBox.IsKeyboardFocusWithin) return;

        GoToBox.Text = Stamp(_at);
    }

    private void MarkIn_Click(object sender, RoutedEventArgs e) => Mark(inPoint: true);
    private void MarkOut_Click(object sender, RoutedEventArgs e) => Mark(inPoint: false);

    /// <summary>
    /// Sets a mark at the playhead, or takes it off if it is already here.
    ///
    /// <b>Setting it again where it already is means unset.</b> There was no way to undo a mark
    /// at all before: once in was down the range existed and the only way out was to put it
    /// somewhere harmless. Pressing the same mark twice without moving is the obvious gesture for
    /// "forget that", and it is unambiguous - the playhead has not moved, so nothing else could
    /// have been meant.
    ///
    /// Judged on the exact frame rather than near it, deliberately. A tolerance would mean a mark
    /// nudged one frame and re-pressed vanished instead of moving, and which of the two happened
    /// would depend on a number the operator cannot see.
    /// </summary>
    private void Mark(bool inPoint)
    {
        // Near the last mark out, or the edge of an edit already made, the mark goes exactly on
        // it - and the playhead with it, so the picture is the frame marked. Back to back edits by
        // pointer and key were a frame or two apart, or overlapping. Shift marks where the playhead is.
        if (Keyboard.Modifiers != ModifierKeys.Shift && SnapMark(_at, inPoint) is { } snapped && snapped != _at)
        {
            if (_playing) _at = snapped;
            else Seek(snapped);
        }

        bool cleared;

        if (inPoint)
        {
            cleared = _markIn == _at;

            if (cleared) _markIn = null;
            else
            {
                _markIn = _at;
                if (_markOut is { } o && o <= _at) _markOut = null;
            }
        }
        else
        {
            cleared = _markOut == _at;

            if (cleared) _markOut = null;
            else
            {
                _markOut = _at;
                _lastMarkOut = _at;
                if (_markIn is { } i && i >= _at) _markIn = null;
            }
        }

        // Into the EDL log, with the frames and capture files of the range once both are down.
        LogMark(inPoint, cleared);

        Draw();
        ShowPosition();
    }

    /// <summary>
    /// A frame of the ruler as a point on the screen, in device pixels: where it is across the
    /// timeline, at the timeline's top edge. Off the visible stretch it is the nearer end. Null
    /// when the timeline is not on screen.
    /// </summary>
    private Point? TimelinePointOnScreen(long rulerFrame)
    {
        double width = TrackCanvas.ActualWidth;
        if (width <= 1 || !TrackCanvas.IsVisible) return null;

        double x = TimelineZoom.XOf(rulerFrame, ViewStart, ViewSpan, width)
                   ?? (rulerFrame < ViewStart ? 0 : width);

        try { return RulerCanvas.PointToScreen(new Point(Math.Clamp(x, 0, width), 0)); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>How near, in pixels of the timeline, a mark has to be put to go onto an edge.</summary>
    private const double MarkSnapPixels = 8;

    /// <summary>
    /// The last mark out set, kept after the marks are used and cleared, so the next edit's mark
    /// in can go exactly where that one ended.
    /// </summary>
    private long? _lastMarkOut;

    /// <summary>
    /// Where a mark put at <paramref name="frame"/> goes instead: the nearest within
    /// <see cref="MarkSnapPixels"/> of the last mark out, the ends of the edits on the timeline
    /// (ingest media, deleted scenes, scene cuts), and the other mark. Null when none is near.
    /// The window is pixels rather than frames so it means the same at every zoom: at a frame
    /// view a mark three frames off is meant; zoomed out to the hour it cannot be.
    /// </summary>
    private long? SnapMark(long frame, bool inPoint)
    {
        double width = TrackCanvas.ActualWidth;
        if (width <= 1) return null;

        long window = (long)Math.Floor(MarkSnapPixels * ViewSpan / width);
        if (window < 1) return null;

        var edges = new List<long>();

        // Not for the out mark being dragged: the last one set is where it started from, and it
        // would be pulled back there.
        if (_lastMarkOut is { } lastOut && !(_markDrag == false)) edges.Add(lastOut);

        List<IngestItem> items = IngestItems();

        foreach (Overlay overlay in _overlays)
        {
            if (overlay.Plan is null) continue;

            (long from, long to) = RulerSpan(overlay, items);
            edges.Add(from);
            if (to != from) edges.Add(to);
        }

        long? best = null;

        foreach (long edge in edges)
            if (Math.Abs(edge - frame) <= window && (best is not { } b || Math.Abs(edge - frame) < Math.Abs(b - frame)))
                best = edge;

        return best;
    }

    // ------------------------------------------------------------------ dragging a mark

    /// <summary>How near a mark's line, in pixels, the pointer has to be to take hold of it.</summary>
    private const double MarkGrabPixels = 6;

    /// <summary>The mark being dragged: true for in, false for out, null when none is.</summary>
    private bool? _markDrag;

    /// <summary>True once a drag has actually moved its mark, so a plain click on a mark logs nothing.</summary>
    private bool _markDragMoved;

    /// <summary>
    /// The mark whose line is under <paramref name="x"/> on the segments lane, or null. When both
    /// are within reach - a short range, zoomed out - the nearer one wins, and on a tie the side
    /// of it the pointer is on: left of the pair takes in, right takes out.
    /// </summary>
    private bool? MarkUnder(double x)
    {
        double width = TrackCanvas.ActualWidth;
        if (width <= 1) return null;

        double? xi = _markIn is { } i ? TimelineZoom.XOf(i, ViewStart, ViewSpan, width) : null;
        double? xo = _markOut is { } o ? TimelineZoom.XOf(o, ViewStart, ViewSpan, width) : null;

        double di = xi is { } a ? Math.Abs(x - a) : double.MaxValue;
        double dout = xo is { } b ? Math.Abs(x - b) : double.MaxValue;

        if (di > MarkGrabPixels && dout > MarkGrabPixels) return null;
        if (Math.Abs(di - dout) < 0.5 && xi is { } li) return x <= li;

        return di <= dout;
    }

    /// <summary>
    /// Left button down on a mark's line takes hold of it, instead of seeking. Handled as a
    /// preview so the click never reaches <see cref="Timeline_Click"/>.
    /// </summary>
    private void Mark_Down(object sender, MouseButtonEventArgs e)
    {
        if (MarkUnder(e.GetPosition(TrackCanvas).X) is not { } inPoint) return;

        LeaveRecordingView();
        Pause();
        HideDetails();

        _markDrag = inPoint;
        _markDragMoved = false;

        TrackCanvas.CaptureMouse();
        TrackCanvas.Cursor = Cursors.SizeWE;

        e.Handled = true;
    }

    /// <summary>
    /// Moves the mark being dragged to the frame under the pointer, and the playhead with it so
    /// the picture shows the frame the mark is on - dragging a mark is seeking with it. In stays
    /// before out by at least a frame, so the range can be stretched or shrunk but not turned
    /// inside out. Not dragging, it shows a resize cursor over a mark that can be taken hold of.
    /// </summary>
    private void Mark_Move(object sender, MouseEventArgs e)
    {
        double x = e.GetPosition(TrackCanvas).X;

        if (_markDrag is not { } inPoint)
        {
            if (_panning) return;

            Cursor? want = MarkUnder(x) is not null ? Cursors.SizeWE : null;
            if (!ReferenceEquals(TrackCanvas.Cursor, want)) TrackCanvas.Cursor = want;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) { EndMarkDrag(); return; }

        DragMarkTo(inPoint, x);
        e.Handled = true;
    }

    /// <summary>
    /// Moves the mark being dragged to the frame under <paramref name="x"/> on the timeline, and the
    /// playhead with it so the picture shows the frame the mark is on - dragging a mark is seeking with
    /// it. In stays before out by at least a frame.
    /// </summary>
    private void DragMarkTo(bool inPoint, double x)
    {
        long frame = TimelineZoom.FrameAt(x, ViewStart, ViewSpan, TrackCanvas.ActualWidth, _dayFrames - 1);

        // Onto the edge of an edit, or the last mark out, when near one - as marking with the key
        // does. Shift held drags it freely.
        if (Keyboard.Modifiers != ModifierKeys.Shift && SnapMark(frame, inPoint) is { } snapped) frame = snapped;

        if (inPoint)
        {
            if (_markOut is { } o) frame = Math.Min(frame, o - 1);
            if (_markIn == frame) return;
            _markIn = frame;
        }
        else
        {
            if (_markIn is { } i) frame = Math.Max(frame, i + 1);
            if (_markOut == frame) return;
            _markOut = frame;
        }

        // Held still while a mark is dragged, so the view does not slide out from under it with
        // air. Dragging past the edge still brings the view along, through the seek.
        if (!_markDragMoved) Freeze(true, "dragging a mark");
        _markDragMoved = true;

        Seek(frame);
    }

    private void Mark_Up(object sender, MouseButtonEventArgs e)
    {
        if (_markDrag is null) return;

        EndMarkDrag();
        e.Handled = true;
    }

    /// <summary>The capture taken away - the window lost focus mid-drag - ends the drag where it is.</summary>
    private void Mark_LostCapture(object sender, MouseEventArgs e) => EndMarkDrag();

    private void EndMarkDrag()
    {
        if (_markDrag is not { } inPoint) return;

        _markDrag = null;
        if (Mouse.Captured is UIElement held) held.ReleaseMouseCapture();
        TrackCanvas.Cursor = null;

        if (!_markDragMoved) return;

        if (!inPoint && _markOut is { } dropped) _lastMarkOut = dropped;

        // Into the EDL log where it was let go, as if it had been marked there.
        LogMark(inPoint, cleared: false);

        Draw();
        ShowPosition();
        Focus();
    }

    // ------------------------------------------------------------------ zoom

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(+1);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(-1);

    private void Zoom(int by)
    {
        // The single-bar view opens no wider than the delay: once a rung already shows all of
        // it, a wider one would only show the same thing.
        if (by < 0 && !_infinite && BarCap is { } cap && Span >= cap) return;

        int was = _zoom;
        _zoom = TimelineZoom.Step(_zoom, by, _rate);

        if (_zoom == was) return;

        ShowZoom();

        // Zooming is done to look at where the playhead is, so it stays in view and the thumb
        // is resized to match the new span.
        EnsureVisible(_at);
        ShowScroll();

        Draw();
        DrawOnAir();
    }

    private void ShowZoom()
    {
        ZoomLevel level = _ladder[_zoom];

        // Capped by the delay in the single-bar view, and said so - a rung name that promised an
        // hour while showing three minutes would be wrong.
        ZoomText.Text = !_infinite && BarCap is { } cap && level.SpanFrames > cap
            ? $"delay {new Timecode(cap, _rate)}"
            : level.Name;

        InfiniteButton.ToolTip = _infinite
            ? "Infinite: every segment on the clock, zoomable out to the whole day. Click for the recording as one bar."
            : "One bar: the recording as one block, zoomed out no further than the delay. Click for every segment on the clock.";
    }

    // ------------------------------------------------------------------ keys

    /// <summary>
    /// Space plays and pauses; the arrows seek by a step of the current zoom; + and - zoom;
    /// I and O mark; A jumps to what is on air.
    ///
    /// Handled as a preview so space does not reach whichever button has focus and press it
    /// instead. A key that is not ours is left alone, so the clip list still scrolls.
    /// </summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.A or Key.Up or Key.Down)
            LeaveRecordingView();

        // A piece of the audio lane picked up, and no block: the level and delete keys are its.
        bool onAudio = _selected is null && _audioPiece is not null;

        switch (e.Key)
        {
            case Key.Z when Keyboard.Modifiers == ModifierKeys.Control: Undo(); break;
            case Key.Y when Keyboard.Modifiers == ModifierKeys.Control: Redo(); break;
            case Key.Z when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift): Redo(); break;
            case Key.E when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift): ResendEdl(); break;

            // Cuts the sound at the playhead, as a razor would.
            case Key.C when Keyboard.Modifiers == ModifierKeys.None: CutAudio(); break;

            case Key.Space: PlayPause(); break;

            // The recording as it comes in, and back. Any key that moves the playhead also goes
            // back, above: it is the timeline being asked for.
            case Key.R: ToggleRecordingView(); break;

            // Shift travels by a step of the current zoom - a minute at the hour view - for
            // getting across a recording rather than along it.
            case Key.Left when Keyboard.Modifiers == ModifierKeys.Shift: Nudge(-1); break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.Shift: Nudge(+1); break;

            // Ctrl is a second, the other size a cut gets looked for in.
            case Key.Left when Keyboard.Modifiers == ModifierKeys.Control: NudgeFrame(-_rate); break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.Control: NudgeFrame(+_rate); break;

            // Plain arrows are a frame, at every zoom. This is the unit an edit is decided in, so
            // it is what the bare key does; the zoom step moved to shift, where travelling
            // belongs. Before this, the arrows meant something different at each zoom level and
            // the only frame-exact key was a modifier nobody would guess.
            case Key.Left: NudgeFrame(-1); break;
            case Key.Right: NudgeFrame(+1); break;

            case Key.Home: Pause(); Seek(_placed.Count > 0 ? _placed[0].StartFrame : 0); break;
            case Key.End: Pause(); Seek(_placed.Count > 0 ? _placed[^1].EndFrame - 1 : 0); break;

            case Key.OemPlus or Key.Add: Zoom(+1); break;
            case Key.OemMinus or Key.Subtract: Zoom(-1); break;

            case Key.I: Mark(inPoint: true); break;
            case Key.O: Mark(inPoint: false); break;

            case Key.A when Keyboard.Modifiers == ModifierKeys.Shift: PlayOnAir(); break;
            case Key.A: GoToOnAir(); break;
            case Key.S when Keyboard.Modifiers == ModifierKeys.Shift: SyncToAir(); break;

            case Key.B: EditBookmark(); break;

            // Between bookmarks, which at a frame a press would otherwise be a long walk.
            case Key.Up: StepBookmark(-1); break;
            case Key.Down: StepBookmark(+1); break;

            case Key.M:
                MuteButton.IsChecked = MuteButton.IsChecked != true;
                ApplyLevel();
                break;

            // The selected layer item: a decibel at a time, and off.
            case Key.OemOpenBrackets when onAudio: NudgeAudio(-1); break;
            case Key.OemCloseBrackets when onAudio: NudgeAudio(+1); break;

            case Key.OemOpenBrackets: NudgeSelectedGain(-1); break;
            case Key.OemCloseBrackets: NudgeSelectedGain(+1); break;
            case Key.Delete or Key.Back: DeleteSelected(); break;

            default: return;
        }

        e.Handled = true;
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;

        Zoom(e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ dragging the view

    /// <summary>Where the drag started: the mouse in pixels, and the view in frames.</summary>
    private Point _panFrom;
    private long _panFromScroll;
    private bool _panning;

    /// <summary>
    /// The canvas the drag started on, which is the one holding the mouse.
    ///
    /// Captured on that element rather than on the window, and this is the difference between
    /// working and not: capture routes every subsequent mouse event to the captured element, so
    /// capturing the window would have sent the move and the release somewhere the canvas
    /// handlers never see — a drag that began and then could not end.
    /// </summary>
    private UIElement? _panOn;

    /// <summary>
    /// Middle button down on the timeline grabs the view.
    ///
    /// The middle button, not the left: the left one puts the playhead somewhere, which is the
    /// thing an operator does most and must not become a drag. Pressing the wheel is the gesture
    /// every other timeline uses for this, and the hand cursor is how it says so.
    ///
    /// At the widest zoom the whole day is already on screen and there is nothing to drag, so it
    /// does not pretend otherwise - no cursor change, no capture.
    /// </summary>
    private void Pan_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if (ViewSpan >= _dayFrames) return;

        // Dragging the view is the same intent as scrolling it: hold still and let me look.
        Freeze(true, "dragging the timeline");

        _panning = true;
        _panFrom = e.GetPosition(TrackCanvas);
        _panFromScroll = _scroll;

        Cursor = Cursors.Hand;

        // Captured so the drag survives the pointer leaving the canvas, which it will - dragging
        // a timeline to its edge is how you ask for more of it.
        _panOn = sender as UIElement;
        _panOn?.CaptureMouse();

        e.Handled = true;
    }

    private void Pan_Move(object sender, MouseEventArgs e)
    {
        if (!_panning) return;

        double width = TrackCanvas.ActualWidth;
        if (width <= 1) return;

        // Pixels dragged, converted to frames at this zoom. Dragging right shows earlier time,
        // which is the direction that feels like moving the film rather than the window.
        double moved = e.GetPosition(TrackCanvas).X - _panFrom.X;
        long by = (long)Math.Round(moved / width * ViewSpan);

        long want = _panFromScroll - by;

        if (want == _scroll) return;

        _scroll = want;
        ClampScroll();
        ShowScroll();
        Draw();
        DrawOnAir();
    }

    private void Pan_Up(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;

        EndPan();
        e.Handled = true;
    }

    /// <summary>
    /// The pointer leaving is not the end of a drag - the mouse is captured, so a drag past the
    /// edge is still a drag. This only matters for the case where the button was released
    /// somewhere this window never heard about, which would otherwise leave a hand cursor and a
    /// timeline that scrolls on mouse-move forever.
    /// </summary>
    private void Pan_Leave(object sender, MouseEventArgs e)
    {
        if (_panning && e.MiddleButton == MouseButtonState.Released) EndPan();
    }

    private void EndPan()
    {
        if (!_panning) return;

        _panning = false;
        Cursor = Cursors.Arrow;

        _panOn?.ReleaseMouseCapture();
        _panOn = null;
    }

    private void Timeline_Click(object sender, MouseButtonEventArgs e)
    {
        LeaveRecordingView();

        // The recording is one block, picture and sound: a click on a pair's name chooses what is heard.
        if (TrackClicked(e)) return;

        Pause();

        // What was clicked, as well as where. The playhead moves either way - that is the
        // gesture and it must not become conditional on what happened to be under the pointer -
        // but a bookmark or a segment also puts its details on screen, and anything else takes
        // them off again.
        long under = TimelineZoom.FrameAt(e.GetPosition(TrackCanvas).X, ViewStart, ViewSpan,
                                          TrackCanvas.ActualWidth, _dayFrames - 1);

        if (InNoTouchZone(under))
        {
            HideDetails();
            Refuse("NO EDIT ZONE - the next ten seconds of air cannot be selected or changed.");
            return;
        }

        // A deleted scene is drawn across the segments, so it is picked up here - and Del
        // restores it.
        if (CutNear(under) is { } cut)
        {
            _selected = cut;
            _selectedSound = false;
            _audioPiece = null;
        }
        else if (_overlays.FirstOrDefault(o => o.IsBlank && HoldsOnRuler(o, under)) is { } blank)
        {
            // A deleted scene is picked up with its marks on it, so changing it is moving a mark
            // and pressing Delete Scene again - and Del puts the whole of it back.
            _selected = blank;
            _selectedSound = false;
            _audioPiece = null;

            (long from, long to) = RulerSpan(blank, IngestItems());
            _markIn = from;
            _markOut = to;
        }
        else
        {
            // The recording itself: picture and sound are one block, so the click also picks up the
            // piece of its sound there - for C, [ and ] and the level buttons - as the sound lane did.
            _selected = null;
            _selectedSound = false;
            _audioPiece = AudioPieceAt(under);
        }

        ShowLayer();

        // A click only seeks and selects: no details card pops up over the timeline. A
        // bookmark's note is on Up / Down.
        HideDetails();

        Seek(under);

        Focus();
        StartScrub(TrackCanvas, under);
    }

    // ------------------------------------------------------------------ drawing

    private void Timeline_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ShowScroll();
        Draw();
        DrawOnAir();
    }

    /// <summary>A frame of the day, as station timecode.</summary>
    /// <summary>A frame of the ruler as a timecode - wrapped at midnight, the way the clock reads.</summary>
    private string Stamp(long dayFrame) =>
        new Timecode((dayFrame % _oneDay + _oneDay) % _oneDay, _rate).ToString();

    // ------------------------------------------------------- details of what was clicked

    /// <summary>
    /// Puts the details card on screen beside what was clicked.
    ///
    /// Kept inside the canvas: a card hanging off the right-hand edge would be clipped, and the
    /// operator clicked near the edge precisely because that is where the thing they want is.
    /// </summary>
    private void ShowDetails(string heading, string body, double nearX)
    {
        DetailsHeading.Text = heading;
        DetailsBody.Text = body;

        DetailsCard.Visibility = Visibility.Visible;

        // Measured before placing, because the width depends on the text and the text is only
        // just set.
        DetailsCard.UpdateLayout();

        double width = DetailsCard.ActualWidth > 0 ? DetailsCard.ActualWidth : 260;
        double room = TrackCanvas.ActualWidth;

        double left = nearX + 12 + width > room
            ? Math.Max(0, nearX - 12 - width)
            : nearX + 12;

        DetailsCard.Margin = new Thickness(left, 6, 0, 0);
    }

    private void HideDetails() => DetailsCard.Visibility = Visibility.Collapsed;

    /// <summary>
    /// Keeps the open details card on whatever the playhead is over.
    ///
    /// <b>Only when it is already open.</b> Clicking opens it and clicking empty timeline closes
    /// it; the arrow keys move what it is about, they do not summon it. A card that appeared
    /// because somebody nudged a frame would be a panel opening itself over the timeline.
    ///
    /// This is what makes two bookmarks a few frames apart readable: step onto one, step onto
    /// the next, and the card follows — rather than having to click each in turn at a zoom where
    /// they are three pixels apart.
    /// </summary>
    private void FollowDetails()
    {
        if (DetailsCard.Visibility != Visibility.Visible) return;

        double width = TrackCanvas.ActualWidth;

        if (width <= 1) return;

        // Where the playhead is on screen, so the card sits beside what it is describing rather
        // than staying where the last click happened.
        double at = TimelineZoom.XOf(_at, ViewStart, ViewSpan, width) ?? 0;

        if (_bookmarks.Nearest(_at, FramesPerPixel() * 5) is { } hit)
        {
            ShowDetails($"Bookmark  {Stamp(hit.Frame)}",
                        (hit.Note.Length > 0 ? hit.Note : "(no note)") +
                        $"\n\nframe {hit.Frame:N0} of the day" +
                        "\n\nUp and Down step between bookmarks.",
                        at);
            return;
        }

        if (_placed.FirstOrDefault(p => p.Holds(_at)) is { } segment)
        {
            ShowDetails(segment.Clip.DisplayName, SegmentDetails(segment), at);
            return;
        }

        ShowDetails($"Nothing at {Stamp(_at)}",
                    "No recording and no bookmark here.\n\nUp and Down step between bookmarks.",
                    at);
    }

    /// <summary>
    /// Goes to the next or previous bookmark.
    ///
    /// Up and Down, because stepping a frame at a time to reach the next one is twenty-five
    /// presses a second of recording, and the arrow keys are already the thing an operator's
    /// hand is on. The details card follows, so this reads them in turn.
    /// </summary>
    private void StepBookmark(int direction)
    {
        Bookmark? target = direction > 0
            ? _bookmarks.All.Where(m => m.Frame > _at).OrderBy(m => m.Frame).Cast<Bookmark?>().FirstOrDefault()
            : _bookmarks.All.Where(m => m.Frame < _at).OrderByDescending(m => m.Frame).Cast<Bookmark?>().FirstOrDefault();

        if (target is not { } mark)
        {
            StoreText.Text = _bookmarks.Count == 0
                ? "No bookmarks on this day. Press B to add one."
                : direction > 0 ? "No bookmark after this one." : "No bookmark before this one.";
            return;
        }

        Pause();
        Seek(mark.Frame);

        // Opened rather than only followed: stepping to a bookmark is asking what it says.
        double width = TrackCanvas.ActualWidth;

        ShowDetails($"Bookmark  {Stamp(mark.Frame)}",
                    (mark.Note.Length > 0 ? mark.Note : "(no note)") +
                    $"\n\nframe {mark.Frame:N0} of the day" +
                    "\n\nUp and Down step between bookmarks.",
                    width > 1 ? TimelineZoom.XOf(_at, ViewStart, ViewSpan, width) ?? 0 : 0);
    }

    private void DetailsClose_Click(object sender, RoutedEventArgs e) => HideDetails();

    /// <summary>
    /// What is worth knowing about a segment: where it sits, how long it is, what it is encoded
    /// as, and where it is on the disk.
    ///
    /// The path last and in full, because the question behind clicking a segment is often "which
    /// file is this" — and a name alone does not answer it on a store with a folder per
    /// recording.
    /// </summary>
    private string SegmentDetails(Placed segment)
    {
        CapturedClip clip = segment.Clip;

        var lines = new List<string>
        {
            $"{Stamp(segment.StartFrame)} - {Stamp(segment.EndFrame)}",
            $"{segment.Frames:N0} frames{(segment.Pending ? " (assumed - still recording)" : "")}",
            clip.DurationText == "-" ? "length not read" : $"length {clip.DurationText}",
            clip.FormatText,
            clip.SizeText,
            clip.MasterText,
        };

        if (MediaLibrary.RecordingFolder(clip.Path) is { } folder)
            lines.Add($"recording {folder}");

        lines.Add("");
        lines.Add(clip.Path);

        if (clip.MasterPath is { } master) lines.Add(master);

        return string.Join("\n", lines);
    }

    /// <summary>
    /// A ruler interval that suits a span: the one belonging to the tightest rung that would
    /// still hold it. Falls back to the current rung's when nothing fits, which is the
    /// ordinary non-infinite case.
    /// </summary>
    private long TickFor(long span, ZoomLevel current)
    {
        if (span == current.SpanFrames) return current.TickFrames;

        _ladderBySpan ??= _ladder.OrderBy(r => r.SpanFrames).ToArray();

        foreach (ZoomLevel rung in _ladderBySpan)
            if (rung.SpanFrames >= span) return rung.TickFrames;

        return current.TickFrames;
    }

    private void ShowPosition()
    {
        PositionText.Text = Stamp(_at);

        PlayButton.IsEnabled = _loaded is not null || _onIngest is not null;
        MarkInButton.IsEnabled = MarkOutButton.IsEnabled = true;

        // The marks read off the timeline, where they are drawn and labelled. What a readout here
        // can usefully add is the length of the range, which is on the Export button - the one
        // place it is about to matter - and in a tooltip rather than as text that grows sideways
        // across the volume slider.
        ExportButton.ToolTip = _markIn is { } a && _markOut is { } b && b > a
            ? $"Export {Stamp(a)} to {Stamp(b)}  ({new Timecode(b - a, _rate)}, {b - a:N0} frames)"
            : "Mark in and out on the timeline first";

        // An open details card follows the playhead, so the arrow keys read along the timeline
        // rather than only the mouse. Not while playing: the card would rewrite itself
        // twenty-five times a second and be unreadable.
        if (!_playing) FollowDetails();

        // There is nothing to export until both marks are set the right way round. Waiting for a
        // master, the button is the way to call the wait off, so it stays live.
        bool marked = _markIn is { } mIn && _markOut is { } mOut && mOut > mIn;
        DeleteSceneButton.IsEnabled = marked;

        if (_waitingExport is not null) ShowWaitingExport(banner: false);
        else ExportButton.IsEnabled = marked && !_exporting;

        ShowGoTo();
    }

    /// <summary>
    /// The ruler, every segment of the day in its place, the marks and the playhead.
    ///
    /// What is drawn is bounded by the window rather than by the day, so an hour at one tick
    /// every five minutes is twelve labels and a handful of blocks whether the store holds an
    /// hour or a week.
    /// </summary>
    /// <summary>What has already gone to air: a dark orange, the warning colour, behind the Warn outline.</summary>
    private static readonly Brush AiredFill = Frozen(new SolidColorBrush(Color.FromRgb(0x5C, 0x3A, 0x10)));

    // Made once and frozen. Each was a new brush for every block of every redraw, hundreds a time.
    private static readonly Brush SegmentFill = Frozen(new SolidColorBrush(Color.FromRgb(0x23, 0x36, 0x4E)));
    private static readonly Brush MarkedRangeFill = Frozen(new SolidColorBrush(Color.FromArgb(0x50, 0x4A, 0xD1, 0x95)));
    private static readonly Brush IngestItemFill = Frozen(new SolidColorBrush(Color.FromArgb(0x55, 0x3B, 0x82, 0xF6)));
    private static readonly Brush TagBackground = Frozen(new SolidColorBrush(Color.FromArgb(0xD0, 0x10, 0x14, 0x19)));

    private static readonly FontFamily Mono = new("Consolas");

    private static readonly DoubleCollection Dash32 = FrozenDash(3, 2);
    private static readonly DoubleCollection Dash23 = FrozenDash(2, 3);
    private static readonly DoubleCollection Dash42 = FrozenDash(4, 2);

    private static DoubleCollection FrozenDash(double on, double off)
    {
        var dash = new DoubleCollection { on, off };
        dash.Freeze();
        return dash;
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Redraws the timeline, and says so in the log when a redraw took long enough to be seen as
    /// a stutter in playback - it runs on the thread that drives the player. At most once a minute.
    /// </summary>
    private void Draw()
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp();

        DrawTimeline();

        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds;

        if (ms > 40 && (DateTime.UtcNow - _slowDrawSaidAt).TotalMinutes >= 1)
        {
            _slowDrawSaidAt = DateTime.UtcNow;

            ActivityLog.Shared.Warn(LogSource.App,
                $"Live Edit's timeline took {ms:0} ms to redraw ({_placed.Count:N0} segments on the day) - " +
                "long enough to be seen as a stutter in playback.",
                @event: "liveedit.slowdraw");
        }
    }

    private DateTime _slowDrawSaidAt = DateTime.MinValue;

    private void DrawTimeline()
    {
        RulerCanvas.Children.Clear();
        TrackCanvas.Children.Clear();

        double width = TrackCanvas.ActualWidth;
        if (width <= 1) return;

        ZoomLevel level = _ladder[_zoom];
        long span = ViewSpan;
        long start = ViewStart;

        var line = (Brush)FindResource("Line");
        var muted = (Brush)FindResource("Muted");

        // Ticks land on multiples of the interval rather than on the window's edge, so they stay
        // put as the window scrolls instead of sliding along with it.
        //
        // In the infinite view the span is the recording, not a rung, so the rung's interval is
        // the wrong size for it - an hour-long recording fitted to the screen with the 24-hour
        // rung's hourly ticks would carry one label. The rung that would have held this span is
        // borrowed instead, which keeps the intervals to the same round numbers as everywhere
        // else rather than inventing ragged ones.
        long tick = Math.Max(1, TickFor(span, level));

        for (long f = start / tick * tick; f <= start + span; f += tick)
        {
            if (f < 0 || f >= _dayFrames) continue;
            if (TimelineZoom.XOf(f, start, span, width) is not { } x) continue;

            RulerCanvas.Children.Add(new Line
            {
                X1 = x, X2 = x, Y1 = 14, Y2 = 24,
                Stroke = line, StrokeThickness = 1,
            });

            var label = new TextBlock { Text = Stamp(f), Foreground = muted, FontSize = 10 };

            Canvas.SetLeft(label, x + 3);
            Canvas.SetTop(label, 1);
            RulerCanvas.Children.Add(label);
        }

        double height = Math.Max(24, TrackCanvas.ActualHeight - 2);

        if (!_infinite) DrawOneBar(width, start, span, height);

        // Where air is, for colouring what has already gone out.
        long? airedTo = OnAirFrame();

        // One row for every segment, whichever recording it came from.
        //
        // A row per recording folder was tried and taken out again: on a store with several
        // recordings in a day it cut the timeline into thin strips, each too short to carry a
        // name or a frame count, and the segments an operator was actually working on got a
        // third of the height. The overlap it was guarding against is real but rare, and it is
        // handled by drawing order instead - the recording in question goes on last, so it is
        // the one on top and the one that is clickable where two cover the same minute.
        // The ingest items once for the whole redraw, not once per segment.
        List<IngestItem> items = IngestItems();

        // Anything wholly outside the window is skipped before any work is done on it. A day's
        // store is hundreds of segments and the window shows a dozen; splitting every one of
        // them around the inserts, a dozen times a second while following air, was the lag in
        // playback - the redraw shares the thread that drives the player.
        IEnumerable<Placed> inOrder = !_infinite
            ? Enumerable.Empty<Placed>()
            : Visible(_placed, items, start, span, _longestPlaced)
                .OrderBy(p => p.Folder == _primaryFolder)
                .ThenBy(p => p.StartFrame);

        // Segments narrower than a pixel or so, drawn as one block per run rather than one each.
        // A whole day fitted to the screen is thousands of segments a fifth of a pixel wide, and a
        // rectangle for every one, a dozen times a second, looks exactly like one block anyway.
        double runFrom = -1, runTo = -1;
        (bool Aired, bool Primary) runKind = default;

        foreach (Placed placed in inOrder)
        {
            // Cut at every insert that lands inside it.
            //
            // An insert goes in between rather than over, so a segment with something inserted
            // part-way through is no longer one block on the ruler: it is the part before, then
            // the inserted item, then the rest. Without this the block ran straight under the
            // inserted item and claimed time that now belongs to something else. A segment with
            // no insert in it is one piece at its own position, which is the ordinary case.
            IReadOnlyList<IngestTimeline.Piece> pieces =
                IngestTimeline.Split(placed.StartFrame, placed.Frames, items);

            bool current = ReferenceEquals(placed, _loaded);

            // Which piece carries the name and the counts: the widest one on screen, since a
            // ten-pixel sliver has no room for either.
            int labelOn = -1;
            double labelWidth = 0;

            for (int i = 0; i < pieces.Count; i++)
            {
                double w = pieces[i].Frames / (double)span * width;

                if (w > labelWidth) { labelWidth = w; labelOn = i; }
            }

            for (int i = 0; i < pieces.Count; i++)
            {
                IngestTimeline.Piece piece = pieces[i];

                // Culled against the ruler, or a piece pushed into view by an insert would be
                // skipped as out of range.
                if (piece.RulerEnd < start || piece.RulerStart > start + span) continue;

                double px0 = Math.Max(0, (piece.RulerStart - start) / (double)span * width);
                double px1 = Math.Min(width, (piece.RulerEnd - start) / (double)span * width);

                if (px1 - px0 < 1.5 && !current && !placed.Pending)
                {
                    (bool, bool) kind = (airedTo is { } air && piece.RulerEnd <= air,
                                         _primaryFolder is null || placed.Folder == _primaryFolder);

                    if (runFrom >= 0 && kind == runKind && px0 <= runTo + 1)
                    {
                        runTo = Math.Max(runTo, px1);
                        continue;
                    }

                    FlushRun();
                    (runFrom, runTo, runKind) = (px0, px1, kind);
                    continue;
                }

                FlushRun();
                DrawSegmentPiece(placed, piece, i == labelOn, current, width, start, span, height);
            }
        }

        FlushRun();

        void FlushRun()
        {
            if (runFrom < 0) return;

            TrackCanvas.Children.Add(new Rectangle
            {
                Width = Math.Max(1, runTo - runFrom),
                Height = height,
                RadiusX = 3,
                RadiusY = 3,
                Fill = runKind.Aired ? AiredFill : SegmentFill,
                Stroke = (Brush)FindResource(runKind.Aired ? "Warn" : "Accent"),
                StrokeThickness = 1,
                Opacity = runKind.Primary ? 1.0 : 0.5,
                Margin = new Thickness(runFrom, 0, 0, 0),
            });

            runFrom = runTo = -1;
        }

        void DrawSegmentPiece(Placed placed, IngestTimeline.Piece piece, bool labelled,
                              bool current, double width, long start, long span, double height)
        {
            double from = Math.Max(0, (piece.RulerStart - start) / (double)span * width);
            double to = Math.Min(width, (piece.RulerEnd - start) / (double)span * width);

            // Whether this segment belongs to the recording in question. Where two recordings
            // cover the same minute the other one is dimmed, so the row reads as "this
            // recording, and something else also here" rather than as two equal claims.
            bool primary = _primaryFolder is null ||
                           placed.Folder == _primaryFolder;

            // Already gone to air, wholly: orange, so what is past cannot be mistaken for what
            // can still be changed.
            bool aired = airedTo is { } air && piece.RulerEnd <= air;

            TrackCanvas.Children.Add(new Rectangle
            {
                Width = Math.Max(1, to - from),
                Height = height,
                RadiusX = 3,
                RadiusY = 3,

                // A segment still being recorded is drawn as an outline with no fill: it is on
                // the clock, it is where the recorder is, and it cannot be played yet.
                Fill = placed.Pending
                    ? PendingBlockFill
                    : aired ? AiredFill
                    : SegmentFill,

                Stroke = (Brush)FindResource(placed.Pending || aired ? "Warn" : current ? "Ok" : "Accent"),
                StrokeThickness = current ? 2 : 1,
                Opacity = primary ? 1.0 : 0.5,
                Margin = new Thickness(from, 0, 0, 0),
            });

            // The segment going out now: orange up to the transmitter, as it is drawn by the
            // marker, and its ordinary colour after.
            if (!aired && airedTo is { } partway && piece.RulerStart < partway && partway < piece.RulerEnd)
            {
                double split = Math.Min(to, (partway - start) / (double)span * width);

                if (split > from)
                    TrackCanvas.Children.Add(new Rectangle
                    {
                        Width = split - from,
                        Height = height,
                        RadiusX = 3,
                        RadiusY = 3,
                        Fill = AiredFill,
                        Opacity = primary ? 1.0 : 0.5,
                        IsHitTestVisible = false,
                        Margin = new Thickness(from, 0, 0, 0),
                    });
            }

            // Only on the piece that carries the label, and only if there is room: a segment cut
            // by an insert would otherwise print its name twice, once on each half.
            if (labelled && to - from > 60)
            {
                var name = new TextBlock
                {
                    Text = placed.Pending ? $"{placed.Clip.DisplayName}  (recording)" : placed.Clip.DisplayName,
                    Foreground = Brush(placed.Pending ? "Warn" : primary ? "Text" : "Muted"),
                    FontSize = 10.5,
                    MaxWidth = Math.Max(20, to - from - 12),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                Canvas.SetLeft(name, from + 6);
                Canvas.SetTop(name, 7);
                TrackCanvas.Children.Add(name);

                // The frame count under the name, and the span it covers. Frames rather than
                // only a duration because this is the unit everything else here is in, and
                // "how many frames is that segment" is otherwise a sum nobody should do by hand.
                // An open segment says its count is the assumed one, not a measured one.
                var counts = new TextBlock
                {
                    Text = $"{placed.Frames:N0} frames  {Stamp(placed.StartFrame)} - {Stamp(placed.EndFrame)}" +
                           (placed.Pending ? "  (assumed)" : ""),
                    Foreground = Brush(placed.Pending ? "Warn" : "Muted"),
                    FontSize = 9.5,
                    FontFamily = Mono,
                    MaxWidth = Math.Max(20, to - from - 12),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                Canvas.SetLeft(counts, from + 6);
                Canvas.SetTop(counts, 24);
                TrackCanvas.Children.Add(counts);
            }
        }

        // The range, when both ends are set.
        if (_markIn is { } inAt && _markOut is { } outAt && outAt > inAt)
        {
            double a = Math.Max(0, (inAt - start) / (double)span * width);
            double b = Math.Min(width, (outAt - start) / (double)span * width);

            if (b > a)
                TrackCanvas.Children.Add(new Rectangle
                {
                    Width = b - a,
                    Height = height,
                    Fill = MarkedRangeFill,
                    Margin = new Thickness(a, 0, 0, 0),
                });
        }

        // And each end as a line of its own, whether the other end is set or not.
        //
        // A shaded range needs both marks before it shows anything, so marking in and then
        // looking for where it landed showed nothing at all. One mark is a decision worth seeing
        // on its own, and a mark outside the window is drawn nowhere rather than at the edge,
        // which would put it at a time it is not.
        // No card of timecodes over the range: the marks are drawn, labelled and draggable, and
        // their timecodes are in the EDL log.
        PlaceMarkLines(start, span, width);

        GreyCovered(TrackCanvas, width, start, span, height, sound: false);
        DrawBlanks(TrackCanvas, width, start, span, height, sound: false);

        DrawCuts(width, start, span, height);
        DrawBookmarks(width, start, span, height);
        DrawDrops(width, start, span, height);

        // Off the window, it is not drawn at all - at x 0 it read as the playhead having wrapped round
        // to the left edge.
        Playhead.Margin = new Thickness(TimelineZoom.XOf(_at, start, span, width) ?? -10, 0, 0, 0);

        DrawIngest(width, start, span);
        DrawGraphics(width, start, span);
        DrawAudio(width, start, span);
    }

    /// <summary>
    /// The ingest layers: what has been laid into this recording, each item one block in its layer's
    /// band - one file, picture and sound together, its waveform drawn inside it. Where a higher layer covers a lower item, that
    /// part of the lower item is shaded: air plays the top one. A stretched item is dashed, so a fit-to-fill reads as "not at its own speed" without
    /// having to be clicked.
    /// </summary>
    private void DrawIngest(double width, long start, long span)
    {
        IngestCanvas.Children.Clear();

        ShowIngestLanes();

        if (IngestCanvas.ActualHeight <= 4) return;

        List<IngestItem> items = IngestItems();
        long? airedTo = OnAirFrame();

        double X(long rulerFrame) => (rulerFrame - start) / (double)span * width;

        // The layers' bands, a line between each.
        for (int layer = 0; layer < _ingestLayers; layer++)
        {
            (double top, double h) = LayerBand(layer);

            if (top > 0)
                IngestCanvas.Children.Add(new Rectangle
                {
                    Width = width, Height = 1, Fill = Brush("Line"), Margin = new Thickness(0, top, 0, 0), IsHitTestVisible = false,
                });
        }

        // What a higher layer covers, for shading the part of a lower item that does not play.
        var spans = _overlays
            .Where(o => o.Plan is { } p && IngestLayers.CanStack(p))
            .Select(o => (Item: o, Span: RulerSpan(o, items)))
            .ToList();

        foreach (Overlay overlay in _overlays.Where(o => o.IsMedia))
        {
            IngestPlan plan = overlay.Plan!.Value;

            // Where it sits on the ruler, which inserts before it have pushed along.
            long at = IngestTimeline.RulerStart(new IngestItem(overlay.Path, plan, overlay.Id), items);
            long end = at + overlay.Frames;

            if (end < start || at > start + span) continue;

            double from = Math.Max(0, X(at));
            double to = Math.Min(width, X(end));

            (double top, double h) = LayerBand(overlay.Layer);
            double blockHeight = Math.Max(6, h - 4);

            // The waveform across the whole block, faint, behind the name: picture and sound are one.
            double soundTop = top + 3;
            double soundHeight = Math.Max(4, blockHeight - 2);

            bool aired = airedTo is { } air && end <= air;
            bool chosen = ReferenceEquals(overlay, _selected);

            // One block for the whole item, picture and sound: it is one file.
            {
                IngestCanvas.Children.Add(new Rectangle
                {
                    Width = Math.Max(2, to - from),
                    Height = blockHeight,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = aired ? AiredFill : IngestItemFill,
                    Stroke = Brush(chosen ? "Tc" : aired ? "Warn" : "Accent"),
                    StrokeThickness = chosen ? 2 : 1,
                    StrokeDashArray = plan.Stretched ? Dash32 : null,
                    Margin = new Thickness(from, top + 2, 0, 0),
                });

                // The part of a marked range this covers but does not fill - a replace shorter than
                // its range - outlined, because that stretch is the original carrying on.
                if (plan.Covers > plan.Frames)
                {
                    double coversTo = Math.Min(width, X(at + plan.Covers));

                    if (coversTo > to)
                        IngestCanvas.Children.Add(new Rectangle
                        {
                            Width = coversTo - to,
                            Height = blockHeight,
                            Fill = Brushes.Transparent,
                            Stroke = Brush("Muted"),
                            StrokeThickness = 1,
                            StrokeDashArray = Dash23,
                            Margin = new Thickness(to, top + 2, 0, 0),
                        });
                }

                if (to - from > 50)
                {
                    var name = new TextBlock
                    {
                        Text = $"{overlay.Name}   {plan.Mode}" +
                               (plan.Stretched ? $" {plan.Speed:0.###}x" : "") +
                               (plan.Tracks == IngestTracks.VideoOnly ? "   video only" : plan.Tracks == IngestTracks.AudioOnly ? "   audio only" : "") +
                               (overlay.GainDb != 0 ? $"   {Db(overlay.GainDb)}" : ""),
                        Foreground = (Brush)FindResource("Text"),
                        FontSize = 9.5,
                        FontFamily = Mono,
                        MaxWidth = Math.Max(20, to - from - 8),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        IsHitTestVisible = false,
                    };

                    Canvas.SetLeft(name, from + 5);
                    Canvas.SetTop(name, top + 4);
                    Panel.SetZIndex(name, 1);   // over the waveform drawn after it
                    IngestCanvas.Children.Add(name);
                }
            }

            if (plan.HasAudio)
                DrawIngestSound(overlay, plan, at, end, from, to, soundTop, soundHeight, width, start, span, airedTo);

            // Covered by an item on a higher layer: that part does not play, picture or sound. An
            // insert too: the higher item plays in its place there.
            if (!plan.HasNoMedia)
                foreach ((Overlay above, (long aFrom, long aTo)) in spans)
                {
                    if (above.Layer <= overlay.Layer || aTo <= at || aFrom >= end) continue;

                    double c0 = Math.Max(from, X(Math.Max(at, aFrom)));
                    double c1 = Math.Min(to, X(Math.Min(end, aTo)));
                    if (c1 - c0 < 1) continue;

                    IngestCanvas.Children.Add(new Rectangle
                    {
                        Width = c1 - c0,
                        Height = h - 3,
                        Fill = LayerCoveredFill,
                        Margin = new Thickness(c0, top + 2, 0, 0),
                        IsHitTestVisible = false,
                    });
                }
        }
    }

    /// <summary>Over the part of an item a higher layer plays over instead.</summary>
    private static readonly Brush LayerCoveredFill = Frozen(new SolidColorBrush(Color.FromArgb(0xA0, 0x0B, 0x0F, 0x14)));

    /// <summary>
    /// The deleted scenes, across the segments: each a mark at the join where the recording either
    /// side of it now meets, saying how much was taken out there. On the segments rather than the
    /// ingest lane, because that lane is only there once ingest media is.
    /// </summary>
    private void DrawCuts(double width, long start, long span, double height)
    {
        List<IngestItem> items = IngestItems();

        foreach (Overlay overlay in _overlays.Where(o => o.Plan is { Mode: IngestMode.Cut }))
        {
            IngestPlan plan = overlay.Plan!.Value;
            long at = IngestTimeline.RulerStart(new IngestItem(overlay.Path, plan, overlay.Id), items);

            if (TimelineZoom.XOf(at, start, span, width) is not { } x) continue;

            bool chosen = ReferenceEquals(overlay, _selected);

            TrackCanvas.Children.Add(new Rectangle
            {
                Width = chosen ? 3 : 2,
                Height = height,
                Fill = Brush(chosen ? "Tc" : "Bad"),
                Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0),
            });

            var tag = new Border
            {
                Background = TagBackground,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(3, 0, 3, 0),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = $"✂ -{new Timecode(plan.Covers, _rate)}",
                    Foreground = Brush(chosen ? "Tc" : "Bad"),
                    FontSize = 9.5,
                    FontFamily = Mono,
                    FontWeight = FontWeights.Bold,
                },
            };

            Canvas.SetLeft(tag, x + 4);
            Canvas.SetTop(tag, Math.Max(0, height / 2 - 7));
            TrackCanvas.Children.Add(tag);
        }
    }

    /// <summary>
    /// A drop was recorded somewhere in the plant. Only redraws when it is on the day being
    /// looked at, so a window left open on last Tuesday is not rebuilt by tonight's losses.
    /// </summary>
    private void OnDropsChanged()
    {
        // One redraw however many arrive before it runs. A plant that is struggling drops frames
        // by the hundred, and a whole timeline redrawn for each was more work at the worst time.
        if (Interlocked.Exchange(ref _dropRedrawQueued, 1) != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            Volatile.Write(ref _dropRedrawQueued, 0);

            if (DropMarks.Shared.AnyOn(_day)) Draw();
        }, DispatcherPriority.Background);
    }

    private int _dropRedrawQueued;

    private void OnWebStreamConfigured() => WebStream.Shared.Current.WriteTo(_settings);

    private void LiveEditWindow_Closing(object? sender, CancelEventArgs e)
    {
        // The transmission is this window's: the timeline it plays is here. Closing ends it, so
        // that is asked rather than done quietly.
        // A transmission armed from the playback deck is that deck's to end: closing this window
        // only stops further edits reaching it.
        if (LiveAir.Shared.State is not (LiveAirState.Off or LiveAirState.Failed) &&
            LiveAir.Shared.Owner == LiveAirOwner.LiveEdit)
        {
            // Asked when the operator closes this window. Not when the whole application is
            // going - the capture deck closing closes this too, and WPF will not show anything
            // while a window is closing; that was a crash on the way out. Then it simply ends.
            bool ask;

            try
            {
                ask = MessageBox.Show(this,
                        "Live Edit is live. Closing it ends the transmission - the TX goes to black.\n\nClose anyway?",
                        "Live Edit is live", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK;
            }
            catch (InvalidOperationException)
            {
                ask = false;
            }

            if (ask)
            {
                e.Cancel = true;
                return;
            }

            EndLive("Live Edit went off air - its window was closed.");
        }

        // An export being cut, or waiting for its master, is this window's too: it is called off
        // when the window closes rather than left running with nobody to see it finish.
        if (_exportCancel is not null || _waitingExport is not null)
        {
            bool keep;

            try
            {
                keep = MessageBox.Show(this,
                        "An export is running. Closing Live Edit calls it off and removes what it has written so far.\n\nClose anyway?",
                        "Export running", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK;
            }
            catch (InvalidOperationException)
            {
                keep = false;
            }

            if (keep)
            {
                e.Cancel = true;
                return;
            }

            _waitingExport = null;
            _exportCancel?.Cancel();
        }

        // The timeline as left, so it is there when Live Edit is opened again.
        StopSavingEdits();

        _closed = true;

        UnwireLive();
        _graphicsWatcher?.Dispose();
        StopXml();
        LeaveRecordingView();
        _heldPicture.Dispose();

        _tick.Stop();
        _watch.Stop();
        StopIngestWatch();

        // A static event holds this window for the life of the process otherwise.
        DropMarks.Shared.Changed -= OnDropsChanged;

        foreach (IDisposable gauge in _gauges) gauge.Dispose();
        _gauges = Array.Empty<IDisposable>();

        // Written on the way out as well as on every change, so a note typed and then forgotten
        // about is not lost by closing the window.
        SaveBookmarks();

        StopMonitor();
        LeaveJoin();

        Player.Stop();
        Player.Close();
        _standby.Stop();
        _standby.Close();
        StopIngestSound();
        _preview?.Dispose();
        _preview = null;
    }

    // ------------------------------------------------------------- the two media tabs

    /// <summary>True while the right-hand panel is showing exported ranges rather than captures.</summary>
    private bool _showingIngest;

    /// <summary>
    /// Switches the right-hand panel between what was recorded and what has been cut out of it.
    ///
    /// Two toggles rather than radio buttons because the rest of this window is toggles, but they
    /// behave as one choice: clicking the lit one puts it back rather than leaving neither on and
    /// the panel empty.
    /// </summary>
    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        bool ingest = ReferenceEquals(sender, IngestTab);
        bool graphics = ReferenceEquals(sender, GraphicsTab);
        bool xml = ReferenceEquals(sender, XmlTab);

        CaptureTab.IsChecked = !ingest && !graphics && !xml;
        IngestTab.IsChecked = ingest;
        GraphicsTab.IsChecked = graphics;
        XmlTab.IsChecked = xml;

        if (ingest == _showingIngest && graphics == _showingGraphics && xml == _showingXml) return;

        _showingIngest = ingest;
        _showingGraphics = graphics;
        _showingXml = xml;

        ClipList.Visibility = ingest || graphics || xml ? Visibility.Collapsed : Visibility.Visible;
        IngestPanel.Visibility = ingest ? Visibility.Visible : Visibility.Collapsed;
        GraphicsPanel.Visibility = graphics ? Visibility.Visible : Visibility.Collapsed;
        XmlPanel.Visibility = xml ? Visibility.Visible : Visibility.Collapsed;
        IngestSettingsButton.Visibility = ingest ? Visibility.Visible : Visibility.Collapsed;
        ImportGraphicsButton.Visibility = graphics ? Visibility.Visible : Visibility.Collapsed;
        AddTextButton.Visibility = graphics ? Visibility.Visible : Visibility.Collapsed;
        AddXmlButton.Visibility = xml ? Visibility.Visible : Visibility.Collapsed;

        ShowTabMonitor();

        // The XML text shown to be placed comes and goes with the tab.
        ShowGraphicsPreview(force: true);

        if (xml) LoadXmlTab();
        else if (graphics) LoadGraphics();
        else if (ingest) LoadIngest();
        else LoadClips();
    }

    /// <summary>
    /// Opens whichever folder the panel is showing, in Explorer.
    ///
    /// The capture store or the ingest folder beside it, depending on the tab - the two are not
    /// the same place and the one being looked at is the one meant.
    /// </summary>
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        StorePaths store = MediaLibrary.PathsFor(_settings);

        if (_showingXml && _settings.XmlHotFolder.Trim().Length == 0)
        {
            Refuse("XML FEED - no hot folder is chosen yet. Browse for one first.");
            return;
        }

        string folder = _showingXml
            ? _settings.XmlHotFolder.Trim()
            : _showingGraphics
            ? MediaLibrary.GraphicsFolder()
            : _showingIngest
            ? _ingestFolder is { IsLoose: false } open ? open.Path : IngestLibrary.RootFor(_settings)
            : store.Root ?? store.Low;

        try
        {
            Directory.CreateDirectory(folder);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder)
            {
                UseShellExecute = true,
            });

            StoreText.Text = folder;
        }
        catch (Exception ex) when (ex is IOException or
                                   System.ComponentModel.Win32Exception or
                                   UnauthorizedAccessException)
        {
            // The path still said out loud, which is most of what was wanted.
            StoreText.Text = $"{folder}  ({ex.Message})";
        }
    }

    /// <summary>
    /// Selecting an export previews it in the monitor and says what was written about it.
    ///
    /// The monitor is the only place an export can be looked at. It has no place on the station
    /// day — it is a range cut out of one, not a thing that happened at a time — so there is no
    /// position on this ruler that would mean anything for it, and the big screen is the ruler's.
    /// </summary>
    private void IngestList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebinding) return;
        if (IngestList.SelectedItem is not CapturedClip clip) return;

        // Played through the small H.264 copy written beside it. The export itself is DNxHD,
        // which Media Foundation cannot decode, so playing the export directly gave a blank
        // picture and no reason for it.
        string? preview = RangeExport.PlayablePathFor(clip.Path);

        if (preview is not null) ShowInMonitor(preview, clip.DisplayName, actual: clip.Path);
        else
        {
            StopMonitor();

            _monitoring = clip.Path;

            MonitorText.Text = clip.DisplayName;
            MonitorPlayButton.IsEnabled = MonitorStopButton.IsEnabled = false;
            MonitorDeleteButton.Visibility = Visibility.Collapsed;

            MonitorPlaceholder.Text =
                $"{clip.Name}\n\nno preview copy beside it. Exports are cut from the DNxHD " +
                "masters, which this application cannot decode. Open it in a player, or export " +
                "the range again - new exports get a preview.";

            MonitorPlaceholder.Visibility = Visibility.Visible;
        }

        string said = ExportNote(clip.Path);

        StoreText.Text = said.Length > 0
            ? $"{clip.Name}  -  {said}"
            : $"{clip.Name}  -  {clip.Path}";
    }

    /// <summary>What the sidecar says about an export, or nothing if it cannot be read.</summary>
    private static string ExportNote(string mediaPath)
    {
        try
        {
            // Beside the high-res, for ingest media listed by its low-res.
            string sidecar = System.IO.Path.ChangeExtension(IngestLibrary.MasterFor(mediaPath) ?? mediaPath, ".json");

            if (!File.Exists(sidecar)) return "";

            using System.Text.Json.JsonDocument doc =
                System.Text.Json.JsonDocument.Parse(File.ReadAllText(sidecar));

            return doc.RootElement.TryGetProperty("metadata", out System.Text.Json.JsonElement m)
                ? m.GetString() ?? ""
                : "";
        }
        catch (IOException) { return ""; }
        catch (System.Text.Json.JsonException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    // ------------------------------------------------------------- exporting a range

    /// <summary>
    /// The files the marked range covers, and what the result should be called.
    ///
    /// <b>Masters where there are masters.</b> The viewer plays proxies because they scrub; an
    /// export is material somebody will transmit, so it comes off the DNxHD. But all or none: the
    /// parts are joined with a stream copy, and mixing a master and a proxy would hand ffmpeg two
    /// codecs and produce either a failure or something worse. A range where any segment is
    /// missing its master falls back to proxies throughout, and the log says which it used.
    ///
    /// A proxy still being written is left out entirely. It has no readable duration, so it is
    /// laid out on an assumption, and cutting against an assumption is how you export the wrong
    /// material.
    ///
    /// <b>Masters by their own offsets.</b> A master runs five minutes and holds several proxies,
    /// so the cut is planned on the recording's masters as laid out on the clock - never on the
    /// proxies' starts with the master's name swapped in, which cut the wrong minutes from it.
    ///
    /// <b>A master still being written is waited for.</b> The newest five minutes are always in an
    /// open master. When the range reaches into it, <paramref name="waitFor"/> is that master's
    /// start, and the caller waits for it to close rather than cutting from the proxies.
    /// </summary>
    /// <summary>
    /// A marked range of the ruler planned for export: the recording frames the timeline shows
    /// there, a run for each stretch it plays straight through, each planned as
    /// <see cref="PlanRange"/> does and laid end to end. <paramref name="runStarts"/> says where in
    /// the parts each run after the first begins.
    ///
    /// Marks are ruler frames. Handed to <see cref="PlanRange"/> as they were, the export came from
    /// too early by every insert before the marks and too late by every deleted scene.
    /// </summary>
    /// <remarks>
    /// <b>Ingest media in the range</b> goes into the export as well, as the timeline plays it: then
    /// <paramref name="timeline"/> is each stretch in order, the recording's and the media's, for
    /// <see cref="TimelineExport"/> to render, and the parts are what to show for it. Null when the
    /// range is the recording alone, which is cut by stream copy as before.
    /// </remarks>
    private (IReadOnlyList<RangePart> Parts, string Extension, bool Masters) PlanMarked(
        long rulerIn, long rulerOut, out DateTime? waitFor, out IReadOnlyList<int> runStarts, out string? problem,
        out IReadOnlyList<ExportSegment>? timeline)
    {
        waitFor = null;
        runStarts = [];
        problem = null;
        timeline = null;

        if (SoundExtent() is not { } extent) return ([], ".mp4", false);

        // What plays there, the layers flattened: the item on top where they overlap.
        IReadOnlyList<AirPiece> air = AirPieces();
        IReadOnlyList<TimelineSpan> spans = IngestTimeline.Spans(rulerIn, rulerOut, extent.First, extent.End,
                                                                 air.Select(p => p.Item).ToList());

        if (spans.Any(s => s.Item is not null))
            return PlanTimeline(spans, air, out waitFor, out problem, out timeline);

        IReadOnlyList<(long From, long To)> runs =
            IngestTimeline.RecordingRuns(rulerIn, rulerOut, extent.First, extent.End, IngestItems());

        var parts = new List<RangePart>();
        var starts = new List<int>();
        string? extension = null;
        bool? masters = null;

        foreach ((long from, long to) in runs)
        {
            (IReadOnlyList<RangePart> runParts, string runExtension, bool runMasters) = PlanRange(from, to, out DateTime? waits);

            waitFor ??= waits;
            if (runParts.Count == 0) continue;

            if (masters is { } m && m != runMasters)
            {
                problem = "Part of the marked range has its high-res masters and part only the low-res copies, so it cannot be cut as one. Mark either side of the change.";
                return ([], runExtension, false);
            }

            masters = runMasters;
            extension ??= runExtension;

            if (parts.Count > 0) starts.Add(parts.Count);
            parts.AddRange(runParts);
        }

        runStarts = starts;
        return (parts, extension ?? ".mp4", masters ?? false);
    }

    /// <summary>
    /// A marked range with ingest media in it, planned stretch by stretch: the recording's cut as
    /// <see cref="PlanRange"/> cuts it, the media from where it plays. Media laid over the recording
    /// with only its picture or only its sound takes the other from the recording under it, as on air.
    /// </summary>
    private (IReadOnlyList<RangePart> Parts, string Extension, bool Masters) PlanTimeline(
        IReadOnlyList<TimelineSpan> spans, IReadOnlyList<AirPiece> air,
        out DateTime? waitFor, out string? problem, out IReadOnlyList<ExportSegment>? timeline)
    {
        waitFor = null;
        problem = null;
        timeline = null;

        var segments = new List<ExportSegment>();
        var shown = new List<RangePart>();
        bool? masters = null;
        DateTime? waits = null;

        // The recording's frames for a stretch, all from masters or all from proxies.
        IReadOnlyList<RangePart>? Recording(long captured, long frames, out string? mixed)
        {
            mixed = null;
            (IReadOnlyList<RangePart> parts, _, bool fromMasters) = PlanRange(captured, captured + frames, out DateTime? opens);
            waits ??= opens;

            if (parts.Count == 0) return null;

            if (masters is { } m && m != fromMasters)
            {
                mixed = "Part of the marked range has its high-res masters and part only the low-res copies, so it cannot be cut as one. Mark either side of the change.";
                return null;
            }

            masters = fromMasters;
            return parts;
        }

        foreach (TimelineSpan span in spans)
        {
            if (span.Item is not { } item)
            {
                IReadOnlyList<RangePart>? parts = Recording(span.CapturedFrom, span.Frames, out problem);
                if (problem is not null) return ([], ".mp4", false);

                segments.Add(new ExportSegment(span.Frames, parts));
                if (parts is not null) shown.AddRange(parts);
                continue;
            }

            IngestPlan plan = item.Plan;
            Overlay? source = air.FirstOrDefault(p => p.Item.Id == item.Id) is { SourceId: not null } piece ? SourceOf(piece) : null;

            // Laid over with only one track, the other is the recording's under it.
            IReadOnlyList<RangePart>? under = null;

            if (plan.Mode != IngestMode.Insert && !(plan.HasVideo && plan.HasAudio))
            {
                under = Recording(span.CapturedFrom, span.Frames, out problem);
                if (problem is not null) return ([], ".mp4", false);
            }

            // From the high-res, as air plays it, where there is one.
            string path = IngestLibrary.MasterFor(item.Path) ?? item.Path;

            segments.Add(new ExportSegment(span.Frames, under, path, span.SourceOffset, plan.Speed,
                                           plan.HasVideo, plan.HasAudio, source?.GainDb ?? 0));
            shown.Add(new RangePart(path, span.SourceOffset, span.Frames));
        }

        waitFor = waits;
        timeline = segments;

        // With none of the recording in it, the export is made as one from masters would be.
        bool high = masters ?? true;
        return (shown, (high ? RecordingProfile.HighRes : RecordingProfile.LowRes).Extension, high);
    }

    private (IReadOnlyList<RangePart> Parts, string Extension, bool Masters) PlanRange(
        long inFrame, long outFrame, out DateTime? waitFor)
    {
        waitFor = null;

        List<Placed> touched = _placed
            .Where(p => p.EndFrame > inFrame && p.StartFrame < outFrame)
            .OrderBy(p => p.StartFrame)
            .ToList();

        List<Placed> finished = touched.Where(p => !p.Pending).ToList();

        // Every part of the range has a master, closed or not. Otherwise proxies throughout.
        bool masters = touched.Count > 0 && touched.All(p => p.Clip.MasterPath is not null);

        var parts = new List<RangePart>();

        if (masters)
        {
            foreach (IGrouping<string?, Placed> recording in touched
                         .GroupBy(p => p.Folder, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g.Min(p => p.StartFrame)))
            {
                // A flat old recording, paired by name: its master is the proxy's own span.
                if (recording.Key is null || recording.Any(p => p.Clip.Masters is null))
                {
                    parts.AddRange(RangePlan.Parts(
                        recording.Where(p => !p.Pending).Select(p => (p.Clip.MasterPath!, p.StartFrame, p.Frames)).ToList(),
                        inFrame, outFrame));
                    continue;
                }

                IReadOnlyList<MasterSegment> laid = Store().MastersOf(recording.Key);

                parts.AddRange(RangePlan.FromMasters(
                    laid.Select(m => (m.Path, FrameOn(m.Starts),
                                      m.Open ? 0L : (long)Math.Round(m.Runs.TotalSeconds * _rate))).ToList(),
                    recording.Min(p => p.StartFrame), recording.Max(p => p.EndFrame),
                    inFrame, outFrame, out bool waits));

                if (waits) waitFor = laid.First(m => m.Open).Starts;
            }

            // Masters with a gap the proxies do not have - deleted by hand, say - are not cut
            // across. A frame or two short is the proxies' cuts landing on a keyframe, not a gap.
            long want = RangePlan.Parts(finished.Select(p => (p.Clip.Path, p.StartFrame, p.Frames)).ToList(),
                                        inFrame, outFrame).Sum(p => p.Frames);

            if (waitFor is null && parts.Sum(p => p.Frames) + 2 < want)
            {
                masters = false;
                parts.Clear();
            }
        }

        if (!masters)
            parts.AddRange(RangePlan.Parts(
                finished.Select(p => (p.Clip.Path, p.StartFrame, p.Frames)).ToList(), inFrame, outFrame));

        string source = parts.Count > 0 ? parts[0].Path : ".mp4";

        return (parts, System.IO.Path.GetExtension(source).TrimStart('.'), masters);
    }

    /// <summary>
    /// An export waiting for the master it needs to close: what to call it, what was marked, and
    /// when the master began, for the countdown. Null when nothing is waiting.
    /// </summary>
    private (string Name, string Metadata, long In, long Out, DateTime MasterStarted)? _waitingExport;

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        // Pressed again while waiting: the wait is called off.
        if (_waitingExport is { } waiting)
        {
            _waitingExport = null;
            HideExporting();
            ExportButton.Content = "Export";
            StoreText.Text = $"Export of {waiting.Name} called off.";

            ActivityLog.Shared.Info(LogSource.App,
                $"EXPORT  {waiting.Name} called off while waiting for its master.",
                @event: "liveedit.exportcancelled");

            ShowPosition();
            return;
        }

        if (_markIn is not { } inFrame || _markOut is not { } outFrame || outFrame <= inFrame)
            return;

        (IReadOnlyList<RangePart> parts, string extension, bool masters) =
            PlanMarked(inFrame, outFrame, out DateTime? waitFor, out _, out string? mixed, out _);

        if (mixed is not null)
        {
            StoreText.Text = mixed;
            return;
        }

        if (parts.Count == 0 && waitFor is null)
        {
            StoreText.Text = "The marked range covers no finished media - a segment still being "
                           + "recorded cannot be exported until the recorder closes it.";
            return;
        }

        if (Ffmpeg.Locate(_settings.FfmpegPath) is null)
        {
            StoreText.Text = "ffmpeg was not found, so a range cannot be cut.";
            return;
        }

        // Waiting for a master, the dialog is shown the range as it will be cut once it closes.
        if (waitFor is not null) extension = RecordingProfile.HighRes.Extension;

        var dialog = new ExportDialog(
            RangePlan.SuggestName(RecordingName(), new Timecode(inFrame, _rate)),
            extension,
            new Timecode(inFrame, _rate), new Timecode(outFrame, _rate),
            _rate, waitFor is null ? parts : new[] { new RangePart("the master being recorded", 0, outFrame - inFrame) },
            ExportFolderFor(waitFor is null ? parts : []))
        {
            Owner = this,
        };

        if (dialog.ShowDialog() != true) return;

        if (waitFor is { } started)
        {
            _waitingExport = (dialog.ExportName, dialog.Metadata, inFrame, outFrame, started);

            ActivityLog.Shared.Info(LogSource.App,
                $"EXPORT  {dialog.ExportName} waits for the master being recorded to close, " +
                $"about {MasterCountdown(started)} from now, and will then be cut from it.",
                @event: "liveedit.exportwaiting");

            ShowWaitingExport();
            return;
        }

        RunExport(dialog.ExportName, dialog.Metadata, inFrame, outFrame);
    }

    /// <summary>How long until a master that began at <paramref name="started"/> is due to close.</summary>
    private static string MasterCountdown(DateTime started)
    {
        TimeSpan left = started.AddSeconds(RecordingProfile.MasterSegmentSeconds) - DateTime.Now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;

        return $"{(int)left.TotalMinutes}:{left.Seconds:00}";
    }

    /// <summary>The button and the banner while an export waits for its master: a countdown, and a way out.</summary>
    private void ShowWaitingExport(bool banner = true)
    {
        if (_waitingExport is not { } waiting) return;

        string countdown = MasterCountdown(waiting.MasterStarted);

        ExportButton.Content = $"Waiting for master, {countdown}";
        ExportButton.ToolTip = "The range reaches into the master still being recorded. It is cut from "
                             + "the master as soon as the recorder closes it. Press to call it off.";
        ExportButton.IsEnabled = true;

        if (banner) ShowExporting(waiting.Name, $"waiting for the master to close, {countdown}");
    }

    /// <summary>
    /// On the store's two-second watch: an export waiting for its master starts once the master
    /// has closed and the store has read it.
    /// </summary>
    private void TryWaitingExport()
    {
        if (_waitingExport is not { } waiting || _listing) return;

        PlanMarked(waiting.In, waiting.Out, out DateTime? still, out _, out _, out _);

        if (still is not null)
        {
            ShowWaitingExport();
            return;
        }

        _waitingExport = null;
        ExportButton.Content = "Export";

        RunExport(waiting.Name, waiting.Metadata, waiting.In, waiting.Out);
    }

    /// <summary>Cuts a range that has everything it needs on disk, planned afresh now.</summary>
    private void RunExport(string name, string metadata, long inFrame, long outFrame)
    {
        (IReadOnlyList<RangePart> parts, string extension, bool masters) =
            PlanMarked(inFrame, outFrame, out _, out IReadOnlyList<int> runStarts, out string? mixed,
                       out IReadOnlyList<ExportSegment>? timeline);

        if (parts.Count == 0 || Ffmpeg.Locate(_settings.FfmpegPath) is not { } ffmpeg)
        {
            HideExporting();
            StoreText.Text = mixed ?? $"Export of {name} could not start: the range covers no finished media.";
            return;
        }

        string folder = ExportFolderFor(parts);
        int rate = _rate;

        ActivityLog.Shared.Info(LogSource.App,
            $"EXPORT  {name}.{extension} into {folder}, from {new Timecode(inFrame, rate)} to "
          + $"{new Timecode(outFrame, rate)}, {parts.Count} segment"
          + $"{(parts.Count == 1 ? "" : "s")}, from the {(masters ? "masters" : "proxies")}{(runStarts.Count > 0 ? $", in {runStarts.Count + 1} runs - the recording jumps at a deleted scene inside the range" : "")}{(timeline is not null ? $" - with the ingest media in it, as the timeline plays it: {timeline.Count(s => s.IsMedia)} piece(s) of media, rendered" : "")}.",
            @event: "liveedit.export",
            detail: metadata.Length > 0 ? metadata : null);

        // The cut itself. Long on a long range, so it runs off the dispatcher, and the button goes
        // dead meanwhile rather than letting a second cut of the same name start behind the first.
        ExportButton.IsEnabled = false;

        // Shown on the Ingest tab, and switched to it now rather than when it finishes: an
        // operator who pressed Export should be looking at the thing being made, not at a
        // timeline that gives no sign anything is happening.
        ShowExporting($"{name}.{extension}", "starting", 0);

        if (!_showingIngest) Tab_Changed(IngestTab, new RoutedEventArgs());

        var cancel = new CancellationTokenSource();
        _exportCancel = cancel;
        _exportStarted = DateTime.Now;
        int progressQueued = 0;

        // Off the dispatcher, so it hops back before touching the banner - at most one update queued
        // at a time, ffmpeg says how far it is twice a second.
        void Progress(ExportProgress p)
        {
            if (Interlocked.Exchange(ref progressQueued, 1) == 1) return;

            Dispatcher.BeginInvoke(() =>
            {
                Volatile.Write(ref progressQueued, 0);
                if (!_closed && _exporting) ShowExporting($"{name}.{extension}", p.Stage, p.Fraction);
            });
        }

        // With ingest media in the range, the timeline rendered as it plays; the recording alone, cut.
        Task.Run(() => timeline is not null
                     ? TimelineExport.Write(ffmpeg, folder, name, metadata, timeline, rate, masters, Progress, cancel.Token)
                     : RangeExport.Write(ffmpeg, folder, name, metadata, parts, rate, extension,
                                         progress: Progress, cancel: cancel.Token, runStarts: runStarts))
            .ContinueWith(t =>
            {
                _exportCancel = null;
                bool cancelledHere = cancel.IsCancellationRequested;
                cancel.Dispose();

                ExportResult result = t.IsFaulted
                    ? new ExportResult(false, "", t.Exception?.GetBaseException().Message ?? "failed")
                    : t.Result;

                // Called off by closing the window: said in the log, and the closed window left alone.
                if (_closed)
                {
                    ActivityLog.Shared.Warn(LogSource.App,
                        $"EXPORT  {name}.{extension} was called off: Live Edit was closed while it was being cut.",
                        @event: "liveedit.exportcancelled");
                    return;
                }

                ExportButton.IsEnabled = true;
                HideExporting();

                if (!result.Ok)
                {
                    if (cancelledHere)
                    {
                        StoreText.Text = $"Export of {name} cancelled; nothing was left behind.";
                        ActivityLog.Shared.Info(LogSource.App, $"EXPORT  {name}.{extension} cancelled by the operator.",
                                                @event: "liveedit.exportcancelled");
                    }
                    else
                    {
                        StoreText.Text = $"Export failed: {result.Problem}";
                        ActivityLog.Shared.Warn(LogSource.App,
                            $"EXPORT failed: {result.Problem}", @event: "liveedit.exportfailed");
                    }

                    if (_showingIngest) LoadIngest();
                    return;
                }

                TimeSpan took = DateTime.Now - _exportStarted;

                ActivityLog.Shared.Ok(LogSource.App,
                    $"EXPORT wrote {System.IO.Path.GetFileName(result.Path)} and its low-res copy in {took.TotalSeconds:F0} s." +
                    (result.Problem.Length > 0 ? $" {result.Problem}" : ""),
                    @event: "liveedit.exported", file: result.Path);

                // Show them the thing they just made: the recording's folder, open.
                if (!_showingIngest) Tab_Changed(IngestTab, new RoutedEventArgs());
                OpenIngestFolderAt(folder, select: IngestLibrary.LowPathFor(result.Path));

                StoreText.Text = $"Exported {System.IO.Path.GetFileName(result.Path)} in {took.TotalSeconds:F0} s." +
                                 (result.Problem.Length > 0 ? $" {result.Problem}" : "");

            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>When the export running now began, for the time left.</summary>
    private DateTime _exportStarted;

    /// <summary>
    /// The recording's folder on the ingest media path that a range goes into: the recording its
    /// first segment belongs to, by the folder it was recorded in, or the timeline's recording.
    /// </summary>
    private string ExportFolderFor(IReadOnlyList<RangePart> parts)
    {
        string? recording = parts.Count > 0
            ? System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(parts[0].Path))
            : null;

        if (recording is null || RecordingSequence.FolderStartedAt(recording) is null) recording = RecordingName();

        return IngestLibrary.FolderFor(IngestLibrary.RootFor(_settings), recording);
    }

    private void ExportCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_waitingExport is not null)
        {
            Export_Click(sender, e);
            return;
        }

        if (_exportCancel is { } cancel)
        {
            ExportBusyStage.Text = "cancelling...";
            ExportCancelButton.IsEnabled = false;
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>True while an export is being written, so the panel does not contradict itself.</summary>
    private bool _exporting;

    /// <summary>Calls off the export being cut, if one is. Null when none is running.</summary>
    private CancellationTokenSource? _exportCancel;

    /// <summary>The window has closed: work finishing in the background leaves it alone.</summary>
    private bool _closed;

    /// <summary>
    /// Puts the Ingest panel into its working state: which part is running, how far through the
    /// whole export it is, and roughly how long is left. With no fraction - waiting for a master -
    /// the bar runs without claiming one.
    /// </summary>
    private void ShowExporting(string name, string stage, double? fraction = null)
    {
        _exporting = true;

        ExportBusyName.Text = name;
        ExportBusy.Visibility = Visibility.Visible;
        ExportCancelButton.IsEnabled = true;

        if (fraction is { } f)
        {
            ExportBusyBar.IsIndeterminate = false;
            ExportBusyBar.Value = f;

            TimeSpan spent = DateTime.Now - _exportStarted;
            string left = f > 0.05 && f < 1
                ? $"  -  about {Math.Max(1, (int)(spent.TotalSeconds * (1 - f) / f))} s left"
                : "";

            ExportBusyPercent.Text = $"{f * 100:F0}%";
            ExportBusyStage.Text = stage + left;
        }
        else
        {
            ExportBusyBar.IsIndeterminate = true;
            ExportBusyPercent.Text = "";
            ExportBusyStage.Text = stage;
        }

        IngestEmptyText.Visibility = Visibility.Collapsed;

        StoreText.Text = fraction is { } done ? $"{name} - {stage} {done * 100:F0}%" : $"{name} - {stage}";
    }

    private void HideExporting()
    {
        _exporting = false;
        ExportBusy.Visibility = Visibility.Collapsed;
        ExportBusyBar.IsIndeterminate = false;
        ExportBusyBar.Value = 0;
    }

    /// <summary>
    /// What to call the recording a range came out of: its folder, which is named for the moment
    /// the recorder rolled.
    /// </summary>
    private string RecordingName()
    {
        string? folder = _placed.Count > 0
            ? System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(_placed[0].Clip.Path))
            : null;

        return string.IsNullOrEmpty(folder) ? _day.ToString("yyyy-MM-dd") : folder;
    }

    // ------------------------------------------------------------------ bookmarks

    /// <summary>
    /// The day's edit and censor points. One book per day, read when the ruler moves to it.
    /// </summary>
    private BookmarkBook _bookmarks = new();

    private void LoadBookmarks()
    {
        _bookmarks = BookmarkBook.Load(BookmarkBook.PathFor(_day));

        if (_bookmarks.Count > 0)
            ActivityLog.Shared.Info(LogSource.App,
                $"Live Edit read {_bookmarks.Count} bookmark(s) for {_day:yyyy-MM-dd}.",
                @event: "liveedit.bookmarks");
    }

    private void SaveBookmarks()
    {
        if (!_bookmarks.Save(BookmarkBook.PathFor(_day)))
            StoreText.Text = "The bookmarks could not be written to disk.";
    }

    private void Bookmark_Click(object sender, RoutedEventArgs e) => EditBookmark();

    /// <summary>
    /// Puts a bookmark on the playhead, or opens the one already there.
    ///
    /// "Already there" is judged with the same tolerance the eye uses - within a few pixels of
    /// the current zoom - because the playhead is never on the exact frame a mark was set from
    /// across a day-wide ruler, and a strict match would mean pressing B beside a bookmark
    /// silently made a second one a pixel away from the first.
    ///
    /// That is the opposite of the choice made for the in/out marks, and deliberately: in and out
    /// are set from the playhead and re-pressed from the same place, so exactness there is what
    /// makes the toggle unambiguous. A bookmark is also something you go back to by eye.
    /// </summary>
    /// <summary>
    /// Opens the day's bookmarks: all of them, with the fields to add and amend.
    ///
    /// The window works on the book directly, so what comes back is only whether anything
    /// changed and whether the operator asked to be taken somewhere.
    /// </summary>
    private void EditBookmark()
    {
        int before = _bookmarks.Count;

        var dialog = new BookmarkDialog(_bookmarks, _rate, _dayFrames, _at, _day)
        {
            Owner = this,
        };

        dialog.ShowDialog();

        if (dialog.Changed)
        {
            SaveBookmarks();

            ActivityLog.Shared.Info(LogSource.App,
                $"BOOKMARKS changed in Live Edit - {_bookmarks.Count} now on " +
                $"{_day:yyyy-MM-dd} (was {before}).",
                @event: "liveedit.bookmark",
                detail: string.Join("\n", _bookmarks.All.Select(
                    m => $"{new Timecode(m.Frame, _rate)}  {m.Label}")));

            Draw();
        }

        if (dialog.GoTo is { } frame)
        {
            Pause();
            Seek(frame);
        }
    }

    /// <summary>
    /// How many frames one pixel of the timeline is worth, at least one.
    ///
    /// The conversion between what the operator can see and what the timeline counts in, which is
    /// what every "did they mean this one" question here reduces to.
    /// </summary>
    private long FramesPerPixel()
    {
        double width = TrackCanvas.ActualWidth;

        return width <= 1 ? 1 : Math.Max(1, (long)Math.Round(ViewSpan / width));
    }

    /// <summary>
    /// The bookmarks in the window: an amber line each, named where there is room to name them.
    ///
    /// Amber because the two colours already on this timeline mean something that must not be
    /// confused with an editorial note - green is the in/out range an export is cut from, red is
    /// where the transmitter actually is.
    ///
    /// The note is written beside the line once the zoom is close enough that lines are not on
    /// top of each other (and in the EDL log at every zoom), because at a day-wide view
    /// thirty censor points are thirty lines three pixels apart and any label would be a smear -
    /// but the operator still needs to be able to ask which one is which.
    /// </summary>
    private void DrawBookmarks(double width, long start, long span, double height)
    {
        // Labels once a pixel is worth less than a second, which is the "sufficiently zoomed in"
        // part. Zoom alone is not enough though: two censor points four seconds apart are four
        // pixels apart at that threshold, and their notes would print over each other into an
        // unreadable smear. So a label is also only drawn where the last one has finished, and
        // the rest are reachable on hover. Zooming in further spreads them out and they appear.
        bool named = span / Math.Max(1.0, width) < _rate;

        var amber = Brush("Warn");

        // Every visible bookmark's position worked out first, because a label's width has to be
        // decided from the room between it and the <i>next</i> one - which cannot be known while
        // drawing them one at a time. That is what was wrong before: each label was measured at
        // its natural width and simply skipped if it collided, so two close bookmarks showed one
        // label and a gap, and a long note next to a short one still ran over it.
        List<(Bookmark Mark, double X)> visible = _bookmarks
            .Between(start, start + span)
            .Select(m => (Mark: m, X: TimelineZoom.XOf(m.Frame, start, span, width)))
            .Where(p => p.X is not null)
            .Select(p => (p.Mark, X: p.X!.Value))
            .OrderBy(p => p.X)
            .ToList();

        // Two rows to write on, alternating, so a pair closer together than one label is wide
        // can still both be read. The row a label goes on is decided by whether the one before
        // it on that row has finished.
        double[] rowRight = { double.NegativeInfinity, double.NegativeInfinity };
        double[] rowTop = { 42, 55 };

        for (int i = 0; i < visible.Count; i++)
        {
            (Bookmark mark, double x) = visible[i];

            TrackCanvas.Children.Add(new Rectangle
            {
                Width = 2,
                Height = height,
                Fill = amber,
                Margin = new Thickness(x, 0, 0, 0),
            });

            if (!named) continue;

            // The first row whose last label has ended before this one starts. Neither free
            // means there is genuinely no room, and the note is left off rather than
            // being printed over a neighbour.
            int row = x >= rowRight[0] ? 0 : x >= rowRight[1] ? 1 : -1;

            if (row < 0) continue;

            // How much room there is before the next bookmark that will want the same row -
            // which is the next-but-one when both rows are in use. The label is capped to that,
            // so a long note beside a close neighbour is truncated with an ellipsis instead of
            // running across it.
            double nextOnThisRow = double.PositiveInfinity;

            for (int j = i + 1; j < visible.Count; j++)
            {
                // A following bookmark will take row 0 if it can, so the one that will collide
                // with this row is the first one far enough right to land here again.
                if (j - i > 2) break;

                if ((j - i) % 2 == 1 && row == 0) continue;

                nextOnThisRow = visible[j].X;
                break;
            }

            double room = Math.Min(nextOnThisRow - x - 8, width - x - 8);

            // Below this there is no room for even a few characters, so nothing is written.
            if (room < 26) continue;

            double cap = Math.Min(170, room);

            var label = new TextBlock
            {
                Text = mark.Label,
                Foreground = amber,
                FontSize = 9.5,
                FontFamily = Mono,
                MaxWidth = cap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            label.Measure(new Size(cap, double.PositiveInfinity));

            double text = Math.Min(cap, label.DesiredSize.Width);

            Canvas.SetLeft(label, x + 5);
            Canvas.SetTop(label, rowTop[row]);
            TrackCanvas.Children.Add(label);

            rowRight[row] = x + 5 + text + 6;
        }
    }

    /// <summary>
    /// Where frames were lost, marked in black.
    ///
    /// Black because the other three colours on this timeline are taken and each means something
    /// an operator acts on — green is the range an export is cut from, amber is an editorial
    /// note, red is where the transmitter is. A loss is none of those: it is a fact about the
    /// material, and black against a dark timeline reads as an absence rather than as a thing to
    /// do something about.
    ///
    /// Two kinds, drawn the same but labelled apart: frames the encoder never wrote, which is a
    /// hole in the recording, and frames the transmitter repeated or skipped, which is not. The
    /// tooltip says which, because "there is a drop here" is only half an answer.
    /// </summary>
    private void DrawDrops(double width, long start, long span, double height)
    {
        // Every day this ruler reaches into, so a drop after midnight on a recording that ran on
        // past it is marked where it happened.
        IEnumerable<DropMark> drops = Enumerable.Range(0, (int)((_dayFrames - 1) / _oneDay) + 1)
            .SelectMany(d => DropMarks.Shared.On(_day.AddDays(d)));

        // One mark to a pixel. A bad feed can drop thousands of frames in a minute, and at a wide
        // zoom they all land on the same few pixels: two rectangles each, every redraw, for marks
        // drawn on top of one another.
        var marked = new HashSet<int>();

        foreach (DropMark drop in drops)
        {
            long frame = FrameOn(drop.At);

            if (frame < start || frame > start + span) continue;

            if (TimelineZoom.XOf(frame, start, span, width) is not { } x) continue;

            if (!marked.Add((int)x)) continue;

            // Drawn from the foot upwards rather than the full height, so a loss cannot be
            // mistaken for a bookmark at a glance and does not hide the picture behind it.
            TrackCanvas.Children.Add(new Rectangle
            {
                Width = 2,
                Height = Math.Max(8, height / 3),
                Fill = Brushes.Black,
                Margin = new Thickness(x, height - Math.Max(8, height / 3), 0, 0),
            });
        }
    }

    // ------------------------------------------------- the monitor for the selected file

    /// <summary>What the small monitor is showing, so a failure can name it and offer to bin it.</summary>
    private string? _monitoring;

    private bool _monitorPlaying;

    /// <summary>
    /// Shows a file in the small monitor beside the lists.
    ///
    /// Separate from <see cref="Player"/> on purpose. The big screen follows the timeline, and
    /// loading a list selection into it used to move the playhead - so checking whether a file
    /// was the right one cost the operator the position they had lined up. Nothing here touches
    /// the day, the playhead or the marks.
    /// </summary>
    /// <param name="actual">
    /// The file this preview stands for, when they differ — an export is played through the small
    /// copy beside it, but Delete and the log must name the export itself and not its stand-in.
    /// </param>
    private void ShowInMonitor(string path, string caption, string? actual = null)
    {
        StopMonitor();

        _activeAt = DateTime.UtcNow;

        _monitoring = actual ?? path;

        MonitorText.Text = caption;
        MonitorDeleteButton.Visibility = Visibility.Collapsed;
        MonitorPlaceholder.Text = "opening...";
        MonitorPlaceholder.Visibility = Visibility.Visible;

        MonitorPlayButton.IsEnabled = MonitorStopButton.IsEnabled = false;

        try
        {
            // Asked again when a copy of it has been made, unless something else is there by then.
            string? shown = _monitoring;

            if (MonitorPathOf(path, () => { if (_monitoring == shown) ShowInMonitor(path, caption, actual); }) is not { } playable)
                return;

            Monitor.Source = new Uri(playable);

            // Paused on the first frame rather than playing: a list selection is a question
            // about what a file is, and audio starting unbidden over a studio monitor is its
            // own kind of problem.
            Monitor.Play();
            Monitor.Pause();
        }
        catch (UriFormatException)
        {
            MonitorFailed($"{System.IO.Path.GetFileName(path)} is not a path this can open.");
        }
    }

    private void StopMonitor()
    {
        _monitorPlaying = false;
        _monitorTick.Stop();
        _monitorDragging = false;

        try
        {
            Monitor.Stop();
            Monitor.Close();
        }
        catch (InvalidOperationException) { }

        Monitor.Source = null;
        MonitorPlayButton.Content = "▶";

        _monitorLength = 0;
        MonitorSeek.IsEnabled = false;
        SetMonitorSeek(0);
        ShowMonitorTime();
    }

    private void Monitor_Opened(object sender, RoutedEventArgs e)
    {
        MonitorPlaceholder.Visibility = Visibility.Collapsed;
        MonitorDeleteButton.Visibility = Visibility.Collapsed;
        MonitorPlayButton.IsEnabled = MonitorStopButton.IsEnabled = true;

        // The seek bar can only be set up once the length is known, which is here. A file whose
        // duration cannot be read - a growing segment, an odd container - leaves the bar
        // disabled rather than showing a scale that means nothing.
        double seconds = Monitor.NaturalDuration.HasTimeSpan
            ? Monitor.NaturalDuration.TimeSpan.TotalSeconds
            : 0;

        _monitorLength = seconds;

        MonitorSeek.IsEnabled = seconds > 0;
        MonitorSeek.Maximum = seconds > 0 ? seconds : 1;

        SetMonitorSeek(Monitor.Position.TotalSeconds);
        ShowMonitorTime();

        _monitorTick.Start();
    }

    /// <summary>
    /// Moves the seek bar while the preview plays.
    ///
    /// Four times a second, not every frame: this is a position readout on a thumbnail, and the
    /// dispatcher has a 25 ms timeline loop and a live preview to serve. Nothing here is
    /// measured against it.
    /// </summary>
    private readonly DispatcherTimer _monitorTick =
        new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };

    private double _monitorLength;

    /// <summary>True while the operator has hold of the thumb, or while we are moving it.</summary>
    private bool _monitorDragging;
    private bool _settingMonitorSeek;

    private void OnMonitorTick()
    {
        if (Monitor.Source is null) { _monitorTick.Stop(); return; }

        // Not while it is being dragged: writing the player's position into the thumb the
        // operator is holding fights them for it.
        if (_monitorDragging) return;

        SetMonitorSeek(Monitor.Position.TotalSeconds);
        ShowMonitorTime();
    }

    /// <summary>
    /// Writes a position into the bar without that being read back as a seek request.
    ///
    /// ValueChanged fires whoever moved it, so without this flag every tick would look like the
    /// operator asking to seek and the player would be re-seeked to where it already was, four
    /// times a second.
    /// </summary>
    private void SetMonitorSeek(double seconds)
    {
        _settingMonitorSeek = true;
        MonitorSeek.Value = Math.Clamp(seconds, 0, MonitorSeek.Maximum);
        _settingMonitorSeek = false;
    }

    private void MonitorSeek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingMonitorSeek || Monitor.Source is null) return;

        // Applied as it moves, so dragging scrubs rather than jumping only on release -
        // ScrubbingEnabled is on, so the picture follows the thumb.
        Monitor.Position = TimeSpan.FromSeconds(e.NewValue);

        ShowMonitorTime();
    }

    private void MonitorSeek_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
        _monitorDragging = true;

    private void MonitorSeek_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _monitorDragging = false;

        if (Monitor.Source is not null) Monitor.Position = TimeSpan.FromSeconds(MonitorSeek.Value);
    }

    private void ShowMonitorTime()
    {
        if (Monitor.Source is null || _monitorLength <= 0)
        {
            MonitorTimeText.Text = "--:-- / --:--";
            return;
        }

        MonitorTimeText.Text = $"{Clock(Monitor.Position.TotalSeconds)} / {Clock(_monitorLength)}";

        static string Clock(double seconds) =>
            TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss");
    }

    private void Monitor_Ended(object sender, RoutedEventArgs e)
    {
        _monitorPlaying = false;
        MonitorPlayButton.Content = "▶";

        Monitor.Position = TimeSpan.Zero;
        Monitor.Pause();
    }

    /// <summary>
    /// A file that will not open. This is the one case on this panel worth an action, because the
    /// usual reason is a recording that was cut off - an ffmpeg killed, a disk filled, a machine
    /// restarted mid-segment - which leaves a file with no index that will never play.
    /// </summary>
    private void Monitor_Failed(object sender, ExceptionRoutedEventArgs e) =>
        MonitorFailed(e.ErrorException?.Message ?? "the file could not be opened");

    private void MonitorFailed(string why)
    {
        _monitorPlaying = false;
        MonitorPlayButton.IsEnabled = MonitorStopButton.IsEnabled = false;

        MonitorPlaceholder.Text = _monitoring is { } path
            ? $"{System.IO.Path.GetFileName(path)} will not play.\n\n{why}"
            : why;

        MonitorPlaceholder.Visibility = Visibility.Visible;

        // Offered only for a file that actually failed. A delete button standing beside every
        // clip in a running plant's store is an accident waiting to be clicked.
        MonitorDeleteButton.Visibility = _monitoring is not null ? Visibility.Visible : Visibility.Collapsed;

        ActivityLog.Shared.Warn(LogSource.App,
            $"Live Edit could not open {System.IO.Path.GetFileName(_monitoring ?? "a file")}: {why}",
            @event: "liveedit.unreadable", file: _monitoring);
    }

    private void MonitorPlay_Click(object sender, RoutedEventArgs e)
    {
        if (Monitor.Source is null) return;

        if (_monitorPlaying)
        {
            Monitor.Pause();
            _monitorPlaying = false;
            MonitorPlayButton.Content = "▶";
        }
        else
        {
            Monitor.Play();
            _monitorPlaying = true;
            MonitorPlayButton.Content = "II";
        }
    }

    private void MonitorStop_Click(object sender, RoutedEventArgs e)
    {
        if (Monitor.Source is null) return;

        Monitor.Pause();
        Monitor.Position = TimeSpan.Zero;

        _monitorPlaying = false;
        MonitorPlayButton.Content = "▶";
    }

    /// <summary>
    /// Deletes a file that will not open, once the operator has said so twice over.
    ///
    /// <b>Guarded harder than it looks.</b> This deletes real media off a plant's disk, and the
    /// window it is offered from sits beside a running recording. So: it is only ever offered for
    /// a file that actually failed to open, it refuses a segment the recorder still has open -
    /// which is exactly what the newest file looks like, unreadable because its index is not
    /// written yet - and it names the file and its size in the question rather than asking
    /// "are you sure".
    ///
    /// The master beside it goes too when there is one. A proxy deleted on its own would leave a
    /// master with nothing to find it by, which is worse than either outcome.
    /// </summary>
    private void MonitorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_monitoring is not { } path) return;

        // The one that is still being written is unreadable for a good reason and will play
        // perfectly once the recorder closes it. Deleting it would destroy live media.
        if (Pending(path))
        {
            MessageBox.Show(this,
                $"{System.IO.Path.GetFileName(path)} is still being recorded.\n\n" +
                "It cannot be read yet because ffmpeg writes the index last, and it will play " +
                "normally once the segment closes. Nothing has been deleted.",
                "Still recording", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Everything that belongs to this one piece of media.
        //
        // A file in the store is a proxy with a master beside it. An export is a .mov with an
        // H.264 preview copy and a .json of its metadata beside it. Deleting only the one that
        // failed to open would leave the rest behind - the Ingest list reads the folder, so a
        // sidecar and a preview with no media would keep showing up as a broken row that could
        // not be cleared, and the operator would have to go to Explorer to finish the job.
        List<string> victims = Companions(path);

        long bytes = victims.Sum(Size);

        string question =
            "Delete this from the disk?\n\n" +
            string.Join("\n", victims) +
            $"\n\n{bytes / (double)(1L << 20):F0} MB in total, " +
            $"{victims.Count} file{(victims.Count == 1 ? "" : "s")}.\n\n" +
            "This cannot be undone.";

        if (MessageBox.Show(this, question, "Delete unreadable file",
                            MessageBoxButton.YesNo, MessageBoxImage.Warning,
                            MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        StopMonitor();

        var gone = new List<string>();
        string? failed = null;

        foreach (string victim in victims)
        {
            try
            {
                if (File.Exists(victim)) File.Delete(victim);
                gone.Add(victim);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = ex.Message;
                break;
            }
        }

        if (failed is not null)
        {
            StoreText.Text = $"Could not delete: {failed}";

            ActivityLog.Shared.Warn(LogSource.App,
                $"Live Edit failed to delete {System.IO.Path.GetFileName(path)}: {failed}",
                @event: "liveedit.deletefailed", file: path);
        }
        else
        {
            StoreText.Text = $"Deleted {System.IO.Path.GetFileName(path)}.";

            ActivityLog.Shared.Ok(LogSource.App,
                $"DELETE removed {gone.Count} unreadable file(s), " +
                $"{bytes / (double)(1L << 20):F0} MB: {System.IO.Path.GetFileName(path)}.",
                @event: "liveedit.deleted", file: path,
                detail: string.Join("\n", gone));
        }

        _monitoring = null;
        MonitorText.Text = "";
        MonitorDeleteButton.Visibility = Visibility.Collapsed;
        MonitorPlaceholder.Text = "select a file to preview it";

        // The lists and the timeline both held that file.
        if (_showingIngest) LoadIngest(); else LoadClips();
    }

    /// <summary>True while the recorder still has this file open.</summary>
    private bool Pending(string path) =>
        _placed.Any(p => p.Pending &&
                         string.Equals(p.Clip.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The master that goes with a proxy when it is deleted: only one holding nothing but this
    /// proxy's picture, as every master did when both were cut alike. A master is five minutes
    /// now, so deleting it with one unreadable proxy would take the minutes around it as well;
    /// it stays, and goes when the storage limit takes it with all the proxies it holds.
    /// </summary>
    private string? MasterOf(string path)
    {
        if (_placed.FirstOrDefault(p => string.Equals(p.Clip.Path, path, StringComparison.OrdinalIgnoreCase))?.Clip
            is not { MasterPath: { } master } clip)
            return null;

        if (clip.Masters is null) return master;

        bool shared = _placed.Any(p =>
            !string.Equals(p.Clip.Path, path, StringComparison.OrdinalIgnoreCase) &&
            p.Clip.Masters?.Any(m => string.Equals(m.Path, master, StringComparison.OrdinalIgnoreCase)) == true);

        return clip.Masters.Count == 1 && !shared ? master : null;
    }

    /// <summary>
    /// Every file that belongs to one piece of media: the media itself first, then whatever was
    /// written beside it.
    ///
    /// Only files that exist, so the caller's count and total are the truth rather than a list
    /// of things it intends to try.
    /// </summary>
    private List<string> Companions(string path)
    {
        var all = new List<string> { path };

        // A capture proxy's master.
        if (MasterOf(path) is { } master) all.Add(master);

        // Ingest media, listed by its low-res: the high-res beside it and its sidecar.
        if (IngestLibrary.MasterFor(path) is { } high)
        {
            all.Add(high);
            all.Add(System.IO.Path.ChangeExtension(high, ".json"));
        }

        // An export's playable copy and its metadata. Named by convention beside the export, so
        // they are found whether or not this window listed them.
        all.Add(System.IO.Path.ChangeExtension(path, ".json"));

        all.Add(System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(path) ?? "",
            System.IO.Path.GetFileNameWithoutExtension(path) + RangeExport.PreviewSuffix));

        return all
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .ToList();
    }

    private static long Size(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }
}
