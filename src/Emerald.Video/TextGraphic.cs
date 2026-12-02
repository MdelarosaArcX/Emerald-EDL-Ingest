using Emerald.Core;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Emerald.Video;

/// <summary>
/// Draws a text graphic: for Live Edit's big screen as a vector drawing, and for air as a PNG.
/// Both come from <see cref="Draw"/>, so what the operator sees is what goes out.
///
/// <b>Why air gets a file.</b> The compositor prepares pictures on background tasks, and WPF only
/// draws text on a thread of its own kind (STA). So Live Edit draws the text, on its UI thread, into
/// a PNG at exactly the size it is shown - crisp, never a small picture stretched - and air is given
/// that file like any imported picture. The file is named after everything that went into it, so
/// it is never rewritten while air may be reading it: a change makes a new file.
///
/// Every call must be made on an STA thread: Live Edit's UI thread, or one made for a test.
/// </summary>
public static class TextGraphic
{
    /// <summary>Bumped whenever the drawing changes, so files made by an older one are not reused.</summary>
    private const string Version = "1";

    /// <summary>The space kept round the words, as a share of the font size: room for italics and accents.</summary>
    private const double PadShare = 0.12;

    /// <summary>The text's own size in programme pixels, padding included. Never less than 1 x 1.</summary>
    public static (int Width, int Height) Measure(GraphicText text)
    {
        (FormattedText formatted, double pad, double width) = Format(text);

        return (Math.Max(1, (int)Math.Ceiling(width + 2 * pad)),
                Math.Max(1, (int)Math.Ceiling(formatted.Height + 2 * pad)));
    }

    /// <summary>The text at its own size (<see cref="Measure"/>), frozen, so it can be shown at any size.</summary>
    public static Drawing Draw(GraphicText text)
    {
        (FormattedText formatted, double pad, _) = Format(text);
        (int w, int h) = Measure(text);

        var group = new DrawingGroup();

        using (DrawingContext dc = group.Open())
        {
            // Nothing to see, but it fixes the drawing's bounds to the measured size, so a
            // stretched preview lines up exactly with the picture air is given.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            dc.DrawText(formatted, new Point(pad, pad));
        }

        group.Freeze();
        return group;
    }

    /// <summary>The text stretched to <paramref name="width"/> x <paramref name="height"/>, as premultiplied BGRA.</summary>
    public static BitmapSource Render(GraphicText text, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        (int w, int h) = Measure(text);

        var visual = new DrawingVisual();
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);

        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(width / (double)w, height / (double)h));
            dc.DrawDrawing(Draw(text));
            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        return bitmap;
    }

    /// <summary>
    /// The PNG of the text at <paramref name="width"/> x <paramref name="height"/> in
    /// <paramref name="folder"/>: made the first time it is asked for, the same file every time
    /// after. Each use marks the file as used, so a tidy-up can tell old ones from current ones.
    /// </summary>
    public static string FileFor(GraphicText text, int width, int height, string folder)
    {
        string path = Path.Combine(folder, $"text-{Hash(text, width, height)}.png");

        if (File.Exists(path))
        {
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch { /* read-only or in use: still the right file */ }
            return path;
        }

        Directory.CreateDirectory(folder);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Render(text, width, height)));

        string part = path + $".{Guid.NewGuid():N}.part";

        using (FileStream file = File.Create(part)) encoder.Save(file);

        try
        {
            File.Move(part, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            File.Delete(part);   // made by someone else meanwhile: the same picture
        }

        return path;
    }

    private static string Hash(GraphicText text, int width, int height)
    {
        string all = string.Join("\u0001", Version, text.Text, text.Font, text.Size.ToString("R", CultureInfo.InvariantCulture),
                                 text.Bold, text.Italic, text.Color, text.Align, width, height);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all)))[..20].ToLowerInvariant();
    }

    private static (FormattedText Text, double Pad, double Width) Format(GraphicText text)
    {
        double size = Math.Clamp(text.Size, 1, 1000);

        var typeface = new Typeface(
            new FontFamily(string.IsNullOrWhiteSpace(text.Font) ? "Segoe UI" : text.Font),
            text.Italic ? FontStyles.Italic : FontStyles.Normal,
            text.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStretches.Normal);

        uint argb = Graphics.TryParseColor(text.Color, out uint parsed, out _) ? parsed : 0xFFFFFFFF;
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();

        // An empty text still has a line's height, so the graphic never shrinks to nothing.
        string words = text.Text.Replace("\r\n", "\n");
        if (words.Length == 0) words = " ";

        var formatted = new FormattedText(words, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                          typeface, size, brush, 1.0);

        double width = formatted.WidthIncludingTrailingWhitespace;

        // Centred and right-aligned lines need a width to line up in: the widest line's, and a
        // pixel more so rounding never wraps a line.
        if (text.Align != GraphicTextAlign.Left)
        {
            width = Math.Ceiling(width) + 1;
            formatted.MaxTextWidth = width;
            formatted.TextAlignment = text.Align == GraphicTextAlign.Center ? TextAlignment.Center : TextAlignment.Right;
        }

        return (formatted, Math.Ceiling(size * PadShare) + 2, width);
    }
}
