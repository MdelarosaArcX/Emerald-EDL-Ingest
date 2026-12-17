using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emerald.Core;
using Emerald.Media;
using Emerald.Video;
using Microsoft.Win32;
using Polygon = System.Windows.Shapes.Polygon;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Emerald.LiveEdit;

/// <summary>
/// Graphics: PNGs (with their transparency), animated GIFs and text laid over the programme.
///
/// <b>Text</b> is typed here (Add text), not imported: its words, font, size and colour are kept on
/// the item, the big screen draws it from them, and air is given a PNG of it drawn at exactly the
/// size it is shown - see <see cref="TextGraphic"/>. Otherwise it is a graphic like any other.
///
/// Imported on the Graphics tab into the <c>graphics</c> folder beside <c>media</c>, dragged onto
/// the big screen - which puts one on the Graphics lane at the playhead for ten seconds, at its
/// own size - then moved and trimmed on the lane, and placed, sized and faded in the properties
/// at the left of the big screen or by dragging it on the screen itself.
///
/// <b>To air.</b> The lane goes with the EDL, as the sound's levels do: each graphic is sent as
/// <see cref="GraphicSpan"/>s pinned to the pictures it was laid over, and the transmitter lays it
/// over each frame as air reaches it - see <see cref="GraphicsCompositor"/>. The big screen shows
/// it the same way, from the same rules in <see cref="Graphics"/>.
///
/// <b>XML items</b> are on a lane of their own and show the XML hot folder's text, live - see
/// LiveEditWindow.Xml.cs. They move and trim like any graphic; their place and look are the XML tab's.
///
/// <b>Air first.</b> As with every edit here, nothing air has reached or is about to can change:
/// a graphic air has reached cannot be moved, resized or have its start trimmed. Its end can still
/// be made longer - the frames already shown are the same either way - as long as that end is
/// ahead of the no edit zone.
/// </summary>
public partial class LiveEditWindow
{
    private const string GraphicDragFormat = "EmeraldGraphic";

    /// <summary>How long a graphic dropped on the big screen stays up, before it is trimmed.</summary>
    private const int GraphicSeconds = 10;

    /// <summary>How near an edge of a block, in pixels, takes hold of the edge rather than the block.</summary>
    private const double GraphicEdgePixels = 6;

    private const double GraphicLaneHeight = 22;

    /// <summary>The graphics on the timeline. Records, replaced whole on a change, so undo can keep the list.</summary>
    private List<GraphicItem> _graphicItems = new();

    private string? _selectedGraphicId;

    private GraphicItem? SelectedGraphic =>
        _selectedGraphicId is { } id ? _graphicItems.FirstOrDefault(g => g.Id == id) : null;

    private bool _showingGraphics;

    // ------------------------------------------------------------------ the Graphics tab

    /// <summary>A picture in the graphics folder, as the list shows it.</summary>
    public sealed class GraphicFile
    {
        public required string Path { get; init; }
        public required string Name { get; init; }
        public required string Detail { get; init; }
        public BitmapSource? Thumbnail { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }

        /// <summary>Its kind and size as read from the file, before anything about its template is added.</summary>
        public string BaseDetail { get; init; } = "";

        public GraphicFile WithDetail(string detail) => new()
        {
            Path = Path,
            Name = Name,
            Detail = detail,
            BaseDetail = BaseDetail,
            Thumbnail = Thumbnail,
            Width = Width,
            Height = Height,
        };
    }

    private readonly ObservableCollection<GraphicFile> _graphicFiles = new();
    private FileSystemWatcher? _graphicsWatcher;
    private DispatcherTimer? _graphicsSettle;

    /// <summary>Real sizes and thumbnails by path, read once.</summary>
    private readonly Dictionary<string, GraphicFile> _graphicInfo = new(StringComparer.OrdinalIgnoreCase);

