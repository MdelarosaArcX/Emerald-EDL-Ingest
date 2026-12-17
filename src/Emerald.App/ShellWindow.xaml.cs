using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emerald.Core;
using Emerald.Deltacast;
using Emerald.Edl;
using Emerald.Ingest;
using Emerald.LiveEdit;
using Emerald.Media;
using Emerald.Video;

namespace Emerald.App;

/// <summary>
/// The Emerald IP capture deck: the store on the left, the receiver on the right.
///
/// The stage plays back what has already been captured while the deck down the side shows
/// the receiver live and records it — which is why both halves live in one window rather
/// than two. EDL and Live Edit still open as windows in this process, so the shell preview
/// and the EDL recorder go on sharing one receiver through <see cref="RxLease"/>. Two
/// processes could not negotiate over hardware neither owns.
///
/// The recording configuration on the deck is the one the EDL records with: the settings
/// object is handed to <see cref="EdlWindow"/> and both assemble their recording through
/// <see cref="RecordingSetup"/>.
/// </summary>
public partial class ShellWindow : Window
{
    /// <summary>The design the layout is drawn at, before it is scaled to the monitor.</summary>
    private const double DesignWidth = 1060;
    private const double DesignHeight = 790;

    /// <summary>Rates the receiver is told to assume when it reports no standard of its own.</summary>
    private sealed record FpsOption(string Label, int Rate)
    {
        public override string ToString() => Label;
    }

    /// <summary>One tile in the clip strip. The thumbnail arrives later, hence the notification.</summary>
    private sealed class ClipItem : INotifyPropertyChanged
    {
        public required string Path { get; init; }
        public required string Display { get; init; }
        public required string Stamp { get; init; }
        public required string Details { get; init; }
        public required TimeSpan Duration { get; init; }

        /// <summary>How many sound tracks it has.</summary>
        public int Tracks { get; init; } = 1;

        private ImageSource? _thumbnail;

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly AppSettings _settings = App.Settings;
    private readonly RxPreview _preview = new();

    /// <summary>The picture of an IP stream before it is recorded.</summary>
    private readonly IpPreview _ipPreview = new();
    private readonly SdiCapture _capture = new();

    /// <summary>
    /// The meters and the speaker monitor. Fed by whichever of the preview and the recorder
    /// is holding the receiver, so the levels keep moving across the handover between them.
    /// </summary>
    private readonly AudioMonitor _audio = new();
    private readonly ObservableCollection<AudioPairRow> _audioPairs = new();

    /// <summary>The pair count last acted on, so the added tracks are renumbered when it moves.</summary>
    private int _pairsSeen = -1;

    /// <summary>
    /// The pair count as the record should see it: only once it has stopped moving.
    ///
    /// Two seconds, which is longer than any flicker caused by a pause in the audio and far
    /// shorter than the time it takes an operator to notice a language has gone.
    /// </summary>
    private readonly Settled<int> _pairsReported = new(TimeSpan.FromSeconds(2));

    /// <summary>The application's one clock. This window joins it; it never owns it.</summary>
    private readonly TimecodeService _timecode = TimecodeLink.Service;
    private readonly ObservableCollection<ClipItem> _clips = new();

    // The clock is redrawn a frame at a time; everything else needs looking at twice a
    // second at most, and doing both on one timer would either stutter the count or spend
    // the machine's afternoon re-reading the recorder's state.
    private readonly DispatcherTimer _clock = new(DispatcherPriority.Render)
        { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    // Long enough for the video renderer to have presented a frame. Pausing sooner than that
    // leaves the stage black, because a paused MediaElement shows only what it has already
    // played - which is also why cueing plays at all.
    private readonly DispatcherTimer _cue = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private IReadOnlyList<BoardInfo> _boards = Array.Empty<BoardInfo>();

    /// <summary>Suppresses field handlers while the UI is being populated programmatically.</summary>
    private bool _loading = true;

    private EdlWindow? _edl;
    private LiveEditWindow? _liveEdit;
    private IngestControllerWindow? _ingest;
    private PlaybackWindow? _playback;
    private MonitorWindow? _monitor;

    // Player
    private bool _playing;
    private bool _cueing;
    private TimeSpan _clipLength;
    private TimeSpan? _markIn, _markOut;
    private bool _syncingInfo;
    private bool _expanded;

    // Recorder
    private bool _recording;
    private DateTime _recordStartedUtc;

    /// <summary>When this recording rolled, local time, as its folder is named.</summary>
    private DateTime _recordRolledAt;

    /// <summary>
    /// This recording's folder name, kept from when it started for its ingest folder to be tidied
    /// when it stops. Not read back from PipelineState: that names the recording only once the
    /// receiver has said what it locked to, and a recording stopped without that left its empty
    /// ingest folder behind.
    /// </summary>
    private string? _recordFolder;
    private TimeSpan? _recordLimit;

    // Bumped whenever the strip is rebuilt, so thumbnails from a previous pass are dropped
    // rather than landing on tiles that are no longer the ones they were rendered for.
    private int _stripGeneration;

    private string _previewNote = "";

    // The monitor while the recorder owns the receiver: its frames, copied off the capture
    // thread and written into a bitmap of this window's own.
    private byte[]? _tapBuffer;
    private WriteableBitmap? _tapBitmap;

    public ShellWindow()
    {
        InitializeComponent();

        // Before the window is shown, so it opens centred on the size it will actually be.
        FitToScreen();

        _preview.Status += OnPreviewStatus;
        _preview.FrameReady += OnPreviewFrame;
        _preview.FormatChanged += OnPreviewFormat;
        _preview.Audio += _audio.Push;

        _ipPreview.Status += OnPreviewStatus;
        _ipPreview.FrameReady += OnPreviewFrame;
        _ipPreview.FormatChanged += OnPreviewFormat;
        _ipPreview.Audio += _audio.Push;

        _capture.Message += OnCaptureMessage;
        _capture.PreviewFrame += OnCapturePreviewFrame;

        // The same picture, for Live Edit's big screen. Its number is the frame being shown:
        // the count goes up only after the preview of that frame has been handed out.
        _capture.PreviewFrame += (bgra, width, height) =>
            RecordingPicture.Shared.Offer(bgra, width, height, _capture.FramesRecorded);

        _capture.Audio += _audio.Push;
        _capture.Finished += OnCaptureFinished;
        _capture.FormatDetected += OnCaptureFormat;
        _capture.Rolled += OnCaptureRolled;
        _capture.EncoderReplaced += OnEncoderReplaced;

        // Armed and disarmed on the playback deck, acted on here - this is the side that
        // holds the receiver and therefore the only side that can open a delay line.
        TidalLock.Shared.Changed += OnTidalLockChanged;
        LiveAir.Shared.Changed += OnLiveAirChanged;

        ClipStrip.ItemsSource = _clips;
        AudioTrackRows.ItemsSource = _audioPairs;
        CaptureAudioList.ItemsSource = _captureAudio;

        FpsCombo.ItemsSource = new[]
        {
            new FpsOption("24", 24),
            new FpsOption("25 DVB-T", 25),
            new FpsOption("30", 30),
            new FpsOption("50", 50),
            new FpsOption("60", 60),
        };

        VideoBitrateCombo.ItemsSource = RecordingProfile.ProxyBitrates;
        ProxyEncoderCombo.ItemsSource = RecordingProfile.ProxyEncoders;
        DelayReadyCombo.ItemsSource = DelayReadyChoices;
        DelayRamCombo.ItemsSource = DelayRamChoices;
        AudioBitrateCombo.ItemsSource = RecordingProfile.AudioBitrates;
        SampleRateCombo.ItemsSource = RecordingProfile.SampleRates;
        SegmentCombo.ItemsSource = RecordingProfile.SegmentLengths;
        HighLimitCombo.ItemsSource = StorageLimits;
        LowLimitCombo.ItemsSource = StorageLimits;

        _clock.Tick += OnClockTick;
        _tick.Tick += OnTick;
        _cue.Tick += OnCueTick;

        Loaded += ShellWindow_Loaded;
        Closing += ShellWindow_Closing;
        StateChanged += (_, _) => Volatile.Write(ref _minimised, WindowState == WindowState.Minimized);
    }

    // ------------------------------------------------------------------ startup

    private async void ShellWindow_Loaded(object sender, RoutedEventArgs e)
    {
        StorePaths paths = MediaLibrary.PathsFor(_settings);
        HighResBox.Text = paths.High;
        LowResBox.Text = paths.Low;
        DelayPathBox.Text = App.TidalLockRingFolder(_settings);
        RecordTitleBox.Text = RecordingSequence.PrefixOr(_settings.RecordingTitle);
        RecordDescriptionBox.Text = _settings.RecordingDescription;
        SetDurationBox.Text = _settings.RecordingDuration;

        HighLimitCombo.SelectedItem =
            StorageLimits.FirstOrDefault(o => o.Value == (_settings.HighResLimitGb ?? 0)) ?? StorageLimits[0];
        LowLimitCombo.SelectedItem =
            StorageLimits.FirstOrDefault(o => o.Value == (_settings.LowResLimitGb ?? 0)) ?? StorageLimits[0];

        InputBox.SelectedIndex = _settings.CaptureFromIp ? 1 : 0;
        IpUrlBox.Text = _settings.IpInputUrl;
        ApplyInputUi();

        LoadProfile();
        UpdateBreadcrumbs();
        UpdateRecordUi();
        RenumberCaptureAudio();
        ShowStorage();

        // The controls hold what was saved; from here on a change is the operator's. Nothing
        // used to clear this, so every handler that waits for it - the folders, the storage
        // limits, Delay ready - never acted on a change until Record was pressed.
        _loading = false;

        TimecodeLink.Connect(_settings);
        TimecodeLink.UrlChanged += OnTimecodeUrlChanged;
        ApiUrlBox.Text = TimecodeLink.Url;

        _clock.Start();
        _tick.Start();

        // Before the board scan, so the scan's own lines land on the panel rather than being
        // the first thing missing from it.
        StartCaptureLog();

        await ScanBoards();
        RefreshClips();
    }

    /// <summary>
    /// Opens at the largest whole-design fit the monitor allows, leaving the taskbar and the
    /// title bar their room. From there the window resizes freely: the Viewbox scales the
    /// design to fill it, so this only chooses where that starts.
    /// </summary>
    private void FitToScreen()
    {
        double chromeWidth = 2 * SystemParameters.ResizeFrameVerticalBorderWidth;
        double chromeHeight = SystemParameters.WindowCaptionHeight
                            + 2 * SystemParameters.ResizeFrameHorizontalBorderHeight;

        double availableWidth = SystemParameters.WorkArea.Width - chromeWidth - 40;
        double availableHeight = SystemParameters.WorkArea.Height - chromeHeight - 24;

        double scale = Math.Clamp(
            Math.Min(availableWidth / DesignWidth, availableHeight / DesignHeight), 1.0, 1.6);

        Width = Math.Round(DesignWidth * scale + chromeWidth);
        Height = Math.Round(DesignHeight * scale + chromeHeight);
    }

    private async Task ScanBoards()
    {
        bool wasLoading = _loading;
        _loading = true;

        RefreshButton.IsEnabled = false;
        ApiVersionText.Text = "scanning boards...";

        BoardScanResult scan = await BoardService.ScanAsync();
        _boards = scan.Boards;

        BoardBox.ItemsSource = _boards;

        ApiVersionText.Text = scan.Error is not null
            ? scan.Error
            : $"VideoMaster {scan.ApiVersionString} - {_boards.Count} board{(_boards.Count == 1 ? "" : "s")}";

        // A deck with no boards is a deck that cannot record, and why is the first question
        // asked about it. The playback deck has always written this down; this one did not.
        if (scan.Error is { } problem)
            ActivityLog.Shared.Error(LogSource.Board, $"Boards could not be scanned: {problem}",
                                     @event: "board.scanfailed");
        else
            ActivityLog.Shared.Info(LogSource.Board,
                $"VideoMaster {scan.ApiVersionString}, {_boards.Count} board(s): " +
                $"{(_boards.Count == 0 ? "none" : string.Join(", ", _boards.Select(b => $"{b.Index} {b.Model}")))}.",
                @event: "board.scanned");

        // Come up on whatever the operator last recorded from, and only on a board that can
        // actually receive: the preview and the recorder share one receiver, so showing a
        // different one by default would be misleading.
        BoardInfo? board = _boards.FirstOrDefault(b => b.Index == _settings.CaptureBoardIndex && b.RxCount > 0)
                        ?? _boards.FirstOrDefault(b => b.RxCount > 0)
                        ?? _boards.FirstOrDefault();

        BoardBox.SelectedItem = board;
        _loading = wasLoading;

        // Whatever is in the box wins over the stored value where both exist, so a re-scan keeps
        // the operator's choice. RememberSource normally keeps the two the same; this is the
        // floor under it for the paths that re-scan without going through a selection change.
        PopulatePorts((PortBox.SelectedItem as ChannelPort)?.Name ?? _settings.CapturePort);
        RefreshButton.IsEnabled = true;
        UpdateBoardDetail();
        StartPreview();
    }

    private void PopulatePorts(string? preferred)
    {
        bool wasLoading = _loading;
        _loading = true;

        var board = BoardBox.SelectedItem as BoardInfo;
        PortBox.ItemsSource = board?.RxPorts;

        PortBox.SelectedItem = board is null
            ? null
            : board.RxPorts.FirstOrDefault(p => p.Name == preferred) ?? board.RxPorts.FirstOrDefault();

        _loading = wasLoading;
    }

    private void UpdateBoardDetail()
    {
        BoardDetailText.Text = BoardBox.SelectedItem is BoardInfo board
            ? $"{board.DisplayName} - {board.BoardTypeName}, {board.RxCount} RX / {board.TxCount} TX"
            : "no DELTACAST board selected";
    }

    // ------------------------------------------------------------------ preview

    private void StartPreview()
    {
        if (_settings.CaptureFromIp)
        {
            // The card's receiver is not what will be recorded, so it is not shown: the stream is,
            // read by a preview of its own until Record is pressed.
            _preview.Stop();
            _ipPreview.Stop();
            if (_recording || _capture.IsRunning) return;

            PreviewImage.Source = null;
            PreviewPlaceholder.Visibility = Visibility.Visible;

            string url = _settings.IpInputUrl.Trim();

            if (url.Length == 0)
            {
                SetStatus("IP stream: type the stream's address.", false);
            }
            else if (Ffmpeg.Locate(_settings.FfmpegPath) is not { } ffmpeg)
            {
                SetStatus("IP stream: ffmpeg was not found, so the stream cannot be shown or recorded.", true);
            }
            else
            {
                _ipPreview.Start(new IpSource(url, string.IsNullOrWhiteSpace(_settings.StreamlinkPath) ? null : _settings.StreamlinkPath.Trim()),
                                 ffmpeg);
            }

            UpdateSourceDetails();
            return;
        }

        _ipPreview.Stop();

        if (BoardBox.SelectedItem is not BoardInfo board || PortBox.SelectedItem is not ChannelPort port)
        {
            _preview.Stop();
            SetStatus("no receiver selected", true);
            UpdateSourceDetails();
            return;
        }

        // Recording owns the receiver while it runs; re-opening the preview underneath it
        // would only be refused by the lease.
        if (_recording || _capture.IsRunning) return;

        SetStatus($"opening RX{port.Index} on board {board.Index}...", false);
        PreviewImage.Source = null;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        UpdateSourceDetails();

        _preview.Start(board.Index, port.Index);
    }

    private void OnPreviewStatus(string text, bool problem)
    {
        SetStatus(text, problem);

        // A message about not having the input means there is nothing to show; drop the last
        // frame so a stale picture cannot be mistaken for live signal.
        if (problem)
        {
            PreviewImage.Source = null;
            PreviewPlaceholder.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// The line under the picture — and, when it is a problem, the record as well.
    ///
    /// This label is where the capture deck says everything that went wrong: no receiver
    /// selected, a folder it cannot write to, a recording the settings would not build, the
    /// delay line dropping frames because the disk could not keep up. All of it was on screen
    /// and nowhere else, so the deck could refuse to record and leave nothing behind at all —
    /// no <c>capture.started</c>, no explanation, a gap where a recording should have been.
    ///
    /// Only the problems. The ordinary case is a caption that changes as the operator moves
    /// around the deck, and writing that down would bury the record in narration.
    /// </summary>
    private void SetStatus(string text, bool problem)
    {
        _previewNote = text;
        PreviewStatus.Text = text;
        PreviewStatus.Foreground = (Brush)FindResource(problem ? "Warn" : "IpMuted");
        SourceDescriptionText.Text = text;

        // Repeats are dropped: some of these are set from the half-second tick, and the same
        // sentence once a second for an hour is not a record of anything.
        if (!problem || text == _lastProblem) return;

        _lastProblem = text;

        ActivityLog.Shared.Warn(LogSource.Capture, text, @event: "capture.problem",
                                correlation: _recording ? _capture.SessionId : null);
    }

    /// <summary>The last problem written down, so a repeated one is not written down again.</summary>
    private string _lastProblem = "";

    private void OnPreviewFrame(WriteableBitmap bitmap)
    {
        PreviewImage.Source = bitmap;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void OnPreviewFormat(CaptureFormat? format) =>
        SourceDurationText.Text = format is null ? "no lock" : $"live  |  {format.Name}";

    private void UpdateSourceDetails()
    {
        if (_settings.CaptureFromIp)
        {
            SourceUrlText.Text = $"IP stream  |  {IpSource.Mask(_settings.IpInputUrl)}";
            SourceTitleText.Text = "IP stream";
            SourceDescriptionText.Text = _previewNote.Length == 0 ? "-" : _previewNote;
            return;
        }

        var board = BoardBox.SelectedItem as BoardInfo;
        var port = PortBox.SelectedItem as ChannelPort;

        SourceUrlText.Text = board is null || port is null
            ? "no receiver selected"
            : $"board {board.Index}  |  {port.Name}";

        SourceTitleText.Text = board?.Model ?? "-";
        SourceDescriptionText.Text = _previewNote.Length == 0 ? "-" : _previewNote;
    }

    // ------------------------------------------------------------------ input: SDI card or IP stream

    private void InputBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        string want = (InputBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "sdi";
        if (string.Equals(want, _settings.CaptureInput, StringComparison.OrdinalIgnoreCase)) return;

        // A recording keeps the input it started on.
        if (_recording || _capture.IsRunning)
        {
            _loading = true;
            InputBox.SelectedIndex = _settings.CaptureFromIp ? 1 : 0;
            _loading = false;
            SetStatus("the input can be changed once this recording has stopped.", true);
            return;
        }

        string was = _settings.CaptureFromIp ? "IP stream" : "SDI card";
        _settings.CaptureInput = want;
        _settings.Save();

        ActivityLog.Shared.Info(LogSource.Capture,
            $"INPUT set to {(_settings.CaptureFromIp ? "IP stream " + IpSource.Mask(_settings.IpInputUrl) : "SDI card")} (was {was}).",
            @event: "capture.input");

        ApplyInputUi();
        StartPreview();
    }

    private void IpUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        string url = IpUrlBox.Text.Trim();
        if (url == _settings.IpInputUrl) return;

        _settings.IpInputUrl = url;
        _settings.Save();

        ActivityLog.Shared.Info(LogSource.Capture, $"IP STREAM address set to {IpSource.Mask(url)}.",
                                @event: "capture.ipaddress");
        StartPreview();
    }

    /// <summary>The board and receiver for the card; the address for a stream.</summary>
    private void ApplyInputUi()
    {
        bool ip = _settings.CaptureFromIp;
        Visibility card = ip ? Visibility.Collapsed : Visibility.Visible;
        Visibility stream = ip ? Visibility.Visible : Visibility.Collapsed;

        BoardLabel.Visibility = BoardBox.Visibility = PortLabel.Visibility = PortRow.Visibility = card;
        IpUrlLabel.Visibility = IpUrlBox.Visibility = stream;
    }

    private void BoardBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        PopulatePorts(null);
        UpdateBoardDetail();
        RememberSource();
        StartPreview();
    }

    private void PortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        RememberSource();
        StartPreview();
    }

    /// <summary>
    /// Writes the chosen board and receiver into the settings as soon as they are chosen.
    ///
    /// <b>This is what makes a refresh keep the change.</b> The port used to live only in the
    /// combo box until something else happened to save the deck, and a refresh re-populates the
    /// list from the <i>stored</i> port — so changing RX0 to RX1 and then pressing refresh put it
    /// straight back to RX0, silently, and the next recording came off the old receiver. Saving
    /// here means the stored value and the box always agree.
    ///
    /// Said in the log too. Which receiver a recording came from is not recoverable afterwards
    /// from the file, so the moment it changed is worth having written down.
    /// </summary>
    private void RememberSource()
    {
        if (BoardBox.SelectedItem is not BoardInfo board) return;

        string? port = (PortBox.SelectedItem as ChannelPort)?.Name;

        bool moved = board.Index != _settings.CaptureBoardIndex ||
                     (port is not null && port != _settings.CapturePort);

        if (!moved) return;

        string was = $"board {_settings.CaptureBoardIndex} {_settings.CapturePort}";

        _settings.CaptureBoardIndex = board.Index;
        if (port is not null) _settings.CapturePort = port;
        _settings.Save();

        ActivityLog.Shared.Info(LogSource.Capture,
            $"SOURCE set to board {board.Index} {port ?? "-"} (was {was}). " +
            "A recording already running keeps the receiver it started on.",
            @event: "capture.source");

        SetStatus($"source: board {board.Index} {port ?? "-"}", false);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _preview.Stop();

        // The current choice, not the stored one, so a refresh never undoes a change the operator
        // has just made in the box beside it.
        RememberSource();

        await ScanBoards();
    }

    // ------------------------------------------------------------------ the profile

    /// <summary>Puts the stored recording settings into the fields that drive them.</summary>
    private void LoadProfile()
    {
        bool wasLoading = _loading;
        _loading = true;

        RecordingProfile profile = RecordingProfile.From(_settings);

        FpsCombo.SelectedItem = FpsCombo.Items.OfType<FpsOption>()
                                    .FirstOrDefault(o => o.Rate == _settings.CaptureFrameRate)
                             ?? FpsCombo.Items.OfType<FpsOption>().First(o => o.Rate == 25);

        Select(VideoBitrateCombo, RecordingProfile.ProxyBitrates, profile.ProxyBitrateKbps);
        Select(ProxyEncoderCombo, RecordingProfile.ProxyEncoders, profile.GpuProxy);
        Select(DelayReadyCombo, DelayReadyChoices, _settings.KeepDelayReady);
        Select(DelayRamCombo, DelayRamChoices, _settings.DelayRamLimitGb);
        DelayLine.MemoryLimitSetting = Math.Max(0, _settings.DelayRamLimitGb) * (1L << 30);
        Select(AudioBitrateCombo, RecordingProfile.AudioBitrates, profile.AudioBitrateKbps);
        Select(SampleRateCombo, RecordingProfile.SampleRates, profile.AudioSampleRate);
        Select(SegmentCombo, RecordingProfile.SegmentLengths, profile.SegmentSeconds);

        _loading = wasLoading;
        ShowProfile(profile);

        static void Select<T>(ComboBox box, IReadOnlyList<RecordingOption<T>> options, T value) =>
            box.SelectedItem = options.FirstOrDefault(o => EqualityComparer<T>.Default.Equals(o.Value, value))
                            ?? options[0];
    }

    /// <summary>The profile as the fields currently stand.</summary>
    private RecordingProfile CurrentProfile() => new(
        ProxyBitrateKbps: Value(VideoBitrateCombo, RecordingProfile.Default.ProxyBitrateKbps),
        AudioBitrateKbps: Value(AudioBitrateCombo, RecordingProfile.Default.AudioBitrateKbps),
        AudioSampleRate: Value(SampleRateCombo, RecordingProfile.Default.AudioSampleRate),
        SegmentSeconds: Value(SegmentCombo, RecordingProfile.Default.SegmentSeconds),
        GpuProxy: Value(ProxyEncoderCombo, _settings.RecordingGpuProxy));

    private static T Value<T>(ComboBox box, T fallback) =>
        box.SelectedItem is RecordingOption<T> option ? option.Value : fallback;

    /// <summary>
    /// A change to any encoder field is written straight through to the settings, because
    /// they are the settings the EDL records with too — it holds this same object.
    /// </summary>
    private void Profile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        RecordingProfile profile = CurrentProfile();
        profile.ApplyTo(_settings);
        _settings.CaptureFrameRate = SelectedRate();

        // A segment length chosen here is a decision, and the settings migration that moves the
        // old two-minute default to thirty seconds must leave it alone. Saved straight away,
        // because Live Edit reads the settings file for it and should not wait for this deck to close.
        if (ReferenceEquals(sender, SegmentCombo))
        {
            _settings.RecordingSegmentChosen = true;
            _settings.Save();
        }

        ShowProfile(profile);

        // Worth writing down because it does not only change this deck: this is the settings
        // object the EDL records with too, so a change here quietly changes what that writes.
        ActivityLog.Shared.Info(LogSource.Capture,
            $"Recording profile changed: {ProfileNote.Text}", "capture.profile");

        // The stage quotes clip lengths against the configured rate.
        if (ClipStrip.SelectedItem is ClipItem clip)
            ClipDurationText.Text = $"{Format(_clipLength > TimeSpan.Zero ? _clipLength : clip.Duration)}  |  {SelectedRate()} fps";
    }

