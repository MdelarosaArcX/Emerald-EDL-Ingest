using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using Emerald.Core;
using Emerald.Video;
using Microsoft.Win32;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Emerald.LiveEdit;

/// <summary>
/// The XML FEED tab: text from an XML file another system drops in a hot folder, put on the screen
/// and on air, and changed there whenever the file is.
///
/// <b>One file.</b> Only the file name set on the tab is read; anything else dropped in the folder,
/// XML or not, is left alone. It is noticed as soon as it lands or is overwritten (a folder watcher,
/// with a poll four times a second behind it for shares that drop events), then shown after the
/// tab's wait - 0 seconds is at once. Files still being written are tried again for a few seconds.
///
/// <b>When, and what.</b> XML items on the XML lane say when the text shows; they move and trim like
/// any graphic, with the same rules against air. What they show is the file's text, at the tab's
/// place, font and colour. A new file, once read and past the tab's wait, goes on air 5 seconds
/// later while live - inside the 10 second no edit zone, so it is on the timeline just ahead of the
/// on-air marker first - and at once when nothing is live. Not a programme delay later: the second
/// it goes on air is the second it was given. See <see cref="LiveXml"/>.
///
/// <b>Safe.</b> Read with no DTD and no external entities (<see cref="XmlFeed"/>), never more than
/// 4 MB, and off the UI thread, so a slow or vanished network folder cannot freeze the window.
/// </summary>
public partial class LiveEditWindow
{
    /// <summary>XML items are drawn over every picture and text graphic.</summary>
    private const int XmlLayer = 1000;

    /// <summary>The Tag of the XML text shown on the big screen to be placed, with no item under the playhead.</summary>
    private const string XmlGuideTag = "xml-guide";

    /// <summary>What the guide says before any file has been read.</summary>
    private const string XmlPlaceholder = "XML text shows here";

    private static readonly GraphicItem XmlGuideItem = new(XmlGuideTag, "", 0, 0, 0, 0, 0, 0, Layer: XmlLayer, Xml: true);

    private bool _showingXml;

    private FileSystemWatcher? _xmlWatcher;
    private DispatcherTimer? _xmlPoll;
    private DispatcherTimer? _xmlSettle;
    private DispatcherTimer? _xmlRedraw;
    private bool _xmlBusy;
    private DateTime _xmlRewatchAt;

    /// <summary>The file as last seen: its time and size. Null when it is not there.</summary>
    private (DateTime Written, long Length)? _xmlStamp;

    /// <summary>A change seen and waiting to be shown at this time (UTC).</summary>
    private DateTime? _xmlDue;

    /// <summary>The next change is shown at once, not after the wait: a new folder, file name or selection.</summary>
    private bool _xmlImmediate = true;

    private int _xmlTries;

    /// <summary>The words showing now. Null until a file has been read.</summary>
    private string? _xmlText;

    private DateTime? _xmlReadAt;
    private string? _xmlError;

    /// <summary>Moves on every change of text, place or look, so the big screen redraws.</summary>
    private int _xmlVersion;

    private bool _xmlFilling;
    private bool _xmlFieldsReady;

    private (GraphicText Text, int Width, int Height)? _xmlSized;
    private (GraphicText Text, string Path, int Width, int Height)? _xmlDrawn;

    // ------------------------------------------------------------------ watching

    private string XmlFilePath()
    {
        string folder = _settings.XmlHotFolder.Trim();
        return folder.Length == 0 || _settings.XmlFileName.Length == 0 ? "" : Path.Combine(folder, _settings.XmlFileName);
    }

    /// <summary>
    /// The feed's set-up as kept in the database - one for the whole application, not per
    /// recording. The first time, what settings.json has is taken over and kept.
    /// </summary>
    private void LoadXmlFeed()
    {
        try
        {
            if (Edits() is not { } store) return;

            if (store.LoadValue<XmlFeedSetup>(XmlFeedSetup.Key) is { } kept) kept.ApplyTo(_settings);
            else store.SaveValue(XmlFeedSetup.Key, XmlFeedSetup.From(_settings));
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Warn(LogSource.LiveEdit,
                $"XML  the feed's set-up could not be read from the database ({ex.Message}); settings.json's is used.",
                @event: "xml.storefailed");
        }
    }

