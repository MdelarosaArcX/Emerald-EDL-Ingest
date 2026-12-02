using Emerald.Core;
using Emerald.Deltacast;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Emerald.Video;

/// <summary>
/// Where a recording's frames come from: the SDI card's receiver, as always, or an IP stream.
///
/// The recorder asks it for one frame at a time - its picture and its sound - and everything after
/// that (the encoder, the delay line, the preview, the meters, midnight) is the same whichever it
/// is. One frame is locked at a time, and is the recorder's to read until it is unlocked.
/// </summary>
internal interface ICaptureInput : IDisposable
{
    /// <summary>What it is called in what the deck says: "RX1", "the IP stream".</summary>
    string Name { get; }

    /// <summary>
    /// Claims and opens it, and waits for a picture: the format it gives, or null with why not in
    /// <paramref name="problem"/>.
    /// </summary>
    CaptureFormat? Open(CancellationToken ct, out string? problem);

    /// <summary>Set up for the format, before anything is flowing.</summary>
    void Configure();

    /// <summary>Frames start flowing. Null, or why they could not.</summary>
    string? Start();

    /// <summary>How many stereo pairs it carries, settled before the encoder starts.</summary>
    int DetectPairs(SdiAudioReader audio, CancellationToken ct);

    /// <summary>Waits for the next frame and holds it. False when none came in time.</summary>
    bool Lock();

    /// <summary>The held frame's picture, valid until <see cref="Unlock"/>. False when it has none.</summary>
    bool Picture(out IntPtr buffer, out uint size);

    /// <summary>The held frame's sound into <paramref name="audio"/>: samples per channel, 0 for none.</summary>
    int ReadAudio(SdiAudioReader audio);

    void Unlock();
}

/// <summary>
/// The DELTACAST receiver: exactly the calls the recorder has always made on the card, in the same
/// order, moved here so an IP stream can stand in its place.
///
/// <b>A lost signal records black, not nothing.</b> When the cable is pulled or the source goes
/// away, the card simply stops handing out slots. Recording nothing then is worse than it sounds:
/// the recording falls behind the clock by however long the signal was gone, so Live Edit puts
/// everything after it in the wrong place and shows the gap as no recording at all, and the delay
/// line runs dry. So once no frame has come for <see cref="LostAfter"/>, the gap so far is made up
/// in black and silence, and black goes on being recorded at the frame rate, on a clock of its own,
/// until the signal is back - looked for once a second, exactly as the preview does: the stream
/// stopped, the standard read again, and started again only when it is the one being recorded.
/// A source that comes back in a different format stays black: one recording has one format.
/// </summary>
internal sealed class SdiInput : ICaptureInput
{
    /// <summary>Short, so a lost signal is noticed in a fraction of a second rather than after two.</summary>
    private const uint IoTimeoutMs = 200;

    /// <summary>No frame off the wire for this long and the signal is lost.</summary>
    internal static readonly TimeSpan LostAfter = TimeSpan.FromMilliseconds(600);

    private readonly uint _boardIndex;
    private readonly int _rxChannel;
    private readonly int _fallbackRate;
    private readonly string? _session;
    private readonly Action<string, bool>? _say;

    private IntPtr _board, _stream, _slot;
    private RxLease? _lease;
    private uint _std;
    private CaptureFormat? _format;

    // ---- the signal lost
    private long _lastFrameAt;
    private SignalGap? _gap;
    private FrameClock? _darkClock;
    private byte[]? _black;
    private bool _holdingBlack;
    private bool _tookOwed;
    private int _sinceLook;
    private uint? _saidOther;

    public SdiInput(uint boardIndex, int rxChannel, int fallbackRate, string? session = null, Action<string, bool>? say = null)
    {
        _boardIndex = boardIndex;
        _rxChannel = rxChannel;
        _fallbackRate = fallbackRate;
        _session = session;
        _say = say;
    }

