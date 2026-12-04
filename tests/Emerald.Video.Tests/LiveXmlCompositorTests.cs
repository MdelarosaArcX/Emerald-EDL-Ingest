using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Emerald.Core;
using Emerald.Video;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// An XML item on air: it shows the XML text as it was when the frame on air was recorded, keeps
/// the text before on until a new one is ready, and shows nothing once it is cleared.
/// <see cref="LiveXml"/> is one for the process, so these run apart from everything else.
/// </summary>
[Collection(ProcessWideCollection.Name)]
public sealed class LiveXmlCompositorTests : IDisposable
{
    private const int W = 1920, H = 1080;
    private readonly string _folder = Directory.CreateTempSubdirectory("emerald-xmlair-").FullName;
    public LiveXmlCompositorTests() => LiveXml.Clear();

    public void Dispose()
    {
        LiveXml.Clear();
        try { Directory.Delete(_folder, true); } catch { }
    }

    private string Png(string name, int w, int h, byte r, byte g, byte b)
    {
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { pixels[i * 4] = b; pixels[i * 4 + 1] = g; pixels[i * 4 + 2] = r; pixels[i * 4 + 3] = 255; }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4)));

        string path = Path.Combine(_folder, name);
        using (var file = File.Create(path)) encoder.Save(file);
        return path;
    }

    private static byte[] Grey()
    {
        var frame = new byte[W * H * 2];
        for (int i = 0; i < frame.Length; i += 4) { frame[i] = 128; frame[i + 1] = 126; frame[i + 2] = 128; frame[i + 3] = 126; }
        return frame;
    }

    private static int Luma(byte[] frame, int x, int y) => frame[(y * W + x) * 2 + 1];

    /// <summary>An XML item over recording frames 0-100; its own box is unused.</summary>
    private static readonly GraphicSpan[] XmlItem = [new("x", "", 1000, null, 0, 100, 1, 0, 100, 0, 0, 0, 0, 0, 0, Live: true)];

    /// <summary>Applies until <paramref name="shown"/> says the frame is as wanted, or ten seconds.</summary>
    private static byte[] ApplyUntil(GraphicsCompositor compositor, Func<byte[], bool> shown, long frame = 10)
    {
        var clock = Stopwatch.StartNew();
        byte[] aired;

        do
        {
            aired = compositor.Apply(Grey(), GraphicPosition.Recording(frame));
            if (shown(aired)) return aired;
            Thread.Sleep(20);
        }
        while (clock.ElapsedMilliseconds < 10000);

        return aired;
    }

    [Fact]
    public void The_live_text_shows_where_it_is_set_and_follows_a_new_file_and_a_move()
    {
        string white = Png("white.png", 40, 20, 255, 255, 255);
        string black = Png("black.png", 40, 20, 0, 0, 0);
        var compositor = new GraphicsCompositor(() => XmlItem, W, H, 25);

        LiveXml.Picture = new XmlPicture(white, 100, 50, 40, 20, "first");
        byte[] aired = ApplyUntil(compositor, f => Luma(f, 110, 60) > 200);

        Assert.InRange(Luma(aired, 110, 60), 230, 236);   // white, limited range
        Assert.Equal(126, Luma(aired, 98, 60));            // nothing beside it

        // A new file: a new picture, and the white stays until it is ready - never a gap.
        LiveXml.Picture = new XmlPicture(black, 100, 50, 40, 20, "second");
        aired = compositor.Apply(Grey(), GraphicPosition.Recording(10));
        Assert.NotEqual(126, Luma(aired, 110, 60));

        aired = ApplyUntil(compositor, f => Luma(f, 110, 60) < 30);
        Assert.InRange(Luma(aired, 110, 60), 14, 18);      // black, limited range

        // Moved: at once, the same picture.
        LiveXml.Picture = LiveXml.Picture! with { X = 300 };
        aired = compositor.Apply(Grey(), GraphicPosition.Recording(10));
        Assert.Equal(126, Luma(aired, 110, 60));
        Assert.InRange(Luma(aired, 310, 60), 14, 18);
    }

    [Fact]
    public void A_new_text_goes_on_air_on_its_second_by_the_clock_ready_ahead_of_it()
    {
        string white = Png("white.png", 40, 20, 255, 255, 255);
        string black = Png("black.png", 40, 20, 0, 0, 0);

        // The clock, set by the test. Any frame of the recording: the moment is the clock's.
        var t0 = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        DateTime now = t0.AddSeconds(-1);
        var compositor = new GraphicsCompositor(() => XmlItem, W, H, 25, () => now);

        LiveXml.Set(new XmlPicture(white, 100, 50, 40, 20, "first"), t0);
        LiveXml.Set(new XmlPicture(black, 100, 50, 40, 20, "second"), t0.AddSeconds(5));   // read at t0, on air 5 s later

        // Before its moment, nothing: no text was on air yet.
        Assert.Equal(126, Luma(compositor.Apply(Grey(), GraphicPosition.Recording(10)), 110, 60));

        // From t0, the first text - not the newer one waiting.
        now = t0.AddSeconds(1);
        byte[] aired = ApplyUntil(compositor, f => Luma(f, 110, 60) > 200);
        Assert.InRange(Luma(aired, 110, 60), 230, 236);

        // A frame before its second: still the first; the second is being got ready meanwhile.
        now = t0.AddSeconds(4.96);
        for (int i = 0; i < 100; i++) { aired = compositor.Apply(Grey(), GraphicPosition.Recording(10)); Thread.Sleep(10); }
        Assert.InRange(Luma(aired, 110, 60), 230, 236);

        // On its second: the new text, on that very frame.
        now = t0.AddSeconds(5);
        aired = compositor.Apply(Grey(), GraphicPosition.Recording(10));
        Assert.InRange(Luma(aired, 110, 60), 14, 18);
    }

    [Fact]
    public void Cleared_or_outside_the_item_nothing_shows()
    {
        string white = Png("white.png", 40, 20, 255, 255, 255);
        var compositor = new GraphicsCompositor(() => XmlItem, W, H, 25);

        LiveXml.Picture = new XmlPicture(white, 100, 50, 40, 20, "text");
        ApplyUntil(compositor, f => Luma(f, 110, 60) > 200);

        // Past the item's end: the frame handed back untouched.
        byte[] grey = Grey();
        Assert.Same(grey, compositor.Apply(grey, GraphicPosition.Recording(150)));

        // The file had no text: nothing, not the text before.
        LiveXml.Picture = null;
        grey = Grey();
        Assert.Equal(126, Luma(compositor.Apply(grey, GraphicPosition.Recording(10)), 110, 60));
    }
}
