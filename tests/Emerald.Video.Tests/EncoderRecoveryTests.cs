using Emerald.Video;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// A broken recording encoder replaced without stopping: the new one takes over on the frame its
/// folder is named for, to the second, as midnight's does.
/// </summary>
public sealed class EncoderRecoveryTests
{
    private static readonly DateTime Started = new(2026, 12, 2, 8, 18, 28);

    [Fact]
    public void Nothing_is_planned_while_the_encoder_works()
    {
        var r = new EncoderRecovery(true, Started, 25);
        Assert.False(r.Plan(1000, null, out _, out _));
    }

    [Fact]
    public void The_new_folder_starts_on_a_whole_second_a_little_ahead_and_the_frame_matches_it()
    {
        var r = new EncoderRecovery(true, Started, 25);
        r.Break(3937);

        // 3937 frames is 157.48 s in: the next whole second is 158, and three more is 161.
        Assert.True(r.Plan(3940, null, out DateTime folder, out long at));
        Assert.Equal(161 * 25, at);
        Assert.Equal(Started.AddSeconds(161), folder);
        Assert.Equal(3937, r.BrokeAt);

        // One at a time.
        Assert.False(r.Plan(3941, null, out _, out _));
    }

    [Fact]
    public void After_a_replacement_the_next_is_counted_from_the_new_folder()
    {
        var r = new EncoderRecovery(true, Started, 25);
        r.Break(100);
        r.Plan(100, null, out DateTime first, out long at);
        r.Replaced(first, at);

        Assert.False(r.Broken);

        r.Break(at + 260);
        Assert.True(r.Plan(at + 260, null, out DateTime second, out long at2));

        // 260 frames is 10.4 s into the new folder: 11 s, then 3 more.
        Assert.Equal(at + 14 * 25, at2);
        Assert.Equal(first.AddSeconds(14), second);
    }

    [Fact]
    public void Not_ready_in_time_is_given_up_and_the_next_gets_longer()
    {
        var r = new EncoderRecovery(true, Started, 25);
        r.Break(0);
        r.Plan(0, null, out _, out long at);
        Assert.Equal(EncoderRecovery.FirstLeadSeconds * 25, at);

        r.TooSlow();
        Assert.True(r.Plan(at, null, out _, out long later));
        Assert.Equal(at + EncoderRecovery.FirstLeadSeconds * 2 * 25, later);
    }

    [Fact]
    public void One_that_could_not_start_is_tried_again_after_a_pause()
    {
        long was = EncoderRecovery.RetryMs;
        EncoderRecovery.RetryMs = 60_000;

        try
        {
            var r = new EncoderRecovery(true, Started, 25);
            r.Break(0);
            r.Plan(0, null, out _, out _);
            r.Failed();

            Assert.False(r.Plan(10, null, out _, out _));
            Assert.True(r.Broken);
        }
        finally
        {
            EncoderRecovery.RetryMs = was;
        }
    }

    [Fact]
    public void Near_midnight_it_is_left_to_midnights_own_new_encoder()
    {
        var r = new EncoderRecovery(true, Started, 25);
        r.Break(1000);

        Assert.False(r.Plan(1000, midnightAt: 1000 + 10 * 25, out _, out _));
        Assert.True(r.Plan(1000, midnightAt: 1000 + 60 * 25, out _, out _));
    }

    [Fact]
    public void A_recording_into_one_file_is_never_broken_for_replacing()
    {
        var r = new EncoderRecovery(false, Started, 25);
        r.Break(10);

        Assert.False(r.Broken);
        Assert.False(r.Plan(10, null, out _, out _));
    }
}
