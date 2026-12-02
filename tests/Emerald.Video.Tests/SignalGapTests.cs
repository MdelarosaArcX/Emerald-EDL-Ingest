using Emerald.Video;
using System.Diagnostics;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// An SDI signal lost mid-recording: the frames the wire missed before the loss was certain are
/// made up in black, so the recording stays as long as the time it has been running.
/// </summary>
public sealed class SignalGapTests
{
    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Theory]
    [InlineData(25, 600, 15)]     // the loss decided 600 ms after the last frame: 15 frames missed
    [InlineData(25, 639, 15)]     // part of a frame is not a frame
    [InlineData(25, 640, 16)]
    [InlineData(50, 600, 30)]
    [InlineData(30, 1000, 30)]
    public void The_frames_missed_before_the_loss_was_certain_are_owed(int rate, double sinceLast, int owed)
    {
        var gap = new SignalGap(rate, Ms(1000), Ms(1000 + sinceLast));

        int taken = 0;
        while (gap.TakeOwed()) taken++;

        Assert.Equal(owed, taken);
        Assert.False(gap.HasOwed);
        Assert.Equal(owed, gap.Frames);
    }

    [Fact]
    public void Black_on_the_clock_is_counted_with_the_owed_frames()
    {
        var gap = new SignalGap(25, 0, Ms(600));

        while (gap.TakeOwed()) { }
        for (int i = 0; i < 100; i++) gap.Count();

        Assert.Equal(115, gap.Frames);
    }

    [Fact]
    public void A_clock_that_went_backwards_owes_nothing() =>
        Assert.False(new SignalGap(25, Ms(5000), Ms(4000)).HasOwed);

    [Fact]
    public void A_signal_is_lost_well_inside_a_second_but_not_on_a_late_frame()
    {
        // Several frame times, so one slot a little late is never taken for a loss; well under a
        // second, so Live Edit and the delay see black almost at once.
        Assert.InRange(SdiInputLostAfterMs(), 200, 1000);
    }

    private static double SdiInputLostAfterMs() =>
        ((TimeSpan)typeof(SignalGap).Assembly.GetType("Emerald.Video.SdiInput")!
            .GetField("LostAfter", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(null)!).TotalMilliseconds;
}
