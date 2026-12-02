using Emerald.Video;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// The delay's memory limit: its ring never takes more than it, and a delay that needs more than it
/// is held on disk instead. Process-wide, so run apart from everything else.
/// </summary>
[Collection(ProcessWideCollection.Name)]
public sealed class DelayMemoryLimitTests : IDisposable
{
    private static readonly CaptureFormat Tiny = new("tiny", 64, 36, 25);
    private readonly string _folder = Directory.CreateTempSubdirectory("emerald-delaylimit-").FullName;
    private readonly long _limitWas = DelayLine.MemoryLimitSetting;
    private readonly long _reserveWas = DelayLine.MemoryReserve;

    public DelayMemoryLimitTests() => DelayLine.MemoryReserve = 0;

    public void Dispose()
    {
        DelayLine.MemoryLimitSetting = _limitWas;
        DelayLine.MemoryReserve = _reserveWas;
        try { Directory.Delete(_folder, true); } catch { }
    }

    private long Stride()
    {
        using DelayLine probe = DelayLine.Create(_folder, Tiny, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(26), TimeSpan.FromSeconds(12));
        return probe.MemoryBytes / probe.MemorySlots;
    }

    [Fact]
    public void Without_a_limit_set_it_is_half_the_machine()
    {
        DelayLine.MemoryLimitSetting = 0;
        Assert.Equal(DelayLine.AutomaticMemoryLimit, DelayLine.MemoryLimit);
        Assert.InRange(DelayLine.AutomaticMemoryLimit, 1L << 30, long.MaxValue);
    }

    [Fact]
    public void The_ring_takes_no_more_than_the_limit()
    {
        long stride = Stride();

        // Room for 290 frames: more than the delay and its guard (275), less than the 300 asked.
        DelayLine.MemoryLimitSetting = stride * 290;

        using DelayLine line = DelayLine.Create(_folder, Tiny, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(26), TimeSpan.FromSeconds(12));

        Assert.False(line.IsDirect);
        Assert.Equal(290, line.MemorySlots);
        Assert.True(line.MemoryBytes <= DelayLine.MemoryLimit);
    }

    [Fact]
    public void A_delay_that_needs_more_than_the_limit_is_held_on_disk()
    {
        long stride = Stride();
        DelayLine.MemoryLimitSetting = stride * 250;      // the delay and its guard need 275

        using DelayLine line = DelayLine.Create(_folder, Tiny, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(26), TimeSpan.FromSeconds(12));

        Assert.True(line.IsDirect);
        Assert.Equal(0, line.MemorySlots);
    }
}