    private void ShowProfile(RecordingProfile profile)
    {
        // The receiver's own format is what the master keeps; the proxy is half of it.
        SourceFormatText.Text = RecordingProfile.Summary(RecordingProfile.HighRes);

        string proxy = profile.ProxyBitrateKbps > 0 ? $"{profile.ProxyBitrateKbps}k" : "auto";

        ProfileNote.Text =
            $"{RecordingProfile.Label(RecordingProfile.SegmentLengths, profile.SegmentSeconds)} proxy segments, " +
            $"{RecordingProfile.MasterSegmentSeconds / 60} min master  ·  " +
            $"low\\ {(profile.GpuProxy ? "on the GPU if installed" : RecordingProfile.LowRes.VideoLabel)} {proxy}  ·  " +
            $"high\\ {RecordingProfile.HighRes.VideoLabel}  ·  " +
            $"{RecordingProfile.AudioLabel} {profile.AudioBitrateKbps}k " +
            $"{RecordingProfile.Label(RecordingProfile.SampleRates, profile.AudioSampleRate)}";

        ProfileNote.Foreground = (Brush)FindResource("IpDim");
    }

    // ------------------------------------------------------------------ the store

    /// <summary>The high-res and low-res folders as typed, each one left empty being its folder in the default store.</summary>
    private StorePaths Store =>
        MediaLibrary.PathsFor(_settings.CaptureFolder, HighResBox.Text, LowResBox.Text);

    /// <summary>The store as one folder, for the places that show or open one: the proxies' folder's store.</summary>
    private string StoreFolder => Store.Root ?? Store.Low;

    private void StorePath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        ApplyStorePaths();
    }

    private void ApplyStorePaths()
    {
        StorePaths store = Store;
        HighResBox.Text = store.High;
        LowResBox.Text = store.Low;

        if (_settings.HighResFolder == store.High && _settings.LowResFolder == store.Low) return;

        _settings.HighResFolder = store.High;
        _settings.LowResFolder = store.Low;

        // Saved straight away: Live Edit reads its capture media from these folders, and should
        // not wait for this deck to close to find out where the recording is going.
        AppSettings.SaveStoreFolders(store.High, store.Low);

        // The ring is never put on a recording drive, so moving the recordings can move it.
        DelayPathBox.Text = App.TidalLockRingFolder(_settings);

        ActivityLog.Shared.Info(LogSource.Capture,
            $"Masters go to {store.High}, proxies to {store.Low}" +
            (store.Split ? " - on different drives." : "."),
            @event: "capture.folders");

        RefreshClips();
        ShowStorage();
    }

    private void BrowseStorePath_Click(object sender, RoutedEventArgs e)
    {
        TextBox box = ReferenceEquals(sender, HighResBrowse) ? HighResBox : LowResBox;

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = ReferenceEquals(box, HighResBox)
                ? "Folder for the high-res masters"
                : "Folder for the low-res proxies",
        };

        if (Directory.Exists(box.Text.Trim())) dialog.InitialDirectory = box.Text.Trim();
        if (dialog.ShowDialog(this) != true) return;

