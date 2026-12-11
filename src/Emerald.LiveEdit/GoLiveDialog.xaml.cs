using System.Windows;
using System.Windows.Controls;
using Emerald.Core;
using Emerald.Deltacast;
using Emerald.Video;

namespace Emerald.LiveEdit;

/// <summary>
/// What going live needs to know: which board, which TX ports, how far behind, and how much the
/// delay may grow.
///
/// No TX port is a choice too, IP only: air is paced by the computer's clock and goes out as the IP
/// stream alone, so the IP stream is then switched on and cannot be switched off here. With a port
/// chosen the IP stream is the operator's to switch.
///
/// The first three are what the playback deck asks before its own tidal lock. The fourth is new
/// to this, because Live Edit's transmission is the one that plays inserts: each one holds the
/// recording back for its length, the delay buffer is a ring of fixed size, and so the room for
/// them has to be decided now rather than discovered on air.
/// </summary>
public partial class GoLiveDialog : Window
{
    public uint BoardIndex { get; private set; }
    public IReadOnlyList<int> Ports { get; private set; } = Array.Empty<int>();
    public TimeSpan Delay { get; private set; }
    public DelayStart Start { get; private set; }
    public TimeSpan Headroom { get; private set; }

    private readonly AppSettings _settings;
    private readonly int _rate;

    // The IP stream as the operator left it before IP only switched it on, given back when a port
    // is chosen again.
    private bool _streamBeforeIpOnly;
    private bool _ipOnlyShown;

    private sealed record Choice(TimeSpan Value, string Label, DelayStart Start = DelayStart.Fixed)
    {
        public override string ToString() => Label;
    }

    private static readonly Choice[] Delays =
    {
        new(TimeSpan.Zero, "no delay"),
        new(TimeSpan.FromSeconds(30), "30 s"),
        new(TimeSpan.FromMinutes(1), "1 min"),
        new(TimeSpan.FromMinutes(2), "2 min"),
        new(TimeSpan.FromMinutes(5), "5 min"),
        new(TimeSpan.FromMinutes(10), "10 min"),

        // From the top of the recording rather than a set time behind it: the delay is settled
        // when the capture deck hands over the line, from how much is recorded by then.
        new(TimeSpan.Zero, "from first segment", DelayStart.FromFirstSegment),
        new(TimeSpan.Zero, "when first segment is ready", DelayStart.WhenFirstSegmentReady),
    };

    private static readonly Choice[] Headrooms =
    {
        new(TimeSpan.Zero, "none - no inserts"),
        new(TimeSpan.FromMinutes(1), "1 min"),
        new(TimeSpan.FromMinutes(2), "2 min"),
        new(TimeSpan.FromMinutes(5), "5 min"),
        new(TimeSpan.FromMinutes(10), "10 min"),
        new(TimeSpan.FromMinutes(15), "15 min"),
        new(TimeSpan.FromMinutes(30), "30 min"),
    };

    public GoLiveDialog(AppSettings settings, int rate)
    {
        InitializeComponent();

        _settings = settings;
        _rate = rate;

        DelayBox.ItemsSource = Delays;
        DelayBox.SelectedItem = Delays.FirstOrDefault(d => d.Start == settings.LiveDelayStart &&
                                                           (d.Start != DelayStart.Fixed || (int)d.Value.TotalSeconds == settings.LiveDelaySeconds))
                                ?? Delays[3];

        HeadroomBox.ItemsSource = Headrooms;
        HeadroomBox.SelectedItem = Headrooms.FirstOrDefault(h => (int)h.Value.TotalSeconds == settings.LiveHeadroomSeconds)
                                   ?? Headrooms[3];

        // As the stream is now, which the playback deck may have changed since this window opened.
        WebStreamSettings stream = WebStream.Shared.Current;
        WebStreamBox.IsChecked = stream.Enabled;
        WebStreamUrlBox.Text = string.IsNullOrWhiteSpace(stream.Url) ? settings.WebStreamUrl : stream.Url;
        ShowViewers();

        GoButton.IsEnabled = false;
        IpOnlyBox.IsEnabled = false;
        PortsNote.Text = "scanning boards...";

        Loaded += async (_, _) => ShowBoards(await BoardService.ScanAsync());
    }

    private void ShowBoards(BoardScanResult scan)
    {
        List<BoardInfo> boards = scan.Boards.Where(b => b.TxCount > 0).ToList();

        BoardBox.ItemsSource = boards;

        if (boards.Count == 0)
        {
            // Nothing to send to but the network: IP only, and nothing else to choose.
            PortsNote.Text = (scan.Error ?? "No board with a TX port was found.") +
                             " Air can go out as the IP stream only.";
            IpOnlyBox.IsChecked = true;
            IpOnlyBox.IsEnabled = false;
            ShowIpOnly();
            ShowSummary();
            return;
        }

        IpOnlyBox.IsEnabled = true;
        BoardBox.SelectedItem = boards.FirstOrDefault(b => b.Index == _settings.LiveBoardIndex) ?? boards[0];
    }