    public string Name => $"RX{_rxChannel}";

    public CaptureFormat? Open(CancellationToken ct, out string? problem)
    {
        problem = null;

        // Claim the receiver before touching it. A live preview on the same input holds
        // a yielding lease and is closed by this call; anything else is a real conflict.
        try
        {
            _lease = RxLease.Acquire(_boardIndex, _rxChannel, "recording");
        }
        catch (RxBusyException busy)
        {
            problem = busy.Message;
            return null;
        }

        uint rc = VideoMasterHD.VHD_OpenBoardHandle(_boardIndex, ref _board, IntPtr.Zero, 0);
        if (rc != 0) { problem = $"cannot open board {_boardIndex} (error {rc})."; return null; }

        int setupLock = 0;

        // JOINED so the slots carry ANC, which is where embedded audio lives.
        rc = VideoMasterHD.VHD_OpenStreamHandle(_board, VideoMasterHD.RxStreamType(_rxChannel),
                VideoMasterHD.VHD_SDI_STPROC_JOINED, ref setupLock, ref _stream, IntPtr.Zero);

        if (rc != 0)
        {
            problem = rc == 18
                ? $"RX{_rxChannel} is already open in another application - close dCARE and try again."
                : $"cannot open RX{_rxChannel} (error {rc}).";
            return null;
        }

        // The receiver may not have locked yet at the moment capture starts, so give it
        // a little time rather than giving up on a single look.
        uint detectRc = 0;
        bool locked = false;

        for (int attempt = 0; attempt < 20 && !ct.IsCancellationRequested; attempt++)
        {
            detectRc = VideoMasterHD.VHD_GetStreamPropertyEx(
                _stream, VideoMasterHD.VHD_SDI_SP_VIDEO_STANDARD, 1, ref _std);

            if (detectRc == 0) { locked = true; break; }
            Thread.Sleep(100);
        }

        if (!locked)
        {
            problem = $"no signal on RX{_rxChannel} after 2s (detect error {detectRc}) - nothing to record.";
            return null;
        }

        return _format = CaptureFormat.FromStandard(_std, _fallbackRate);
    }

    public void Configure()
    {
        VideoMasterHD.VHD_SetStreamProperty(_stream, VideoMasterHD.VHD_SDI_SP_VIDEO_STANDARD, _std);
        VideoMasterHD.VHD_SetStreamProperty(_stream, VideoMasterHD.VHD_CORE_SP_BUFFER_PACKING,
                                            VideoMasterHD.VHD_BUFPACK_VIDEO_YUV422_8);
        VideoMasterHD.VHD_SetStreamProperty(_stream, VideoMasterHD.VHD_CORE_SP_TRANSFER_SCHEME,
                                            VideoMasterHD.VHD_TRANSFER_SLAVED);
        VideoMasterHD.VHD_SetStreamProperty(_stream, VideoMasterHD.VHD_CORE_SP_BUFFERQUEUE_DEPTH, 4);
        VideoMasterHD.VHD_SetStreamProperty(_stream, VideoMasterHD.VHD_CORE_SP_IO_TIMEOUT, IoTimeoutMs);
    }

    public string? Start()
    {
        uint rc = VideoMasterHD.VHD_StartStream(_stream);
        return rc == 0 ? null : $"StartStream failed (error {rc}).";
    }

