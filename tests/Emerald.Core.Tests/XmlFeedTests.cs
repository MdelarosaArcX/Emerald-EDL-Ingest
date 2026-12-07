using System.Text;
using System.Xml;
using Emerald.Core;
using Xunit;

namespace Emerald.Core.Tests;

/// <summary>
/// The XML hot folder's file read for the screen: which text, safely, in the file's own encoding,
/// and only the one file name.
/// </summary>
public sealed class XmlFeedTests
{
    private const string News = """
        <?xml version="1.0" encoding="utf-8"?>
        <news>
          <!-- not shown -->
          <item><title>Storm warning</title><body>Roads closed in the north.</body></item>
          <item><title>Score: 2 - 1</title><body>
              Second half under way.
          </body></item>
          <ticker speed="slow">Live from the studio</ticker>
        </news>
        """;

    [Fact]
    public void With_nothing_chosen_every_element_s_text_is_a_line_in_file_order()
    {
        Assert.Equal(
            "Storm warning\nRoads closed in the north.\nScore: 2 - 1\nSecond half under way.\nLive from the studio",
            XmlFeed.Read(News));
    }

    [Fact]
    public void An_element_name_takes_only_those_in_any_case()
    {
        Assert.Equal("Storm warning\nScore: 2 - 1", XmlFeed.Read(News, "TITLE"));
    }

    [Fact]
    public void An_xpath_takes_exactly_those_nodes_attributes_too()
    {
        Assert.Equal("Score: 2 - 1", XmlFeed.Read(News, "/news/item[2]/title"));
        Assert.Equal("slow", XmlFeed.Read(News, "/news/ticker/@speed"));
        Assert.Equal("Roads closed in the north.\nSecond half under way.", XmlFeed.Read(News, "//body"));
    }

    [Fact]
    public void A_bad_xpath_is_said_as_bad_xml()
    {
        Assert.Throws<XmlException>(() => XmlFeed.Read(News, "/news/[["));
    }

    [Fact]
    public void Half_a_file_is_not_xml()
    {
        Assert.Throws<XmlException>(() => XmlFeed.Read("<news><item><title>Storm"));
    }

    [Fact]
    public void A_dtd_is_refused_so_no_entity_can_reach_a_file_or_grow_without_end()
    {
        const string sneaky = """
            <?xml version="1.0"?>
            <!DOCTYPE x [ <!ENTITY secret SYSTEM "file:///c:/windows/win.ini"> ]>
            <x>&secret;</x>
            """;

        Assert.Throws<XmlException>(() => XmlFeed.Read(sneaky));
    }

    [Fact]
    public void The_file_is_read_in_the_encoding_it_declares()
    {
        byte[] latin = Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><t>Café São Paulo</t>");

        Assert.Equal("Café São Paulo", XmlFeed.Read(latin));
    }

    [Fact]
    public void No_text_at_all_is_an_empty_string_not_an_error()
    {
        Assert.Equal("", XmlFeed.Read("<news><item/></news>"));
    }

    [Theory]
    [InlineData("onair.xml", "onair.xml")]
    [InlineData("  scores ", "scores.xml")]
    [InlineData(@"C:\feeds\ticker.XML", "ticker.XML")]
    public void A_typed_name_becomes_one_xml_file_name(string typed, string expected)
    {
        Assert.True(XmlFeed.TryFileName(typed, out string name));
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a|b.xml")]
    public void Nothing_usable_is_refused(string typed)
    {
        Assert.False(XmlFeed.TryFileName(typed, out _));
    }

    [Fact]
    public void Only_the_named_file_is_the_file()
    {
        Assert.True(XmlFeed.IsTheFile(@"D:\hot\OnAir.xml", "onair.xml"));
        Assert.False(XmlFeed.IsTheFile(@"D:\hot\onair2.xml", "onair.xml"));
        Assert.False(XmlFeed.IsTheFile(@"D:\hot\onair.xml.tmp", "onair.xml"));
        Assert.False(XmlFeed.IsTheFile(@"D:\hot\onair.txt", "onair.xml"));
    }
}
