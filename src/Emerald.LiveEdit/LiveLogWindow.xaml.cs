using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>One cue on the timeline, as the log window lists it.</summary>
public sealed record EdlRow(string At, string In, string What, string Length, string Status, Brush StatusBrush);

/// <summary>
/// Live Edit's own record: the EDL the timeline has written - every ingest item and deleted
/// scene, when the recording reaches it and what became of it - above the lines Live Edit and
/// its transmitter have written to the application's record.
///
/// Not a second log. The lines are the activity log's, filtered to the ones that are Live
/// Edit's business, so what is read here is exactly what is on disk afterwards.
///
/// Opened with no EDL it is the <b>all logs</b> window: the log alone, every line of today from
/// every part of Emerald - read back from the database, then live - with nothing left off the top.
/// </summary>
public partial class LiveLogWindow : Window
{
    public sealed record LogRow(string Time, string Source, double SourceWidth, string Message, Brush Brush, LogLine Line);

    private readonly Func<IReadOnlyList<EdlRow>>? _edl;
    private readonly Func<string>? _live;
    private readonly ObservableCollection<LogRow> _lines = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    /// <summary>
    /// Lines arrive from whichever thread wrote them - capture, playout, the transmitter - and
    /// queue here to be added on a timer, rather than each marshalling itself: one BeginInvoke per
    /// line from a real-time loop floods the dispatcher.
    /// </summary>
    private readonly ConcurrentQueue<LogLine> _incoming = new();
    private readonly DispatcherTimer _drain = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };

    /// <summary>Live Edit's window keeps its newest lines; the all logs window keeps the whole day.</summary>
    private const int MaxLines = 600;

    /// <summary>The all logs window: every source, the whole day.</summary>
    private readonly bool _all;

    /// <summary>While today is read back from the database, live lines wait in the queue.</summary>
    private bool _reading;

    /// <summary>Lines of this session already in the list, by sequence, so none is shown twice.</summary>
    private long _shownThrough = -1;

    private ScrollViewer? _scroller;

    private static readonly DateTimeOffset SessionStarted = Process.GetCurrentProcess().StartTime;

    /// <summary>Live Edit's log window: its EDL, and its own part of the log.</summary>
    public LiveLogWindow(Func<IReadOnlyList<EdlRow>> edl, Func<string> live) : this(edl, live, all: false) { }

    /// <summary>The all logs window: only the log, every line of today from everywhere.</summary>
    public static LiveLogWindow AllLogs() => new(null, null, all: true);

    private LiveLogWindow(Func<IReadOnlyList<EdlRow>>? edl, Func<string>? live, bool all)
    {
        InitializeComponent();

        _edl = edl;
        _live = live;
        _all = all;
        _reading = all;

        LogList.ItemsSource = _lines;

        if (all)
        {
            Title = "Emerald - All logs";
            Width = 1100;
            Height = 760;
            ShowInTaskbar = true;

            EdlHeader.Visibility = EdlHint.Visibility = EdlPanel.Visibility = Visibility.Collapsed;
            Layout.RowDefinitions[2].Height = new GridLength(0);
            LogHeader.Margin = new Thickness(0, 0, 0, 6);
            LogTitle.Text = "ALL LOGS";
            AllLogsButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            foreach (LogLine line in ActivityLog.Shared.Snapshot().Where(Shown).TakeLast(MaxLines))
                _lines.Add(Row(line));

            _timer.Tick += (_, _) => ShowEdl();
            _timer.Start();

            ShowEdl();
        }

        ActivityLog.Shared.Line += OnLine;

        _drain.Tick += (_, _) => Drain();
        _drain.Start();

        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => Copy()));

        Loaded += (_, _) =>
        {
            _scroller = FindScroller(LogList);
            if (all) ReadToday();
            ShowCount();
            ScrollToEnd();
        };

        Closed += (_, _) =>
        {
            _timer.Stop();
            _drain.Stop();
            ActivityLog.Shared.Line -= OnLine;
        };
    }

    /// <summary>Live Edit's lines, and its transmitter's.</summary>
    public static bool Ours(LogLine line) =>
        line.Source == LogSource.LiveEdit ||
        line.Event?.StartsWith("liveedit.", StringComparison.Ordinal) == true;

    /// <summary>
    /// What this window lists. Progress lines are left out of both: they are never written down,
    /// and one arrives every few frames while something is under way.
    /// </summary>
    private bool Shown(LogLine line) => !line.Transient && (_all || Ours(line));

    /// <summary>Called from whichever thread wrote the line. Does as little as possible.</summary>
    private void OnLine(LogLine line)
    {
        if (Shown(line)) _incoming.Enqueue(line);
    }

    private void Drain()
    {
        if (_reading || _incoming.IsEmpty) return;

        bool follow = AtEnd();
        bool added = false;

        while (_incoming.TryDequeue(out LogLine? line))
        {
            if (line.Seq <= _shownThrough) continue;

            _lines.Add(Row(line));
            added = true;
        }

        if (!added) return;

        if (!_all)
            while (_lines.Count > MaxLines) _lines.RemoveAt(0);

        ShowCount();
        if (follow) ScrollToEnd();
    }

    /// <summary>
    /// The whole of today, off the UI thread: what the database holds - earlier sessions too - and
    /// what this session has written that is still only in memory, in order. Live lines wait until
    /// it is on screen, then carry on after it.
    /// </summary>
    private async void ReadToday()
    {
        _reading = true;
        LogCount.Text = "reading today ...";

        DateTime today = DateTime.Today;
        List<LogLine> day;

        try
        {
            day = await Task.Run(() =>
            {
                LogLine[] stored = ActivityLog.Shared.Database is null ? Array.Empty<LogLine>() : ActivityLog.Shared.ReadDay(today);
                LogLine[] memory = ActivityLog.Shared.Snapshot();

                // This session's lines can be in both; memory has them all, so the stored copies go.
                var inMemory = memory.Select(l => l.Seq).ToHashSet();

                return stored.Where(l => !(l.At >= SessionStarted && inMemory.Contains(l.Seq)))
                             .Concat(memory.Where(l => l.At.Date == today))
                             .Where(Shown)
                             .OrderBy(l => l.At).ThenBy(l => l.Seq)
                             .ToList();
            });
        }
        catch (Exception ex)
        {
            day = ActivityLog.Shared.Snapshot().Where(Shown).ToList();
            ActivityLog.Shared.Warn(LogSource.LiveEdit, $"Today's log could not be read back from the database: {ex.Message}",
                                    @event: "liveedit.logreadfailed");
        }

        _lines.Clear();
        foreach (LogLine line in day) _lines.Add(Row(line));

        _shownThrough = day.Where(l => l.At >= SessionStarted).Select(l => l.Seq).DefaultIfEmpty(-1).Max();
        _reading = false;

        Drain();
        ShowCount();
        ScrollToEnd();
    }

    private LogRow Row(LogLine line) => new(
        line.Time,
        _all ? line.SourceText : "",
        _all ? 78 : 0,
        line.Message,
        (Brush)FindResource(line.Level switch
        {
            LogLevel.Error => "Bad",
            LogLevel.Warn => "Warn",
            LogLevel.Ok => "Ok",
            _ => "Text",
        }),
        line);

    private void ShowCount() =>
        LogCount.Text = _all ? $"{_lines.Count:N0} line{(_lines.Count == 1 ? "" : "s")} today" : "";

    private void ShowEdl()
    {
        if (_edl is null || _live is null) return;

        IReadOnlyList<EdlRow> rows = _edl();

        EdlList.ItemsSource = rows;
        EdlEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        LiveText.Text = _live();
    }

    // ------------------------------------------------------------------ scrolling

    /// <summary>At the newest line, or near it: new lines keep it in view. Scrolled back, they do not.</summary>
    private bool AtEnd() => _scroller is null || _scroller.VerticalOffset >= _scroller.ScrollableHeight - 2;

    private void ScrollToEnd()
    {
        if (_lines.Count > 0) LogList.ScrollIntoView(_lines[^1]);
        _scroller?.ScrollToEnd();
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        if (root is ScrollViewer found) return found;

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindScroller(VisualTreeHelper.GetChild(root, i)) is { } scroller) return scroller;
        }

        return null;
    }

    // ------------------------------------------------------------------ buttons

    private void AllLogs_Click(object sender, RoutedEventArgs e)
    {
        LiveLogWindow? open = Application.Current.Windows.OfType<LiveLogWindow>().FirstOrDefault(w => w._all);

        if (open is null)
        {
            open = AllLogs();
            open.Show();
        }
        else if (open.WindowState == WindowState.Minimized)
        {
            open.WindowState = WindowState.Normal;
        }

        open.Activate();
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => Copy();

    /// <summary>The selected lines, or all of them when none is selected, as text.</summary>
    private void Copy()
    {
        var picked = LogList.SelectedItems.Cast<LogRow>().ToHashSet(ReferenceEqualityComparer.Instance);
        IEnumerable<LogRow> rows = picked.Count > 0 ? _lines.Where(picked.Contains) : _lines;

        var text = new StringBuilder();

        foreach (LogRow row in rows)
        {
            LogLine line = row.Line;
            text.Append(line.Time).Append('\t').Append(line.SourceText).Append('\t')
                .Append(line.Level.ToString().ToUpperInvariant()).Append('\t').AppendLine(line.Message);
        }

        if (text.Length == 0) return;

        try { Clipboard.SetText(text.ToString()); }
        catch (System.Runtime.InteropServices.COMException) { /* the clipboard was busy; nothing lost */ }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _lines.Clear();
        ShowCount();
    }
}
