using Emerald.Core;
using Emerald.Video;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;
using Xunit.Abstractions;

namespace Emerald.Video.Tests;

/// <summary>
/// Live Edit's graphics laid over air: the colours a PNG turns into, its transparency, the screen's
/// edges, that the frame handed in is never written to, a GIF's frames by time, and the cost.
/// </summary>
public sealed class GraphicsCompositorTests(ITestOutputHelper output) : IDisposable
{
    private const int W = 1920, H = 1080;
    private readonly string _folder = Directory.CreateTempSubdirectory("emerald-graphics-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch { }
    }

    /// <summary>A PNG of one colour, straight (not premultiplied) BGRA.</summary>
    private string Png(string name, int w, int h, byte r, byte g, byte b, byte a)
    {
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { pixels[i * 4] = b; pixels[i * 4 + 1] = g; pixels[i * 4 + 2] = r; pixels[i * 4 + 3] = a; }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4)));

        string path = Path.Combine(_folder, name);
        using (var file = File.Create(path)) encoder.Save(file);
        return path;
    }

    /// <summary>A mid-grey UYVY frame.</summary>
    private static byte[] Grey()
    {
        var frame = new byte[W * H * 2];
        for (int i = 0; i < frame.Length; i += 4) { frame[i] = 128; frame[i + 1] = 126; frame[i + 2] = 128; frame[i + 3] = 126; }
        return frame;
    }

    private static GraphicSpan Span(string path, int x, int y, int w, int h, long from = 0, long to = 100) =>
        new("g", path, 0, null, from, to, 1, 0, to - from, 0, 0, x, y, w, h);

    /// <summary>Applies once the image is ready - it is prepared on a background task.</summary>
    private static byte[] ApplyWhenReady(GraphicsCompositor compositor, byte[] frame, GraphicPosition at)
    {
        var clock = Stopwatch.StartNew();
        byte[] result = compositor.Apply(frame, at);

        while (ReferenceEquals(result, frame) && clock.ElapsedMilliseconds < 10000)
        {
            Thread.Sleep(20);
            result = compositor.Apply(frame, at);
        }

        return result;
    }

    private static (int U, int Y0, int V, int Y1) Pair(byte[] frame, int x, int y)
    {
        int at = (y * W + (x & ~1)) * 2;
        return (frame[at], frame[at + 1], frame[at + 2], frame[at + 3]);
    }

    [Fact]
    public void An_opaque_red_picture_goes_to_air_as_bt709_red_where_it_is_placed_and_nowhere_else()
    {
        string red = Png("red.png", 40, 20, 255, 0, 0, 255);
        GraphicSpan[] spans = [Span(red, 100, 50, 40, 20)];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);
        byte[] grey = Grey();

        byte[] aired = ApplyWhenReady(compositor, grey, GraphicPosition.Recording(10));

        (int u, int y0, int v, int y1) = Pair(aired, 110, 60);
        Assert.InRange(y0, 61, 65);          // BT.709 limited range red: Y 63, Cb 102, Cr 240
        Assert.InRange(y1, 61, 65);
        Assert.InRange(u, 100, 104);
        Assert.InRange(v, 238, 240);

        Assert.Equal((128, 126, 128, 126), Pair(aired, 98, 60));     // just left of it
        Assert.Equal((128, 126, 128, 126), Pair(aired, 110, 70));    // just below it

        // The frame handed in is untouched: it may be shared black, or pushed again on a hold.
        Assert.Equal((128, 126, 128, 126), Pair(grey, 110, 60));
    }

    [Fact]
    public void Half_transparent_white_over_grey_lands_half_way()
    {
        string white = Png("white.png", 20, 20, 255, 255, 255, 128);
        GraphicSpan[] spans = [Span(white, 0, 0, 20, 20)];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);

        (int u, int y0, int v, _) = Pair(ApplyWhenReady(compositor, Grey(), GraphicPosition.Recording(0)), 4, 4);

        Assert.InRange(y0, 178, 183);        // between 126 and 235
        Assert.InRange(u, 127, 129);         // white and grey have no colour
        Assert.InRange(v, 127, 129);
    }

    [Fact]
    public void A_picture_partly_off_the_screen_is_cut_at_its_edges()
    {
        string red = Png("edge.png", 50, 50, 255, 0, 0, 255);
        GraphicSpan[] spans = [Span(red, -25, H - 25, 50, 50), Span(red, W - 25, -25, 50, 50) with { Id = "h" }];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);

        byte[] aired = ApplyWhenReady(compositor, Grey(), GraphicPosition.Recording(0));

        Assert.InRange(Pair(aired, 0, H - 1).Y0, 61, 65);
        Assert.InRange(Pair(aired, W - 2, 0).Y1, 61, 65);
        Assert.Equal(126, Pair(aired, 30, H - 1).Y0);
    }

    [Fact]
    public void With_nothing_showing_the_frame_goes_out_as_it_came_without_a_copy()
    {
        string red = Png("idle.png", 10, 10, 255, 0, 0, 255);
        GraphicSpan[] spans = [Span(red, 0, 0, 10, 10, from: 100, to: 200)];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);
        byte[] grey = Grey();

        Assert.Same(grey, compositor.Apply(grey, GraphicPosition.Recording(50)));
        Assert.Same(grey, compositor.Apply(grey, null));
        Assert.Same(grey, compositor.Apply(grey, GraphicPosition.InCue("x", 150)));
    }

    [Fact]
    public void A_missing_file_is_left_off_and_air_carries_on()
    {
        GraphicSpan[] spans = [Span(Path.Combine(_folder, "gone.png"), 0, 0, 10, 10)];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);
        byte[] grey = Grey();

        for (int i = 0; i < 50; i++)
        {
            Assert.Same(grey, compositor.Apply(grey, GraphicPosition.Recording(10)));
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void A_gif_shows_the_frame_its_own_timing_says()
    {
        var image = new GraphicImage(1, 1, [new byte[4], new byte[4], new byte[4]], [100, 200, 100]);

        Assert.Equal(0, image.FrameAt(0));
        Assert.Equal(0, image.FrameAt(99));
        Assert.Equal(1, image.FrameAt(100));
        Assert.Equal(1, image.FrameAt(299));
        Assert.Equal(2, image.FrameAt(300));
        Assert.Equal(0, image.FrameAt(400));          // and round again
        Assert.Equal(400, image.LoopMs);
    }

    [Fact]
    public void A_picture_is_scaled_to_the_size_set_on_the_lane()
    {
        string red = Png("small.png", 10, 10, 255, 0, 0, 255);
        GraphicSpan[] spans = [Span(red, 0, 0, 100, 60)];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);

        byte[] aired = ApplyWhenReady(compositor, Grey(), GraphicPosition.Recording(0));

        Assert.InRange(Pair(aired, 98, 58).Y1, 61, 65);
        Assert.Equal(126, Pair(aired, 100, 30).Y0);
        Assert.Equal(126, Pair(aired, 50, 60).Y0);
    }

    [Fact]
    public void A_full_screen_picture_is_laid_over_well_inside_a_frame()
    {
        string half = Png("full.png", W, H, 0, 128, 255, 200);
        GraphicSpan[] spans = [Span(half, 0, 0, W, H)];
        var compositor = new GraphicsCompositor(() => spans, W, H, 25);
        byte[] grey = Grey();

        ApplyWhenReady(compositor, grey, GraphicPosition.Recording(0));

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 25; i++) compositor.Apply(grey, GraphicPosition.Recording(i));
        double each = clock.Elapsed.TotalMilliseconds / 25;

        output.WriteLine($"full screen 1920x1080 with transparency: {each:F2} ms a frame");
        Assert.True(each < 30, $"{each:F1} ms a frame");
    }
}