    /// <summary>
    /// Counts the stereo pairs on the wire, by reading the first slots for their audio alone.
    ///
    /// It has to be settled here because the encoder's channel count is fixed once ffmpeg
    /// starts, and nothing else knows how many languages the feed is carrying. Two seconds of
    /// looking is generous; a feed that has produced no audio by then is recorded as the
    /// single pair it has always been, which is also the right answer for silence.
    ///
    /// The slots read here are discarded. At 25 fps that is well under a second of picture,
    /// spent before the recording is considered to have started.
    /// </summary>
    public int DetectPairs(SdiAudioReader reader, CancellationToken ct)
    {
        var looking = Stopwatch.StartNew();
        int best = 0;

        while (looking.Elapsed < TimeSpan.FromSeconds(2) && !ct.IsCancellationRequested)
        {
            IntPtr slot = IntPtr.Zero;
            if (VideoMasterHD.VHD_LockSlotHandle(_stream, ref slot) != 0) continue;

            try
            {
                if (reader.Read(slot) > 0) best = Math.Max(best, reader.PairsPresent());
            }
            finally
            {
                VideoMasterHD.VHD_UnlockSlotHandle(slot);
            }

            // Kept looking for the whole window rather than stopping at the first answer. A
            // pair is counted on having carried a sample that was not zero, and a language
            // falls silent between words - so the highest count over two seconds is a far
            // better guess at the track layout than whatever the first slot happened to hold.
        }

        return Math.Max(1, best);
    }

    public bool Lock()
    {
        _holdingBlack = false;

        if (_gap is not null) return LockDark();

        _slot = IntPtr.Zero;

        if (VideoMasterHD.VHD_LockSlotHandle(_stream, ref _slot) == 0)
        {
            _lastFrameAt = Stopwatch.GetTimestamp();
            return true;
        }

        // Before the first frame, a missing signal is the recorder's to report, as it always was.
        if (_lastFrameAt == 0 || _format is null) return false;

        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastFrameAt, now) < LostAfter) return false;

        GoDark(now);
        return LockDark();
    }

    /// <summary>The signal has gone: black from here, the frames it has already missed first.</summary>
    private void GoDark(long now)
    {
        VideoMasterHD.VHD_StopStream(_stream);

        _gap = new SignalGap(_format!.FrameRate, _lastFrameAt, now);
        _darkClock ??= new FrameClock(_format.FrameRate);
        _darkClock.Restart();
        _sinceLook = 0;
        _saidOther = null;

        if (_black is null)
        {
            // Pinned, because the recorder is handed its address, as it is a slot's.
            _black = GC.AllocateArray<byte>(_format.FrameBytes, pinned: true);
            for (int i = 0; i < _black.Length; i += 4)
            {
                _black[i] = 128;      // U
                _black[i + 1] = 16;   // Y
                _black[i + 2] = 128;  // V
                _black[i + 3] = 16;   // Y
            }
        }

        ActivityLog.Shared.Warn(LogSource.Capture,
            $"RX{_rxChannel} LOST - no signal; recording black and silence until it is back.",
            @event: "capture.signallost", correlation: _session);
        _say?.Invoke($"RX{_rxChannel}: no signal - recording black until it is back.", true);
    }

    private bool LockDark()
    {
        // The frames the wire missed before the loss was certain, so the recording stays exactly
        // as long as the time it has been running. One between each tick of the clock rather
        // than all at once: a burst of them is more than the encoder's queue takes.
        if (!_tookOwed && _gap!.TakeOwed())
        {
            _tookOwed = true;
            _holdingBlack = true;
            return true;
        }

        _tookOwed = false;
        _darkClock!.Wait();

        if (++_sinceLook >= _format!.FrameRate && !_gap!.HasOwed)
        {
            _sinceLook = 0;

            if (TryBack())
            {
                // Picked up again: the next frame is the wire's. The one owed for this tick is
                // still black, so none is lost while the stream starts.
                _gap = null;
                _lastFrameAt = Stopwatch.GetTimestamp();
            }
        }

        _gap?.Count();
        _holdingBlack = true;
        return true;
    }

    /// <summary>Looks for the signal again, the way the preview does. True when the stream is running again.</summary>
    private bool TryBack()
    {
        uint std = 0;
        if (VideoMasterHD.VHD_GetStreamPropertyEx(_stream, VideoMasterHD.VHD_SDI_SP_VIDEO_STANDARD, 1, ref std) != 0)
            return false;

        if (std != _std)
        {
            if (_saidOther != std)
            {
                _saidOther = std;
                string came = CaptureFormat.FromStandard(std, _fallbackRate).Name;

                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"RX{_rxChannel} has a signal again, but {came}: this recording is {_format!.Name}, so it goes on " +
                    "recording black. Stop and record again to take the new format.",
                    @event: "capture.signalother", correlation: _session);
                _say?.Invoke($"RX{_rxChannel}: back as {came}, but recording {_format.Name} - still black.", true);
            }

            return false;
        }

        Configure();

        uint rc = VideoMasterHD.VHD_StartStream(_stream);
        if (rc != 0) return false;

        long seconds = (long)Math.Round(_gap!.Frames / (double)_format!.FrameRate);

        ActivityLog.Shared.Ok(LogSource.Capture,
            $"RX{_rxChannel} BACK - signal again after {seconds} s of black ({_gap.Frames} frames).",
            @event: "capture.signalback", correlation: _session);
        _say?.Invoke($"RX{_rxChannel}: signal back.", false);

        return true;
    }

    public bool Picture(out IntPtr buffer, out uint size)
    {
        if (_holdingBlack)
        {
            buffer = Marshal.UnsafeAddrOfPinnedArrayElement(_black!, 0);
            size = (uint)_black!.Length;
            return true;
        }

        buffer = IntPtr.Zero;
        size = 0;

        return VideoMasterHD.VHD_GetSlotBuffer(_slot, VideoMasterHD.VHD_SDI_BT_VIDEO, ref buffer, ref size) == 0
               && buffer != IntPtr.Zero;
    }

    /// <summary>The slot's sound; none while black, which also lets the meters fall.</summary>
    public int ReadAudio(SdiAudioReader audio) =>
        _holdingBlack ? audio.Load([], 0, 2) : audio.Read(_slot);

    public void Unlock()
    {
        if (_holdingBlack) return;

        VideoMasterHD.VHD_UnlockSlotHandle(_slot);
    }

    public void Dispose()
    {
        if (_stream != IntPtr.Zero) { VideoMasterHD.VHD_StopStream(_stream); VideoMasterHD.VHD_CloseStreamHandle(_stream); }
        if (_board != IntPtr.Zero) VideoMasterHD.VHD_CloseBoardHandle(_board);

        _stream = IntPtr.Zero;
        _board = IntPtr.Zero;

        _darkClock?.Dispose();
        _darkClock = null;

        _lease?.Dispose();
        _lease = null;
    }
}