    private static string GraphicsFolder()
    {
        string folder = MediaLibrary.GraphicsFolder();
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Lists the graphics folder, reading each picture's size and a thumbnail off the UI thread.</summary>
    private void LoadGraphics()
    {
        GraphicsList.ItemsSource ??= _graphicFiles;

        string folder;

        try { folder = GraphicsFolder(); }
        catch (Exception ex)
        {
            GraphicsHint.Text = $"The graphics folder cannot be made: {ex.Message}";
            return;
        }

        WatchGraphics(folder);
        TidyTextFolder();

        Task.Run(() => Directory.EnumerateFiles(folder)
                .Where(Graphics.IsImage)
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .Select(ReadGraphicFile)
                .OfType<GraphicFile>()
                .ToList())
            .ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                if (!t.IsCompletedSuccessfully) return;

                string? picked = PickedPicture?.Path;
                int hidden = 0;

                _graphicFiles.Clear();
                foreach (GraphicFile file in t.Result)
                {
                    lock (_graphicInfo) _graphicInfo[file.Path] = file;

                    if (!ListsPicture(file.Path))
                    {
                        hidden++;
                        continue;
                    }

                    _graphicFiles.Add(file.WithDetail(DetailWithPreset(file, file.BaseDetail)));
                }

                GraphicsList.SelectedItem = _graphicFiles.FirstOrDefault(f => string.Equals(f.Path, picked, StringComparison.OrdinalIgnoreCase));
                ShowLibraryEditor();
                ShowMonitorPicture();

                GraphicsHint.Text = (_graphicFiles.Count == 0 && hidden == 0
                    ? "No pictures yet. Import PNG or GIF pictures, then drag one onto the big screen."
                    : $"{_graphicFiles.Count} picture(s){(hidden > 0 ? $", {hidden} hidden" : "")}. " +
                      "Drag one onto the big screen to put it on the timeline at the playhead. Select one to set the size it goes on at.") +
                    " Add text puts words on at the playhead.";
            }));
    }

    /// <summary>A picture's size, kind and a small thumbnail. Null when it cannot be read.</summary>
    private static GraphicFile? ReadGraphicFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnLoad);
            BitmapFrame first = decoder.Frames[0];

            int frames = decoder.Frames.Count;
            int w = first.PixelWidth, h = first.PixelHeight;

            if (decoder is GifBitmapDecoder && decoder.Metadata is BitmapMetadata meta)
            {
                try
                {
                    if (meta.GetQuery("/logscrdesc/Width") is ushort lw && lw > 0) w = lw;
                    if (meta.GetQuery("/logscrdesc/Height") is ushort lh && lh > 0) h = lh;
                }
                catch { /* the frame's own size, then */ }
            }

            double scale = Math.Min(1, 112.0 / Math.Max(1, Math.Max(first.PixelWidth, first.PixelHeight)));
            var thumb = new TransformedBitmap(first, new ScaleTransform(scale, scale));
            thumb.Freeze();

            string kind = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

            return new GraphicFile
            {
                Path = path,
                Name = Path.GetFileName(path),
                Detail = $"{kind}  {w} x {h}" + (frames > 1 ? $"  -  {frames} frames, animated" : ""),
                BaseDetail = $"{kind}  {w} x {h}" + (frames > 1 ? $"  -  {frames} frames, animated" : ""),
                Thumbnail = thumb,
                Width = w,
                Height = h,
            };
        }
        catch
        {
            return null;
        }
    }

    private void WatchGraphics(string folder)
    {
        if (_graphicsWatcher is not null) return;

        try
        {
            _graphicsSettle = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
            _graphicsSettle.Tick += (_, _) =>
            {
                _graphicsSettle!.Stop();
                if (_showingGraphics) LoadGraphics();
            };

            _graphicsWatcher = new FileSystemWatcher(folder) { IncludeSubdirectories = false };
            // Not for the templates file: it is written as a template is changed, and reading the folder
            // again then would rebuild the list under the value being dragged.
            FileSystemEventHandler changed = (_, a) =>
            {
                if (string.Equals(a.Name, PresetFileName, StringComparison.OrdinalIgnoreCase)) return;
                Dispatcher.BeginInvoke(() => { _graphicsSettle.Stop(); _graphicsSettle.Start(); });
            };
            _graphicsWatcher.Created += changed;
            _graphicsWatcher.Deleted += changed;
            _graphicsWatcher.Changed += changed;
            _graphicsWatcher.Renamed += (_, _) => Dispatcher.BeginInvoke(() => { _graphicsSettle.Stop(); _graphicsSettle.Start(); });
            _graphicsWatcher.EnableRaisingEvents = true;
        }
        catch
        {
            // Refresh still lists it.
        }
    }

    private void ImportGraphics_Click(object sender, RoutedEventArgs e)
    {
        var ask = new OpenFileDialog
        {
            Title = "Import pictures",
            Filter = "PNG and GIF pictures (*.png;*.gif)|*.png;*.gif",
            Multiselect = true,
        };

        if (ask.ShowDialog(this) != true) return;

        ImportGraphics(ask.FileNames);
    }

    /// <summary>
    /// Copies pictures into the graphics folder: PNG and GIF only. A name already there gets a
    /// number rather than replacing a picture that may be on the timeline. Returns where each went.
    /// </summary>
    private List<string> ImportGraphics(IEnumerable<string> files)
    {
        var placed = new List<string>();
        var refused = new List<string>();
        string folder;

        try { folder = GraphicsFolder(); }
        catch (Exception ex)
        {
            Refuse($"The graphics folder cannot be made: {ex.Message}");
            return placed;
        }

        foreach (string file in files)
        {
            if (!Graphics.IsImage(file) || !File.Exists(file))
            {
                refused.Add(Path.GetFileName(file));
                continue;
            }

            try
            {
                if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(file))?.TrimEnd('\\'),
                                  Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    placed.Add(file);
                    continue;
                }

                string name = Path.GetFileNameWithoutExtension(file), ext = Path.GetExtension(file).ToLowerInvariant();
                string into = Path.Combine(folder, name + ext);

                for (int n = 2; File.Exists(into); n++)
                    into = Path.Combine(folder, $"{name} ({n}){ext}");

                File.Copy(file, into);
                placed.Add(into);
            }
            catch (Exception ex)
            {
                refused.Add($"{Path.GetFileName(file)} ({ex.Message})");
            }
        }

        if (placed.Count > 0)
            ActivityLog.Shared.Info(LogSource.LiveEdit,
                $"GRAPHICS  imported {placed.Count} picture(s) into {folder}: {string.Join(", ", placed.Select(Path.GetFileName))}.",
                @event: "graphics.import");

        if (refused.Count > 0)
            Refuse($"Only PNG and GIF pictures can be imported - not taken: {string.Join(", ", refused)}.");

        if (_showingGraphics) LoadGraphics();

        return placed;
    }

    private void GraphicsPanel_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void GraphicsPanel_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) ImportGraphics(files);
    }

    private Point _graphicDragFrom;

    private void GraphicsList_MouseDown(object sender, MouseButtonEventArgs e) =>
        _graphicDragFrom = e.GetPosition(GraphicsList);

    private void GraphicsList_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        Point now = e.GetPosition(GraphicsList);

        if (Math.Abs(now.X - _graphicDragFrom.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _graphicDragFrom.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        // The row under the pointer where it went down, selected or not yet.
        if ((e.OriginalSource as DependencyObject) is { } hit &&
            ItemsControl.ContainerFromElement(GraphicsList, hit) is ListBoxItem { DataContext: GraphicFile file })
        {
            var data = new DataObject();
            data.SetData(GraphicDragFormat, file.Path);
            DragDrop.DoDragDrop(GraphicsList, data, DragDropEffects.Copy);
        }
    }

    // ------------------------------------------------------------------ dropping on the big screen

    private static string? DroppedGraphic(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(GraphicDragFormat)) return e.Data.GetData(GraphicDragFormat) as string;

        return (e.Data.GetData(DataFormats.FileDrop) as string[] ?? []).FirstOrDefault(Graphics.IsImage);
    }

    private void Viewer_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedGraphic(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Viewer_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (DroppedGraphic(e) is not { } path) return;

        // From Explorer: into the graphics folder first, so the timeline never points at a desktop.
        if (!e.Data.GetDataPresent(GraphicDragFormat))
        {
            if (ImportGraphics([path]).FirstOrDefault() is not { } imported) return;
            path = imported;
        }

        Point at = e.GetPosition(GraphicsLayer);
        bool onPicture = at.X >= 0 && at.Y >= 0 && at.X < 1920 && at.Y < 1080;

        PlaceGraphic(path, onPicture ? at : null);
    }

    /// <summary>The picture's own width and height, read once.</summary>
    private (int Width, int Height) RealSize(string path)
    {
        lock (_graphicInfo)
            if (_graphicInfo.TryGetValue(path, out GraphicFile? known)) return (known.Width, known.Height);

        GraphicFile? read = ReadGraphicFile(path);

        if (read is null) return (0, 0);

        lock (_graphicInfo) _graphicInfo[path] = read;
        return (read.Width, read.Height);
    }

    /// <summary>
    /// Puts a picture on the Graphics lane at the playhead for ten seconds, at its own size, centred
    /// on where it was dropped - or on the screen - on the lowest lane free for that stretch.
    /// </summary>
    private void PlaceGraphic(string path, Point? centre)
    {
        (int w, int h) = RealSize(path);

        if (w <= 0 || h <= 0)
        {
            Refuse($"{Path.GetFileName(path)} could not be read as a picture.");
            return;
        }

        Place(path, null, w, h, centre);
    }

    /// <summary>A text graphic as it first appears: words to type over, white, bold, centred on the screen.</summary>
    private static readonly GraphicText NewText = new("Your text here");

    private void AddText_Click(object sender, RoutedEventArgs e) => PlaceText(NewText, null);

    /// <summary>Puts a text graphic on the Graphics lane at the playhead, the same way a dropped picture goes.</summary>
    private void PlaceText(GraphicText text, Point? centre)
    {
        (int w, int h) = TextGraphic.Measure(text);

        if (Place("", text, w, h, centre) is not null)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                // Ready to type over the placeholder.
                GraphicTextBox.Focus();
                GraphicTextBox.SelectAll();
            });
    }

    private GraphicItem? Place(string path, GraphicText? text, int w, int h, Point? centre)
    {
        string name = text is null ? Path.GetFileName(path) : "the text";
        long start = Math.Clamp(_at, 0, Math.Max(0, _dayFrames - 1));

        if (!Editable(start))
        {
            Refuse($"NO EDIT ZONE - the playhead is where air has been or is about to be. Move it ahead of " +
                   $"{(EditableFrom is { } from ? Stamp(from) : "air")} and put {name} on again.");
            return null;
        }

        long frames = Math.Min(GraphicSeconds * (long)_rate, _dayFrames - start);
        if (frames <= 0) return null;

        Point c = centre ?? new Point(960, 540);
        int x = (int)Math.Round(c.X - w / 2.0), y = (int)Math.Round(c.Y - h / 2.0);
        double opacity = 1;
        long fadeIn = 0, fadeOut = 0;

        // A picture goes on as its template says, or at its own size made to fit the screen.
        if (text is null)
        {
            GraphicPreset preset = PresetOf(path);
            (x, y, w, h) = PlaceFor(path, w, h, centre, preset);
            opacity = Math.Clamp(preset.Opacity, 0, 1);
            fadeIn = Math.Min(frames, (long)Math.Round(preset.FadeInSeconds * _rate));
            fadeOut = Math.Min(frames - fadeIn, (long)Math.Round(preset.FadeOutSeconds * _rate));
        }

        var item = new GraphicItem(
            Guid.NewGuid().ToString("N"), path, start, frames,
            x, y, w, h, fadeIn, fadeOut,
            Layer: FreeLayer(start, start + frames, null), Text: text, Opacity: opacity);

        Remember($"placing {item.Name}");

        _graphicItems.Add(item);
        SelectGraphic(item.Id);

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"GRAPHIC  {item.Name} placed at {Stamp(start)} for {GraphicSeconds} s, {w}x{h} at {item.X},{item.Y}, lane {item.Layer + 1}" +
            (opacity < 1 ? $", {Math.Round(opacity * 100)}%." : "."),
            @event: "graphics.placed", correlation: item.Id, file: FileOf(item));

        PushCues("graphic placed");
        Draw();

        return item;
    }

    /// <summary>The picture file a graphic shows, for the log; null for text, which has none of its own.</summary>
    private static string? FileOf(GraphicItem g) => g.Text is null ? g.Path : null;

    /// <summary>A graphic's own size: a picture's pixels, or the text's size at its font size.</summary>
    private (int Width, int Height) NaturalSize(GraphicItem g)
    {
        if (g.Text is not { } text) return RealSize(g.Path);

        try { return TextGraphic.Measure(text); }
        catch { return (g.Width, g.Height); }
    }

    /// <summary>The lowest lane with nothing on it between <paramref name="from"/> and <paramref name="to"/>.</summary>
    private int FreeLayer(long from, long to, string? except)
    {
        for (int layer = 0; ; layer++)
            if (!_graphicItems.Any(g => !g.Xml && g.Id != except && g.Layer == layer && g.StartFrame < to && g.EndFrame > from))
                return layer;
    }

    // ------------------------------------------------------------------ changing one

    /// <summary>
    /// The earliest ruler frame at which <paramref name="after"/> puts something different on air
    /// than <paramref name="before"/>, or null when nothing changes. A different end or fade out
    /// changes only from where the shorter one starts fading - see <see cref="Graphics.FirstDifference"/>.
    /// </summary>
    private static long? GraphicChange(GraphicItem? before, GraphicItem? after)
    {
        if (before is null && after is null) return null;
        if (before is null) return after!.StartFrame;
        if (after is null) return before.StartFrame;
        if (before == after) return null;

        if (before with { Frames = after.Frames, FadeOutFrames = after.FadeOutFrames } == after)
            return Math.Max(before.StartFrame,
                            Math.Min(before.EndFrame - before.FadeOutFrames, after.EndFrame - after.FadeOutFrames));

        return Math.Min(before.StartFrame, after.StartFrame);
    }

    /// <summary>True while a drag is changing a graphic: the EDL goes once, when it is let go.</summary>
    private bool _graphicDragging;

    /// <summary>
    /// Replaces a graphic with its changed self, if air allows. One undo step for a run of changes
    /// under the same <paramref name="key"/>. Returns false, and says why, when refused.
    /// </summary>
    private bool ChangeGraphic(GraphicItem before, GraphicItem after, string what, string key, bool quiet = false)
    {
        if (before == after) return true;

        if (GraphicChange(before, after) is { } at && !Editable(at))
        {
            if (!quiet)
                Refuse(Editable(before.EndFrame)
                    ? $"NO EDIT ZONE - {before.Name} has gone to air. Only its end can be made longer now."
                    : $"NO EDIT ZONE - {before.Name} has gone to air or is about to, so it cannot be changed.");
            return false;
        }

        int index = _graphicItems.FindIndex(g => g.Id == before.Id);
        if (index < 0) return false;

        Remember(what, key);
        _graphicItems[index] = after;

        if (!_graphicDragging) PushCues(what);

        DrawGraphics(TrackCanvas.ActualWidth, ViewStart, ViewSpan);
        ShowGraphicProps();
        ShowGraphicsPreview(force: true);

        return true;
    }

    private void DeleteGraphic(GraphicItem graphic)
    {
        if (!Editable(graphic.StartFrame))
        {
            Refuse($"NO EDIT ZONE - {graphic.Name} has gone to air or is about to, so it cannot be removed. Its end can be trimmed back to just ahead of the zone.");
            return;
        }

        Remember($"removing {graphic.Name}");
        _graphicItems.RemoveAll(g => g.Id == graphic.Id);
        SelectGraphic(null);

        ActivityLog.Shared.Info(LogSource.LiveEdit, $"GRAPHIC  {graphic.Name} at {Stamp(graphic.StartFrame)} removed.",
                                @event: "graphics.removed", correlation: graphic.Id, file: FileOf(graphic));

        PushCues("graphic removed");
        Draw();
    }

    /// <summary>Selects a graphic (null for none): the block and the ingest selection are one at a time.</summary>
    private void SelectGraphic(string? id)
    {
        _selectedGraphicId = id;

        if (id is not null)
        {
            _selected = null;
            _selectedSound = false;
            _audioPiece = null;
        }

        ShowGraphicProps();
        ShowGraphicsPreview(force: true);

        if (SelectedGraphic is { } g)
        {
            LayerText.Text = g.Xml
                ? $"XML TEXT  {Stamp(g.StartFrame)} for {new Timecode(g.Frames, _rate)}   drag to move, an edge to trim   " +
                  "place and look on the XML FEED tab   Del removes"
                : $"GRAPHIC  {g.Name}  {g.Width}x{g.Height} at {g.X},{g.Y}  {Stamp(g.StartFrame)} for " +
                  $"{new Timecode(g.Frames, _rate)}   drag to move, an edge to trim   Del removes";
            LayerText.Foreground = Brush("Accent");
        }
    }

    // ------------------------------------------------------------------ the lane

    private static readonly Brush GraphicFill = Frozen(new SolidColorBrush(Color.FromArgb(0x70, 0x8B, 0x5C, 0xF6)));
    private static readonly Brush GraphicFade = Frozen(new SolidColorBrush(Color.FromArgb(0x60, 0x00, 0x00, 0x00)));
    private static readonly Brush XmlFill = Frozen(new SolidColorBrush(Color.FromArgb(0x70, 0x14, 0xB8, 0xA6)));

    /// <summary>The sub-lanes the pictures and text use. XML items are on their own lane, not counted.</summary>
    private int GraphicLanes => _graphicItems.Any(g => !g.Xml) ? _graphicItems.Where(g => !g.Xml).Max(g => g.Layer) + 1 : 0;

    private void ShowGraphicsLane()
    {
        GridLength want = GraphicLanes == 0
            ? new GridLength(0)
            : new GridLength(Math.Min(4, GraphicLanes) * GraphicLaneHeight + 4);

        if (GraphicsRow.Height != want) GraphicsRow.Height = want;

        GridLength xml = _graphicItems.Any(g => g.Xml) ? new GridLength(GraphicLaneHeight + 4) : new GridLength(0);

        if (XmlRow.Height != xml) XmlRow.Height = xml;
    }

    private double LaneTop(int layer) => (GraphicLanes - 1 - layer) * GraphicLaneHeight + 2;

    /// <summary>
    /// The graphics lane: each graphic a block on its layer's lane, the top layer on top, its fades
    /// as ramps. XML items the same, on the XML lane under it.
    /// </summary>
    private void DrawGraphics(double width, long start, long span)
    {
        GraphicsCanvas.Children.Clear();
        XmlCanvas.Children.Clear();
        ShowGraphicsLane();

        if (width <= 1 || span <= 0 || _graphicItems.Count == 0) return;

        long? air = OnAirFrame();

        foreach (GraphicItem g in _graphicItems)
        {
            if (g.EndFrame < start || g.StartFrame > start + span) continue;

            Canvas lane = g.Xml ? XmlCanvas : GraphicsCanvas;
            double x0 = (g.StartFrame - start) / (double)span * width;
            double x1 = (g.EndFrame - start) / (double)span * width;
            double from = Math.Max(-2, x0), to = Math.Min(width + 2, x1);
            double top = g.Xml ? 2 : LaneTop(g.Layer), h = GraphicLaneHeight - 3;
            bool chosen = g.Id == _selectedGraphicId;

            var block = new Rectangle
            {
                Width = Math.Max(3, to - from),
                Height = h,
                RadiusX = 3,
                RadiusY = 3,
                Fill = g.Xml ? XmlFill : GraphicFill,
                Stroke = Brush(chosen ? "Tc" : "Accent"),
                StrokeThickness = chosen ? 2 : 1,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(block, from);
            Canvas.SetTop(block, top);
            lane.Children.Add(block);

            // What air has already shown of it: orange, as the recording is.
            if (air is { } a && a > g.StartFrame)
            {
                double airX = Math.Min(to, (Math.Min(a, g.EndFrame) - start) / (double)span * width);

                if (airX > from)
                {
                    var aired = new Rectangle { Width = airX - from, Height = h, Fill = AiredFill, Opacity = 0.8, IsHitTestVisible = false };
                    Canvas.SetLeft(aired, from);
                    Canvas.SetTop(aired, top);
                    lane.Children.Add(aired);
                }
            }

            // The fades, as ramps: dark where it is still faint.
            AddRamp(lane, x0, x0 + g.FadeInFrames / (double)span * width, top, h, rising: true);
            AddRamp(lane, x1 - g.FadeOutFrames / (double)span * width, x1, top, h, rising: false);

            if (to - from > 30)
            {
                var name = new TextBlock
                {
                    Text = g.Xml ? $"XML  {XmlLabel()}" : g.Name,
                    Foreground = Brush("Text"),
                    FontSize = 9.5,
                    FontFamily = Mono,
                    MaxWidth = Math.Max(10, to - from - 10),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(name, Math.Max(from, 0) + 5);
                Canvas.SetTop(name, top + 3);
                lane.Children.Add(name);
            }
        }

        foreach ((Canvas lane, string text) in new[] { (GraphicsCanvas, "GRAPHICS"), (XmlCanvas, "XML") })
        {
            var label = new TextBlock { Text = text, Foreground = Brush("Accent"), FontFamily = Mono, FontSize = 9.5, IsHitTestVisible = false, Opacity = 0.7 };
            Canvas.SetLeft(label, 4);
            Canvas.SetTop(label, Math.Max(0, lane.ActualHeight - 14));
            lane.Children.Add(label);
        }
    }

    private static void AddRamp(Canvas lane, double from, double to, double top, double h, bool rising)
    {
        if (to - from < 1) return;

        var ramp = new Polygon
        {
            Fill = GraphicFade,
            IsHitTestVisible = false,
            Points = rising
                ? [new Point(from, top), new Point(to, top), new Point(from, top + h)]
                : [new Point(from, top), new Point(to, top), new Point(to, top + h)],
        };

        lane.Children.Add(ramp);
    }

    private enum GraphicGrip { Body, Start, End }

    /// <summary>The graphic under a point of a lane - the graphics lane or the XML lane - and which part of it.</summary>
    private (GraphicItem Graphic, GraphicGrip Grip)? GraphicUnder(Point p, Canvas lane)
    {
        double width = TrackCanvas.ActualWidth;
        if (width <= 1 || _graphicItems.Count == 0) return null;

        long start = ViewStart, span = ViewSpan;
        bool xml = ReferenceEquals(lane, XmlCanvas);

        foreach (GraphicItem g in _graphicItems.Where(g => g.Xml == xml).OrderByDescending(g => g.Layer))
        {
            double top = xml ? 2 : LaneTop(g.Layer);
            if (p.Y < top || p.Y > top + GraphicLaneHeight) continue;

            double x0 = (g.StartFrame - start) / (double)span * width;
            double x1 = (g.EndFrame - start) / (double)span * width;

            if (p.X < x0 - GraphicEdgePixels || p.X > x1 + GraphicEdgePixels) continue;

            // A short block: the nearer edge, unless it is in the middle third.
            double edge = Math.Min(GraphicEdgePixels, (x1 - x0) / 3);

            if (Math.Abs(p.X - x1) <= edge || p.X > x1) return (g, GraphicGrip.End);
            if (Math.Abs(p.X - x0) <= edge || p.X < x0) return (g, GraphicGrip.Start);
            return (g, GraphicGrip.Body);
        }

        return null;
    }

    private (GraphicItem Original, GraphicGrip Grip, long DownFrame, string Key)? _laneDrag;
    private Canvas? _laneCanvas;
    private bool _laneDragMoved;
    private int _dragSerial;

    private long LaneFrameAt(double x) =>
        TimelineZoom.FrameAt(x, ViewStart, ViewSpan, TrackCanvas.ActualWidth, _dayFrames - 1);

    private void Graphics_Down(object sender, MouseButtonEventArgs e)
    {
        Canvas lane = sender as Canvas ?? GraphicsCanvas;
        Point p = e.GetPosition(lane);

        if (GraphicUnder(p, lane) is not { } hit)
        {
            // Empty lane: seek, as the other lanes do, and let go of a selected graphic.
            SelectGraphic(null);
            LeaveRecordingView();
            Seek(LaneFrameAt(p.X));
            Draw();
            return;
        }

        LeaveRecordingView();
        Pause();

        SelectGraphic(hit.Graphic.Id);

        // Seek into it, so the big screen shows it, when the playhead is not already over it.
        if (_at < hit.Graphic.StartFrame || _at >= hit.Graphic.EndFrame)
            Seek(Math.Clamp(LaneFrameAt(p.X), hit.Graphic.StartFrame, hit.Graphic.EndFrame - 1));

        _laneDrag = (hit.Graphic, hit.Grip, LaneFrameAt(p.X), $"graphic-lane-{hit.Graphic.Id}-{++_dragSerial}");
        _laneDragMoved = false;
        _laneCanvas = lane;
        lane.CaptureMouse();

        Draw();
        e.Handled = true;
    }

    private void Graphics_Move(object sender, MouseEventArgs e)
    {
        if (_panning) { Pan_Move(sender, e); return; }

        Canvas lane = _laneDrag is not null && _laneCanvas is { } held ? held : sender as Canvas ?? GraphicsCanvas;
        Point p = e.GetPosition(lane);

        if (_laneDrag is not { } drag)
        {
            Cursor? want = GraphicUnder(p, lane) switch
            {
                { Grip: GraphicGrip.Body } => Cursors.SizeAll,
                { } => Cursors.SizeWE,
                null => null,
            };
            if (!ReferenceEquals(lane.Cursor, want)) lane.Cursor = want;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) { EndLaneDrag(); return; }

        long delta = LaneFrameAt(p.X) - drag.DownFrame;
        GraphicItem o = drag.Original;

        GraphicItem after = drag.Grip switch
        {
            GraphicGrip.Body => o with { StartFrame = Math.Clamp(o.StartFrame + delta, 0, Math.Max(0, _dayFrames - o.Frames)) },
            GraphicGrip.Start => TrimStart(o, Math.Clamp(o.StartFrame + delta, 0, o.EndFrame - 1)),
            _ => o with { Frames = Math.Clamp(o.Frames + delta, 1, _dayFrames - o.StartFrame) },
        };

        if (SelectedGraphic is not { } now || after == now) return;

        // XML items share one lane and one text: never two at once, so it stops at the next one.
        if (o.Xml)
        {
            if (_graphicItems.Any(g => g.Xml && g.Id != o.Id && g.StartFrame < after.EndFrame && g.EndFrame > after.StartFrame))
                return;
        }

        // Moved or stretched over another graphic on its lane: onto the first lane free for it.
        else if (_graphicItems.Any(g => !g.Xml && g.Id != o.Id && g.Layer == after.Layer && g.StartFrame < after.EndFrame && g.EndFrame > after.StartFrame))
            after = after with { Layer = FreeLayer(after.StartFrame, after.EndFrame, o.Id) };

        if (!_laneDragMoved) Freeze(true, "dragging a graphic");

        _graphicDragging = true;
        bool quiet = _laneDragMoved;   // said once per drag, not on every pixel
        _laneDragMoved = true;

        string what = drag.Grip == GraphicGrip.Body ? $"moving {o.Name}" : $"trimming {o.Name}";

        // Checked against the graphic as it was before the drag, so a drag that stays in an
        // allowed range is allowed throughout.
        if (GraphicChange(o, after) is { } at && !Editable(at))
        {
            if (!quiet)
                Refuse(Editable(o.EndFrame)
                    ? $"NO EDIT ZONE - {o.Name} has gone to air. Only its end can be made longer now."
                    : $"NO EDIT ZONE - {o.Name} has gone to air or is about to, so it cannot be changed.");
            return;
        }

        ChangeGraphic(now, after, what, drag.Key, quiet: true);
        e.Handled = true;
    }

    /// <summary>The start moved, the end left where it is.</summary>
    private static GraphicItem TrimStart(GraphicItem g, long start) =>
        g with { StartFrame = start, Frames = g.EndFrame - start };

    private void Graphics_Up(object sender, MouseButtonEventArgs e)
    {
        if (_laneDrag is null) return;

        EndLaneDrag();
        e.Handled = true;
    }

    private void Graphics_LostCapture(object sender, MouseEventArgs e) => EndLaneDrag();

    private void EndLaneDrag()
    {
        if (_laneDrag is not { } drag) return;

        _laneDrag = null;
        _graphicDragging = false;

        Canvas lane = _laneCanvas ?? GraphicsCanvas;
        _laneCanvas = null;
        lane.ReleaseMouseCapture();
        lane.Cursor = null;

        if (!_laneDragMoved) return;

        if (SelectedGraphic is { } now && now != drag.Original)
        {
            ActivityLog.Shared.Info(LogSource.LiveEdit,
                $"GRAPHIC  {now.Name} now {Stamp(now.StartFrame)} for {new Timecode(now.Frames, _rate)}, lane {now.Layer + 1}.",
                @event: "graphics.changed", correlation: now.Id, file: FileOf(now));

            PushCues(drag.Grip == GraphicGrip.Body ? "graphic moved" : "graphic trimmed");
        }

        Draw();
        SelectGraphic(_selectedGraphicId);
        Focus();
    }

    // ------------------------------------------------------------------ the properties

    private void ShowGraphicProps()
    {
        GraphicItem? g = SelectedGraphic;

        if (g is null)
        {
            if (GraphicProps.Visibility != Visibility.Collapsed)
            {
                GraphicProps.Visibility = Visibility.Collapsed;
                ViewerCell.Margin = new Thickness(0);
                ViewerFrame.Margin = new Thickness(0);
            }
            return;
        }

        if (GraphicProps.Visibility != Visibility.Visible)
        {
            GraphicProps.Visibility = Visibility.Visible;
            var room = new Thickness(GraphicProps.Width + 12, 0, 0, 0);
            ViewerCell.Margin = room;
            ViewerFrame.Margin = room;
        }

        // An XML item: when it shows is its own; where and how are the XML tab's.
        GraphicPlaceProps.Visibility = g.Xml ? Visibility.Collapsed : Visibility.Visible;
        GraphicSavePresetButton.Visibility = g is { Xml: false, Text: null } ? Visibility.Visible : Visibility.Collapsed;

        if (g.Xml)
        {
            GraphicName.Text = g.Name;
            GraphicName.ToolTip = _xmlText ?? "Nothing read from the hot folder yet";
            GraphicInfo.Text = $"Shows whatever {_settings.XmlFileName} says at the time. Its place, font and colour are on the XML FEED tab.";
            ShowTextProps(g);
        }
        else
        {
            ShowPictureInfo(g);
        }

        SetBox(GraphicFadeIn, g.FadeInFrames / (double)_rate);
        SetBox(GraphicFadeOut, g.FadeOutFrames / (double)_rate);
        SetBox(GraphicOpacity, Math.Round(g.Opacity * 100));

        bool aired = !Editable(g.StartFrame);

        GraphicX.IsEnabled = GraphicY.IsEnabled = GraphicW.IsEnabled = GraphicH.IsEnabled = GraphicFadeIn.IsEnabled = GraphicOpacity.IsEnabled = !aired;
        GraphicFadeOut.IsEnabled = Editable(g.EndFrame - g.FadeOutFrames);

        GraphicTiming.Text =
            $"Starts {Stamp(g.StartFrame)}\nLength {new Timecode(g.Frames, _rate)}\nEnds   {Stamp(g.EndFrame)}" +
            (aired ? "\n\nON AIR - only its end can be made longer." : "");
        GraphicTiming.Foreground = Brush(aired ? "Warn" : "Text");
    }

    /// <summary>A picture's or a text's name, own size, place and size in the properties.</summary>
    private void ShowPictureInfo(GraphicItem g)
    {
        (int rw, int rh) = NaturalSize(g);

        GraphicName.Text = g.Name;
        GraphicName.ToolTip = g.Text is null ? g.Path : g.Text.Text;
        GraphicInfo.Text = g.Text is null
            ? $"{Path.GetExtension(g.Path).TrimStart('.').ToUpperInvariant()}, its own size {rw} x {rh}  -  lane {g.Layer + 1}"
            : $"Text, its own size {rw} x {rh}  -  lane {g.Layer + 1}";
        GraphicRealSizeButton.Content = g.Text is null ? "Real size" : "Text size";
        GraphicRealSizeButton.ToolTip = g.Text is null
            ? "Back to the picture's own width and height"
            : "Back to the text's own size at its font size";

        ShowTextProps(g);

        SetBox(GraphicX, g.X);
        SetBox(GraphicY, g.Y);
        SetBox(GraphicW, g.Width);
        SetBox(GraphicH, g.Height);
    }

    private static void SetBox(ScrubBox box, double value)
    {
        if (box.Scrubbing || box.IsKeyboardFocusWithin) return;
        box.Value = value;
    }

    private GraphicItem? FromProps(GraphicItem g) => g with
    {
        // An XML item's place is the XML tab's: the boxes, hidden for it, still hold another's.
        X = g.Xml ? g.X : (int)Math.Round(GraphicX.Value),
        Y = g.Xml ? g.Y : (int)Math.Round(GraphicY.Value),
        Width = g.Xml ? g.Width : Math.Max(1, (int)Math.Round(GraphicW.Value)),
        Height = g.Xml ? g.Height : Math.Max(1, (int)Math.Round(GraphicH.Value)),
        FadeInFrames = (long)Math.Round(GraphicFadeIn.Value * _rate),
        FadeOutFrames = (long)Math.Round(GraphicFadeOut.Value * _rate),
        Opacity = Math.Clamp(GraphicOpacity.Value / 100.0, 0, 1),
    };

    private void GraphicProp_Changed(object sender, RoutedEventArgs e)
    {
        if (SelectedGraphic is not { } g || FromProps(g) is not { } after) return;

        // Fades longer than the graphic make no sense; between them they fit in it.
        long room = after.Frames;
        after = after with
        {
            FadeInFrames = Math.Min(after.FadeInFrames, room),
            FadeOutFrames = Math.Min(after.FadeOutFrames, room - Math.Min(after.FadeInFrames, room)),
        };

        if (!ChangeGraphic(g, after, $"setting {g.Name}", $"graphic-props-{g.Id}-{(sender as FrameworkElement)?.Name}"))
            ShowGraphicProps();
    }

    private void GraphicSize_Changed(object sender, RoutedEventArgs e)
    {
        if (SelectedGraphic is not { } g) return;

        if (GraphicLockAspect.IsChecked == true && g.Width > 0 && g.Height > 0)
        {
            double aspect = g.Width / (double)g.Height;

            if (ReferenceEquals(sender, GraphicW))
                GraphicH.Value = Math.Max(1, Math.Round(GraphicW.Value / aspect));
            else
                GraphicW.Value = Math.Max(1, Math.Round(GraphicH.Value * aspect));
        }

        GraphicProp_Changed(sender, e);
    }

    private void GraphicRealSize_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGraphic is not { } g) return;

        (int w, int h) = NaturalSize(g);
        if (w <= 0) return;

        if (!ChangeGraphic(g, g with { Width = w, Height = h }, $"setting {g.Name} to its own size", $"graphic-real-{g.Id}"))
            ShowGraphicProps();
    }

    // ------------------------------------------------------------------ text

    /// <summary>True while the properties are being filled in from the graphic, so their change events are not edits.</summary>
    private bool _fillingTextProps;

    private bool _textPropsReady;

    /// <summary>A colour drag in the picker that has changed the graphic but not yet gone to air.</summary>
    private bool _colorUnsent;

    private void ShowTextProps(GraphicItem g)
    {
        if (g.Text is not { } t)
        {
            GraphicTextProps.Visibility = Visibility.Collapsed;
            GraphicColorPopup.IsOpen = false;
            return;
        }

        GraphicTextProps.Visibility = Visibility.Visible;
        _fillingTextProps = true;

        try
        {
            if (!_textPropsReady)
            {
                _textPropsReady = true;
                GraphicFont.ItemsSource = Fonts.SystemFontFamilies
                    .Select(f => f.Source)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                GraphicColorPicker.ColorChanged += GraphicColorPicker_Changed;
            }

            if (!GraphicTextBox.IsKeyboardFocusWithin && GraphicTextBox.Text != t.Text) GraphicTextBox.Text = t.Text;

            // A font not on this machine is still shown, so it is not silently changed.
            if (GraphicFont.ItemsSource is List<string> fonts && !fonts.Contains(t.Font, StringComparer.OrdinalIgnoreCase))
            {
                fonts.Add(t.Font);
                GraphicFont.Items.Refresh();
            }
            GraphicFont.SelectedItem = (GraphicFont.ItemsSource as List<string>)?.FirstOrDefault(f => string.Equals(f, t.Font, StringComparison.OrdinalIgnoreCase));

            SetBox(GraphicFontSize, t.Size);
            GraphicBold.IsChecked = t.Bold;
            GraphicItalic.IsChecked = t.Italic;
            GraphicAlign.SelectedIndex = (int)t.Align;

            Color color = ColorOf(t.Color);
            GraphicColorFill.Background = new SolidColorBrush(color);
            if (!GraphicColorHex.IsKeyboardFocusWithin) GraphicColorHex.Text = t.Color;
            if (!GraphicColorPicker.Dragging) GraphicColorPicker.Color = Color.FromRgb(color.R, color.G, color.B);

            // Like the position: fixed once air has reached it.
            GraphicTextProps.IsEnabled = Editable(g.StartFrame);
            if (!GraphicTextProps.IsEnabled) GraphicColorPopup.IsOpen = false;
        }
        finally
        {
            _fillingTextProps = false;
        }
    }

    private static Color ColorOf(string hex) =>
        Graphics.TryParseColor(hex, out uint argb, out _)
            ? Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)
            : Colors.White;

    /// <summary>
    /// A text graphic with new words or a new look. Its size follows the text: however far the
    /// operator has stretched it from the text's own size, the new text is stretched as far.
    /// </summary>
    private GraphicItem Restyled(GraphicItem g, GraphicText text)
    {
        if (g.Text is not { } was || was == text) return g with { Text = text };

        (int ow, int oh) = TextGraphic.Measure(was);
        (int nw, int nh) = TextGraphic.Measure(text);

        // Only the colour changed: the same size.
        if ((ow, oh) == (nw, nh)) return g with { Text = text };

        return g with
        {
            Text = text,
            Width = Math.Max(1, (int)Math.Round(nw * (g.Width / (double)Math.Max(1, ow)))),
            Height = Math.Max(1, (int)Math.Round(nh * (g.Height / (double)Math.Max(1, oh)))),
        };
    }

    private void ChangeText(Func<GraphicText, GraphicText> change, string what, string key)
    {
        if (_fillingTextProps || SelectedGraphic is not { Text: { } t } g) return;

        GraphicText next = change(t);
        if (next == t) return;

        if (!ChangeGraphic(g, Restyled(g, next), $"{what} of {g.Name}", $"{key}-{g.Id}"))
            ShowGraphicProps();
    }

    private void GraphicText_Changed(object sender, TextChangedEventArgs e) =>
        ChangeText(t => t with { Text = GraphicTextBox.Text.Replace("\r\n", "\n") }, "the words", "graphic-text");

    private void GraphicTextStyle_Changed(object sender, RoutedEventArgs e) =>
        ChangeText(t => t with
        {
            Font = GraphicFont.SelectedItem as string ?? t.Font,
            Size = Math.Round(GraphicFontSize.Value, 1),
            Bold = GraphicBold.IsChecked == true,
            Italic = GraphicItalic.IsChecked == true,
            Align = GraphicAlign.SelectedIndex is >= 0 and <= 2 ? (GraphicTextAlign)GraphicAlign.SelectedIndex : t.Align,
        }, "the look", $"graphic-style-{(sender as FrameworkElement)?.Name}");

    private void GraphicColorSwatch_Click(object sender, RoutedEventArgs e) =>
        GraphicColorPopup.IsOpen = !GraphicColorPopup.IsOpen;

    private void GraphicColorHex_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TakeColorHex();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SelectedGraphic is { Text: { } t })
        {
            GraphicColorHex.Text = t.Color;
            Focus();
            e.Handled = true;
        }
    }

    private void GraphicColorHex_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => TakeColorHex();

    private void TakeColorHex()
    {
        if (SelectedGraphic is not { Text: { } t }) return;

        if (!Graphics.TryParseColor(GraphicColorHex.Text, out _, out string hex))
        {
            if (GraphicColorHex.Text.Trim() != t.Color)
                Refuse($"\"{GraphicColorHex.Text.Trim()}\" is not a colour. Type it as hex: #RRGGBB, or #AARRGGBB for see-through.");
            GraphicColorHex.Text = t.Color;
            return;
        }

        GraphicColorHex.Text = hex;
        ChangeText(x => x with { Color = hex }, "the colour", "graphic-color");
    }

    /// <summary>
    /// The picker: the graphic follows it as it is dragged, and goes to air once, when the drag
    /// ends. How see-through it is, set in hex, is kept.
    /// </summary>
    private void GraphicColorPicker_Changed(Color picked, bool final)
    {
        if (SelectedGraphic is not { Text: { } t } g) return;

        byte alpha = ColorOf(t.Color).A;
        uint argb = (uint)alpha << 24 | (uint)picked.R << 16 | (uint)picked.G << 8 | picked.B;
        Graphics.TryParseColor(argb.ToString("X8"), out _, out string hex);

        GraphicItem after = g with { Text = t with { Color = hex } };
        bool changes = after != g;

        _graphicDragging = !final;
        bool done = ChangeGraphic(g, after, $"the colour of {g.Name}", $"graphic-color-{g.Id}", quiet: _colorUnsent);
        _graphicDragging = false;

        if (!final)
        {
            _colorUnsent |= done && changes;
            return;
        }

        // The last step of the drag changed nothing more, so ChangeGraphic sent nothing: send it now.
        if (_colorUnsent && !(done && changes)) PushCues("text colour");
        _colorUnsent = false;
    }

    /// <summary>The text as the big screen shows it: the same drawing air's picture is made from, stretched to the graphic's size.</summary>
    private readonly Dictionary<GraphicText, ImageSource> _textPreviews = new();

    private ImageSource? TextPreview(GraphicText text)
    {
        if (_textPreviews.TryGetValue(text, out ImageSource? known)) return known;

        try
        {
            if (_textPreviews.Count > 64) _textPreviews.Clear();

            var image = new DrawingImage(TextGraphic.Draw(text));
            image.Freeze();
            return _textPreviews[text] = image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Where a text graphic's pictures for air are kept: a folder of its own inside the graphics folder.</summary>
    private static string TextFolder() => Path.Combine(GraphicsFolder(), "text");

    private readonly Dictionary<(GraphicText, int, int), string> _textFiles = new();

    /// <summary>The PNG air is given for a text graphic, made once for each look and size.</summary>
    private string TextFile(GraphicItem g)
    {
        var key = (g.Text!, g.Width, g.Height);

        if (_textFiles.TryGetValue(key, out string? known) && File.Exists(known)) return known;

        try
        {
            string path = TextGraphic.FileFor(g.Text!, g.Width, g.Height, TextFolder());
            if (_textFiles.Count > 256) _textFiles.Clear();
            return _textFiles[key] = path;
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Write(LogSource.LiveEdit, LogLevel.Error,
                $"GRAPHIC  {g.Name} could not be drawn for air: {ex.Message} It is left off air.",
                @event: "graphics.missing", correlation: g.Id);
            return "";
        }
    }

    private bool _textFolderTidied;

    /// <summary>
    /// Clears out text pictures not used for a day and not on air now. Each is small, but every
    /// change of words, colour or size makes one, so they would pile up.
    /// </summary>
    private void TidyTextFolder()
    {
        if (_textFolderTidied) return;
        _textFolderTidied = true;

        string folder;
        try { folder = TextFolder(); }
        catch { return; }

        var onAir = LiveAir.Shared.Graphics.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (LiveXml.Picture is { } xml) onAir.Add(xml.Path);

        Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(folder)) return;

                DateTime before = DateTime.UtcNow.AddDays(-1);

                foreach (string file in Directory.EnumerateFiles(folder, "text-*.png"))
                    if (!onAir.Contains(file) && File.GetLastWriteTimeUtc(file) < before)
                        try { File.Delete(file); } catch { /* in use: next time */ }
            }
            catch
            {
                // Only tidying.
            }
        });
    }

    private void GraphicRemove_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGraphic is { } g) DeleteGraphic(g);
    }

    private void GraphicPropsClose_Click(object sender, RoutedEventArgs e)
    {
        SelectGraphic(null);
        Draw();
    }

    // ------------------------------------------------------------------ the big screen

    /// <summary>A picture read for the big screen: its frames as WPF bitmaps.</summary>
    private sealed record PreviewPicture(GraphicImage Image, BitmapSource[] Frames);

    private readonly Dictionary<string, Task<PreviewPicture?>> _previewPictures = new(StringComparer.OrdinalIgnoreCase);
    private string _previewShown = "";

    private PreviewPicture? Picture(string path)
    {
        if (!_previewPictures.TryGetValue(path, out Task<PreviewPicture?>? task))
        {
            _previewPictures[path] = task = Task.Run(() =>
            {
                try
                {
                    GraphicImage image = GraphicImage.Load(path);

                    BitmapSource[] frames = image.Frames.Select(f =>
                    {
                        var b = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null, f, image.Width * 4);
                        b.Freeze();
                        return (BitmapSource)b;
                    }).ToArray();

                    return new PreviewPicture(image, frames);
                }
                catch
                {
                    return null;
                }
            });

            task.ContinueWith(_ => Dispatcher.BeginInvoke(() => ShowGraphicsPreview(force: true)));
        }

        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    /// <summary>
    /// The graphics under the playhead on the big screen, as air will show them. Redrawn only when
    /// what is shown changes - a GIF's frame, a fade's step, a move - not on every tick.
    /// </summary>
    private void ShowGraphicsPreview(bool force = false)
    {
        long at = _at;

        var showing = _graphicItems
            .Where(g => at >= g.StartFrame && at < g.EndFrame)
            .OrderBy(g => g.Layer)
            .Select(g =>
            {
                long frame = at - g.StartFrame;
                double opacity = Graphics.Opacity(frame, g.Frames, g.FadeInFrames, g.FadeOutFrames) * Math.Clamp(g.Opacity, 0, 1);

                // The XML text as it was when the picture here was recorded, where the XML tab puts it.
                if (g.Xml)
                {
                    string? words = XmlTextAt(at);
                    return (Graphic: XmlPlaced(g, words), Opacity: opacity, Source: XmlSource(words),
                            Index: _xmlVersion * 31 + (words?.GetHashCode() ?? 0));
                }

                if (g.Text is { } text)
                    return (Graphic: g, Opacity: opacity, Source: TextPreview(text), Index: 0);

                PreviewPicture? picture = Picture(g.Path);
                int index = picture is null ? -1 : picture.Image.FrameAt(frame * 1000L / Math.Max(1, _rate));
                ImageSource? source = picture is null || index < 0 ? null : picture.Frames[Math.Min(index, picture.Frames.Length - 1)];
                return (Graphic: g, Opacity: opacity, Source: source, Index: index);
            })
            .ToList();

        // The selected one is outlined even outside its time, faintly, so it can be placed.
        GraphicItem? selected = SelectedGraphic is { Xml: true } x ? XmlPlaced(x, XmlTextAt(at)) : SelectedGraphic;

        // On the XML FEED tab with no XML item under the playhead: the text where it will go, to place it.
        bool guide = _showingXml && !showing.Any(s => s.Graphic.Xml);

        string key = string.Join("|", showing.Select(s => $"{s.Graphic}{s.Index}{Math.Round(s.Opacity, 2)}")) +
                     $"#{selected}#{(guide ? $"guide{_xmlVersion}" : "")}";

        if (!force && key == _previewShown) return;
        _previewShown = key;

        GraphicsLayer.Children.Clear();

        foreach ((GraphicItem g, double opacity, ImageSource? source, int _) in showing)
        {
            if (source is null) continue;

            var image = new Image
            {
                Source = source,
                Width = g.Width,
                Height = g.Height,
                Stretch = Stretch.Fill,
                Opacity = opacity,
                Tag = g.Id,
                Cursor = Cursors.SizeAll,
                ToolTip = $"{g.Name} - drag to move it, or select it and drag a corner to size it",
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            image.MouseLeftButtonDown += ScreenGraphic_Down;

            Canvas.SetLeft(image, g.X);
            Canvas.SetTop(image, g.Y);
            GraphicsLayer.Children.Add(image);
        }

        if (guide) AddXmlGuide();

        if (selected is not null) AddHandles(selected, inTime: showing.Any(s => s.Graphic.Id == selected.Id));
    }

    /// <summary>
    /// The selected graphic's outline and its four corners, for sizing on the screen. An XML item
    /// has no corners: its size is its text's, at the XML tab's font size.
    /// </summary>
    private void AddHandles(GraphicItem g, bool inTime)
    {
        double scale = GraphicsView.ActualWidth > 0 ? 1920 / GraphicsView.ActualWidth : 2;
        double grip = 10 * scale, line = 1.5 * scale;

        var outline = new Rectangle
        {
            Width = g.Width,
            Height = g.Height,
            Stroke = Brush("Tc"),
            StrokeThickness = line,
            StrokeDashArray = inTime ? null : [4, 3],
            IsHitTestVisible = false,
            Opacity = inTime ? 1 : 0.6,
        };
        Canvas.SetLeft(outline, g.X);
        Canvas.SetTop(outline, g.Y);
        GraphicsLayer.Children.Add(outline);

        if (g.Xml) return;

        for (int corner = 0; corner < 4; corner++)
        {
            int cx = corner & 1, cy = corner >> 1;

            var handle = new Rectangle
            {
                Width = grip,
                Height = grip,
                Fill = Brush("Tc"),
                Stroke = Brushes.Black,
                StrokeThickness = scale,
                Tag = corner,
                Cursor = cx == cy ? Cursors.SizeNWSE : Cursors.SizeNESW,
                ToolTip = "Drag to size. Hold Shift to change its shape.",
            };
            handle.MouseLeftButtonDown += ScreenHandle_Down;

            Canvas.SetLeft(handle, g.X + cx * g.Width - grip / 2);
            Canvas.SetTop(handle, g.Y + cy * g.Height - grip / 2);
            GraphicsLayer.Children.Add(handle);
        }
    }

    /// <summary>A drag on the big screen: moving the picture, or sizing it from a corner (0-3; -1 is a move).</summary>
    private (GraphicItem Original, int Corner, Point From, string Key)? _screenDrag;

    private void ScreenGraphic_Down(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;

        // The XML text shown to be placed, on the XML FEED tab: moves the text, no item.
        if (id == XmlGuideTag)
        {
            StartScreenDrag(XmlPlaced(XmlGuideItem), -1, e);
            return;
        }

        if (_graphicItems.FirstOrDefault(g => g.Id == id) is not { } g) return;

        SelectGraphic(id);
        Draw();
        StartScreenDrag(g.Xml ? XmlPlaced(g) : g, -1, e);
    }

    private void ScreenHandle_Down(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not int corner || SelectedGraphic is not { } g) return;

        StartScreenDrag(g, corner, e);
    }

    private void StartScreenDrag(GraphicItem g, int corner, MouseButtonEventArgs e)
    {
        Pause();

        _screenDrag = (g, corner, e.GetPosition(GraphicsLayer), $"graphic-screen-{g.Id}-{++_dragSerial}");
        _graphicDragging = true;

        GraphicsLayer.MouseMove += ScreenDrag_Move;
        GraphicsLayer.MouseLeftButtonUp += ScreenDrag_Up;
        GraphicsLayer.LostMouseCapture += ScreenDrag_Lost;
        GraphicsLayer.CaptureMouse();

        e.Handled = true;
    }

    private void ScreenDrag_Move(object sender, MouseEventArgs e)
    {
        if (_screenDrag is not { } drag) return;

        if (e.LeftButton != MouseButtonState.Pressed) { EndScreenDrag(); return; }

        Point p = e.GetPosition(GraphicsLayer);
        int dx = (int)Math.Round(p.X - drag.From.X), dy = (int)Math.Round(p.Y - drag.From.Y);
        GraphicItem o = drag.Original;

        // The XML text: the XML tab's place moves, live, for every XML item.
        if (o.Xml)
        {
            MoveXml(o.X + dx, o.Y + dy);
            e.Handled = true;
            return;
        }

        if (SelectedGraphic is not { } now) return;

        GraphicItem after;

        if (drag.Corner < 0)
        {
            after = o with { X = o.X + dx, Y = o.Y + dy };
        }
        else
        {
            int cx = drag.Corner & 1, cy = drag.Corner >> 1;

            double left = o.X + (cx == 0 ? dx : 0), right = o.X + o.Width + (cx == 1 ? dx : 0);
            double top = o.Y + (cy == 0 ? dy : 0), bottom = o.Y + o.Height + (cy == 1 ? dy : 0);

            double w = Math.Max(4, right - left), h = Math.Max(4, bottom - top);

            // Its shape kept, from the width dragged, unless Shift is held.
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && o.Width > 0)
            {
                h = Math.Max(4, w * o.Height / (double)o.Width);
                if (cy == 0) top = bottom - h;
            }

            if (cx == 0) left = right - w;

            after = o with
            {
                X = (int)Math.Round(left),
                Y = (int)Math.Round(top),
                Width = (int)Math.Round(w),
                Height = (int)Math.Round(h),
            };
        }

        ChangeGraphic(now, after, drag.Corner < 0 ? $"moving {o.Name} on the screen" : $"sizing {o.Name}", drag.Key,
                      quiet: !ReferenceEquals(now, o));
        e.Handled = true;
    }

    private void ScreenDrag_Up(object sender, MouseButtonEventArgs e) => EndScreenDrag();

    private void ScreenDrag_Lost(object sender, MouseEventArgs e) => EndScreenDrag();

    private void EndScreenDrag()
    {
        if (_screenDrag is not { } drag) return;

        _screenDrag = null;
        _graphicDragging = false;

        GraphicsLayer.MouseMove -= ScreenDrag_Move;
        GraphicsLayer.MouseLeftButtonUp -= ScreenDrag_Up;
        GraphicsLayer.LostMouseCapture -= ScreenDrag_Lost;
        GraphicsLayer.ReleaseMouseCapture();

        if (drag.Original.Xml)
        {
            XmlMoved(drag.Original.X, drag.Original.Y);
            SelectGraphic(_selectedGraphicId);
            return;
        }

        if (SelectedGraphic is { } now && now != drag.Original)
        {
            ActivityLog.Shared.Info(LogSource.LiveEdit,
                $"GRAPHIC  {now.Name} now {now.Width}x{now.Height} at {now.X},{now.Y}.",
                @event: "graphics.changed", correlation: now.Id, file: FileOf(now));

            PushCues("graphic placed on the screen");
        }

        SelectGraphic(_selectedGraphicId);
    }

    // ------------------------------------------------------------------ to air

    /// <summary>
    /// The graphics as the transmitter is given them: each split where the picture under it
    /// changes - from the recording to an ingest item's media, or across a cut - and pinned to
    /// that picture, so on air it sits over exactly what it sat over here.
    /// </summary>
    private List<GraphicSpan> GraphicSpans()
    {
        var spans = new List<GraphicSpan>();
        if (_graphicItems.Count == 0) return spans;

        List<IngestItem> items = IngestItems();

        // The pictures that replace the recording on the ruler: every piece with video that air is
        // sent - the layers flattened, so a graphic is pinned to the cue that actually plays under it.
        List<AirPiece> air = AirPieces().ToList();
        List<IngestItem> played = air.Select(p => p.Item).ToList();

        var covering = air
            .Where(p => p.Item.Plan is { HasVideo: true, Mode: not (IngestMode.Blank or IngestMode.Cut) } && SourceOf(p) is not null)
            .Select(p => (Id: p.Item.Id ?? SourceOf(p)!.Id, Plan: p.Item.Plan, At: IngestTimeline.RulerStart(p.Item, played)))
            .OrderBy(c => c.At)
            .ToList();

        double rate = _liveRate / (double)Math.Max(1, _rate);

        foreach (GraphicItem g in _graphicItems)
        {
            // Text goes to air as a picture of itself, drawn at exactly the size it is shown. An XML
            // item's picture is the live one, not in the EDL.
            string path = g.Xml ? "" : g.Text is null ? g.Path : TextFile(g);
            string? cue = null;
            long from = 0, last = 0, offset = 0;
            double step = rate;
            bool open = false;

            void Close()
            {
                if (!open) return;

                spans.Add(new GraphicSpan(g.Id, path, g.Layer, cue, from, last + Math.Max(1, (long)Math.Ceiling(step)), step,
                    offset, ToRecording(g.Frames), ToRecording(g.FadeInFrames), ToRecording(g.FadeOutFrames),
                    g.X, g.Y, g.Width, g.Height, Live: g.Xml, Opacity: g.Opacity));
                open = false;
            }

            for (long r = g.StartFrame; r < g.EndFrame; r++)
            {
                string? here;
                long value;
                double hereStep;

                var over = covering.FirstOrDefault(c => r >= c.At && r < c.At + c.Plan.Frames);

                if (over.Id is not null)
                {
                    here = over.Id;
                    value = ToRecording((long)Math.Round((r - over.At) * over.Plan.Speed));
                    hereStep = over.Plan.Speed * rate;
                }
                else
                {
                    here = null;
                    value = DayToRecording(IngestTimeline.At(r, items).CapturedFrame);
                    hereStep = rate;
                }

                bool runs = open && here == cue && value >= last && value <= last + Math.Ceiling(hereStep) + 1;

                if (!runs)
                {
                    Close();
                    cue = here;
                    from = value;
                    step = hereStep;
                    offset = ToRecording(r - g.StartFrame);
                    open = true;
                }

                last = value;
            }

            Close();
        }

        return spans;
    }

    // ------------------------------------------------------------------ the day moving

    /// <summary>Every graphic keeps its moment when the ruler's day moves, as the placements do.</summary>
    private void ShiftGraphics(long shift)
    {
        if (shift == 0) return;
        _graphicItems = _graphicItems.Select(g => g with { StartFrame = g.StartFrame + shift }).ToList();
    }
}
