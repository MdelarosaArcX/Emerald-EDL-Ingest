using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Emerald.LiveEdit;

/// <summary>
/// The monitor above the lists follows the tab. Capture and Ingest Media have files to play, so it
/// is the player. Graphics has pictures, so it shows the one selected - a GIF moving - and a click
/// opens it large. XML Feed has no file to play, so it shows the text the XML file holds now.
/// </summary>
public partial class LiveEditWindow
{
    private DispatcherTimer? _pictureTick;
    private readonly Stopwatch _pictureClock = Stopwatch.StartNew();
    private Window? _pictureWindow;
    private Image? _pictureWindowImage;

    /// <summary>The player, the picture or the XML text, for the tab now open.</summary>
    private void ShowTabMonitor()
    {
        bool player = !_showingGraphics && !_showingXml;

        // Leaving the player: what it was playing stops making sound behind a picture.
        if (!player && _monitorPlaying) MonitorPlay_Click(this, new RoutedEventArgs());

        MonitorPlayer.Visibility = player ? Visibility.Visible : Visibility.Collapsed;
        MonitorPicture.Visibility = _showingGraphics ? Visibility.Visible : Visibility.Collapsed;
        MonitorXml.Visibility = _showingXml ? Visibility.Visible : Visibility.Collapsed;

        if (_showingGraphics) ShowMonitorPicture();
        else StopPictureTick();

        if (_showingXml) ShowMonitorXml();
    }

    // ------------------------------------------------------------------ the selected picture

    /// <summary>The picture selected in the Graphics list in the monitor, its name and size under it.</summary>
    private void ShowMonitorPicture()
    {
        if (!_showingGraphics) return;

        if (PickedPicture is not { } file)
        {
            MonitorImage.Source = null;
            MonitorPictureHint.Text = _graphicFiles.Count == 0 ? "no pictures yet - Import some" : "select a picture to see it";
            MonitorPictureHint.Visibility = Visibility.Visible;
            MonitorPictureCaption.Text = "";
            MonitorPicture.Cursor = null;
            StopPictureTick();
            return;
        }

        MonitorPictureCaption.Text = $"{file.Name}  -  {file.BaseDetail}  -  click to see it large";
        MonitorPicture.Cursor = Cursors.Hand;
        _pictureClock.Restart();

        // Read off the UI thread; the tick puts it up when it is ready, and moves a GIF on.
        _pictureTick ??= new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, (_, _) => PictureTick(), Dispatcher);
        _pictureTick.Start();
        PictureTick();
    }

    private void PictureTick()
    {
        string? path = _showingGraphics ? PickedPicture?.Path : null;

        if (path is null)
        {
            StopPictureTick();
            return;
        }

        if (Picture(path) is not { } picture)
        {
            MonitorPictureHint.Text = "reading the picture...";
            MonitorPictureHint.Visibility = Visibility.Visible;
            return;
        }

        int index = picture.Image.Animated
            ? Math.Clamp(picture.Image.FrameAt(_pictureClock.ElapsedMilliseconds), 0, picture.Frames.Length - 1)
            : 0;

        ImageSource frame = picture.Frames[index];

        MonitorPictureHint.Visibility = Visibility.Collapsed;
        if (!ReferenceEquals(MonitorImage.Source, frame)) MonitorImage.Source = frame;
        if (_pictureWindowImage is { } large && !ReferenceEquals(large.Source, frame)) large.Source = frame;

        // A still picture is up once and for all; only a GIF needs the tick.
        if (!picture.Image.Animated && _pictureWindow is null) _pictureTick?.Stop();
    }

    private void StopPictureTick() => _pictureTick?.Stop();

    /// <summary>The selected picture in a window of its own, as large as the screen allows and never larger than itself.</summary>
    private void MonitorPicture_Click(object sender, MouseButtonEventArgs e)
    {
        if (PickedPicture is not { } file) return;

        _pictureWindow?.Close();

        Rect work = SystemParameters.WorkArea;
        double scale = Math.Min(1, Math.Min(work.Width * 0.85 / Math.Max(1, file.Width), work.Height * 0.85 / Math.Max(1, file.Height)));

        var image = new Image
        {
            Stretch = Stretch.Uniform,
            Source = MonitorImage.Source,
            Margin = new Thickness(12),
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        var window = new Window
        {
            Owner = this,
            Title = $"{file.Name}  -  {file.Width} x {file.Height}",
            Width = Math.Max(320, file.Width * scale + 40),
            Height = Math.Max(240, file.Height * scale + 64),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = MonitorPicture.Children.OfType<Border>().First().Background,
            Content = image,
        };

        // Esc, or a click on the picture, puts it away.
        window.KeyDown += (_, k) => { if (k.Key == Key.Escape) window.Close(); };
        image.MouseLeftButtonUp += (_, _) => window.Close();
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_pictureWindow, window)) return;
            _pictureWindow = null;
            _pictureWindowImage = null;
        };

        _pictureWindow = window;
        _pictureWindowImage = image;

        window.Show();
        _pictureTick?.Start();
    }

    // ------------------------------------------------------------------ the XML text

    /// <summary>The text the XML file holds now, as the XML tab last read it.</summary>
    private void ShowMonitorXml()
    {
        if (!_showingXml) return;

        string file = _settings.XmlFileName.Trim();
        string folder = _settings.XmlHotFolder.Trim();

        MonitorXmlTitle.Text = folder.Length == 0
            ? "XML FEED  -  no hot folder chosen yet"
            : $"XML FEED  -  {Path.Combine(folder, file)}" +
              (_xmlReadAt is { } at ? $"  -  read {at:HH:mm:ss}" : "");

        string text = _xmlText is null ? "(nothing read yet)" : _xmlText.Length == 0 ? "(the file has no text)" : _xmlText;

        if (MonitorXmlText.Text != text) MonitorXmlText.Text = text;
        MonitorXmlText.Foreground = Brush(_xmlText is { Length: > 0 } ? "Text" : "Muted");
    }
}
