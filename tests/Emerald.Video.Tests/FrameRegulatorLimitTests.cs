using Emerald.Video;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// The store between air and the IP stream's encoder, when the encoder stops taking frames: it must
/// let frames go, not keep every one. On 2 December it kept them, about 100 MB a second, until the
/// machine ran out of memory and took the recording's encoder down with it.
/// </summary>
public sealed class FrameRegulatorLimitTests
{
    [Fact]
    public void Frames_nobody_takes_are_let_go_and_their_buffers_used_again()
    {
        const int bytes = 1024;
        var store = new FrameRegulator(bytes, 2, 6, 12);
        int generation = store.Reset();
        var seen = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);

        // Ten seconds of air at 25 a second, and nothing pulled.
        for (int seq = 0; seq < 250; seq++)
        {
            byte[] frame = store.Rent();
            seen.Add(frame);
            store.PushVideo(generation, seq, frame);
            store.PushAudio(generation, seq, new byte[16]);
        }

        Assert.InRange(store.Queued, 1, 12);
        Assert.True(store.Dropped >= 238, $"{store.Dropped} let go");

        // Buffers went round, not one allocated per frame.
        Assert.InRange(seen.Count, 1, 14);

        // And when something pulls again, it gets the newest.
        RegulatedFrame first = store.Pull();
        Assert.NotEqual(RegulatedKind.Black, first.Kind);
    }
}
