namespace Emerald.Video;

/// <summary>
/// Puts an IP stream's audio tracks side by side: each track arrives on a pipe of its own, a frame's
/// worth of stereo at a time, and each frame's worth goes on as one run of interleaved channels - the
/// first track CH 1-2, the second CH 3-4 - once every track has given its part of it.
///
/// <b>Why each track has its own pipe.</b> Merged inside ffmpeg, the merge waits on whichever track
/// is behind, and the picture, read by the same process, waited with it: from a three-language stream
/// it came out at a third of its rate, in bursts two seconds apart. Read apart, each track keeps its
/// own pace and the picture is untouched; they are matched here, by their place in the stream, which
/// is the same count for every track (each is padded from the same zero).
///
/// A track that falls far behind, or stops, does not hold the others: past <see cref="MaxAhead"/>
/// frames the oldest is sent on with silence where that track's part is missing. Pairs beyond the
/// tracks the stream has are silence, so the recording's channel count holds after a reconnection
/// that brings fewer tracks.
/// </summary>
public sealed class TrackMerger
{
    /// <summary>How many frames' worth one track may run ahead of the slowest before it stops waiting.</summary>
    public const int MaxAhead = 25;

    private readonly object _gate = new();
    private readonly int _tracks;
    private readonly int _channels;
    private readonly int _samples;
    private readonly Action<long, byte[]> _ready;
    private readonly SortedDictionary<long, byte[]?[]> _waiting = new();
    private long _sentThrough = -1;

    /// <param name="tracks">Tracks read, each a pipe of stereo 16-bit.</param>
    /// <param name="pairs">Pairs sent on: at least as many as there are tracks.</param>
    /// <param name="samples">Samples per channel in a frame's worth.</param>
    /// <param name="ready">Each frame's worth, in order, with its place in the stream.</param>
    public TrackMerger(int tracks, int pairs, int samples, Action<long, byte[]> ready)
    {
        _tracks = Math.Max(1, tracks);
        _channels = Math.Max(_tracks, pairs) * 2;
        _samples = samples;
        _ready = ready;
    }

    /// <summary>One track's part of frame <paramref name="seq"/>: stereo, 16-bit, interleaved. From any thread.</summary>
    public void Add(int track, long seq, byte[] stereo)
    {
        if (track < 0 || track >= _tracks) return;

        var send = new List<(long Seq, byte[] Chunk)>();

        lock (_gate)
        {
            if (seq <= _sentThrough) return;   // already gone on without it

            if (!_waiting.TryGetValue(seq, out byte[]?[]? parts))
                _waiting[seq] = parts = new byte[]?[_tracks];

            parts[track] = stereo;

            // Everything complete from the front goes on; and anything so old the slowest track has
            // fallen too far behind goes on with silence in its place.
            while (_waiting.Count > 0)
            {
                (long first, byte[]?[] have) = _waiting.First();
                bool complete = have.All(p => p is not null);
                bool stale = _waiting.Count > MaxAhead;

                if (!complete && !stale) break;

                _waiting.Remove(first);
                _sentThrough = first;
                send.Add((first, Interleave(have)));
            }
        }

        foreach ((long s, byte[] chunk) in send) _ready(s, chunk);
    }

    private byte[] Interleave(byte[]?[] parts)
    {
        var chunk = new byte[_samples * _channels * 2];

        for (int t = 0; t < parts.Length; t++)
        {
            if (parts[t] is not { } part) continue;

            int n = Math.Min(_samples, part.Length / 4);

            for (int s = 0; s < n; s++)
            {
                int to = (s * _channels + t * 2) * 2;
                Buffer.BlockCopy(part, s * 4, chunk, to, 4);
            }
        }

        return chunk;
    }
}