/// <summary>
/// The arithmetic of a lost signal, apart from the card so it can be tested: how many frames the
/// wire missed between its last frame and the moment the loss was certain, made up at once in
/// black, and how many black frames there have been in all.
/// </summary>
internal sealed class SignalGap
{
    private int _owed;

    /// <summary>Black frames recorded for this gap so far.</summary>
    public long Frames { get; private set; }

    /// <param name="lastFrameAt">Stopwatch timestamp of the last frame off the wire.</param>
    /// <param name="now">Stopwatch timestamp the loss was decided at.</param>
    public SignalGap(int frameRate, long lastFrameAt, long now)
    {
        double frame = Stopwatch.Frequency / (double)Math.Max(1, frameRate);

        // Frames that were due after the last one and have not come: one every frame time, up to now.
        _owed = (int)Math.Max(0, Math.Floor((now - lastFrameAt) / frame));
    }

    /// <summary>Frames the wire missed that are still to be made up.</summary>
    public bool HasOwed => _owed > 0;

    /// <summary>True, and one fewer owed, while frames the wire missed are still to be made up.</summary>
    public bool TakeOwed()
    {
        if (_owed <= 0) return false;

        _owed--;
        Frames++;
        return true;
    }

    /// <summary>One more black frame, on the clock.</summary>
    public void Count() => Frames++;
}
