using Emerald.Video;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// When the IP stream starts MediaMTX itself: only for an address on this computer, and looking
/// for it on the port the address names. Nothing here starts a process.
/// </summary>
public sealed class MediaMtxTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("0.0.0.0")]
    public void Loopback_is_this_computer(string host) => Assert.True(MediaMtx.IsThisComputer(host));

    [Fact]
    public void Its_own_name_is_this_computer() => Assert.True(MediaMtx.IsThisComputer(Environment.MachineName));

    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("mediamtx.example.com")]
    public void Another_computer_is_not(string host) => Assert.False(MediaMtx.IsThisComputer(host));

    [Theory]
    [InlineData("rtsp://127.0.0.1:8554/onair", 8554)]
    [InlineData("rtsp://127.0.0.1/onair", 554)]
    [InlineData("rtmp://127.0.0.1/onair", 1935)]
    [InlineData("rtmp://127.0.0.1:1936/onair", 1936)]
    public void The_port_to_look_for_it_on(string url, int port) =>
        Assert.Equal(port, MediaMtx.TcpPort(new Uri(url)));

    [Fact]
    public void Srt_is_udp_so_no_port_is_probed() =>
        Assert.Null(MediaMtx.TcpPort(new Uri("srt://127.0.0.1:8890?streamid=publish:onair")));

    [Fact]
    public void An_address_elsewhere_starts_nothing() =>
        Assert.Null(MediaMtx.EnsureFor("rtsp://203.0.113.7:8554/onair"));

    [Fact]
    public void No_address_starts_nothing() => Assert.Null(MediaMtx.EnsureFor(""));
}
