using Emerald.Core;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>Text graphics: the colours the hex box takes, and how a text graphic is named on the lane.</summary>
public sealed class GraphicTextTests
{
    [Theory]
    [InlineData("#FFFFFF", 0xFFFFFFFFu, "#FFFFFF")]
    [InlineData("ff8800", 0xFFFF8800u, "#FF8800")]
    [InlineData("#f80", 0xFFFF8800u, "#FF8800")]
    [InlineData("  #80FF0000 ", 0x80FF0000u, "#80FF0000")]
    [InlineData("#FF123456", 0xFF123456u, "#123456")]     // fully opaque is written without its alpha
    public void A_colour_is_read_from_hex_and_stored_one_way(string typed, uint argb, string stored)
    {
        Assert.True(Graphics.TryParseColor(typed, out uint got, out string normal));
        Assert.Equal(argb, got);
        Assert.Equal(stored, normal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("red")]
    [InlineData(null)]
    public void Anything_but_hex_is_not_a_colour(string? typed) =>
        Assert.False(Graphics.TryParseColor(typed, out _, out _));

    [Fact]
    public void A_text_graphic_is_named_by_its_first_line()
    {
        var item = new GraphicItem("t", "", 0, 250, 0, 0, 100, 50, Text: new GraphicText("BREAKING NEWS\nmore below"));

        Assert.Equal("Text: BREAKING NEWS", item.Name);
        Assert.Equal("Text: (empty)", item with { Text = new GraphicText("") } is var empty ? empty.Name : "");
        Assert.Equal(32, new GraphicText(new string('x', 80)).Label.Length);
        Assert.Equal("logo.png", new GraphicItem("p", @"C:\g\logo.png", 0, 1, 0, 0, 1, 1).Name);
    }

    [Fact]
    public void Two_texts_alike_are_the_same_so_an_unchanged_one_is_no_change()
    {
        var a = new GraphicItem("t", "", 0, 250, 10, 20, 300, 90, Text: new GraphicText("Hello", Color: "#FF0000"));
        var b = a with { Text = new GraphicText("Hello", Color: "#FF0000") };

        Assert.Equal(a, b);
        Assert.NotEqual(a, b with { Text = b.Text! with { Color = "#00FF00" } });
    }
}
