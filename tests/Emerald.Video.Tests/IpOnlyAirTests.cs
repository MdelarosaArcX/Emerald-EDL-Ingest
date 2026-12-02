using Emerald.Deltacast;
using Emerald.Video;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// IP only: Go Live and tidal lock with no TX port chosen. Air is paced by the computer's clock and
/// goes out as the IP stream alone, so no card is opened.
/// </summary>
public sealed class IpOnlyAirTests
{
    [Fact]
    public void No_port_opens_the_computer_clock_not_the_card()
    {
        using ISdiOutput output = AirOutputs.Open(0, Array.Empty<int>(), VideoFormats.Default);

        Assert.IsType<SoftClockOutput>(AirOutputs.Card(output));
        Assert.Equal(VideoFormats.Default.FrameBytes, output.BlackFrame().Length);
    }
}