    /// <summary>Keeps the feed's set-up: in the database, and in settings.json as before.</summary>
    private void SaveXmlFeed()
    {
        _settings.Save();

        try
        {
            Edits()?.SaveValue(XmlFeedSetup.Key, XmlFeedSetup.From(_settings));
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Warn(LogSource.LiveEdit,
                $"XML  the feed's set-up could not be kept in the database: {ex.Message}", @event: "xml.storefailed");
        }
    }

    /// <summary>From the window opening: the feed runs whichever tab is showing, so air follows the file.</summary>
    private void StartXml()
    {
        LoadXmlFeed();

        if (!XmlFeed.TryFileName(_settings.XmlFileName, out string name)) name = "onair.xml";
        _settings.XmlFileName = name;

        _xmlPoll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _xmlPoll.Tick += (_, _) => PollXml();
        _xmlPoll.Start();

        _xmlSettle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _xmlSettle.Tick += (_, _) => { _xmlSettle.Stop(); XmlSettled(); };

        _xmlRedraw = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _xmlRedraw.Tick += (_, _) => { _xmlRedraw.Stop(); PublishXml(); };

        WatchXml();
        PollXml();
    }

    private void StopXml()
    {
        _xmlPoll?.Stop();
        _xmlSettle?.Stop();
        _xmlRedraw?.Stop();
        _xmlWatcher?.Dispose();
        _xmlWatcher = null;
    }

    /// <summary>Watches the folder for the file landing, changing, or being renamed into place.</summary>
    private void WatchXml()
    {
        _xmlWatcher?.Dispose();
        _xmlWatcher = null;

        string folder = _settings.XmlHotFolder.Trim();
        if (folder.Length == 0) return;

        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                Filter = "*.xml",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };

            string name = _settings.XmlFileName;

            void Seen(string path)
            {
                if (XmlFeed.IsTheFile(path, name)) Dispatcher.BeginInvoke(PollXml);
            }

            watcher.Created += (_, e) => Seen(e.FullPath);
            watcher.Changed += (_, e) => Seen(e.FullPath);
            watcher.Deleted += (_, e) => Seen(e.FullPath);
            watcher.Renamed += (_, e) => { Seen(e.FullPath); Seen(e.OldFullPath); };