        box.Text = dialog.FolderName;
        ApplyStorePaths();
    }

    // ------------------------------------------------------------------ delay ring folder

    private void DelayPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        ApplyDelayPath();
    }

    private void DelayPath_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;

        ApplyDelayPath();
        e.Handled = true;
    }

    private void BrowseDelayPath_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Folder for the delay ring (a fast local drive, not the Windows or recording drive)",
        };

        if (Directory.Exists(DelayPathBox.Text.Trim())) dialog.InitialDirectory = DelayPathBox.Text.Trim();
        if (dialog.ShowDialog(this) != true) return;

        DelayPathBox.Text = dialog.FolderName;
        ApplyDelayPath();
    }

    /// <summary>
    /// Takes the folder typed or chosen for the delay ring. An empty box, or the folder
    /// automatic would pick anyway, is stored as automatic, so it keeps following the drives.
    /// A folder that cannot be created is refused and the box goes back to what is in use.
    /// Takes effect when the next ring is made - the next recording - since one already
    /// filling cannot move.
    /// </summary>
    private void ApplyDelayPath()
    {
        string typed = DelayPathBox.Text.Trim().Trim('"');
        string automatic = App.AutomaticTidalLockRingFolder(_settings);
        string before = _settings.TidalLockRingFolder;

        string wanted = typed.Length == 0 || SameFolder(typed, automatic) ? "" : typed;

        if (wanted.Length > 0)
        {
            try
            {
                wanted = Path.GetFullPath(wanted);
                Directory.CreateDirectory(wanted);
            }
            catch (Exception ex)
            {
                SetStatus($"The delay folder {typed} cannot be used: {ex.Message}", true);
                DelayPathBox.Text = App.TidalLockRingFolder(_settings);
                return;
            }
        }

        if (!string.Equals(wanted, before, StringComparison.OrdinalIgnoreCase))
        {
            _settings.TidalLockRingFolder = wanted;
            _settings.Save();

            string inUse = App.TidalLockRingFolder(_settings);
            string disk = DelayLine.DescribeDisk(inUse);
            string windows = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "";
            bool onWindows = string.Equals(Path.GetPathRoot(inUse), windows, StringComparison.OrdinalIgnoreCase);

            if (wanted.Length == 0)
                ActivityLog.Shared.Info(LogSource.Capture,
                    $"DELAY  ring folder back to automatic: {inUse} ({disk}), from the next recording.",
                    @event: "delay.folderchoice");
            else if (onWindows)
                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"DELAY  ring folder set to {inUse} ({disk}), from the next recording. That is the Windows " +
                    "drive, which is the drive most likely to fall behind and drop frames from air.",
                    @event: "delay.folderchoice");
            else
                ActivityLog.Shared.Info(LogSource.Capture,
                    $"DELAY  ring folder set to {inUse} ({disk}), from the next recording.",
                    @event: "delay.folderchoice");

            if (disk.Contains("network", StringComparison.OrdinalIgnoreCase))
                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"DELAY  {inUse} is a network drive. The ring needs about 104 MB/s of local writes; expect dropped frames.",
                    @event: "delay.foldernetwork");
        }

        // What will actually be used - a folder on a recording drive is passed over, and said so.
        DelayPathBox.Text = App.TidalLockRingFolder(_settings);
    }

    private static bool SameFolder(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    /// <summary>Read on the capture thread, which cannot ask the window itself.</summary>
    private bool _minimised;

    private void RefreshClips()
    {
        // The clip strip is collapsed - this side of the page is the capture log now - and
        // listing the store runs ffprobe once per file. On this plant's own store that is a
        // minute of disk for a panel nobody can see, and it would run again on every refresh
        // while a recording is going. The window that lists the store is Live Edit.
        if (StageMedia.Visibility != Visibility.Visible) return;

        StorePaths store = Store;
        int rate = SelectedRate();
        string? ffmpeg = Ffmpeg.Locate(_settings.FfmpegPath);
        string? selected = (ClipStrip.SelectedItem as ClipItem)?.Path;
        int generation = ++_stripGeneration;

        UpdateBreadcrumbs();

        // Listing probes every file with ffprobe, which is far too slow to do on the way
        // through a UI event.
        Task.Run(() =>
        {
            IReadOnlyList<CapturedClip> clips = MediaLibrary.List(store, MediaProbe.LocateFfprobe(ffmpeg), rate);

            var items = clips.Select(c => new ClipItem
            {
                Path = c.Path,
                Tracks = c.Info?.Audio.Count ?? 1,
                Display = c.Name,
                Stamp = $"{c.Recorded:HH:mm:ss}  |  {c.DurationText}",
                // The master's actual codec, read from the file rather than assumed — this is
                // how you tell a clip recorded before the move to DNxHD from one recorded
                // after it, without opening either.
                Details = $"{c.FormatText}, {c.SizeText}  ·  {c.MasterText}",
                Duration = c.Info?.Duration ?? TimeSpan.Zero,
            }).ToList();

            Dispatcher.BeginInvoke(() =>
            {
                if (generation != _stripGeneration) return;

                _clips.Clear();
                foreach (ClipItem item in items) _clips.Add(item);

                StripEmpty.Visibility = _clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                ClipStrip.SelectedItem = _clips.FirstOrDefault(c => c.Path == selected);
            });

            ReportCodecs(clips);

            if (ffmpeg is null) return;

            foreach (ClipItem item in items)
            {
                if (generation != _stripGeneration) return;

                ImageSource? thumb = ClipThumbnails.Get(ffmpeg, item.Path);
                if (thumb is null) continue;

                Dispatcher.BeginInvoke(() =>
                {
                    if (generation == _stripGeneration) item.Thumbnail = thumb;
                });
            }
        });
    }

    private void UpdateBreadcrumbs()
    {
        string folder = StoreFolder;

        try
        {
            var dir = new DirectoryInfo(folder);
            StoreCrumb.Content = dir.Name;
            ParentCrumb.Content = dir.Parent?.Name ?? "...";
        }
        catch (ArgumentException)
        {
            StoreCrumb.Content = "media";
            ParentCrumb.Content = "...";
        }

        StoreCrumb.ToolTip = folder;
        ParentCrumb.ToolTip = folder;
    }

    private void RefreshClips_Click(object sender, RoutedEventArgs e) => RefreshClips();

    private void OpenStore_Click(object sender, RoutedEventArgs e)
    {
        string folder = StoreFolder;

        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"cannot open {folder}: {ex.Message}", true);
        }
    }

    // ------------------------------------------------------------------ the stage

    private void ClipStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClipStrip.SelectedItem is not ClipItem clip)
        {
            Player.Stop();
            Player.Source = null;
            SetPlaying(false);
            _clipLength = TimeSpan.Zero;
            StagePlaceholder.Text = "no clip selected";
            StagePlaceholder.Visibility = Visibility.Visible;
            ClipTitleText.Text = "-";
            ClipDescriptionText.Text = "-";
            ClipDurationText.Text = "-";
            UpdateScrub();
            return;
        }

        ClearMarks();

        ClipTitleText.Text = clip.Display;
        ClipDescriptionText.Text = clip.Details;
        ClipDurationText.Text = $"{Format(clip.Duration)}  |  {SelectedRate()} fps";

        _clipLength = clip.Duration;
        StagePlaceholder.Text = "opening clip...";
        StagePlaceholder.Visibility = Visibility.Visible;

        // Selecting a clip cues it, it does not start it: the operator presses play. Cueing
        // still means letting it run for a moment, because a paused MediaElement presents no
        // frame it has not already played — so it is muted across the cue and stopped by
        // OnCueTick as soon as there is a picture.
        //
        // Of a clip with several sound tracks Windows plays the last, so it is played from a copy
        // with CH 1-2 in it - see TrackCopy - which takes a moment the first time.
        if (clip.Tracks > 1 && !TrackCopy.HasFailed(clip.Path, 0) && Ffmpeg.Locate(_settings.FfmpegPath) is { } ffmpeg)
        {
            if (TrackCopy.Known(clip.Path, 0) is { } copy)
            {
                Cue(copy);
                return;
            }

            Player.Stop();
            Player.Source = null;

            TrackCopy.Request(ffmpeg, clip.Path, 0, () => Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(ClipStrip.SelectedItem, clip)) Cue(TrackCopy.Known(clip.Path, 0) ?? clip.Path);
            }));
            return;
        }

        Cue(clip.Path);
    }

    private void Cue(string path)
    {
        Player.Source = new Uri(path);
        BeginCue();
    }

    /// <summary>Runs the player just far enough to put its first frame on the stage.</summary>
    private void BeginCue()
    {
        _cueing = true;
        Player.IsMuted = true;
        Player.Play();
        SetPlaying(false);
    }

    private void OnCueTick(object? sender, EventArgs e)
    {
        _cue.Stop();
        EndCue();
    }

    private void EndCue()
    {
        if (!_cueing) return;

        _cueing = false;
        Player.Pause();
        Player.IsMuted = MuteButton.Tag == FindResource("IconMute");
        SetPlaying(false);
        UpdateScrub();
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        StagePlaceholder.Visibility = Visibility.Collapsed;

        if (Player.NaturalDuration.HasTimeSpan)
        {
            _clipLength = Player.NaturalDuration.TimeSpan;
            ClipDurationText.Text = $"{Format(_clipLength)}  |  {SelectedRate()} fps";
        }

        // Only now is there anything to present, so the cue is timed from here rather than
        // from the click that opened the file.
        if (_cueing) { _cue.Stop(); _cue.Start(); }

        UpdateScrub();
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        // Held on the last frame rather than stopped. Stop() clears the picture to black,
        // and so does cueing back to the head, so the end of the clip is what stays on
        // screen; play from here starts again at the head.
        Player.Pause();
        SetPlaying(false);
        UpdateScrub();
    }

    private void Player_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _cueing = false;
        SetPlaying(false);
        StagePlaceholder.Text = "this clip cannot be played here";
        StagePlaceholder.Visibility = Visibility.Visible;
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayButton.Tag = FindResource(playing ? "IconPause" : "IconPlay");
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (Player.Source is null) return;

        // A click during the cue is the operator asking for the clip now.
        if (_cueing)
        {
            _cueing = false;
            _cue.Stop();
            Player.IsMuted = MuteButton.Tag == FindResource("IconMute");
            SetPlaying(true);
            return;
        }

        if (_playing) { Player.Pause(); SetPlaying(false); return; }

        // Play at the end of a clip means play it again, not sit there.
        if (_clipLength > TimeSpan.Zero && Player.Position >= _clipLength - TimeSpan.FromMilliseconds(200))
            Player.Position = _markIn ?? TimeSpan.Zero;

        Player.Play();
        SetPlaying(true);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (Player.Source is null) return;

        EndCue();
        Player.Pause();
        Player.Position = _markIn ?? TimeSpan.Zero;
        SetPlaying(false);
        UpdateScrub();
    }

    private void Rewind_Click(object sender, RoutedEventArgs e) => Nudge(TimeSpan.FromSeconds(-10));

    private void Forward_Click(object sender, RoutedEventArgs e) => Nudge(TimeSpan.FromSeconds(10));

    private void Nudge(TimeSpan by)
    {
        if (Player.Source is null) return;

        TimeSpan target = Player.Position + by;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (_clipLength > TimeSpan.Zero && target > _clipLength) target = _clipLength;

        Player.Position = target;
        UpdateScrub();
    }

    private void PrevClip_Click(object sender, RoutedEventArgs e) => StepClip(-1);

    private void NextClip_Click(object sender, RoutedEventArgs e) => StepClip(1);

    private void StepClip(int by)
    {
        if (_clips.Count == 0) return;

        int index = ClipStrip.SelectedIndex + by;
        if (index < 0 || index >= _clips.Count) return;

        ClipStrip.SelectedIndex = index;
        ClipStrip.ScrollIntoView(ClipStrip.SelectedItem);
    }

    private void MarkIn_Click(object sender, RoutedEventArgs e)
    {
        if (Player.Source is null) return;

        _markIn = Player.Position;
        if (_markOut is not null && _markOut <= _markIn) _markOut = null;
        UpdateScrub();
    }

    private void MarkOut_Click(object sender, RoutedEventArgs e)
    {
        if (Player.Source is null) return;

        _markOut = Player.Position;
        if (_markIn is not null && _markIn >= _markOut) _markIn = null;
        UpdateScrub();
    }

    private void ClearMarks_Click(object sender, RoutedEventArgs e)
    {
        ClearMarks();
        UpdateScrub();
    }

    private void ClearMarks()
    {
        _markIn = null;
        _markOut = null;
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        bool muted = MuteButton.Tag != FindResource("IconMute");

        MuteButton.Tag = FindResource(muted ? "IconMute" : "IconVolume");
        MuteButton.Foreground = (Brush)FindResource(muted ? "IpMuted" : "IpBlue");

        // The cue runs silent whatever the operator chose; it restores this on the way out.
        if (!_cueing) Player.IsMuted = muted;
    }

    private void Scrub_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Player.Source is null || _clipLength <= TimeSpan.Zero || ScrubTrack.ActualWidth <= 0) return;

        double ratio = Math.Clamp(e.GetPosition(ScrubTrack).X / ScrubTrack.ActualWidth, 0, 1);
        Player.Position = TimeSpan.FromSeconds(_clipLength.TotalSeconds * ratio);
        UpdateScrub();
    }

    /// <summary>Redraws the playhead and the two marks against the track's own width.</summary>
    private void UpdateScrub()
    {
        double width = ScrubTrack.ActualWidth;

        if (width <= 0 || _clipLength <= TimeSpan.Zero)
        {
            ScrubFill.Width = 0;
            MarkInTick.Visibility = Visibility.Collapsed;
            MarkOutTick.Visibility = Visibility.Collapsed;
            return;
        }

        double At(TimeSpan t) => Math.Clamp(t.TotalSeconds / _clipLength.TotalSeconds, 0, 1) * width;

        ScrubFill.Width = At(Player.Position);

        Place(MarkInTick, _markIn);
        Place(MarkOutTick, _markOut);

        void Place(Border tick, TimeSpan? at)
        {
            if (at is null) { tick.Visibility = Visibility.Collapsed; return; }

            tick.Visibility = Visibility.Visible;
            tick.Margin = new Thickness(Math.Max(0, At(at.Value) - 1), 0, 0, 0);
        }
    }

    private void ToggleInfo_Click(object sender, RoutedEventArgs e) =>
        SetInfoVisible(InfoOverlay.Visibility != Visibility.Visible);

    private void HideInfo_Click(object sender, RoutedEventArgs e) => SetInfoVisible(false);

    private void Notes_Changed(object sender, RoutedEventArgs e)
    {
        // A toggle that starts out checked raises this while the window is still being
        // parsed, when the fields it reaches for have not been assigned yet. The XAML
        // already declares the state those first events would set.
        if (!IsInitialized || _syncingInfo) return;

        SetInfoVisible(NotesToggle.IsChecked == true);
    }

    private void SetInfoVisible(bool visible)
    {
        InfoOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        _syncingInfo = true;
        NotesToggle.IsChecked = visible;
        _syncingInfo = false;
    }

    private void StripToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        StripHost.Visibility = StripToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Hands the picture the rest of the window, and hands it back.</summary>
    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        _expanded = !_expanded;

        StripToggle.IsChecked = !_expanded;
        CaptureDeckTab.IsChecked = !_expanded;
    }

    // ------------------------------------------------------------------ recorder

    private int SelectedRate() => (FpsCombo.SelectedItem as FpsOption)?.Rate ?? 25;

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recording) { StopRecording(); return; }
        StartRecording();
    }

    private void StopRecord_Click(object sender, RoutedEventArgs e) => StopRecording();

    private void StartRecording()
    {
        bool fromIp = _settings.CaptureFromIp;

        // Typed and not yet left: what is in the box is what is recorded.
        if (fromIp) IpUrlBox_LostFocus(IpUrlBox, new RoutedEventArgs());

        var board = BoardBox.SelectedItem as BoardInfo;
        var port = PortBox.SelectedItem as ChannelPort;

        if (fromIp && _settings.IpInputUrl.Trim().Length == 0)
        {
            SetStatus("no IP stream address - type it under Input.", true);
            return;
        }

        if (!fromIp && (board is null || port is null))
        {
            SetStatus("no receiver selected - pick a board and RX port.", true);
            return;
        }

        // What it is recording from, in what is said about it.
        string from = fromIp ? $"IP stream {IpSource.Mask(_settings.IpInputUrl)}" : $"board {board!.Index} {port!.Name}";

        StorePaths store = Store;
        HighResBox.Text = store.High;
        LowResBox.Text = store.Low;

        foreach (string each in store.All)
        {
            try
            {
                Directory.CreateDirectory(each);
            }
            catch (Exception ex)
            {
                SetStatus($"cannot write to {each}: {ex.Message}", true);
                return;
            }
        }

        string folder = store.Root ?? store.High;

        // Written through before the request is assembled, because the request is built from
        // the settings - the same way the EDL builds its own.
        CurrentProfile().ApplyTo(_settings);
        _settings.CaptureFrameRate = SelectedRate();
        _settings.HighResFolder = store.High;
        _settings.LowResFolder = store.Low;
        _settings.HighResLimitGb = HighLimitGb;
        _settings.LowResLimitGb = LowLimitGb;
        _settings.RecordingStorageLimitGb = HighLimitGb;

        // The folders this recording goes into, saved before it starts, so Live Edit shows these
        // segments rather than whatever folders it was last told about.
        AppSettings.SaveStoreFolders(store.High, store.Low);

        IReadOnlyList<CaptureAudioTrack> addedAudio = CurrentCaptureAudio();

        // A folder of its own for this recording, and the next numbers in the year's run. The
        // counter is read here and written back as segments land, because it belongs to the
        // machine rather than to any one recording — the whole point is that it carries on.
        DateTime rolledAt = DateTime.Now;

        RecordingNames naming = RecordingSequence.Next(rolledAt, RecordTitleBox.Text);

        if (!RecordingSetup.TryBuild(_settings, board?.Index ?? 0, port?.Index ?? 0, folder, SelectedRate(),
                                     RecordTitleBox.Text.Trim(), out CaptureRequest? request, out string? problem,
                                     extraAudio: addedAudio, store: store))
        {
            SetStatus(problem!, true);

            if (TidalLock.Shared.State == TidalLockState.Armed)
                TidalLock.Shared.Fail($"Recording could not start: {problem}");

            return;
        }

        // The recorder reads the stream from here on, and shows its own picture.
        if (fromIp) _ipPreview.Stop();

        if (fromIp)
            request = request! with
            {
                Ip = new IpSource(_settings.IpInputUrl.Trim(),
                                  string.IsNullOrWhiteSpace(_settings.StreamlinkPath) ? null : _settings.StreamlinkPath.Trim()),
            };

        _recordLimit = ParseSetDuration(SelectedRate());
        _recordStartedUtc = DateTime.UtcNow;

        // Read back from the folder name rather than kept from the clock, so it is exactly the
        // moment Live Edit will place this recording at, to the same precision.
        _recordRolledAt = RecordingSequence.FolderStartedAt(naming.Folder) ?? rolledAt;

        // The last recording's start, until this one's receiver says what rate to count it in.
        PipelineState.Shared.RecordingStart = null;
        PipelineState.Shared.RecordingStartedAt = null;

        // Nothing to arrange here any more. OnCaptureFormat is always subscribed and opens
        // the line itself once the receiver reports what it locked to, whether tidal lock was
        // armed before this recording or part-way through it.

        _capture.Start(request! with { Names = naming });

        ActivityLog.Shared.Info(LogSource.Capture,
            $"FOLDER {naming.Folder} - this recording's own folder, segments from " +
            $"{naming.FirstFile(RecordingProfile.LowRes.Extension)}, one every " +
            $"{_settings.RecordingSegmentSeconds} s.",
            @event: "capture.folder",
            correlation: _capture.SessionId,
            file: Path.Combine(store.Low, naming.Folder),
            detail: $"folder {naming.Folder}\nfirst number {naming.Start}\nhigh {store.High}\nlow {store.Low}");

        // Its ingest folder too, now rather than at the first export: Live Edit lists it straight
        // away, on air at the top, and anything dropped in for this recording has somewhere to go.
        string ingestRoot = IngestLibrary.RootFor(_settings);
        _recordFolder = naming.Folder;
        if (IngestLibrary.Ensure(ingestRoot, naming.Folder) is null)
            ActivityLog.Shared.Warn(LogSource.Capture,
                $"The ingest folder for {naming.Folder} could not be made in {ingestRoot}; Live Edit will try again.",
                @event: "capture.ingestfolderfailed", correlation: _capture.SessionId);

        // After Start, because that is where the session is minted, and the whole point of the
        // line is to name the recording everything after it will refer to.
        ActivityLog.Shared.Ok(LogSource.Capture,
            $"Recording {request!.NamePrefix} from {from} at " +
            $"{SelectedRate()} fps, masters into {store.High}, proxies into {store.Low}." +
            (_captureAudio.Count > 0 ? $" {_captureAudio.Count} added audio track(s)." : ""),
            @event: "capture.started",
            correlation: _capture.SessionId,
            detail: ProfileNote.Text);

        // From here the store is watched for each segment as it is finished, and every one
        // is written down with its length and its size under this session.
        _segments = new SegmentWatch(store, request.NamePrefix, _recordStartedUtc, naming.Folder);
        _previousSegments = null;
        _segmentRoot = store;
        _segmentPrefix = request.NamePrefix;
        _segmentSession = _capture.SessionId;
        _segmentRate = SelectedRate();

        _recording = true;

        // What ffmpeg was actually handed. From here the rows can say which of them are in
        // the segments being written, and which have been changed since.
        _airborneAudio = addedAudio;
        RefreshCaptureAudioState();

        UpdateRecordUi();

        PipelineState.Shared.Recording = true;
        PipelineState.Shared.Capture = new StageState(
            "RECORDING",
            $"{request.NamePrefix} - {from}",
            LogLevel.Ok);
    }

    // ------------------------------------------------------------------ tidal lock

    private DelayLine? _delayLine;

    private void OpenDelayLine(CaptureFormat format)
    {
        if (TidalLock.Shared.State != TidalLockState.Armed) return;

        // Refused here rather than at the card. The transmitter carries only progressive
        // 1080-line standards and nothing in this path scales, so a receiver on anything else
        // would put a wrongly sized picture to air.
        if (!DelayFormats.TryMatch(format, out _, out string? why))
        {
            TidalLock.Shared.Fail(why!);
            return;
        }

        // A start from the first segment is a delay settled now, against what is recorded.
        if (TidalLock.Shared.Start != DelayStart.Fixed)
            TidalLock.Shared.Resolve(ResolveStart(TidalLock.Shared.Start, TimeSpan.Zero, format.FrameRate, "Tidal lock"));

        // The line that has been filling since the recording began, when it holds this delay:
        // the transmitter starts a delay behind the recorder straight away, rather than sending
        // black while a new line fills.
        if (TakeReadyLine(TidalLock.Shared.Delay, TidalLock.Shared.Delay) is { } ready)
        {
            _delayLine = ready;
            TidalLock.Shared.RecordingRolled(ready, LineStartedAt(ready));
            return;
        }

        try
        {
            _delayLine = DelayLine.Create(App.TidalLockRingFolder(_settings), format, TidalLock.Shared.Delay,
                                          TimeSpan.Zero, TidalLock.Shared.Delay + TimeSpan.FromSeconds(10));
        }
        catch (DelayLineException ex)
        {
            // The recording carries on regardless. Losing the delay must not cost the
            // operator the recording they actually pressed the button for.
            TidalLock.Shared.Fail(ex.Message);
            return;
        }

        _capture.Frame += _delayLine.Offer;

        // So the ledger on the monitoring page can say how many frames the ring turned away.
        DelayLine ring = _delayLine;
        _capture.ReportDelayDrops(() => ring.Dropped);

        // The station clock is reported, not depended on: the countdown runs off frames in
        // the line, so a timecode outage does not stop the delay.
        Timecode? rolledAt = _timecode.TryGetCurrent(out Timecode now) ? now : null;
        TidalLock.Shared.RecordingRolled(_delayLine, rolledAt);
    }

    /// <summary>
    /// Lets go of the delay line. The transmitter keeps its own reference and goes on
    /// draining, so the last minute of the recording still reaches air.
    /// </summary>
    /// <summary>
    /// Hands back the delay ring.
    ///
    /// Everything here up to the notification is cheap and has to happen in order on the UI
    /// thread. Letting go of the ring itself is neither: it joins the ring's own writer
    /// thread and then deletes a file that is gigabytes long, and both decks share one
    /// dispatcher — so doing it here froze the entire application, capture deck included,
    /// for as long as the disk took. That is what DISARM did.
    ///
    /// The field is cleared first, so nothing can reach a line that is on its way out, and
    /// the ring is reference counted: if the transmitter still holds it, this release only
    /// drops the deck's claim and the last one out does the disposing.
    /// </summary>
    private void ReleaseDelayLine()
    {
        if (_delayLine is not { } line) return;

        _delayLine = null;

        // The ready line is shared and outlives this lock: it is sealed when the recording stops
        // (ReleaseReadyLine), not when a lock lets go of it. Only this lock's claim on it goes.
        if (ReferenceEquals(line, _readyLine))
        {
            TidalLock.Shared.RecordingStopped();
            _ = Task.Run(line.Release);
            return;
        }

        _capture.Frame -= line.Offer;
        _capture.ReportDelayDrops(null);
        line.Seal();

        // Said out loud rather than left in a counter. A ring that could not keep up has put
        // gaps in what went to air, and an operator who does not know that cannot act on it.
        if (line.Fault is { } fault)
            SetStatus($"the delay line stopped: {fault}", true);
        else if (line.Dropped > 0)
            SetStatus($"the delay line dropped {line.Dropped} frame(s) - disk {line.Disk} could not keep up.", true);

        TidalLock.Shared.RecordingStopped();

        _ = Task.Run(() =>
        {
            try
            {
                line.Release();
            }
            catch (Exception ex)
            {
                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"The delay line did not close cleanly: {ex.Message}", @event: "delay.releasefailed");
            }
        });
    }

    // ------------------------------------------------------------------ the ready line

    /// <summary>
    /// A delay line that fills for as long as the deck records, whether anything is armed or not.
    ///
    /// <b>Why.</b> A line made at the moment of arming starts empty, so tidal lock and Go Live
    /// both used to send black for the whole delay before anything went to air - two minutes of
    /// black for a two-minute delay, on a recording that had been running for an hour and had
    /// those two minutes in hand all along. With this line already full, arming puts the picture
    /// to air at once, a delay behind the recorder. Only a recording younger than the delay
    /// still has to wait, because then the media genuinely is not there yet.
    ///
    /// <b>Shared.</b> The playback deck's lock and Live Edit's read it side by side, each its own
    /// distance behind. It is reference counted: this deck holds one claim, each lock that takes
    /// it another, each transmitter its own, and it is deleted when the last lets go.
    /// </summary>
    private DelayLine? _readyLine;

    /// <summary>
    /// Sizes to try, longest first: enough for the longest delay the playback deck offers or
    /// for what Live Edit last went live with, room for inserts included - whichever is more -
    /// and then smaller, for a disk that cannot hold that.
    /// </summary>
    private IEnumerable<TimeSpan> ReadySizes() =>
        new[]
        {
            Math.Max(300, _settings.LiveDelaySeconds + (int)LiveAir.UnlimitedInsertRoom.TotalSeconds),
            300,
            120,
        }
        .Distinct()
        .OrderByDescending(s => s)
        .Select(s => TimeSpan.FromSeconds(s));

    private void OpenReadyLine(CaptureFormat format)
    {
        if (!_settings.KeepDelayReady || _readyLine is not null || !_capture.IsRunning) return;

        // A format the transmitter cannot send is not worth keeping ready.
        if (!DelayFormats.TryMatch(format, out _, out _)) return;

        string? problem = null;

        foreach (TimeSpan size in ReadySizes())
        {
            try
            {
                // In RAM: what a transmitter could start from. The line's whole length is the delay and
                // every insert, and is not.
                TimeSpan keep = TimeSpan.FromSeconds(ReadyKeepFrames(1));
                if (keep > size) keep = size;

                _readyLine = DelayLine.Create(App.TidalLockRingFolder(_settings), format, size, TimeSpan.Zero,
                                              DelayInMemory(keep, LiveAir.UnlimitedInsertRoom, format),
                                              required: keep, ffmpeg: Ffmpeg.Locate(_settings.FfmpegPath));
                break;
            }
            catch (DelayLineException ex)
            {
                problem = ex.Message;
            }
        }

        if (_readyLine is not { } line)
        {
            ActivityLog.Shared.Warn(LogSource.Capture,
                $"DELAY  no delay is being kept ready ({problem}) - tidal lock and Go Live will fill " +
                "their delay from when they are armed.",
                @event: "delay.readyfailed", correlation: _capture.SessionId);
            return;
        }

        _capture.Frame += line.Offer;
        _capture.ReportDelayDrops(() => line.Dropped);
        RecordingPicture.Shared.Line = line;

        // Only what a transmitter could start from (see ReadyKeepFrames), and never more than the line
        // has room for: a longer delay chosen after this line opened would otherwise have every frame
        // written out of RAM to the disk from then on, with nothing on air. Go Live with that delay
        // gets a line of its own.
        int rate = line.FrameRate;
        line.KeepBehind(() => Math.Min(ReadyKeepFrames(rate), line.MemoryRoomFrames));

        ActivityLog.Shared.Info(LogSource.Capture,
            $"DELAY  the last {TidalLock.Describe(TimeSpan.FromSeconds(Math.Min(ReadyKeepFrames(rate), Math.Min(line.TargetFrames, line.MemoryRoomFrames)) / (double)line.FrameRate))} " +
            "of the recording is kept ready, so tidal lock and Go Live go to air as soon as they are armed.",
            @event: "delay.ready", correlation: _capture.SessionId, file: line.Path);
    }

    /// <summary>
    /// How much of the ready line is kept when nothing is reading it: the longest delay
    /// tidal lock or Go Live could start with - the deck's, Live Edit's setting, or one either
    /// has resolved - and not the headroom for inserts, which a transmitter only takes up once
    /// it is on air and holding the recording back (it holds its own frames then). At 120 s
    /// that is about 13 GB of a 41 GB ring. Asked from the line's flusher thread.
    /// </summary>
    private long ReadyKeepFrames(int rate)
    {
        double seconds = Math.Max(Math.Max(_settings.LiveDelaySeconds, TidalLock.Shared.Delay.TotalSeconds),
                                  LiveAir.Shared.Delay.TotalSeconds);
        return (long)Math.Ceiling(seconds * rate);
    }

    /// <summary>
    /// How much of a line to ask for in RAM: the delay and its guard, 12.4 GB for 120 s of 1080p25, since raw
    /// frames are 104 MB a second. What inserts add is taken as they need it, compressed (see DelayOverflow).
    /// Where it cannot be, the insert room has to be asked for up front, as much as memory can spare.
    /// </summary>
    private TimeSpan DelayInMemory(TimeSpan delay, TimeSpan headroom, CaptureFormat format) =>
        DelayLine.CanGrow(Ffmpeg.Locate(_settings.FfmpegPath), format, TimeSpan.FromSeconds(4))
            ? DelayLine.MemoryFor(delay)
            : delay + headroom + TimeSpan.FromSeconds(10);

    /// <summary>
    /// Cuts Go Live's insert room to what its line really has, so Live Edit refuses an insert that would
    /// push the delay out of RAM and onto the disk for the rest of the transmission.
    /// </summary>
    private void FitRoom(DelayLine line)
    {
        line.WaitForOverflow(TimeSpan.FromSeconds(3));

        TimeSpan room = TimeSpan.FromSeconds(line.RoomFrames / (double)Math.Max(1, line.FrameRate)) - LiveAir.Shared.Delay;
        if (room >= LiveAir.Shared.Headroom) return;

        if (room < TimeSpan.Zero) room = TimeSpan.Zero;

        ActivityLog.Shared.Info(LogSource.Capture,
            $"DELAY  room for {TidalLock.Describe(room)} of inserts in all: as much as the delay line can hold behind a delay of " +
            $"{TidalLock.Describe(LiveAir.Shared.Delay)} with this computer's memory. Live Edit refuses a longer insert. " +
            "A shorter delay or more memory makes more room.",
            @event: "delay.insertroom", correlation: _capture.SessionId);

        LiveAir.Shared.FitHeadroom(room);
    }

    /// <summary>
    /// The ready line, with a claim taken on it for a lock - when there is one, it has
    /// <paramref name="room"/>, and it still holds the last <paramref name="history"/> of the
    /// recording. Null otherwise, and the lock makes a line of its own.
    /// </summary>
    private DelayLine? TakeReadyLine(TimeSpan room, TimeSpan history)
    {
        if (_readyLine is not { } ready || ready.IsSealed) return null;

        long frames = (long)Math.Ceiling(room.TotalSeconds * ready.FrameRate);
        if (ready.TargetFrames < frames || ready.RoomFrames < frames) return null;

        // A delay set longer than the line was keeping, after it had given the older frames
        // back to the disk: starting it a delay behind would read frames that are gone.
        long behind = (long)Math.Ceiling(history.TotalSeconds * ready.FrameRate);
        if (Math.Max(0, ready.FramesWritten - behind) < ready.OldestHeld)
        {
            ActivityLog.Shared.Info(LogSource.Capture,
                $"DELAY  the ready line holds only the last {new Timecode(ready.FramesWritten - ready.OldestHeld, ready.FrameRate)}, " +
                $"less than the {new Timecode(behind, ready.FrameRate)} asked for, so this delay fills from now.",
                @event: "delay.readyshort", correlation: _capture.SessionId);
            return null;
        }

        ready.AddRef();
        return ready;
    }

    /// <summary>
    /// The delay that starts a transmission at the recording's first frame - now, or once the
    /// first segment is recorded - worked out against the ready line, which is the one line that
    /// holds the recording from its beginning.
    ///
    /// Without it, the line a lock makes for itself begins when it is armed, so "the first
    /// frame" can only mean that moment: from the first segment is then no delay, and when it is
    /// ready is a segment's length.
    /// </summary>
    /// <param name="headroom">Room a line must keep spare for inserts; it shortens how far back it reaches.</param>
    private TimeSpan ResolveStart(DelayStart start, TimeSpan headroom, int rate, string who)
    {
        DelayLine? ready = _readyLine is { IsSealed: false } r ? r : null;

        long written = ready?.FramesWritten ?? 0;
        long segment = (long)Math.Max(1, _settings.RecordingSegmentSeconds) * rate;
        long reach = ready is null
            ? long.MaxValue
            : ready.TargetFrames - (long)Math.Ceiling(headroom.TotalSeconds * rate);

        // And no further back than a transmitter on it may be.
        if (ready is not null) reach = Math.Min(reach, ready.MemoryRoomFrames);

        // Once the line has let older frames go - given back to the disk, or out of RAM unspilled -
        // no further back than it still holds, less a couple of seconds for those let go while
        // this is armed.
        if (ready is not null && ready.OldestHeld > Math.Max(0, written - ready.SlotCount))
            reach = Math.Min(reach, written - ready.OldestHeld - 2L * rate);

        long frames = TidalLock.FramesFor(start, 0, written, segment, reach);
        var delay = new Timecode(frames, rate);

        string said = written > reach
            ? $"{who} starts {delay} behind - the first segment is no longer held (only the last " +
              $"{new Timecode(reach, rate)} is), so it starts from the oldest frame there is."
            : written >= segment || start == DelayStart.FromFirstSegment
                ? $"{who} starts from the first segment of the recording, {delay} behind the recorder."
                : $"{who} starts from the first segment once it is recorded - on air in " +
                  $"{new Timecode(Math.Max(0, frames - written), rate)}, {delay} behind.";

        ActivityLog.Shared.Info(LogSource.Capture, said, @event: "delay.fromstart", correlation: _capture.SessionId);

        return TimeSpan.FromSeconds(frames / (double)rate);
    }

    /// <summary>The station time the line's first frame was taken at, for the lock's log line.</summary>
    private Timecode? LineStartedAt(DelayLine line) =>
        _timecode.TryGetCurrent(out Timecode now) ? now.AddWrapping(-line.FramesWritten) : null;

    /// <summary>
    /// The recording has stopped: no more frames, so whatever is reading it plays out and finishes.
    /// With <paramref name="wait"/>, let go on this thread, so that if nothing else holds it its RAM
    /// is back before this returns - for a line about to be opened in its place.
    /// </summary>
    private void ReleaseReadyLine(bool wait = false)
    {
        if (_readyLine is not { } line) return;

        _readyLine = null;
        RecordingPicture.Shared.Line = null;

        _capture.Frame -= line.Offer;
        _capture.ReportDelayDrops(null);
        line.Seal();

        void Release()
        {
            try { line.Release(); }
            catch (Exception ex)
            {
                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"The ready delay line did not close cleanly: {ex.Message}", @event: "delay.releasefailed");
            }
        }

        if (wait) Release();
        else _ = Task.Run(Release);
    }

    // ------------------------------------------------------------------ Live Edit's line

    /// <summary>
    /// The delay line Live Edit goes live from - a second line, beside tidal lock's rather than
    /// instead of it, so the playback deck's delay and Live Edit's never share a ring or a state.
    /// </summary>
    private DelayLine? _liveLine;

    private void OnLiveAirChanged(LiveAir air)
    {
        Dispatcher.BeginInvoke(() =>
        {
            switch (air.State)
            {
                case LiveAirState.Armed when _liveLine is null:
                    TryOpenLiveLine();
                    break;

                case LiveAirState.Off or LiveAirState.Failed:
                    ReleaseLiveLine();
                    break;
            }
        });
    }

    /// <summary>
    /// Opens Live Edit's line if it has asked for one and there is a recording to feed it.
    /// Idempotent, and called from both directions - going live and then recording, or recording
    /// and then going live.
    /// </summary>
    private void TryOpenLiveLine()
    {
        if (LiveAir.Shared.State != LiveAirState.Armed) return;
        if (_liveLine is not null) return;
        if (!_capture.IsRunning || _captureFormat is not { } format) return;

        if (!DelayFormats.TryMatch(format, out _, out string? why))
        {
            LiveAir.Shared.Fail(why!);
            return;
        }

        if (LiveAir.Shared.Start != DelayStart.Fixed)
            LiveAir.Shared.Resolve(ResolveStart(LiveAir.Shared.Start, LiveAir.Shared.Headroom, format.FrameRate, "Go Live"));

        // Tried out as the recording rolled, so this is not normally a wait at all.
        _readyLine?.WaitForOverflow(TimeSpan.FromSeconds(3));

        // Straight on air from the line that has been filling all along, when it has room for the
        // delay and for the inserts to grow it into.
        if (TakeReadyLine(LiveAir.Shared.Delay + LiveAir.Shared.Headroom, LiveAir.Shared.Delay) is { } ready)
        {
            _liveLine = ready;
            LiveAir.Shared.RecordingRolled(ready, PipelineState.Shared.RecordingStartedAt);
            return;
        }

        // The ready line holds the delay but not all the headroom asked for. Gone live from it all the
        // same, with the headroom it does have: a line of its own would have the same memory to hold
        // its delay in, and would have to fill it first.
        if (TakeReadyLine(LiveAir.Shared.Delay, LiveAir.Shared.Delay) is { } shorter)
        {
            FitRoom(shorter);

            _liveLine = shorter;
            LiveAir.Shared.RecordingRolled(shorter, PipelineState.Shared.RecordingStartedAt);
            return;
        }

        // The ready line cannot serve this delay, and only one line holds its delay in RAM. Let it
        // go first, and wait for it, so the RAM goes to the line about to go on air rather than
        // staying with one nothing will read. Kept beside it, the two would want 27 GB at 120 s,
        // or the new one would get the scraps and play most of its delay from disk. It comes back
        // once this line has closed (ReopenReadyLineAfter).
        if (_readyLine is not null)
        {
            ActivityLog.Shared.Info(LogSource.Capture,
                "DELAY  Go Live needs a line of its own, so the line kept ready is let go and its RAM goes to the new one.",
                @event: "delay.readyreleased", correlation: _capture.SessionId);

            ReleaseReadyLine(wait: true);
        }

        DelayLine line;

        try
        {
            line = DelayLine.Create(App.TidalLockRingFolder(_settings), format,
                                    LiveAir.Shared.Delay, LiveAir.Shared.Headroom,
                                    DelayInMemory(LiveAir.Shared.Delay, LiveAir.Shared.Headroom, format),
                                    required: LiveAir.Shared.Delay, ffmpeg: Ffmpeg.Locate(_settings.FfmpegPath));
        }
        catch (DelayLineException ex)
        {
            LiveAir.Shared.Fail(ex.Message);
            Dispatcher.BeginInvoke(() => OpenReadyLine(format));
            return;
        }

        _liveLine = line;
        _capture.Frame += line.Offer;
        FitRoom(line);
        ReopenReadyLineAfter(line);

        // The REC view reads the newest frames of the recording, which this line holds as well.
        RecordingPicture.Shared.Line = line;

        LiveAir.Shared.RecordingRolled(line, PipelineState.Shared.RecordingStartedAt);
    }

    /// <summary>
    /// Opens the ready line again once <paramref name="line"/> has closed and given its RAM back -
    /// not as soon as Go Live ends, because the transmitter plays out the rest of the delay first,
    /// and a ready line opened meanwhile would find the RAM taken and write every frame to disk.
    /// </summary>
    private void ReopenReadyLineAfter(DelayLine line)
    {
        line.Closed += _ => Dispatcher.BeginInvoke(() =>
        {
            if (DelayLine.MemoryRingHeld || _captureFormat is not { } format) return;
            OpenReadyLine(format);
        });
    }

    /// <summary>
    /// Lets go of Live Edit's line. Sealed, so the transmitter plays out what is in it, and
    /// released off the UI thread for the same reason as tidal lock's - closing a ring is a
    /// join and the deletion of a large file.
    /// </summary>
    private void ReleaseLiveLine()
    {
        if (_liveLine is not { } line) return;

        _liveLine = null;

        if (ReferenceEquals(line, _readyLine))
        {
            LiveAir.Shared.RecordingStopped();
            _ = Task.Run(line.Release);
            return;
        }

        _capture.Frame -= line.Offer;
        line.Seal();

        if (ReferenceEquals(RecordingPicture.Shared.Line, line)) RecordingPicture.Shared.Line = null;

        LiveAir.Shared.RecordingStopped();

        _ = Task.Run(() =>
        {
            try { line.Release(); }
            catch (Exception ex)
            {
                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"Live Edit's delay line did not close cleanly: {ex.Message}", @event: "liveair.releasefailed");
            }
        });
    }

    private async void StopRecording()
    {
        if (!_recording && !_capture.IsRunning) return;

        _recording = false;
        _recordLimit = null;
        RecordText.Text = "Stopping...";

        _airborneAudio = null;
        RefreshCaptureAudioState();

        // Which recording this was, before the state that names it is cleared.
        string? endedFolder = _recordFolder ?? IngestLibrary.LiveRecordingFolder();
        _recordFolder = null;

        // The strip and the delay options both read this. A panel still saying RECORDING ten
        // minutes after the deck stopped is the lie PipelineState exists to avoid.
        PipelineState.Shared.ClearCapture();

        // Stop joins the capture thread so the encoder can finalise the file, which takes
        // long enough to be worth keeping off the UI thread.
        // Stopped first, so the capture thread has joined and no further frame can be offered
        // to a line that is about to be sealed.
        await Task.Run(() => _capture.Stop());

        ReleaseDelayLine();
        ReleaseLiveLine();
        ReleaseReadyLine();

        UpdateRecordUi();
        RefreshClips();

        TidyIngestFolder(endedFolder);

        // The recorder held the receiver; the preview can have it back.
        StartPreview();
    }

    /// <summary>A recording's ingest folder, made when it started, removed again if nothing was ever put in it.</summary>
    private void TidyIngestFolder(string? endedFolder)
    {
        if (endedFolder is null) return;

        string ingestRoot = IngestLibrary.RootFor(_settings);

        _ = Task.Run(() =>
        {
            if (IngestLibrary.RemoveIfEmpty(ingestRoot, endedFolder))
                ActivityLog.Shared.Info(LogSource.Capture,
                    $"The ingest folder for {endedFolder} was removed: the recording ended with nothing exported or dropped into it.",
                    @event: "capture.ingestfolderremoved", file: IngestLibrary.FolderFor(ingestRoot, endedFolder));
        });
    }

    /// <summary>The Set Duration field, or null when it is empty or zero.</summary>
    private TimeSpan? ParseSetDuration(int rate)
    {
        if (!Timecode.TryParse(SetDurationBox.Text, rate, out Timecode value, out _)) return null;
        return value.TotalFrames <= 0 ? null : TimeSpan.FromSeconds(value.TotalSeconds);
    }

    private void UpdateRecordUi()
    {
        bool live = _recording || _capture.IsRunning;

        RecordText.Text = live ? "Recording" : "Record";
        RecordText.Foreground = (Brush)FindResource(live ? "IpMint" : "IpText");
        StopRecordButton.Foreground = (Brush)FindResource(live ? "IpText" : "IpMuted");

        // The receiver cannot be moved out from under a running recording, and neither can the
        // segment length: the encoder is told it once, when it starts.
        BoardBox.IsEnabled = PortBox.IsEnabled = SegmentCombo.IsEnabled = !live;
        InputBox.IsEnabled = IpUrlBox.IsEnabled = !live;

        // Nor can the folders: the recorder, the segment watch and the storage limit are all
        // told them once. Moving them mid-recording left the limit policing an empty folder.
        HighResBox.IsEnabled = LowResBox.IsEnabled = HighResBrowse.IsEnabled = LowResBrowse.IsEnabled = !live;

        // Nor the delay folder: the ring files are already open on it.
        DelayPathBox.IsEnabled = DelayPathBrowse.IsEnabled = !live;
    }

    private void OnCaptureMessage(string text, bool problem) =>
        Dispatcher.BeginInvoke(() => SetStatus(text, problem));

    /// <summary>
    /// What the recording actually turned out to be.
    ///
    /// This is the richest thing the recorder says — how many frames it really got, whether it
    /// ran the length it was asked for, the format it locked to, and why it stopped if it
    /// stopped badly — and until now the deck had no subscriber for it at all. It went to the
    /// ingest controller and nowhere else, so a recording made from this deck finished without
    /// leaving any account of itself.
    ///
    /// Raised on the capture thread, after ffmpeg has closed its files.
    /// </summary>
    private void OnCaptureFinished(CaptureResult result)
    {
        RecordingPicture.Shared.Clear();

        string length = result.Format is { } format && format.FrameRate > 0
            ? new Timecode(result.Frames, format.FrameRate).ToString()
            : $"{result.Frames} frames";

        string outcome = result.Error is { } error
            ? $"failed: {error}"
            : result.ReachedFrameLimit ? "ran its full length" : "stopped early";

        ActivityLog.Shared.Write(
            LogSource.Capture,
            result.Error is null ? LogLevel.Ok : LogLevel.Error,
            $"Recording {result.Request.NamePrefix} finished - {length} recorded, {outcome}.",
            @event: "capture.finished",
            correlation: result.SessionId,
            file: result.Request.Folder,
            detail: $"frames {result.Frames}\nformat {result.Format?.Name ?? "unknown"}\n" +
                    $"folder {result.Request.Folder}\nreached limit {result.ReachedFrameLimit}");

        // The encoder has closed its files, so the last segment is on the disk now and this
        // is the one look that can see it. Then the watch is done with.
        AnnounceSegments();
        _segments = null;
        _previousSegments = null;
        _segmentSession = null;

        _captureFormat = null;

        // The strip stops claiming a recording the moment there is not one. Doing it here
        // rather than in the Stop handler covers the recorder ending on its own, which is
        // exactly the case where a stale "RECORDING" would be a lie.
        PipelineState.Shared.ClearCapture();
    }

    /// <summary>
    /// The format the receiver locked to on the current recording, or null when nothing is
    /// recording.
    ///
    /// Kept because tidal lock can now be armed part-way through a recording, and a delay line
    /// has to be sized from the format that is actually on the wire. The recorder announces it
    /// once, at the start; without remembering it, arming later has nothing to build from.
    /// </summary>
    private CaptureFormat? _captureFormat;

    /// <summary>The format the receiver locked to, which was previously only noticed by tidal lock.</summary>
    private void OnCaptureFormat(CaptureFormat format)
    {
        _captureFormat = format;

        // When this recording rolled, as its folder name says - the start Live Edit places every
        // segment from - counted at the rate the receiver locked to, so a frame number from the
        // recorder or the transmitter is added to it directly. Not a fresh reading of the
        // station clock: two starts is how the playback deck and Live Edit came to disagree.
        PipelineState.Shared.RecordingStart =
            new Timecode(TimelineZoom.FrameOfDay(_recordRolledAt, format.FrameRate), format.FrameRate);
        PipelineState.Shared.RecordingStartedAt = _recordRolledAt;

        ActivityLog.Shared.Info(LogSource.Capture,
            $"Receiver locked to {format.Name} ({format.Width}x{format.Height} @ {format.FrameRate}).",
            @event: "capture.format", correlation: _capture.SessionId);

        // Armed before the recording rolled: this is the moment there is finally a format to
        // size a ring from.
        // The ready line first - the dispatcher keeps this order - so a lock armed before the
        // recording rolled takes it rather than making a line of its own.
        Dispatcher.BeginInvoke(() => OpenReadyLine(format));
        Dispatcher.BeginInvoke(TryOpenDelayLine);
        Dispatcher.BeginInvoke(TryOpenLiveLine);
    }

    /// <summary>
    /// Starts the delay line if tidal lock wants one and everything it needs is here.
    ///
    /// Called from both directions, because either can happen first: arming and then
    /// recording, or — the case that did not work before — recording and then arming. The
    /// recorder only announces its format once, at the start, so arming half an hour into a
    /// recording used to find nothing listening and silently wait for the next one.
    ///
    /// Idempotent: it is safe to call whenever anything changes, which is what lets both
    /// paths simply call it rather than each knowing what the other has already done.
    /// </summary>
    private void TryOpenDelayLine()
    {
        if (TidalLock.Shared.State != TidalLockState.Armed) return;
        if (_delayLine is not null) return;
        if (!_capture.IsRunning || _captureFormat is not { } format) return;

        OpenDelayLine(format);
    }

    /// <summary>
    /// Tidal lock changed somewhere — most likely on the playback deck, which is where it is
    /// armed and disarmed.
    ///
    /// Arming while a recording is already running opens a line immediately. Disarming lets
    /// this one go, so arming again starts a fresh delay rather than rejoining the old one
    /// part-filled: an operator who disarms and re-arms is asking for a minute from now, not
    /// for whatever was left in the ring.
    /// </summary>
    private void OnTidalLockChanged(TidalLock lockState)
    {
        Dispatcher.BeginInvoke(() =>
        {
            switch (lockState.State)
            {
                case TidalLockState.Armed when _delayLine is null:
                    TryOpenDelayLine();
                    break;

                case TidalLockState.Off or TidalLockState.Failed:
                    ReleaseDelayLine();
                    break;
            }
        });
    }

    /// <summary>
    /// The picture while recording. The card allows one open handle per input, so the shell's
    /// own preview steps aside when the recorder claims the receiver — and the recorder hands
    /// back the frames it is already reading, which is what keeps the monitor live across the
    /// handover instead of going dark for the length of the recording.
    /// </summary>
    /// <summary>1 while a recorded frame is on its way to the UI thread and not yet drawn.</summary>
    private int _tapInFlight;

    /// <summary>
    /// The confidence picture while a recording is running, taken from the recorder's own tap.
    ///
    /// <b>At most one frame is in flight, and that is the fix for the preview lagging once
    /// recording starts.</b> Every frame used to be posted to the dispatcher unconditionally.
    /// When the UI thread was busy — and during a recording it is: two timers, a growing log
    /// panel, meters — the posts queued without limit, so the picture fell further and further
    /// behind the receiver and then jumped. That is what a lagging, delayed preview is.
    ///
    /// It was also unsafe. There is one tap buffer, overwritten here on the capture thread,
    /// while queued callbacks had yet to read it: a late frame could be drawn half old and half
    /// new. With one frame outstanding the single buffer is sound again.
    ///
    /// Dropping is right for a monitor. The next frame is 40 ms away and more current than the
    /// one discarded, and nothing recorded is affected — this is the picture on the glass.
    ///
    /// The idle preview went through the same fault and the same fix; this is the other half of
    /// it, which only runs while recording and so was missed.
    /// </summary>
    private void OnCapturePreviewFrame(byte[] bgra, int width, int height)
    {
        // Minimised: two megabytes copied and drawn for every frame, into a window nobody can see.
        // The picture is back with the first frame after it is restored.
        if (Volatile.Read(ref _minimised)) return;

        if (Interlocked.Exchange(ref _tapInFlight, 1) == 1) return;

        // Copied here, on the capture thread, because the recorder reuses its buffers and the
        // write into the bitmap happens a hop later.
        byte[]? buffer = _tapBuffer;

        if (buffer is null || buffer.Length != bgra.Length)
            _tapBuffer = buffer = new byte[bgra.Length];

        Buffer.BlockCopy(bgra, 0, buffer, 0, bgra.Length);

        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (_tapBitmap is null || _tapBitmap.PixelWidth != width || _tapBitmap.PixelHeight != height)
                    _tapBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);

                _tapBitmap.WritePixels(new Int32Rect(0, 0, width, height), buffer, width * 4, 0);

                PreviewImage.Source = _tapBitmap;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
            finally
            {
                // In a finally: a throw here must not wedge the preview shut for the rest of
                // the recording.
                Volatile.Write(ref _tapInFlight, 0);
            }
        }, DispatcherPriority.Render);
    }

    private void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source is not BitmapSource source)
        {
            SetStatus("no frame to save yet.", true);
            return;
        }

        try
        {
            // Where snapshots always went: the store, or the high-res folder when the two are apart.
            string folder = Store.Root ?? Store.High;
            Directory.CreateDirectory(folder);

            string path = Path.Combine(folder, $"snapshot_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");

            // The preview bitmap is written to in place, so the encoder gets a copy of its
            // own rather than whatever the next frame turns it into.
            BitmapSource frame = source.Clone();
            frame.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));

            using (FileStream file = File.Create(path)) encoder.Save(file);

            SetStatus($"saved {Path.GetFileName(path)}", false);
        }
        catch (Exception ex)
        {
            SetStatus($"snapshot failed: {ex.Message}", true);
        }
    }

    // ------------------------------------------------------------------ clock

    /// <summary>
    /// The master clock, redrawn every 25 ms so the frame field counts rather than steps.
    /// <see cref="TimecodeService"/> free-wheels between server polls and slews the
    /// disagreement out, so this only has to ask it what the time is.
    /// </summary>
    /// <summary>
    /// Puts a change the operator made on this deck into the record.
    ///
    /// None of these were written down anywhere. `SetStatus` is one label that the next message
    /// overwrites, and a change to what is being monitored — or worse, to the recording profile
    /// that the EDL also records with — left no trace at all. "Why does this clip sound like
    /// that" was an unanswerable question.
    ///
    /// Correlated to the recording when one is running, so the change and the file it affected
    /// are the same thread on the monitoring page.
    /// </summary>
    /// <summary>
    /// Every audio choice on the deck, into the record.
    ///
    /// <paramref name="file"/> matters for the added tracks: a line naming a file that cannot be
    /// searched for by path is a line that cannot answer "which bed was that", and two files
    /// called english.wav in different folders are not the same audio.
    /// </summary>
    private void LogAudio(string message, string @event, LogLevel level = LogLevel.Info,
                          string? file = null, string? detail = null) =>
        ActivityLog.Shared.Write(LogSource.Capture, level, message, @event,
                                 correlation: _capture.IsRunning ? _capture.SessionId : null,
                                 file: file, detail: detail);

    /// <summary>
    /// Counts what the store's masters are encoded with, and says so once per listing.
    ///
    /// The per-clip label answers "is this one converted"; this answers "how far through is
    /// the store", which is the question an operator actually has after a format change. It
    /// goes to the record rather than a label so the answer is still there tomorrow, and only
    /// when the split changes — a line saying the same thing every refresh is noise.
    /// </summary>
    private void ReportCodecs(IReadOnlyList<CapturedClip> clips)
    {
        string summary = string.Join(", ",
            clips.Where(c => c.HasMaster)
                 .GroupBy(c => c.MasterCodec ?? "unread")
                 .OrderByDescending(g => g.Count())
                 .Select(g => $"{g.Count()} {g.Key}"));

        int orphans = clips.Count(c => c.MasterPath is null && !c.StillBeingWritten);

        if (summary.Length == 0 && orphans == 0) return;

        string line = $"Store: {summary}" + (orphans > 0 ? $", {orphans} with no master" : "") + ".";

        if (line == _lastCodecSummary) return;
        _lastCodecSummary = line;

        ActivityLog.Shared.Info(LogSource.Media, line, "media.codecs");
    }

    private string _lastCodecSummary = "";

    // ------------------------------------------------------------------ storage limit

    /// <summary>
    /// What the store may grow to. Zero is the default and means no limit at all.
    ///
    /// Round numbers rather than a free-text box: the value decides when recordings start
    /// being deleted, and a typo in a field like that is a typo that throws away footage.
    /// </summary>
    private static readonly IReadOnlyList<RecordingOption<int>> StorageLimits = new[]
    {
        new RecordingOption<int>(0, "No limit"),
        new RecordingOption<int>(100, "100 GB"),
        new RecordingOption<int>(200, "200 GB"),
        new RecordingOption<int>(500, "500 GB"),
        new RecordingOption<int>(1000, "1 TB"),
        new RecordingOption<int>(2000, "2 TB"),
    };

    private int HighLimitGb => (HighLimitCombo.SelectedItem as RecordingOption<int>)?.Value ?? 0;
    private int LowLimitGb => (LowLimitCombo.SelectedItem as RecordingOption<int>)?.Value ?? 0;

    /// <summary>The slow tick is twice a second; a sweep every ten seconds is often enough.</summary>
    private const int StorageTicksApart = 20;

    private int _storageTicks;

    private static readonly IReadOnlyList<RecordingOption<bool>> DelayReadyChoices = new[]
    {
        new RecordingOption<bool>(true, "On (instant air)"),
        new RecordingOption<bool>(false, "Off (no ring on disk)"),
    };

    /// <summary>
    /// Whether a recording keeps a delay ring filling before anything is armed. On by default: it is
    /// what puts tidal lock and Go Live to air at once. It costs a ring file on the delay folder's
    /// drive and that drive's write speed (about 104 MB/s at 1080p25), and since the ring is written
    /// ahead to disk, only a few seconds of it in memory.
    /// </summary>
    private void DelayReady_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DelayReadyCombo.SelectedItem is not RecordingOption<bool> choice) return;

        _settings.KeepDelayReady = choice.Value;
        _settings.Save();

        ActivityLog.Shared.Info(LogSource.Capture,
            choice.Value
                ? "Delay kept ready from the next recording: tidal lock and Go Live go to air as soon as they are armed."
                : "No delay kept ready from the next recording: tidal lock and Go Live will fill their delay after they are armed.",
            @event: "delay.readychoice");
    }

    /// <summary>The delay's memory limit: automatic (half the machine's memory), or a size. See <see cref="AppSettings.DelayRamLimitGb"/>.</summary>
    private static readonly IReadOnlyList<RecordingOption<int>> DelayRamChoices = new[]
    {
        new RecordingOption<int>(0, $"Auto ({DelayLine.AutomaticMemoryLimit / (double)(1L << 30):F0} GB)"),
        new RecordingOption<int>(8, "8 GB"),
        new RecordingOption<int>(12, "12 GB"),
        new RecordingOption<int>(16, "16 GB"),
        new RecordingOption<int>(24, "24 GB"),
        new RecordingOption<int>(32, "32 GB"),
        new RecordingOption<int>(48, "48 GB"),
    };

    private void DelayRam_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DelayRamCombo.SelectedItem is not RecordingOption<int> choice) return;

        _settings.DelayRamLimitGb = choice.Value;
        _settings.Save();
        DelayLine.MemoryLimitSetting = Math.Max(0, choice.Value) * (1L << 30);

        ActivityLog.Shared.Info(LogSource.Capture,
            $"DELAY  memory limit {choice.Label}: the delay's ring and its inserts together never take more. " +
            "The ring takes it from the next recording; inserts at once.",
            @event: "delay.ramlimit");
    }

    private void StorageLimit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        _settings.HighResLimitGb = HighLimitGb;
        _settings.LowResLimitGb = LowLimitGb;
        _settings.RecordingStorageLimitGb = HighLimitGb;
        ShowStorage();

        ActivityLog.Shared.Info(LogSource.Media,
            $"Storage limits: high-res {(HighLimitGb == 0 ? "none" : $"{HighLimitGb} GB")}, " +
            $"low-res {(LowLimitGb == 0 ? "none" : $"{LowLimitGb} GB")}. Past a limit the oldest " +
            "recordings in that folder are deleted to make room for the newest.",
            @event: "media.limit");

        // Applied straight away rather than at the next recording: a limit lowered below what
        // is already on disk should take effect when it is set, not hours later.
        EnforceStorageLimit();
    }

    private bool _measuring;

    /// <summary>
    /// Shows what each folder is using against its limit, whether recording or not. Measured
    /// off the UI thread: it lists every file in both folders.
    /// </summary>
    private void ShowStorage()
    {
        if (StorageNote is null || _measuring) return;

        _measuring = true;
        StorePaths store = Store;

        Task.Run(() => StorageWarden.Size(store)).ContinueWith(t =>
        {
            _measuring = false;
            if (t.IsCompletedSuccessfully) ShowStorage(t.Result.High, t.Result.Low);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ShowStorage(long high, long low)
    {
        static string Of(long used, int limitGb) =>
            limitGb == 0 ? StorageSweep.Size(used) : $"{StorageSweep.Size(used)} of {limitGb} GB";

        StorageNote.Text = $"high {Of(high, HighLimitGb)}  ·  low {Of(low, LowLimitGb)}";

        bool over = (HighLimitGb > 0 && high > HighLimitGb * (1L << 30)) ||
                    (LowLimitGb > 0 && low > LowLimitGb * (1L << 30));

        StorageNote.Foreground = (Brush)FindResource(over ? "Warn" : "IpDim");
    }

    /// <summary>
    /// Makes room by deleting the oldest recordings, and says what it deleted.
    ///
    /// Run on the slow tick while recording, because the store only grows while something is
    /// writing to it, and a directory scan is not something to do forty times a second. The
    /// warden itself will not touch a file written in the last couple of minutes, so the
    /// segment currently open is never the one that goes.
    /// </summary>
    private void EnforceStorageLimit()
    {
        long high = HighLimitGb * (1L << 30), low = LowLimitGb * (1L << 30);
        if (high <= 0 && low <= 0) return;

        StorePaths store = _recording && _segmentRoot is { } recording ? recording : Store;

        Task.Run(() => StorageWarden.Enforce(store, high, low, DateTime.UtcNow))
            .ContinueWith(t =>
            {
                // A sweep that threw means the limit is not being enforced and the store keeps
                // growing. The successful case has always been written down; the failure
                // mattered more and was not.
                if (t.IsFaulted)
                {
                    ActivityLog.Shared.Error(LogSource.Media,
                        $"The storage limit could not be enforced: " +
                        $"{t.Exception?.GetBaseException().Message}",
                        @event: "media.limitfailed", file: store.High);
                    return;
                }

                (StorageSweep highSweep, StorageSweep lowSweep) = t.Result;

                if (highSweep.DidAnything)
                    ActivityLog.Shared.Warn(LogSource.Media,
                        $"High-res storage limit reached - {highSweep}.", @event: "media.pruned", file: store.High);

                if (lowSweep.DidAnything)
                    ActivityLog.Shared.Warn(LogSource.Media,
                        $"Low-res storage limit reached - {lowSweep}.", @event: "media.pruned", file: store.Low);

                // The sweep measured both folders; shown from that rather than measured again.
                Dispatcher.BeginInvoke(() =>
                {
                    ShowStorage(highSweep.AfterBytes, lowSweep.AfterBytes);
                    if (highSweep.DidAnything || lowSweep.DidAnything) RefreshClips();
                });
            }, TaskScheduler.Default);
    }


    // ------------------------------------------------------------------ segments

    /// <summary>
    /// Watches the store for each segment as ffmpeg finishes it, so the record can say what
    /// was actually written: two minutes, this many bytes, both halves. Null between
    /// recordings.
    /// </summary>
    private SegmentWatch? _segments;

    /// <summary>The watch on the day before's folder, once a recording has run past midnight.</summary>
    private SegmentWatch? _previousSegments;

    /// <summary>The store and file prefix the recording's watch was made with, for the new day's.</summary>
    private StorePaths? _segmentRoot;
    private string? _segmentPrefix;

    /// <summary>
    /// The recording has run past midnight and carried on into a folder of the new day. Nothing
    /// else about it has changed - it is the same recording, the same frame count, the same
    /// delay - so only the segment watch moves, and the old one is kept for its last segment.
    /// </summary>
    private void OnCaptureRolled(RecordingNames names) => MoveSegmentWatch(names, newDay: true);

    /// <summary>
    /// A broken encoder was replaced: the same recording, frame count and delay, carried on into a
    /// folder of its own - for the segment watch, exactly what midnight is.
    /// </summary>
    private void OnEncoderReplaced(RecordingNames names) => MoveSegmentWatch(names, newDay: false);

    private void MoveSegmentWatch(RecordingNames names, bool newDay)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_segments is null || _segmentRoot is not { } folder) return;

            // The last segment of the one before is still announced from here.
            _previousSegments = _segments;
            _segments = new SegmentWatch(folder, _segmentPrefix ?? "", _recordStartedUtc, names.Folder);

            ActivityLog.Shared.Ok(LogSource.Capture,
                (newDay ? "NEW DAY  the recording carries on into folder " : "NEW ENCODER  the recording carries on into folder ") +
                $"{names.Folder}, segments from {names.FirstFile(RecordingProfile.LowRes.Extension)}. Nothing stopped.",
                @event: newDay ? "capture.newday" : "capture.newencoder",
                correlation: _capture.SessionId,
                file: Path.Combine(folder.Low, names.Folder),
                detail: $"folder {names.Folder}\nfirst number {names.Start}");
        });
    }

    /// <summary>The session the watch belongs to, so its lines are filed under the right recording.</summary>
    private string? _segmentSession;

    /// <summary>
    /// The rate the recording rolled at, kept here because the last look happens on the
    /// capture thread when the encoder finishes, and a combo box cannot be read from there.
    /// </summary>
    private int _segmentRate = 25;

    /// <summary>
    /// Announces every segment that has been finished since the last look.
    ///
    /// Off the UI thread: each unfinished candidate costs an open and a few reads, and the
    /// master index lists a folder. Small, but not something the clock tick should wait on.
    /// Nothing here reads a control, because the last call comes from the capture thread.
    /// </summary>
    private void AnnounceSegments()
    {
        if (_segments is not { } current) return;

        int rate = _segmentRate;
        string? session = _segmentSession;

        // The day before's folder too, after midnight: its last segment is finalised a moment
        // after the handover, by an encoder closing down in the background.
        SegmentWatch[] watches = _previousSegments is { } previous ? new[] { previous, current } : new[] { current };

        Task.Run(() =>
        {
            foreach (CompletedSegment segment in watches.SelectMany(w => w.Poll()))
            {
                string length = segment.Duration is { } d
                    ? new Timecode((long)Math.Round(d.TotalSeconds * rate), rate).ToString()
                    : "unknown length";

                // Name, size and where it is, in the line itself: the operator asked for all
                // three to be readable without opening the detail. A proxy and a master are
                // announced apart, because the master runs five minutes and the proxy less.
                string what = segment.IsMaster ? "master" : "segment";
                string kind = segment.IsMaster ? "master" : "proxy";

                ActivityLog.Shared.Ok(LogSource.Capture,
                    $"SAVED {what} {segment.Number} - {length}: " +
                    $"{kind} {Path.GetFileName(segment.Path)} {CompletedSegment.Size(segment.Bytes)} " +
                    $"in {Path.GetDirectoryName(segment.Path)}.",
                    @event: segment.IsMaster ? "capture.master" : "capture.segment",
                    correlation: session,
                    file: segment.Path,
                    detail: $"{what} {segment.Number}\n" +
                            $"duration {segment.Duration?.TotalSeconds:F2} s\n" +
                            $"{kind} {segment.Path}\n{kind} bytes {segment.Bytes}");
            }

        });
    }

    // ------------------------------------------------------------------ added audio tracks

    private readonly ObservableCollection<CaptureAudioRow> _captureAudio = new();

    /// <summary>As many as an ingest takes, for the same reason: the file has to stay sane.</summary>
    private const int MaxCaptureAudioTracks = 8;

    private void AddCaptureAudio_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select audio to record alongside the receiver",
            Filter = "Audio files|*.wav;*.mp3;*.aac;*.m4a;*.flac;*.ogg;*.opus;*.ac3;*.eac3;*.mp2;*.aif;*.aiff" +
                     "|Media files|*.mxf;*.mov;*.mp4;*.mkv;*.ts;*.avi|All files|*.*",
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) != true) return;

        foreach (string path in dialog.FileNames)
        {
            if (_captureAudio.Count >= MaxCaptureAudioTracks)
            {
                SetStatus($"At most {MaxCaptureAudioTracks} added tracks; " +
                          $"\"{Path.GetFileName(path)}\" was not added.", true);
                break;
            }

            if (_captureAudio.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase))) continue;

            _captureAudio.Add(new CaptureAudioRow
            {
                Path = path,
                Label = Path.GetFileNameWithoutExtension(path),
            });

            LogAudio($"SELECT added audio track \"{Path.GetFileNameWithoutExtension(path)}\" - " +
                     $"{Path.GetFileName(path)} from {Path.GetDirectoryName(path)}.",
                     "capture.audio.added", file: path);
        }

        RenumberCaptureAudio();
    }

    private void RemoveCaptureAudio_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CaptureAudioRow row) return;

        _captureAudio.Remove(row);
        LogAudio($"REMOVE added audio track \"{row.Label}\" - {Path.GetFileName(row.Path)}.",
                 "capture.audio.removed", file: row.Path);
        RenumberCaptureAudio();
    }

    private void RenumberCaptureAudio()
    {
        // Numbered after the embedded pairs, because that is where they land in the file. The
        // pair count comes off the wire, so this is restamped as the feed changes too.
        int pairs = Math.Max(1, Math.Min(_audio.PairsPresent, SdiAudioReader.MaxPairs));

        for (int i = 0; i < _captureAudio.Count; i++)
            _captureAudio[i].TrackLabel = $"Track {pairs + i + 1}";

        CaptureAudioEmpty.Visibility = _captureAudio.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddCaptureAudioButton.IsEnabled = _captureAudio.Count < MaxCaptureAudioTracks;

        RefreshCaptureAudioState();
    }

    /// <summary>
    /// What the running recording was actually handed, or null when nothing is recording.
    ///
    /// The beds become ffmpeg inputs when the encoder starts and cannot be added to, taken
    /// from or re-levelled while it runs, so this is the only honest answer to which tracks
    /// are in the segments being written now.
    /// </summary>
    private IReadOnlyList<CaptureAudioTrack>? _airborneAudio;

    /// <summary>The added tracks as the recorder wants them, in list order.</summary>
    private IReadOnlyList<CaptureAudioTrack> CurrentCaptureAudio() =>
        _captureAudio.Select(r => r.ToTrack()).ToList();

    /// <summary>
    /// Marks each row against the running recording, so a track that is in the file says so
    /// and one that has been changed since the encoder started says that instead of pretending.
    /// </summary>
    private void RefreshCaptureAudioState()
    {
        foreach (CaptureAudioRow row in _captureAudio) row.ShowState(_recording ? _airborneAudio : null);
    }

    private void CaptureGainUp_Click(object sender, RoutedEventArgs e) =>
        NudgeCaptureAudio(sender, gainDb: CaptureAudioRow.GainStepDb, offsetMs: 0);

    private void CaptureGainDown_Click(object sender, RoutedEventArgs e) =>
        NudgeCaptureAudio(sender, gainDb: -CaptureAudioRow.GainStepDb, offsetMs: 0);

    private void CaptureDelayUp_Click(object sender, RoutedEventArgs e) =>
        NudgeCaptureAudio(sender, gainDb: 0, offsetMs: CaptureAudioRow.OffsetStepMs);

    private void CaptureDelayDown_Click(object sender, RoutedEventArgs e) =>
        NudgeCaptureAudio(sender, gainDb: 0, offsetMs: -CaptureAudioRow.OffsetStepMs);

    /// <summary>
    /// Moves one track's gain or offset, and says so out loud.
    ///
    /// Adjusting a bed while the deck is recording changes the next recording rather than
    /// this one — the encoder was given the filters at the moment it started — so the row
    /// goes to NEXT RECORDING and the operator is told why rather than being left to wonder
    /// whether the change took.
    /// </summary>
    private void NudgeCaptureAudio(object sender, double gainDb, int offsetMs)
    {
        if ((sender as FrameworkElement)?.DataContext is not CaptureAudioRow row) return;

        double wasGain = row.GainDb;
        int wasOffset = row.OffsetMs;

        if (gainDb != 0) row.GainDb += gainDb;
        if (offsetMs != 0) row.OffsetMs += offsetMs;

        if (row.GainDb == wasGain && row.OffsetMs == wasOffset) return;

        RefreshCaptureAudioState();

        LogAudio($"\"{row.Label}\" set to {row.GainText} at {row.OffsetText}" +
                 (_recording ? " - this takes effect on the next recording." : "."),
                 "capture.audio.level");

        if (_recording)
            SetStatus($"\"{row.Label}\" is now {row.GainText} at {row.OffsetText} - " +
                      "the recording that is running keeps the levels it started with.", false);
    }

    // ------------------------------------------------------------------ audio meters

    /// <summary>
    /// Redraws the level meters. On the 25 ms clock rather than the half-second tick, because
    /// a meter that updates twice a second is not a meter — it has to move with the sound for
    /// an operator to read a level off it at all.
    /// </summary>
    private void DrawAudioMeters()
    {
        _audio.Tick(_clock.Interval);

        // Every pair the receiver can carry, listed whether it has signal or not.
        //
        // It used to show only the pairs that were live, which meant a language you were
        // waiting for could not be selected until it arrived, and a pair carried on 5-6 with
        // nothing on 3-4 was never listed at all - the count stops at the first gap. SMPTE 299
        // carries eight pairs, so eight rows, each saying what it is doing.
        if (_audioPairs.Count != SdiAudioReader.MaxPairs)
        {
            while (_audioPairs.Count < SdiAudioReader.MaxPairs)
                _audioPairs.Add(new AudioPairRow { Pair = _audioPairs.Count });

            RenumberCaptureAudio();
        }

        // The added tracks are numbered after the embedded pairs, so they move when the feed
        // starts or stops carrying a language. The row count no longer changes with it, so the
        // pair count is what this watches.
        // The rows follow the reading straight away - a panel that lagged two seconds behind the
        // meters would be its own confusion - but the log does not.
        if (_audio.PairsPresent != _pairsSeen)
        {
            _pairsSeen = _audio.PairsPresent;
            RenumberCaptureAudio();
        }

        // What there is to choose from has changed, once it has stopped changing.
        //
        // Written down because it is the thing that explains a selection: a language that was
        // not there to pick five minutes ago, or one that has gone away under a pair still
        // selected. Written only when it has settled, because a receiver on the edge of
        // carrying a pair oscillates - observed flapping between one and none twice a second,
        // filling the capture log with two alternating lines and nothing else.
        //
        // The flapping is not hidden. It is the more useful fact of the two, so it is reported
        // as a count on the line that follows it rather than as one line per edge.
        int now = _audio.PairsPresent;
        int before = _pairsReported.Current;

        if (_pairsReported.Offer(now, DateTime.UtcNow))
        {
            int flaps = _pairsReported.TakeFlaps();

            LogAudio(
                $"WIRE  audio pairs on the receiver: {now} of {SdiAudioReader.MaxPairs} " +
                $"carrying (was {before})" +
                (_recording ? $" - the recording keeps the {_capture.PairsRecording} it started with" : "") + "." +
                (flaps > 0
                    ? $" The count flickered {flaps} time(s) before settling, which means the " +
                      "receiver is on the edge of carrying that pair."
                    : ""),
                "capture.audio.detected",
                now == 0 ? LogLevel.Warn : LogLevel.Info,
                detail: $"pairs now {now}\npairs before {before}\nflaps before settling {flaps}\n" +
                        $"recording {(_recording ? _capture.PairsRecording : 0)}");
        }

        bool listening = ListenButton.IsChecked == true;
        int recording = _recording ? _capture.PairsRecording : 0;

        foreach (AudioPairRow row in _audioPairs) row.Update(_audio, listening, recording);

        // Out of eight, because all eight are listed now: "1 pair" against eight rows would
        // read as seven of them having gone missing.
        AudioPairsText.Text = _audio.PairsPresent switch
        {
            0 => "no audio on the wire",
            var n => $"{n} of {SdiAudioReader.MaxPairs} pairs carrying"
                     + (recording > 0 ? $", {recording} recorded" : ""),
        };
    }

    /// <summary>Selecting a pair is what routes it to the speakers, if listening is on.</summary>
    private void AudioPair_Checked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AudioPairRow row) return;

        foreach (AudioPairRow other in _audioPairs) other.Listening = ReferenceEquals(other, row);

        // Said plainly, and said accurately: selecting a pair with the speakers off is a
        // selection and not monitoring, and claiming otherwise leaves an operator wondering why
        // they cannot hear the pair the record says they are listening to. What it never
        // changes is stated either way, because that is the thing to be sure of before touching
        // this while on air.
        bool speakers = ListenButton.IsChecked == true;
        bool inFile = _recording && row.Pair < _capture.PairsRecording;

        LogAudio(
            $"SELECT {row.Name} - " +
            (speakers ? "now on the speakers of this PC" : "selected; the speakers are off") +
            (row.Present ? "" : ", no signal on it") +
            (inFile ? ", and it is in the recording" : "") +
            ". The picture, the recording and the transmitter are untouched.",
            "capture.audio.pair",
            detail: $"pair {row.Pair + 1}\nchannels {row.Pair * 2 + 1}-{row.Pair * 2 + 2}\n" +
                    $"speakers {speakers}\nsignal {row.Present}\nin recording {inFile}");

        if (ListenButton.IsChecked == true) StartListening(row.Pair);
    }

    private void Listen_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ListenButton.IsChecked == true;

        ListenVolumeRow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        if (!on)
        {
            _audio.Mute(true);
            LogAudio("Speaker monitoring off.", "capture.audio.listen");
            return;
        }

        AudioPairRow? chosen = _audioPairs.FirstOrDefault(r => r.Listening)
                            ?? _audioPairs.FirstOrDefault(r => r.Present)
                            ?? _audioPairs.FirstOrDefault();

        if (chosen is null) { ListenButton.IsChecked = false; return; }

        // Setting Listening ticks the radio button, which raises Checked, which starts
        // listening on its own. Calling it again here would open the monitor twice — harmless
        // on the speakers, but it said so twice in the record, which is how it was noticed.
        bool alreadySelected = chosen.Listening;
        chosen.Listening = true;

        if (alreadySelected) StartListening(chosen.Pair);
    }

    private void StartListening(int pair)
    {
        int rate = SelectedRate();

        _audio.Mute(false);
        _audio.Volume = ListenVolume.Value;
        _audio.Listen(pair, rate);

        if (_audio.CanListen)
        {
            SetStatus($"Monitoring CH {pair * 2 + 1}-{pair * 2 + 2} on this PC - it changes " +
                      "nothing that is recorded or transmitted.", false);
            LogAudio($"Listening to CH {pair * 2 + 1}-{pair * 2 + 2} on this PC (monitor only).",
                     "capture.audio.listen");
            return;
        }

        // No sound device is a fact worth saying out loud rather than a silent button that
        // appears to have worked.
        SetStatus($"Cannot listen: {_audio.ListenProblem ?? "no sound device"}.", true);
        LogAudio($"Cannot listen: {_audio.ListenProblem ?? "no sound device"}.",
                 "capture.audio.listen", LogLevel.Warn);
        ListenButton.IsChecked = false;
    }

    private void ListenVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ListenVolumeText is null) return;

        ListenVolumeText.Text = $"{e.NewValue * 100:0}%";
        _audio.Volume = e.NewValue;
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        ClockText.Text = _timecode.TryGetCurrent(out Timecode now) ? now.ToString() : "--:--:--:--";

        ShowRecordingTimecode();
        DrawAudioMeters();

        if (_playing)
        {
            UpdateScrub();

            // Playback stops at the out point when one is set, so a marked range can be
            // reviewed without watching the rest of the segment.
            if (_markOut is not null && Player.Position >= _markOut)
            {
                Player.Pause();
                SetPlaying(false);
            }
        }
    }

    /// <summary>
    /// The timecode being captured: the time of day of the frame the receiver is taking now,
    /// counted from the recording's first frame rather than read off the clock, so it is the
    /// recording's own position - and how long it has run.
    /// </summary>
    private void ShowRecordingTimecode()
    {
        if (!_recording)
        {
            RecTcPanel.Visibility = Visibility.Collapsed;
            return;
        }

        RecTcPanel.Visibility = Visibility.Visible;

        long frames = _capture.FramesRecorded;
        int rate = _captureFormat?.FrameRate ?? SelectedRate();

        RecTcText.Text = PipelineState.TimecodeOf(PipelineState.Shared.RecordingStart,
                                                  Math.Max(0, frames - 1))?.ToString() ?? "--:--:--:--";
        RecElapsedText.Text = $"+{new Timecode(frames, rate)}";
    }

    private void OnTick(object? sender, EventArgs e)
    {
        LinkButton.Foreground = (Brush)FindResource(_timecode.State switch
        {
            TimecodeLinkState.Online => "IpMint",
            TimecodeLinkState.Connecting => "Warn",
            _ => "IpDim",
        });

        ClockStatusText.Text = $"timecode: {_timecode.State.ToString().ToLowerInvariant()}" +
                               (_timecode.FrameRate > 0 ? $" at {_timecode.FrameRate} fps" : "") +
                               (_timecode.LastError is { Length: > 0 } error ? $" - {error}" : "");

        // The store only grows while something is writing to it, and a sweep walks two
        // folders — so it runs while recording and no more often than every few seconds.
        if (_recording && ++_storageTicks >= StorageTicksApart)
        {
            _storageTicks = 0;
            // The sweep shows what it measured; with no limit set, the folders are measured
            // here instead - once, off the UI thread.
            if (HighLimitGb > 0 || LowLimitGb > 0) EnforceStorageLimit(); else ShowStorage();
            AnnounceSegments();
        }

        // The recorder can also stop on its own - a failed start, or a signal that never
        // arrived - so the button follows the thread rather than only the last click.
        if (_recording && !_capture.IsRunning)
        {
            _recording = false;

            // Nothing more is coming, so every delay line is sealed and what is in them plays
            // out - the same as when the operator stops the recording.
            ReleaseDelayLine();
            ReleaseLiveLine();
            ReleaseReadyLine();

            _airborneAudio = null;
            RefreshCaptureAudioState();
            PipelineState.Shared.ClearCapture();
            _recordLimit = null;
            UpdateRecordUi();
            RefreshClips();

            // Ended all the same: its ingest folder goes if nothing was put in it.
            TidyIngestFolder(_recordFolder);
            _recordFolder = null;

            StartPreview();
            return;
        }

        if (_recording && _recordLimit is not null && DateTime.UtcNow - _recordStartedUtc >= _recordLimit)
        {
            SetStatus($"recorded the set duration of {SetDurationBox.Text}.", false);
            StopRecording();
        }
    }

    // ------------------------------------------------------------------ decks

    private void SourceDeck_Click(object sender, RoutedEventArgs e) =>
        OpenSourceDeck(SourceDrawer.Visibility != Visibility.Visible);

    private void SourceDeck_Toggled(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        OpenSourceDeck(SourceDeckTab.IsChecked == true);
    }

    private void CloseSourceDeck_Click(object sender, RoutedEventArgs e) => OpenSourceDeck(false);

    private void OpenSourceDeck(bool open)
    {
        SourceDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SourceDeckTab.IsChecked = open;
    }

    private void CaptureDeck_Toggled(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;

        bool open = CaptureDeckTab.IsChecked == true;
        CaptureDeck.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        // Coming back by the tab alone should also bring the strip back.
        if (open && _expanded)
        {
            _expanded = false;
            StripToggle.IsChecked = true;
        }
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        // Re-dial the shared timecode feed, and show what it says about itself.
        TimecodeLink.Redial();
        OpenSourceDeck(true);
    }

    /// <summary>
    /// Points every Emerald module at a different timecode generator. The address is one
    /// setting shared by the deck, the EDL and the Ingest Controller, so this is the same
    /// field they each show.
    /// </summary>
    private void ApplyApi_Click(object sender, RoutedEventArgs e)
    {
        if (!TimecodeLink.TrySetUrl(ApiUrlBox.Text, out string? problem))
        {
            ClockStatusText.Text = problem!;
            ClockStatusText.Foreground = (Brush)FindResource("IpRed");
            return;
        }

        ApiUrlBox.Text = TimecodeLink.Url;
        ClockStatusText.Foreground = (Brush)FindResource("IpDim");
    }

    /// <summary>Another module changed the generator's address; show the new one.</summary>
    private void OnTimecodeUrlChanged(string url) =>
        Dispatcher.BeginInvoke(() => ApiUrlBox.Text = url);

    private void Playback_Click(object sender, RoutedEventArgs e) =>
        ShowModule(ref _playback, () => new PlaybackWindow(_settings));

    private void LiveEdit_Click(object sender, RoutedEventArgs e) =>
        ShowModule(ref _liveEdit, () => new LiveEditWindow());

    private void Logging_Click(object sender, RoutedEventArgs e) =>
        ShowModule(ref _edl, () => new EdlWindow(_settings));

    private void Ingest_Click(object sender, RoutedEventArgs e) =>
        ShowModule(ref _ingest, () => new IngestControllerWindow(_settings));

    private void Monitor_Click(object sender, RoutedEventArgs e) =>
        ShowModule(ref _monitor, () => new MonitorWindow(_settings));

    /// <summary>
    /// Opens one of the deck's modules by name, for a second launch of Emerald that was
    /// handed to this instance rather than starting a process of its own. The window is the
    /// same one the nav buttons open, on this deck's settings.
    /// </summary>
    public void OpenModule(string? mode)
    {
        switch (mode)
        {
            case "--edl":
                ShowModule(ref _edl, () => new EdlWindow(_settings));
                break;

            case "--ingest":
                ShowModule(ref _ingest, () => new IngestControllerWindow(_settings));
                break;

            case "--monitor":
                ShowModule(ref _monitor, () => new MonitorWindow(_settings));
                break;

            default:
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                break;
        }
    }

    /// <summary>
    /// Opens a module window, or brings the existing one forward.
    ///
    /// <b>Deliberately not owned.</b> An owned window in WPF is permanently above its owner
    /// and cannot be put behind it — so with the playback deck owned by this one, clicking the
    /// capture deck raised it among every other application's windows and still left it
    /// underneath playback. There was no way to bring it to the front.
    ///
    /// The cost of dropping the ownership is that these no longer close with the shell on
    /// their own, so <see cref="ShellWindow_Closing"/> closes each of them by name. It did
    /// that for two of them already, to give the EDL its chance to stop playout first; now it
    /// does it for all of them because nothing else will.
    /// </summary>
    private void ShowModule<T>(ref T? window, Func<T> create) where T : Window
    {
        if (window is null)
        {
            window = create();

            // Every module window, from one place. They live in other assemblies, so this is
            // where the icon can reach them without each project carrying its own copy of it.
            AppIcon.ApplyTo(window);

            T created = window;
            created.Closed += (_, _) =>
            {
                if (ReferenceEquals(_edl, created)) _edl = null;
                if (ReferenceEquals(_liveEdit, created)) _liveEdit = null;
                if (ReferenceEquals(_ingest, created)) _ingest = null;
                if (ReferenceEquals(_playback, created)) _playback = null;
                if (ReferenceEquals(_monitor, created)) _monitor = null;

                // The EDL edits the settings this deck is showing.
                if (!_loading) LoadProfile();
            };

            window.Show();
            return;
        }

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    // ------------------------------------------------------------------ shutdown

    private void ShellWindow_Closing(object? sender, CancelEventArgs e)
    {
        _clock.Stop();
        _tick.Stop();
        _cue.Stop();
        Player.Close();

        bool wasRecording = _recording || _capture.IsRunning;
        _capture.Stop();

        // Closed while recording: the recording has ended here too, and an ingest folder nothing
        // was put in goes, as it does when Stop is pressed.
        if (wasRecording && _recordFolder is { } ended)
        {
            _recordFolder = null;

            try
            {
                if (IngestLibrary.RemoveIfEmpty(IngestLibrary.RootFor(_settings), ended))
                    ActivityLog.Shared.Info(LogSource.Capture,
                        $"The ingest folder for {ended} was removed: the recording ended with nothing exported or dropped into it.",
                        @event: "capture.ingestfolderremoved");
            }
            catch (Exception) { /* closing: the next sweep catches it */ }
        }

        _preview.Dispose();
        _ipPreview.Dispose();
        _audio.Dispose();

        // The clock is the application's, not this window's. Only the subscription is ours.
        TimecodeLink.UrlChanged -= OnTimecodeUrlChanged;
        TidalLock.Shared.Changed -= OnTidalLockChanged;
        LiveAir.Shared.Changed -= OnLiveAirChanged;

        // A static event holds this window for the life of the process otherwise, and every line
        // written after it closes would still run its handler.
        StopCaptureLog();

        SaveDeckSettings();

        // Every module, by name. They are not owned windows — see ShowModule — so nothing
        // else closes them, and the EDL and the playback deck each need the chance to stop
        // playout and save their settings before the process goes.
        CloseModule(_edl);
        CloseModule(_liveEdit);
        CloseModule(_ingest);
        CloseModule(_playback);
        CloseModule(_monitor);
    }

    /// <summary>
    /// Closes a module that may already be closing. WPF throws if it is, and thrown from here
    /// that took the whole process down, on 22 and 26 October, with the modules after it unsaved.
    /// </summary>
    private static void CloseModule(Window? module)
    {
        try { module?.Close(); }
        catch (InvalidOperationException) { /* already on its way out */ }
    }

    private void SaveDeckSettings()
    {
        CurrentProfile().ApplyTo(_settings);

        _settings.HighResFolder = Store.High;
        _settings.LowResFolder = Store.Low;
        _settings.CaptureFrameRate = SelectedRate();
        _settings.RecordingTitle = RecordTitleBox.Text.Trim();
        _settings.RecordingDescription = RecordDescriptionBox.Text.Trim();
        _settings.RecordingDuration = SetDurationBox.Text.Trim();

        if (BoardBox.SelectedItem is BoardInfo board) _settings.CaptureBoardIndex = board.Index;
        if (PortBox.SelectedItem is ChannelPort port) _settings.CapturePort = port.Name;

        _settings.Save();
    }

    /// <summary>HH:MM:SS:FF against the configured rate, which is how the deck quotes lengths.</summary>
    private string Format(TimeSpan span)
    {
        int rate = SelectedRate();
        return new Timecode((long)Math.Round(span.TotalSeconds * rate), rate).ToString();
    }

    // ------------------------------------------------------------- the capture record

    /// <summary>One line on the capture log panel.</summary>
    private sealed record CaptureLogRow(string Time, string Source, string Message, Brush Brush);

    private Brush Brush(string key) => (Brush)FindResource(key);

    private readonly ObservableCollection<CaptureLogRow> _captureLog = new();

    /// <summary>
    /// How many lines the panel keeps.
    ///
    /// The record itself is kept by <see cref="ActivityLog"/>, in memory and on disk — this is
    /// only what is rendered, and every row is a live visual. A day of capture is tens of
    /// thousands of lines and WPF will not draw them.
    /// </summary>
    private const int CaptureLogLimit = 600;

    /// <summary>
    /// Which sources belong on the capture side.
    ///
    /// Capture is the receiver, the encoder and the store: what the plant is taking in and what
    /// it is writing. <b>Board</b> is here because which card and which receiver is a capture
    /// question on this page. <b>Preview</b> is the monitoring of that same receiver.
    ///
    /// Deliberately not here: Playout, Playback and TidalLock, which are the transmitter's story
    /// and have their own panel on the playback deck. Nor Edl or Ingest, which are other windows.
    /// </summary>
    private static bool IsCapture(LogSource source) =>
        source is LogSource.Capture or LogSource.Preview or LogSource.Board or LogSource.Media;

    /// <summary>
    /// Takes a line from the shared record, if it is a capture line.
    ///
    /// Raised from the capture thread and the encoder's reader thread among others, so it crosses
    /// to the dispatcher before touching the collection.
    /// </summary>
    private void OnCaptureLogLine(LogLine line)
    {
        if (!IsCapture(line.Source)) return;

        Dispatcher.BeginInvoke(() => AddCaptureLine(line));
    }

    private void AddCaptureLine(LogLine line)
    {
        _captureLog.Add(new CaptureLogRow(
            line.At.ToString("HH:mm:ss"),
            line.SourceText,
            line.Message,
            Brush(line.Level switch
            {
                Emerald.Core.LogLevel.Error => "IpRed",
                Emerald.Core.LogLevel.Warn => "Warn",
                Emerald.Core.LogLevel.Ok => "IpMint",
                _ => "IpText",
            })));

        while (_captureLog.Count > CaptureLogLimit) _captureLog.RemoveAt(0);

        // Only when the operator has left it following. Scrolling back to read something and
        // having the view yanked to the bottom by the next line is the thing that makes a live
        // log useless to read.
        if (FollowCaptureLog.IsChecked == true) CaptureLogScroller.ScrollToEnd();
    }

    private void ClearCaptureLog_Click(object sender, RoutedEventArgs e)
    {
        _captureLog.Clear();

        // Said plainly: this clears the panel, not the record. The log on disk is the thing an
        // operator will be asked about tomorrow and a button on a deck must not be able to lose
        // it.
        _captureLog.Add(new CaptureLogRow(
            DateTime.Now.ToString("HH:mm:ss"), "app",
            "Panel cleared. The record itself is untouched - it is still on disk.",
            Brush("IpDim")));
    }

    /// <summary>Starts the panel: the backlog first, then everything as it arrives.</summary>
    private void StartCaptureLog()
    {
        CaptureLogList.ItemsSource = _captureLog;

        // What has already been said this session, so opening the deck into a running plant does
        // not show a blank page.
        foreach (LogLine line in ActivityLog.Shared.Snapshot())
            if (IsCapture(line.Source)) AddCaptureLine(line);

        ActivityLog.Shared.Line += OnCaptureLogLine;
    }

    private void StopCaptureLog() => ActivityLog.Shared.Line -= OnCaptureLogLine;
}
