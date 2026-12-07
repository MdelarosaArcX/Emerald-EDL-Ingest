namespace Emerald.Video;

/// <summary>
/// When and where a broken recording encoder is replaced, apart from the capture loop so it can be
/// tested without a card.
///
/// <b>Why it waits for a whole second.</b> Everything that places a recording's files - Live Edit's
/// ruler, the on-air mark - does it from its folder's start, read from the folder's name to the
/// second, plus the frames in it. So a new encoder takes over on the exact frame at which the
/// current folder's start plus the frames since reaches a whole second a little ahead, and its
/// folder is named for that second. Then its first segment sits exactly where it belongs, as the
/// new day's does at midnight. The few seconds before it are frames no file has: said, and on air
/// regardless, since the delay line is fed by the same loop and never waited for the encoder.
///
/// A replacement not ready by then is given up rather than taking over late, and the next one is
/// given twice as long to start. One that could not start at all is tried again ten seconds later.
/// </summary>
internal sealed class EncoderRecovery
{
    /// <summary>How far ahead, in whole seconds, the first replacement is planned to take over.</summary>
    public const int FirstLeadSeconds = 3;

    /// <summary>The longest a replacement is given to start.</summary>
    public const int MostLeadSeconds = 24;

    /// <summary>How long after a replacement failed to start the next is tried.</summary>
    public static long RetryMs { get; set; } = 10_000;

    /// <summary>How close to midnight a replacement is not planned: midnight's own new encoder will do.</summary>
    public const int MidnightMarginSeconds = 15;

    private readonly int _rate;
    private DateTime _folderStart;
    private long _folderStartFrame;
    private int _lead = FirstLeadSeconds;
    private long _notBefore;

    public EncoderRecovery(bool canReplace, DateTime folderStart, int frameRate)
    {
        CanReplace = canReplace;
        _folderStart = folderStart;
        _rate = Math.Max(1, frameRate);
    }

    /// <summary>False for a recording into one file (the EDL's, an ingest's): its encoder cannot be swapped.</summary>
    public bool CanReplace { get; }

    /// <summary>The encoder has exited or stopped taking frames, and no replacement has taken over yet.</summary>
    public bool Broken { get; private set; }

    /// <summary>The frame it broke at: the first one no file has. -1 while it is not broken.</summary>
    public long BrokeAt { get; private set; } = -1;

    /// <summary>The frame a planned replacement takes over at; -1 when none is planned.</summary>
    public long TakeOverAt { get; private set; } = -1;

    /// <summary>The start of the planned replacement's folder: whole seconds after the current one's.</summary>
    public DateTime NewFolderStart { get; private set; }

    /// <summary>The encoder broke at <paramref name="frame"/>. Once: it stays broken until replaced.</summary>
    public void Break(long frame)
    {
        if (!CanReplace || Broken) return;

        Broken = true;
        BrokeAt = frame;
    }

    /// <summary>
    /// Plans a replacement, if one is wanted and none is planned: true, with the folder's start and
    /// the frame it takes over at. False when it is not the time - none needed, one already on its
    /// way, too soon after a failure, or too near midnight.
    /// </summary>
    /// <param name="frames">Frames recorded so far: the next frame's number.</param>
    /// <param name="midnightAt">The frame midnight's handover is at, if the recording has one.</param>
    public bool Plan(long frames, long? midnightAt, out DateTime folderStart, out long takeOverAt)
    {
        folderStart = default;
        takeOverAt = -1;

        if (!Broken || TakeOverAt >= 0 || Environment.TickCount64 < _notBefore) return false;

        long seconds = (long)Math.Ceiling(Math.Max(0, frames - _folderStartFrame) / (double)_rate) + _lead;
        long at = _folderStartFrame + seconds * _rate;

        if (midnightAt is { } midnight && at > midnight - (long)MidnightMarginSeconds * _rate) return false;

        TakeOverAt = takeOverAt = at;
        NewFolderStart = folderStart = _folderStart.AddSeconds(seconds);
        return true;
    }

    /// <summary>A new encoder took over at <paramref name="frame"/>, into a folder that started at <paramref name="folderStart"/>.</summary>
    public void Replaced(DateTime folderStart, long frame)
    {
        _folderStart = folderStart;
        _folderStartFrame = frame;

        Broken = false;
        BrokeAt = -1;
        TakeOverAt = -1;
        _lead = FirstLeadSeconds;
    }

    /// <summary>The planned replacement was not ready in time: given up, and the next given twice as long.</summary>
    public void TooSlow()
    {
        TakeOverAt = -1;
        _lead = Math.Min(_lead * 2, MostLeadSeconds);
    }

    /// <summary>The planned replacement could not start: tried again after <see cref="RetryMs"/>.</summary>
    public void Failed()
    {
        TakeOverAt = -1;
        _notBefore = Environment.TickCount64 + RetryMs;
    }
}