            // A share that went away, or too much at once: the poll carries on, and it is watched again later.
            watcher.Error += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_xmlWatcher, watcher)) return;
                _xmlWatcher = null;
                watcher.Dispose();
            });

            watcher.EnableRaisingEvents = true;
            _xmlWatcher = watcher;
        }
        catch
        {
            // Not there, or not watchable: the poll still sees the file, and this is tried again.
        }
    }

    /// <summary>Everything about the source changed: watched again, and whatever is there read at once.</summary>
    private void RestartXml()
    {
        _xmlStamp = null;
        _xmlDue = null;
        _xmlImmediate = true;
        _xmlError = null;
        WatchXml();
        PollXml();
    }

    private static (bool Folder, (DateTime, long)? File) StampOf(string folder, string path)
    {
        try
        {
            if (!Directory.Exists(folder)) return (false, null);

            var file = new FileInfo(path);
            return (true, file.Exists ? (file.LastWriteTimeUtc, file.Length) : null);
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>
    /// Looks at the file - off the UI thread, since the folder may be on the network - and when it
    /// has changed, sets when it is to be shown; reads it when that time comes. What the background
    /// finds is handed back to the dispatcher by hand, never left to wherever the task ends.
    /// </summary>
    private void PollXml()
    {
        if (_xmlBusy || _closed) return;

        string folder = _settings.XmlHotFolder.Trim();
        string path = XmlFilePath();

        if (path.Length == 0)
        {
            ShowXmlStatus();
            return;
        }

        _xmlBusy = true;

        Task.Run(() => StampOf(folder, path))
            .ContinueWith(t => Dispatcher.BeginInvoke(() => Polled(path, t.Result)), TaskScheduler.Default);
    }

    /// <summary>On the dispatcher: what the look found.</summary>
    private void Polled(string path, (bool There, (DateTime, long)? Stamp) seen)
    {
        // Set to somewhere else meanwhile: the next look is at the new place.
        if (_closed || path != XmlFilePath())
        {
            _xmlBusy = false;
            return;
        }

        if (seen.There && _xmlWatcher is null && DateTime.UtcNow >= _xmlRewatchAt)
        {
            _xmlRewatchAt = DateTime.UtcNow.AddSeconds(5);
            WatchXml();
        }

        if (seen.Stamp != _xmlStamp)
        {
            _xmlStamp = seen.Stamp;

            if (seen.Stamp is not null && _xmlDue is null)
            {
                // The first file, or one from a new source, at once; a new one over it after the wait.
                int wait = _xmlImmediate || _xmlText is null ? 0 : Math.Max(0, _settings.XmlRefreshSeconds);

                _xmlImmediate = false;
                _xmlTries = 0;
                _xmlDue = DateTime.UtcNow.AddSeconds(wait);

                if (wait > 0)
                    ActivityLog.Shared.Info(LogSource.LiveEdit,
                        $"XML  {_settings.XmlFileName} changed - its text shows in {wait} s.",
                        @event: "xml.changed", file: path);
            }
        }

        if (_xmlDue is { } due && DateTime.UtcNow >= due)
        {
            ReadXml(path);   // clears _xmlBusy when it is done
            return;
        }

        _xmlBusy = false;
        ShowXmlStatus();
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        if (file.Length > XmlFeed.MaxBytes)
            throw new InvalidDataException($"it is {file.Length / 1024:N0} KB, more than the {XmlFeed.MaxBytes >> 20} MB an XML feed may be.");

        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Reads the file off the UI thread, then puts its text on - on the big screen, and on air under an XML item.</summary>
    private void ReadXml(string path)
    {
        Task.Run(() =>
            {
                try { return (Bytes: ReadShared(path), Error: (Exception?)null); }
                catch (Exception ex) { return (Bytes: (byte[]?)null, Error: ex); }
            })
            .ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (!_closed && path == XmlFilePath()) TakeXml(path, t.Result.Bytes, t.Result.Error);
                }
                finally
                {
                    _xmlBusy = false;
                    ShowXmlStatus();
                }
            }), TaskScheduler.Default);
    }

    /// <summary>On the dispatcher: the file's bytes, or why there are none.</summary>
    private void TakeXml(string path, byte[]? bytes, Exception? error)
    {
        string name = _settings.XmlFileName;

        switch (error)
        {
            case null:
                break;

            case FileNotFoundException or DirectoryNotFoundException:
                _xmlDue = null;   // gone again before it could be read: the text before it stays
                return;

            case IOException or UnauthorizedAccessException when ++_xmlTries < 20:
                _xmlDue = DateTime.UtcNow.AddMilliseconds(250);   // still being written
                return;

            default:
                XmlFailed(path, $"{name} could not be read: {error.Message}");
                return;
        }

        string text;

        try
        {
            text = XmlFeed.Read(bytes!, _settings.XmlSelect);
        }
        catch (XmlException) when (++_xmlTries < 12)
        {
            _xmlDue = DateTime.UtcNow.AddMilliseconds(250);   // half written, most likely: once more
            return;
        }
        catch (XmlException ex)
        {
            XmlFailed(path, $"{name} is not XML that can be read: {ex.Message}");
            return;
        }

        _xmlDue = null;
        _xmlError = null;
        _xmlReadAt = DateTime.Now;

        bool changed = text != _xmlText;
        _xmlText = text;
        _xmlVersion++;

        PublishXml();
        ShowGraphicsPreview(force: true);
        Draw();

        string first = text.Split('\n')[0];
        string when = LiveXml.History is { Count: > 0 } h && h[^1].At > DateTime.UtcNow
            ? $" On air at {h[^1].At.ToLocalTime():HH:mm:ss}, {LiveXml.Lead.TotalSeconds:0} s from now."
            : "";

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            (text.Length == 0
                ? $"XML  {name} read: it has no text, so nothing shows."
                : $"XML  {name} read{(changed ? "" : ", the same text as before")}: " +
                  $"{text.Split('\n').Length} line(s), \"{(first.Length > 60 ? first[..59] + "…" : first)}\".") + when,
            @event: "xml.read", file: path);
    }

    private void XmlFailed(string path, string why)
    {
        _xmlDue = null;

        if (_xmlError == why) return;
        _xmlError = why;

        ActivityLog.Shared.Write(LogSource.LiveEdit, LogLevel.Warn,
            $"XML  {why} The text before it stays on.", @event: "xml.bad", file: path);
    }

    // ------------------------------------------------------------------ the text, drawn

    private GraphicText XmlStyle(string text) => new(
        text,
        _settings.XmlFont,
        Math.Clamp(_settings.XmlFontSize, 8, 600),
        _settings.XmlBold,
        _settings.XmlItalic,
        _settings.XmlColor,
        (GraphicTextAlign)Math.Clamp(_settings.XmlAlign, 0, 2));

    private (int Width, int Height) XmlSize(GraphicText text)
    {
        if (_xmlSized is { } known && known.Text == text) return (known.Width, known.Height);

        (int w, int h) = TextGraphic.Measure(text);
        _xmlSized = (text, w, h);
        return (w, h);
    }

    /// <summary>The words as they show now, or the placeholder for the guide before any file.</summary>
    private GraphicText XmlShown(bool placeholder) =>
        XmlStyle(_xmlText is { Length: > 0 } words ? words : placeholder ? XmlPlaceholder : "");

    /// <summary>
    /// An XML item where it is on the screen: at the tab's place, the size of
    /// <paramref name="words"/> - or of the text now, when there are none.
    /// </summary>
    private GraphicItem XmlPlaced(GraphicItem g, string? words = null)
    {
        (int w, int h) = XmlSize(words is { Length: > 0 } ? XmlStyle(words) : XmlShown(placeholder: true));
        return g with { X = _settings.XmlX, Y = _settings.XmlY, Width = w, Height = h };
    }

    /// <summary>The big screen's picture of <paramref name="words"/>; null with no text to show.</summary>
    private ImageSource? XmlSource(string? words) => words is { Length: > 0 } ? TextPreview(XmlStyle(words)) : null;

    /// <summary>
    /// The XML text air shows at <paramref name="rulerFrame"/>. While live: as far from now as that
    /// frame is from the on-air marker, so a new text appears 5 seconds ahead of the marker and
    /// meets it on its second. With nothing live: the text now.
    /// </summary>
    private string? XmlTextAt(long rulerFrame)
    {
        if (LiveXml.History.Count == 0) return _xmlText;

        if (LiveAir.Shared.State is not (LiveAirState.Off or LiveAirState.Failed) && LiveOnAirFrame() is { } air)
            return LiveXml.At(DateTime.UtcNow.AddSeconds((rulerFrame - air) / (double)Math.Max(1, _rate)))?.Text;

        return LiveXml.Picture?.Text;
    }

    private string XmlLabel()
    {
        if (_xmlText is not { Length: > 0 } words) return $"({_settings.XmlFileName} - nothing read yet)";
        return words.Split('\n')[0];
    }

    /// <summary>
    /// The text where it goes, on the XML FEED tab when no XML item is under the playhead, so it can
    /// be placed before there is one: dragged, or set by the X and Y boxes.
    /// </summary>
    private void AddXmlGuide()
    {
        GraphicItem placed = XmlPlaced(XmlGuideItem);
        bool read = _xmlText is { Length: > 0 };

        var image = new Image
        {
            Source = TextPreview(XmlShown(placeholder: true)),
            Width = placed.Width,
            Height = placed.Height,
            Stretch = Stretch.Fill,
            Opacity = read ? 0.75 : 0.45,
            Tag = XmlGuideTag,
            Cursor = Cursors.SizeAll,
            ToolTip = "Where the XML text goes. Drag to move it. Add to timeline says when it shows.",
        };
        image.MouseLeftButtonDown += ScreenGraphic_Down;

        Canvas.SetLeft(image, placed.X);
        Canvas.SetTop(image, placed.Y);
        GraphicsLayer.Children.Add(image);

        double scale = GraphicsView.ActualWidth > 0 ? 1920 / GraphicsView.ActualWidth : 2;

        var outline = new Rectangle
        {
            Width = placed.Width,
            Height = placed.Height,
            Stroke = Brush("Tc"),
            StrokeThickness = 1.5 * scale,
            StrokeDashArray = [4, 3],
            Opacity = 0.6,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(outline, placed.X);
        Canvas.SetTop(outline, placed.Y);
        GraphicsLayer.Children.Add(outline);
    }

    /// <summary>
    /// The text for air: a PNG of it at its own size, made once per text and look, and where it goes.
    /// Air takes it on its next frame under an XML item.
    /// </summary>
    private void PublishXml()
    {
        if (_xmlText is not { Length: > 0 } words)
        {
            if (LiveXml.Picture is not null) LiveXml.Picture = null;
            return;
        }

        GraphicText text = XmlStyle(words);

        if (_xmlDrawn is not { } drawn || drawn.Text != text)
        {
            try
            {
                (int w, int h) = XmlSize(text);
                drawn = (text, TextGraphic.FileFor(text, w, h, TextFolder()), w, h);
                _xmlDrawn = drawn;
            }
            catch (Exception ex)
            {
                ActivityLog.Shared.Write(LogSource.LiveEdit, LogLevel.Error,
                    $"XML  the text could not be drawn for air: {ex.Message} The text before it stays on air.",
                    @event: "xml.bad");
                return;
            }
        }

        var picture = new XmlPicture(drawn.Path, _settings.XmlX, _settings.XmlY, drawn.Width, drawn.Height, words);
        if (picture != LiveXml.Picture) LiveXml.Picture = picture;
    }

    /// <summary>A change of look: on the big screen at once, drawn for air a moment later, once it settles.</summary>
    private void XmlRestyled()
    {
        _xmlVersion++;
        ShowGraphicsPreview(force: true);

        _xmlRedraw?.Stop();
        _xmlRedraw?.Start();

        _xmlSettle?.Stop();
        _xmlSettle?.Start();
    }

    /// <summary>The text moved: everywhere at once - a move needs no new picture.</summary>
    private void MoveXml(int x, int y)
    {
        x = Math.Clamp(x, -3840, 3840);
        y = Math.Clamp(y, -2160, 2160);

        if (x == _settings.XmlX && y == _settings.XmlY) return;

        _settings.XmlX = x;
        _settings.XmlY = y;

        _xmlFilling = true;
        SetBox(XmlXBox, x);
        SetBox(XmlYBox, y);
        _xmlFilling = false;

        _xmlVersion++;
        PublishXml();
        ShowGraphicsPreview(force: true);
    }

    /// <summary>A drag of the text on the big screen let go: kept, and said once.</summary>
    private void XmlMoved(int fromX, int fromY)
    {
        if (fromX == _settings.XmlX && fromY == _settings.XmlY) return;

        SaveXmlFeed();

        ActivityLog.Shared.Info(LogSource.LiveEdit, $"XML  text moved to {_settings.XmlX},{_settings.XmlY} on the screen.",
                                @event: "xml.placed");
    }

    /// <summary>The tab's boxes have stopped changing: kept, and said once.</summary>
    private void XmlSettled()
    {
        SaveXmlFeed();

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"XML  text at {_settings.XmlX},{_settings.XmlY}, {_settings.XmlFont} {_settings.XmlFontSize:0.#}" +
            $"{(_settings.XmlBold ? " bold" : "")}{(_settings.XmlItalic ? " italic" : "")}, {_settings.XmlColor}, " +
            $"shown {(_settings.XmlRefreshSeconds == 0 ? "at once" : $"{_settings.XmlRefreshSeconds} s")} after a new file.",
            @event: "xml.look");
    }

    // ------------------------------------------------------------------ the tab

    private void LoadXmlTab()
    {
        FillXmlFields();
        ShowXmlStatus();
        ShowGraphicsPreview(force: true);
    }

    private void FillXmlFields()
    {
        _xmlFilling = true;

        try
        {
            if (!_xmlFieldsReady)
            {
                _xmlFieldsReady = true;
                XmlFontBox.ItemsSource = Fonts.SystemFontFamilies
                    .Select(f => f.Source)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                XmlColorPicker.ColorChanged += XmlColorPicker_Changed;
            }

            if (!XmlFolderBox.IsKeyboardFocusWithin) XmlFolderBox.Text = _settings.XmlHotFolder;
            if (!XmlFileBox.IsKeyboardFocusWithin) XmlFileBox.Text = _settings.XmlFileName;
            if (!XmlSelectBox.IsKeyboardFocusWithin) XmlSelectBox.Text = _settings.XmlSelect;

            SetBox(XmlRefreshBox, _settings.XmlRefreshSeconds);
            SetBox(XmlXBox, _settings.XmlX);
            SetBox(XmlYBox, _settings.XmlY);
            SetBox(XmlSizeBox, _settings.XmlFontSize);

            if (XmlFontBox.ItemsSource is List<string> fonts && !fonts.Contains(_settings.XmlFont, StringComparer.OrdinalIgnoreCase))
            {
                fonts.Add(_settings.XmlFont);
                XmlFontBox.Items.Refresh();
            }
            XmlFontBox.SelectedItem = (XmlFontBox.ItemsSource as List<string>)?
                .FirstOrDefault(f => string.Equals(f, _settings.XmlFont, StringComparison.OrdinalIgnoreCase));

            XmlBoldBox.IsChecked = _settings.XmlBold;
            XmlItalicBox.IsChecked = _settings.XmlItalic;
            XmlAlignBox.SelectedIndex = Math.Clamp(_settings.XmlAlign, 0, 2);

            Color color = ColorOf(_settings.XmlColor);
            XmlColorFill.Background = new SolidColorBrush(color);
            if (!XmlColorHex.IsKeyboardFocusWithin) XmlColorHex.Text = _settings.XmlColor;
            if (!XmlColorPicker.Dragging) XmlColorPicker.Color = Color.FromRgb(color.R, color.G, color.B);
        }
        finally
        {
            _xmlFilling = false;
        }
    }

    private void ShowXmlStatus()
    {
        if (!_showingXml) return;

        string name = _settings.XmlFileName;
        string folder = _settings.XmlHotFolder.Trim();

        string status =
            folder.Length == 0 ? "Choose the hot folder to watch."
            : _xmlDue is { } due && due > DateTime.UtcNow.AddMilliseconds(300)
                ? $"{name} changed - its text shows in {Math.Ceiling((due - DateTime.UtcNow).TotalSeconds):0} s."
            : _xmlError is { } error ? $"{error} The text before it stays on."
            : _xmlStamp is null ? $"Waiting for {name} in the folder. Only that file is read."
            : _xmlReadAt is { } read && LiveXml.History is { Count: > 0 } h && h[^1].At > DateTime.UtcNow
                ? $"Read {read:HH:mm:ss} from {name}. On air in {Math.Ceiling((h[^1].At - DateTime.UtcNow).TotalSeconds):0} s, " +
                  $"at {h[^1].At.ToLocalTime():HH:mm:ss}."
            : _xmlReadAt is { } at ? $"Read {at:HH:mm:ss} from {name}. Watching for it to change."
            : $"Reading {name}...";

        if (XmlStatusText.Text != status)
        {
            XmlStatusText.Text = status;
            XmlStatusText.Foreground = Brush(_xmlError is not null && _xmlDue is null ? "Warn" : "Muted");
        }

        string current = _xmlText is null ? "(nothing read yet)" : _xmlText.Length == 0 ? "(the file has no text)" : _xmlText;
        if (XmlCurrentText.Text != current) XmlCurrentText.Text = current;

        ShowMonitorXml();
    }

    private void XmlBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the XML hot folder" };

        if (_settings.XmlHotFolder.Length > 0 && Directory.Exists(_settings.XmlHotFolder))
            dialog.InitialDirectory = _settings.XmlHotFolder;

        if (dialog.ShowDialog(this) == true) TakeXmlFolder(dialog.FolderName);
    }

    private void XmlField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FillXmlFields();
            Focus();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;
        e.Handled = true;

        if (ReferenceEquals(sender, XmlFolderBox)) TakeXmlFolder(XmlFolderBox.Text);
        else if (ReferenceEquals(sender, XmlFileBox)) TakeXmlFile();
        else if (ReferenceEquals(sender, XmlSelectBox)) TakeXmlSelect();
        else if (ReferenceEquals(sender, XmlColorHex)) TakeXmlColor();
    }

    private void XmlFolder_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => TakeXmlFolder(XmlFolderBox.Text);

    private void XmlFile_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => TakeXmlFile();

    private void XmlSelect_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => TakeXmlSelect();

    private void XmlColorHex_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => TakeXmlColor();

    private void TakeXmlFolder(string typed)
    {
        string folder = typed.Trim().Trim('"').TrimEnd('\\', '/');
        if (folder.Length == 2 && folder[1] == ':') folder += "\\";   // a drive's root keeps its slash

        if (string.Equals(folder, _settings.XmlHotFolder, StringComparison.OrdinalIgnoreCase)) return;

        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            Refuse($"XML FEED - the folder {folder} cannot be found. Choose one that exists, or Browse.");
            XmlFolderBox.Text = _settings.XmlHotFolder;
            return;
        }

        _settings.XmlHotFolder = folder;
        SaveXmlFeed();
        XmlFolderBox.Text = folder;

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            folder.Length == 0
                ? "XML  hot folder cleared - nothing is watched."
                : $"XML  hot folder set to {folder}, for {_settings.XmlFileName} only.",
            @event: "xml.folder", file: folder.Length == 0 ? null : folder);

        RestartXml();
    }

    private void TakeXmlFile()
    {
        if (!XmlFeed.TryFileName(XmlFileBox.Text, out string name))
        {
            if (XmlFileBox.Text.Trim() != _settings.XmlFileName)
                Refuse($"XML FEED - \"{XmlFileBox.Text.Trim()}\" is not a file name. Type one such as onair.xml.");
            XmlFileBox.Text = _settings.XmlFileName;
            return;
        }

        XmlFileBox.Text = name;
        if (string.Equals(name, _settings.XmlFileName, StringComparison.Ordinal)) return;

        _settings.XmlFileName = name;
        SaveXmlFeed();

        ActivityLog.Shared.Info(LogSource.LiveEdit, $"XML  file name set to {name}: only it is read from the hot folder.",
                                @event: "xml.file");

        RestartXml();
    }

    private void TakeXmlSelect()
    {
        string select = XmlSelectBox.Text.Trim();
        if (select == _settings.XmlSelect) return;

        _settings.XmlSelect = select;
        SaveXmlFeed();

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            select.Length == 0 ? "XML  reads all the text in the file." : $"XML  reads {select} from the file.",
            @event: "xml.select");

        // The same file read again the new way, at once.
        _xmlStamp = null;
        _xmlDue = null;
        _xmlImmediate = true;
        _xmlError = null;
        PollXml();
    }

    private void XmlRefresh_Changed(object sender, RoutedEventArgs e)
    {
        if (_xmlFilling) return;

        _settings.XmlRefreshSeconds = (int)Math.Round(Math.Clamp(XmlRefreshBox.Value, 0, 600));

        _xmlSettle?.Stop();
        _xmlSettle?.Start();
    }

    private void XmlPlace_Changed(object sender, RoutedEventArgs e)
    {
        if (_xmlFilling) return;

        MoveXml((int)Math.Round(XmlXBox.Value), (int)Math.Round(XmlYBox.Value));

        _xmlSettle?.Stop();
        _xmlSettle?.Start();
    }

    private void XmlStyle_Changed(object sender, RoutedEventArgs e)
    {
        if (_xmlFilling || !_xmlFieldsReady) return;

        _settings.XmlFont = XmlFontBox.SelectedItem as string ?? _settings.XmlFont;
        _settings.XmlFontSize = Math.Round(Math.Clamp(XmlSizeBox.Value, 8, 600), 1);
        _settings.XmlBold = XmlBoldBox.IsChecked == true;
        _settings.XmlItalic = XmlItalicBox.IsChecked == true;
        if (XmlAlignBox.SelectedIndex is >= 0 and <= 2) _settings.XmlAlign = XmlAlignBox.SelectedIndex;

        XmlRestyled();
    }

    private void XmlColorSwatch_Click(object sender, RoutedEventArgs e) => XmlColorPopup.IsOpen = !XmlColorPopup.IsOpen;

    private void TakeXmlColor()
    {
        if (!Graphics.TryParseColor(XmlColorHex.Text, out _, out string hex))
        {
            if (XmlColorHex.Text.Trim() != _settings.XmlColor)
                Refuse($"\"{XmlColorHex.Text.Trim()}\" is not a colour. Type it as hex: #RRGGBB, or #AARRGGBB for see-through.");
            XmlColorHex.Text = _settings.XmlColor;
            return;
        }

        XmlColorHex.Text = hex;
        if (hex == _settings.XmlColor) return;

        SetXmlColor(hex);
    }

    /// <summary>The picker: the big screen follows the drag, air the colour it ends on. How see-through it is, set in hex, is kept.</summary>
    private void XmlColorPicker_Changed(Color picked, bool final)
    {
        byte alpha = ColorOf(_settings.XmlColor).A;
        uint argb = (uint)alpha << 24 | (uint)picked.R << 16 | (uint)picked.G << 8 | picked.B;
        Graphics.TryParseColor(argb.ToString("X8"), out _, out string hex);

        SetXmlColor(hex);
    }

    private void SetXmlColor(string hex)
    {
        _settings.XmlColor = hex;

        _xmlFilling = true;
        XmlColorFill.Background = new SolidColorBrush(ColorOf(hex));
        if (!XmlColorHex.IsKeyboardFocusWithin) XmlColorHex.Text = hex;
        _xmlFilling = false;

        XmlRestyled();
    }

    /// <summary>
    /// An XML item on the XML lane at the playhead, for ten seconds, then trimmed and moved like any
    /// graphic. One at a time: it stops short of the next one.
    /// </summary>
    private void AddXml_Click(object sender, RoutedEventArgs e)
    {
        long start = Math.Clamp(_at, 0, Math.Max(0, _dayFrames - 1));

        if (!Editable(start))
        {
            Refuse($"NO EDIT ZONE - the playhead is where air has been or is about to be. Move it ahead of " +
                   $"{(EditableFrom is { } from ? Stamp(from) : "air")} and add the XML text again.");
            return;
        }

        if (_graphicItems.FirstOrDefault(g => g.Xml && g.StartFrame <= start && g.EndFrame > start) is { } there)
        {
            Refuse($"The XML text is already on at the playhead ({Stamp(there.StartFrame)} to {Stamp(there.EndFrame)}). " +
                   "Drag its end to make it longer.");
            return;
        }

        long frames = Math.Min(GraphicSeconds * (long)_rate, _dayFrames - start);

        // Stops where the next XML item starts: one text, one item at a time.
        if (_graphicItems.Where(g => g.Xml && g.StartFrame > start).Select(g => g.StartFrame).DefaultIfEmpty(long.MaxValue).Min() is var next &&
            next < start + frames)
            frames = next - start;

        if (frames <= 0) return;

        var item = new GraphicItem(Guid.NewGuid().ToString("N"), "", start, frames, 0, 0, 0, 0, Layer: XmlLayer, Xml: true);

        Remember("adding the XML text");

        _graphicItems.Add(item);
        SelectGraphic(item.Id);

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"XML  text put on at {Stamp(start)} for {new Timecode(frames, _rate)}, at {_settings.XmlX},{_settings.XmlY}.",
            @event: "xml.placed", correlation: item.Id);

        if (_xmlText is not { Length: > 0 })
            StoreText.Text = _settings.XmlHotFolder.Length == 0
                ? "XML text on the timeline. Choose the hot folder on the XML FEED tab: nothing shows until a file is read."
                : $"XML text on the timeline. It shows once {_settings.XmlFileName} is dropped in {_settings.XmlHotFolder}.";

        PushCues("XML text placed");
        Draw();
    }
}
