using Emerald.Core;
using Emerald.Video;
using System.Windows.Media.Imaging;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// Text graphics drawn for air: their own size, the colour they come out in, the PNG air is given
/// and that a change makes a new one, and that air reads it at the size it was drawn.
/// WPF draws text only on an STA thread, so each test runs on one.
/// </summary>
public sealed class TextGraphicTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("emerald-text-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch { }
    }

    private static void OnSta(Action test)
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failed = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
    }

    [Fact]
    public void Its_own_size_grows_with_the_words_the_font_size_and_the_lines() => OnSta(() =>
    {
        var one = new GraphicText("Hello");
        (int w, int h) = TextGraphic.Measure(one);

        Assert.InRange(w, 100, 400);
        Assert.InRange(h, 72, 160);

        Assert.True(TextGraphic.Measure(one with { Text = "Hello, and welcome" }).Width > w);
        Assert.True(TextGraphic.Measure(one with { Size = 144 }).Height > h * 1.6);
        Assert.True(TextGraphic.Measure(one with { Text = "Hello\nthere" }).Height > h * 1.6);

        // Empty is still a line high, so the graphic never shrinks to nothing.
        Assert.True(TextGraphic.Measure(one with { Text = "" }).Height >= h * 0.9);
    });

    [Fact]
    public void It_is_drawn_in_its_colour_on_a_clear_ground_at_the_size_asked() => OnSta(() =>
    {
        var text = new GraphicText("████", Color: "#FF0000", Bold: false);
        (int w, int h) = TextGraphic.Measure(text);

        BitmapSource bitmap = TextGraphic.Render(text, w * 2, h * 2);
        Assert.Equal(w * 2, bitmap.PixelWidth);
        Assert.Equal(h * 2, bitmap.PixelHeight);

        var px = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(px, bitmap.PixelWidth * 4, 0);

        // Corners clear; the middle - inside the full blocks - solid red.
        Assert.Equal(0, px[3]);
        Assert.Equal(0, px[px.Length - 1]);

        int mid = ((bitmap.PixelHeight / 2) * bitmap.PixelWidth + bitmap.PixelWidth / 2) * 4;
        Assert.Equal(255, px[mid + 3]);
        Assert.Equal(255, px[mid + 2]);
        Assert.True(px[mid + 1] < 10 && px[mid] < 10, $"red, not {px[mid + 2]},{px[mid + 1]},{px[mid]}");
    });

    [Fact]
    public void Air_is_given_one_file_per_look_and_size_and_a_change_makes_a_new_one() => OnSta(() =>
    {
        var text = new GraphicText("ON AIR", Color: "#FFCC00");

        string a = TextGraphic.FileFor(text, 300, 100, _folder);
        string again = TextGraphic.FileFor(text with { }, 300, 100, _folder);
        string recoloured = TextGraphic.FileFor(text with { Color = "#00CCFF" }, 300, 100, _folder);
        string resized = TextGraphic.FileFor(text, 600, 200, _folder);

        Assert.True(File.Exists(a));
        Assert.Equal(a, again);
        Assert.NotEqual(a, recoloured);
        Assert.NotEqual(a, resized);
        Assert.Equal(3, Directory.GetFiles(_folder, "text-*.png").Length);
        Assert.Empty(Directory.GetFiles(_folder, "*.part"));
    });

    [Fact]
    public void Air_reads_the_file_at_the_size_it_was_drawn_so_it_is_never_stretched() => OnSta(() =>
    {
        string path = TextGraphic.FileFor(new GraphicText("Lower third", Color: "#80FFFFFF"), 517, 93, _folder);

        GraphicImage image = GraphicImage.Load(path);
        Assert.Equal(517, image.Width);
        Assert.Equal(93, image.Height);
        Assert.False(image.Animated);

        // Half see-through white: no pixel more than half opaque.
        byte most = 0;
        for (int i = 3; i < image.Frames[0].Length; i += 4) most = Math.Max(most, image.Frames[0][i]);
        Assert.InRange(most, 120, 135);

        var prepared = GraphicsCompositor.Prepare(path, 517, 93);
        Assert.Equal(517, prepared.Width);
    });
}