    private void Board_Changed(object sender, SelectionChangedEventArgs e)
    {
        PortPanel.Children.Clear();

        if (BoardBox.SelectedItem is not BoardInfo board) return;

        HashSet<string> chosen = _settings.LivePorts
            .Split('|', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var busy = new List<string>();

        foreach (ChannelPort port in board.TxPorts)
        {
            // A port another transmission is sending on is shown, and cannot be ticked: its
            // picture is somebody else's on air.
            string? heldBy = SdiPorts.Shared.HeldBy(new SdiPort(board.Index, port.Index));
            bool mine = heldBy is null || heldBy.StartsWith("live edit", StringComparison.OrdinalIgnoreCase);

            var box = new CheckBox
            {
                Content = port.Name,
                Tag = port.Index,
                Margin = new Thickness(0, 0, 14, 4),
                Foreground = (System.Windows.Media.Brush)FindResource(mine ? "Text" : "Muted"),
                IsEnabled = mine,
                IsChecked = mine && chosen.Contains(port.Name),
                ToolTip = mine ? null : $"In use by {heldBy}",
            };

            box.Click += (_, _) => Port_Changed();

            if (!mine) busy.Add($"{port.Name} ({heldBy})");

            PortPanel.Children.Add(box);
        }

        // IP only, as last time: no port ticked.
        if (_settings.LiveIpOnly)
            foreach (CheckBox box in PortPanel.Children.OfType<CheckBox>()) box.IsChecked = false;

        // Otherwise the first free port, when nothing remembered is available.
        else if (!PortPanel.Children.OfType<CheckBox>().Any(b => b.IsChecked == true) &&
                 PortPanel.Children.OfType<CheckBox>().FirstOrDefault(b => b.IsEnabled) is { } first)
            first.IsChecked = true;

        PortsNote.Text = busy.Count > 0 ? $"in use elsewhere: {string.Join(", ", busy)}" : "";

        IpOnlyBox.IsChecked = ChosenPorts().Count == 0;
        ShowIpOnly();
        ShowSummary();
    }

    /// <summary>A port ticked or unticked. None left ticked is IP only.</summary>
    private void Port_Changed()
    {
        IpOnlyBox.IsChecked = ChosenPorts().Count == 0;
        ShowIpOnly();
        ShowSummary();
    }

    /// <summary>
    /// IP only ticked: every port unticked. Unticked: the first free port ticked again, since going
    /// out of nothing at all is not a choice. With no free port it stays ticked.
    /// </summary>
    private void IpOnly_Changed(object sender, RoutedEventArgs e)
    {
        List<CheckBox> ports = PortPanel.Children.OfType<CheckBox>().ToList();

        if (IpOnlyBox.IsChecked == true)
            foreach (CheckBox box in ports) box.IsChecked = false;
        else if (ports.FirstOrDefault(b => b.IsEnabled) is { } free)
            free.IsChecked = true;
        else
            IpOnlyBox.IsChecked = true;

        ShowIpOnly();
        ShowSummary();
    }

    /// <summary>
    /// IP only switches the IP stream on and holds it there: it is the only way air goes out. With
    /// a port chosen again it is the operator's to switch, as they left it.
    /// </summary>
    private void ShowIpOnly()
    {
        bool ipOnly = IpOnlyBox.IsChecked == true;

        if (ipOnly && !_ipOnlyShown) _streamBeforeIpOnly = WebStreamBox.IsChecked == true;
        if (!ipOnly && _ipOnlyShown) WebStreamBox.IsChecked = _streamBeforeIpOnly;
        _ipOnlyShown = ipOnly;

        if (ipOnly) WebStreamBox.IsChecked = true;
        WebStreamBox.IsEnabled = !ipOnly;
        WebStreamBox.Content = ipOnly ? "Send air to phones and browsers (IP only)" : "Also send air to phones and browsers";
        WebStreamBox.ToolTip = ipOnly
            ? "On, and cannot be switched off: with no TX port, the IP stream is the only way air goes out."
            : "The same frames as the SDI card, through MediaMTX. It never slows air.";

        ShowViewers();
    }

    private void Room_Changed(object sender, SelectionChangedEventArgs e) => ShowSummary();

    private void WebStream_Changed(object sender, RoutedEventArgs e) => ShowViewers();

    private void WebStreamUrl_Changed(object sender, TextChangedEventArgs e)
    {
        ShowViewers();
        ShowSummary();
    }

    /// <summary>Where viewers will watch, or that they will not.</summary>
    private void ShowViewers()
    {
        if (WebStreamViewers is null || WebStreamUrlBox is null) return;

        bool on = WebStreamBox.IsChecked == true;
        WebStreamUrlBox.IsEnabled = on;

        var preview = new AppSettings
        {
            WebStreamUrl = WebStreamUrlBox.Text.Trim(),
            WebStreamWebRtcPort = _settings.WebStreamWebRtcPort,
            WebStreamHlsPort = _settings.WebStreamHlsPort,
        };
        (string webRtc, string hls) = preview.WebStreamViewers;

        bool ipOnly = IpOnlyBox?.IsChecked == true;

        WebStreamViewers.Text = on
            ? (ipOnly ? "Air goes out as the IP stream only, paced by the computer's clock. " : "") +
              $"Viewers open {webRtc} (under a second behind air) or {hls} (HLS, a few seconds, any phone). MediaMTX is started in the background when the stream is sent to this computer."
            : "Air goes to the SDI card only.";
    }

    private List<int> ChosenPorts() => PortPanel.Children.OfType<CheckBox>()
        .Where(b => b.IsChecked == true)
        .Select(b => (int)b.Tag)
        .ToList();

    private void ShowSummary()
    {
        if (SummaryText is null) return;

        TimeSpan delay = (DelayBox.SelectedItem as Choice)?.Value ?? TimeSpan.Zero;
        TimeSpan room = (HeadroomBox.SelectedItem as Choice)?.Value ?? TimeSpan.Zero;

        // 1080 lines, 4:2:2, two bytes a pixel: what one frame of the ring costs.
        double bytesPerSecond = 1920.0 * 1080 * 2 * _rate;
        double gb = (delay + room).TotalSeconds * bytesPerSecond / 1e9;

        List<int> ports = ChosenPorts();

        DelayStart start = (DelayBox.SelectedItem as Choice)?.Start ?? DelayStart.Fixed;

        SummaryText.Text =
            (start == DelayStart.Fixed
                ? $"delay {TidalLock.Describe(delay)}, may grow to {TidalLock.Describe(delay + room)} with inserts\n"
                : $"starts {TidalLock.DescribeStart(start, delay)}; the delay is however much is recorded " +
                  $"by then, and may grow by {TidalLock.Describe(room)} with inserts\n") +
            $"delay buffer about {gb:0.#} GB on disk\n" +
            (ports.Count == 0
                ? StreamUrl().Length == 0
                    ? "IP only, but no address to send to - fill in Send to"
                    : "IP stream only - no SDI, paced by the computer's clock"
                : $"out of {string.Join(", ", ports.Select(p => $"TX{p}"))}");

        // IP only needs no board, only an address to send to.
        GoButton.IsEnabled = ports.Count > 0
            ? BoardBox.SelectedItem is BoardInfo
            : IpOnlyBox.IsChecked == true && StreamUrl().Length > 0;
    }

    /// <summary>Where the IP stream goes: as typed, or as it is now when nothing is typed.</summary>
    private string StreamUrl()
    {
        string url = WebStreamUrlBox?.Text.Trim() ?? "";
        return url.Length > 0 ? url : WebStream.Shared.Current.Url?.Trim() ?? "";
    }

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        List<int> ports = ChosenPorts();
        bool ipOnly = ports.Count == 0;
        BoardInfo? board = BoardBox.SelectedItem as BoardInfo;

        if (ipOnly ? IpOnlyBox.IsChecked != true || StreamUrl().Length == 0 : board is null) return;

        BoardIndex = board?.Index ?? _settings.LiveBoardIndex;
        Ports = ports;
        Delay = (DelayBox.SelectedItem as Choice)?.Value ?? TimeSpan.Zero;
        Start = (DelayBox.SelectedItem as Choice)?.Start ?? DelayStart.Fixed;
        Headroom = (HeadroomBox.SelectedItem as Choice)?.Value ?? TimeSpan.Zero;

        if (board is not null) _settings.LiveBoardIndex = board.Index;
        // The ports are kept as they were when going IP only, for the next time the card is used.
        if (!ipOnly) _settings.LivePorts = string.Join("|", board!.TxPorts.Where(p => ports.Contains(p.Index)).Select(p => p.Name));
        _settings.LiveIpOnly = ipOnly;
        _settings.LiveDelaySeconds = (int)Delay.TotalSeconds;
        _settings.LiveDelayStart = Start;
        _settings.LiveHeadroomSeconds = (int)Headroom.TotalSeconds;

        // The IP stream: switched for air whichever window it is switched from.
        WebStreamSettings now = WebStream.Shared.Current;
        bool streamOn = ipOnly || WebStreamBox.IsChecked == true;
        string streamUrl = WebStreamUrlBox.Text.Trim();
        if (streamUrl.Length == 0) streamUrl = now.Url;

        now.WriteTo(_settings);
        _settings.WebStreamEnabled = streamOn;
        _settings.WebStreamUrl = streamUrl;
        _settings.Save();

        if (streamOn != now.Enabled || streamUrl != now.Url)
        {
            ActivityLog.Shared.Info(LogSource.LiveEdit,
                !streamOn ? "IP STREAM switched off from Go Live: air goes to the card only."
                : ipOnly ? $"IP STREAM switched on from Go Live: air goes to {IpSource.Mask(streamUrl)} only (IP only, no SDI)."
                : $"IP STREAM switched on from Go Live: air goes to {IpSource.Mask(streamUrl)} as well as the card.",
                @event: "webstream.switched");

            WebStream.Shared.Configure(WebStreamSettings.From(_settings));
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
