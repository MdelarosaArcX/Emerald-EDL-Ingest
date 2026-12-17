using Emerald.Core;
using Emerald.Deltacast;

namespace Emerald.Video;

/// <summary>
/// Live Edit's transmitter: the delayed recording out of a TX, with the timeline's cues played
/// into it as the recording reaches them - an insert's media before the frame it was dropped
/// at, a replacement over the frames it covers, a deleted scene skipped as though it had never
/// been recorded.
///
/// <b>One thread, one output.</b> Everything that reaches air goes through the single
/// <see cref="ISdiOutput"/> this opens, from the single thread that opened it - the delayed
/// frames and the cue media alike. That is what makes a cut between them a cut, at a frame, and
/// not two engines handing a card to each other. <see cref="ISdiOutput.PushFrame"/> blocks until
/// the card frees a slot, so the card is the clock, as it is for the playback deck's tidal lock.
///
/// <b>The delay is not fixed here.</b> An insert holds the recording back while its media plays,
/// so the delay grows by its length; a cut skips forward through the line, so it shrinks by the
/// range removed. The target lag handed to <see cref="DelayPacer"/> moves with them, so the pacer
/// holds the new delay rather than fighting back to the old one. The line was made with room for
/// the growth when going live; Live Edit refuses an insert that would need more.
///
/// <b>Media is opened ahead.</b> Starting ffmpeg takes long enough to show on air, so each cue's
/// decoders are started a few seconds before the recording reaches it - inside Live Edit's no
/// touch zone, so a cue being prepared can no longer be changed under it.
/// </summary>
public sealed class LiveAirTransmitter : IDisposable
{
    /// <summary>How far ahead of a cue its media is opened, in seconds.</summary>
    public const int PrepareSeconds = 6;

    private readonly uint _boardIndex;
    private readonly int[] _txChannels;
    private readonly DelayLine _line;

    // Keeps the frames this will read on disk while it is not reading them (an insert, a stall).
    private readonly DelayHold _hold;
    private readonly VideoFormat _format;
    private readonly string _ffmpegPath;
    private readonly Func<IReadOnlyList<LiveCue>> _cues;
    private readonly Func<IReadOnlyList<AudioEdit>> _audioEdits;
    private readonly RecordingSound _sound = new();

    // Live Edit's graphics, laid over each frame on its way out - see GraphicsCompositor. Where air
    // is in the timeline, for matching them: set before every push of a picture with a place in it,
    // and left as it was for a held frame, so a graphic stays over a picture held on air.
    private readonly GraphicsCompositor _graphics;
    private GraphicPosition? _at;

    private Thread? _worker;
    private CancellationTokenSource? _cts;

    public DelayCounters Counters { get; } = new();

    /// <summary>Raised on the transmitter's thread; a UI subscriber must marshal.</summary>
    public event Action<DelayStatus>? Status;

    /// <summary>
    /// The delay being held right now, in frames: the delay gone live with, plus every insert
    /// played, less every cut made.
    /// </summary>
    public long TargetFrames => Interlocked.Read(ref _target);

    private long _target;

    /// <param name="cues">
    /// Read every frame for the current list of cues: the newest EDL revision taken, whole, so
    /// each read is one consistent schedule. Reading it is what acknowledges that revision - see
    /// <see cref="LiveAir.CuesForAir"/> - so this is called from the frame loop and nowhere else.
    /// </param>
    /// <param name="audioEdits">
    /// Read every frame for the levels set on the recording's own sound. Not the cues' media:
    /// that plays at its own level.
    /// </param>
    /// <param name="graphics">
    /// Read every frame for the pictures laid over the programme from Live Edit's Graphics lane.
    /// </param>
    /// <param name="txChannels">
    /// The card's TX ports to send air out of. None is IP only: air is paced by the computer's
    /// clock and goes out as the IP stream alone, which must then be on.
    /// </param>
    public LiveAirTransmitter(uint boardIndex, IReadOnlyList<int> txChannels, DelayLine line, TimeSpan delay,
                              string ffmpegPath, Func<IReadOnlyList<LiveCue>> cues,
                              Func<IReadOnlyList<AudioEdit>>? audioEdits = null,
                              Func<IReadOnlyList<GraphicSpan>>? graphics = null)
    {
        if (txChannels.Count == 0 && !WebStream.Shared.Current.Enabled)
            throw new DelayLineException("No TX port was chosen and the IP stream is off: nothing would go to air.");

        if (!DelayFormats.TryMatch(line.Format, out VideoFormat? format, out string? problem))
            throw new DelayLineException(problem!);

        _boardIndex = boardIndex;
        _txChannels = txChannels.Distinct().ToArray();
        _line = line;
        _format = format!;
        _ffmpegPath = ffmpegPath;
        _cues = cues;
        _audioEdits = audioEdits ?? (() => Array.Empty<AudioEdit>());
        _graphics = new GraphicsCompositor(graphics ?? (() => Array.Empty<GraphicSpan>()),
                                           _format.Width, _format.Height, _format.FrameRate);
        // Its own delay, not the line's size - the capture deck's line can hold far more.
        _target = (long)Math.Ceiling(Math.Max(0, delay.TotalSeconds) * _format.FrameRate);

        _line.AddRef();
        _hold = _line.Hold(Math.Max(0, _line.FramesWritten - _target));
    }

    private string Ports =>
        _txChannels.Length switch
        {
            0 => "the IP stream",
            1 => $"TX{_txChannels[0]}",
            _ => string.Join(", ", _txChannels.Select(c => $"TX{c}")),
        };

    /// <summary>No TX port: air goes out as the IP stream alone, by the computer's clock.</summary>
    private bool IpOnly => _txChannels.Length == 0;

    /// <summary>Where air goes, for the messages: the ports and board, or the IP stream alone.</summary>
    private string Where => IpOnly ? "the IP stream only (no SDI)" : $"{Ports} of board {_boardIndex}";

    /// <summary>
    /// Who holds the ports, by the name the decks show. Its own, so the playback deck's tidal
    /// lock and this can never take each other's ports or give each other's back.
    /// </summary>
    public static string OwnerFor(uint boardIndex) => $"live edit (board {boardIndex})";

    private string PortOwner => OwnerFor(_boardIndex);

    public void Start()
    {
        if (_worker is { IsAlive: true }) return;

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        _worker = new Thread(() => Run(ct))
        {
            IsBackground = true,
            Name = "live edit TX",
            Priority = ThreadPriority.AboveNormal,
        };

        _worker.Start();
    }

    public void Stop()
    {
        _cts?.Cancel();

        if (_worker is { IsAlive: true }) _worker.Join(TimeSpan.FromSeconds(5));

        _cts?.Dispose();
        _cts = null;
        _worker = null;
    }

    // ------------------------------------------------------------------ the pump

    private void Run(CancellationToken ct)
    {
        ISdiOutput? output = null;

        DelayFrameBuffer[] buffers = { _line.NewBuffer(), _line.NewBuffer() };
        int next = 0;
        DelayFrameBuffer? onAir = null;

        var done = new HashSet<string>();
        var prepared = new Dictionary<string, Task<CueMedia?>>();
        CueMedia? playing = null;

        // The deleted scene going out as black, if one is: only so its start and end are said once each.
        LiveCue? blanking = null;

        // Already the delay behind the recorder, when the line has been filling since before going
        // live: straight on air rather than black while it fills again.
        long readSeq = Math.Max(0, _line.FramesWritten - Interlocked.Read(ref _target));
        long lastRecording = -1;
        var hold = new OverflowWait();
        var phase = DelayPhase.Opening;
        long fillFrames = 0;

        int samples = AudioSource.SampleRate / _format.FrameRate;
        var left = new short[samples];
        var right = new short[samples];

        // What goes out under a cue or a deleted scene: as many channels as the recording has.
        var fileChannels = new List<short[]>(16);
        // A little over a frame: how long to wait for a decoded frame before holding the last one.
        TimeSpan frameTime = TimeSpan.FromMilliseconds(1200.0 / _format.FrameRate);

        long lookahead = (long)PrepareSeconds * _format.FrameRate;

        try
        {
            Report(DelayPhase.Opening, IpOnly
                ? $"Going live to the IP stream only (no SDI) at {_format.Name}, paced by the computer's clock..."
                : $"Opening {Ports} on board {_boardIndex} to go live at {_format.Name}...", 0);

            // Refused rather than fought over: a port the playback deck or the EDL is already
            // sending on is somebody else's picture on air.
            if (!SdiPorts.Shared.TryHold(PortOwner, _txChannels.Select(c => new SdiPort(_boardIndex, c)).ToArray()))
            {
                string held = string.Join(", ", _txChannels
                    .Select(c => (Port: c, By: SdiPorts.Shared.HeldBy(new SdiPort(_boardIndex, c))))
                    .Where(p => p.By is not null && p.By != PortOwner)
                    .Select(p => $"TX{p.Port} ({p.By})"));

                Report(DelayPhase.Failed, $"Cannot go live: {held} already in use.", 0);
                return;
            }

            output = AirOutputs.Open(_boardIndex, _txChannels, _format, SdiOutput.DelayQueueDepth);

            byte[] black = output.BlackFrame();

            while (!ct.IsCancellationRequested)
            {
                long written = _line.FramesWritten;
                long target = Interlocked.Read(ref _target);
                _hold.Move(readSeq);

                // The next seconds of the ring brought back into memory in the background, so no
                // read below waits on the disk and the card never runs dry. Returns at once.
                _line.PrefetchAhead(readSeq);

                // The newest EDL, read every pass - while filling and holding as well as on air -
                // because reading it is what tells Live Edit this transmitter has its version.
                IReadOnlyList<LiveCue> cues = _cues();

                // ---------------------------------------------------- a cue's media on air
                if (playing is { } job)
                {
                    // Under a mode that lays over the recording, the recording goes by unseen a
                    // frame for every frame of the media - and a cue with only one track takes the
                    // other from it: its sound under a video-only item, its picture under an
                    // audio-only one.
                    DelayFrameBuffer? under = null;

                    if (job.ConsumesRing && !(job.Cue.HasVideo && job.Cue.HasAudio) &&
                        _line.TryRead(readSeq, buffers[next]) == DelayReadResult.Ok)
                        under = buffers[next];

                    // The next frame, already decoded ahead - waited for only about a frame's
                    // time when, for a moment, it is not there yet. An audio-only cue has no
                    // picture to wait for: the recording's, or black under an insert.
                    byte[] frame;
                    bool got, ended;

                    if (job.Frames is { } pictures)
                    {
                        got = pictures.TryTake(out frame, frameTime);
                        ended = !got && pictures.Finished;
                    }
                    else
                    {
                        frame = under?.Video ?? black;
                        got = job.Taken < job.Length;
                        ended = !got;
                    }

                    if (got)
                    {
                        CueSound(job, under, left, right, fileChannels, samples);

                        // In the item's picture, or - an audio-only item - the recording's under it.
                        _at = job.Cue.HasVideo ? GraphicPosition.InCue(job.Cue.Id, job.StartOffset + job.Taken)
                            : under is { } shown ? GraphicPosition.Recording(shown.RecordingFrame)
                            : null;

                        if (!output.PushFrame(Over(frame), fileChannels))
                        {
                            Report(DelayPhase.Failed, $"{Ports} stopped accepting frames.", written);
                            return;
                        }

                        // The frame just sent stays the one on air until the next replaces it,
                        // so the buffer before it can go back to be filled.
                        if (job.Frames is { } readahead)
                        {
                            if (job.Last is { } previous) readahead.Return(previous);
                            job.Last = frame;
                        }

                        job.Taken++;
                    }
                    else if (!ended)
                    {
                        // Decoding has fallen behind for a moment. The picture on air again,
                        // silent, rather than black - and under an insert the recording waits
                        // a frame longer, so the delay takes the frame and nothing is skipped.
                        job.Stalls++;

                        if (!job.ConsumesRing) Interlocked.Increment(ref _target);

                        if (!output.PushFrame(job.Last is { } held ? Over(held) : black))
                        {
                            Report(DelayPhase.Failed, $"{Ports} stopped accepting frames.", written);
                            return;
                        }
                    }

                    if (!ended)
                    {
                        Counters.FramesOut++;

                        // Under an insert the recording waits; under anything else it goes by
                        // unseen, a frame for every frame on air, so it is exactly where it
                        // should be when the media ends.
                        if (job.ConsumesRing) readSeq++;

                        LiveAir.Shared.SetPosition(
                            new LiveAirPosition(lastRecording, job.Cue.Id, job.StartOffset + job.Taken),
                            Interlocked.Read(ref _target));

                        Announce(ref phase, DelayPhase.OnAir, $"On air on {Ports}.", written);
                    }

                    if (job.Taken >= job.Length || ended)
                    {
                        // Media that ran out early made an insert shorter than planned, so the
                        // delay grew by less. Taken off the target, or the pacer would spend the
                        // next minutes repeating frames to make up a lag nobody asked for.
                        if (!job.ConsumesRing && job.Taken < job.Length)
                            Interlocked.Add(ref _target, -(job.Length - job.Taken));

                        Cue(job.Cue, job.Stalls > 0 ? LogLevel.Warn : LogLevel.Ok, "done",
                            $"EDL  {job.Cue.Name} finished on air after {new Timecode(job.Taken, _format.FrameRate)}" +
                            (job.Taken < job.Length ? $" - its media ran out {job.Length - job.Taken:N0} frames early" : "") +
                            (job.Stalls > 0
                                ? $" - decoding fell behind {job.Stalls:N0} time(s), and the frame on air was held for those"
                                : "") +
                            "; back to the recording.");

                        job.Dispose();
                        playing = null;
                    }

                    if (Counters.FramesOut % _format.FrameRate == 0) Report(phase, "", written);
                    continue;
                }

                // ---------------------------------------------------- the delayed recording
                PaceAction action = DelayPacer.Decide(
                    written, readSeq, target, _line.SlotCount,
                    _line.IsSealed, _line.SealedAt, _line.StalledMs, _format.FrameRate);

                switch (action)
                {
                    case PaceAction.Fill:
                        Announce(ref phase, DelayPhase.Filling,
                            $"Filling the delay: {written} of {target} frames.", written);

                        // Once a second while it fills, so a countdown fed by these reports moves:
                        // the report at the bottom of the loop is never reached from here.
                        if (++fillFrames % _format.FrameRate == 0) Report(DelayPhase.Filling, "", written);

                        if (!output.PushFrame(black)) return;
                        continue;

                    case PaceAction.Finish:
                        Announce(ref phase, DelayPhase.Finished, $"The delay has played out. {Counters}.", written);
                        return;

                    case PaceAction.Fail:
                        Announce(ref phase, DelayPhase.Failed,
                            "The receiver has stopped delivering frames. Cutting to black.", written);
                        return;

                    case PaceAction.Resync:
                        Counters.Resyncs++;
                        readSeq = Math.Max(0, written - target);
                        Report(DelayPhase.OnAir,
                            "Fell behind the recorder and re-established the delay - there is a cut in the output.",
                            written);

                        if (!output.PushFrame(black)) return;
                        continue;

                    case PaceAction.Repeat:
                        Counters.Repeats++;

                        Announce(ref phase,
                            _line.StalledMs >= DelayPacer.HoldingAfterMs ? DelayPhase.Holding : phase,
                            "The receiver has paused; holding the last frame.", written);

                        if (!output.PushFrame(Held(onAir, black))) return;
                        continue;
                }

                DelayFrameBuffer into = buffers[next];

                switch (_line.TryRead(readSeq, into))
                {
                    case DelayReadResult.Ok:
                        break;

                    case DelayReadResult.EndOfLine:
                        Announce(ref phase, DelayPhase.Finished, $"The delay has played out. {Counters}.", written);
                        return;

                    // Compressed and not decoded yet. The card has a third of a second queued: waited for
                    // inside that, then the picture on air is held, and after a second it is given up.
                    case DelayReadResult.NotReady when !hold.GiveUp(out bool push):
                        if (!push) continue;
                        Counters.Repeats++;
                        if (!output.PushFrame(Held(onAir, black))) return;
                        continue;

                    case DelayReadResult.NotReady or DelayReadResult.Missing:
                        hold.Reset();
                        Counters.Repeats++;
                        if (!output.PushFrame(Held(onAir, black))) return;
                        readSeq++;
                        Counters.FramesOut++;
                        continue;

                    default:
                        continue;
                }

                hold.Reset();
                long recording = into.RecordingFrame;

                Prepare(recording, lookahead, cues, done, prepared);

                // ---------------------------------------------------- does a cue take over here?
                if (LiveCues.Due(recording, cues, done) is { } cue)
                {
                    done.Add(cue.Id);

                    if (cue.Mode == IngestMode.Cut)
                    {
                        // Straight to the far side of the removed range. The line holds it - it
                        // is between the transmitter and the recorder - so this is a read
                        // position moving, not anything waiting.
                        long jump = Math.Max(0, cue.EndFrame - recording);

                        readSeq += jump;
                        Interlocked.Add(ref _target, -jump);

                        Cue(cue, LogLevel.Ok, "cut",
                            $"EDL  scene cut on air - {new Timecode(jump, _format.FrameRate)} of the recording " +
                            $"skipped (frames {recording:N0} to {cue.EndFrame:N0}); the delay is " +
                            $"{new Timecode(Interlocked.Read(ref _target), _format.FrameRate)} now.");
                        continue;
                    }

                    // Frames of the covered range already gone by, for a cue reached late.
                    long late = cue.Mode == IngestMode.Insert ? 0 : recording - cue.RecordingFrame;
                    long frames = cue.Frames - late;

                    // Live Edit refuses an insert that would push the delay past what the line has
                    // room for, but one placed before going live was never asked. Not played: past
                    // that room every frame for the rest of the transmission would go through the
                    // disk, and the recording carrying on is the better picture.
                    long delayNow = Interlocked.Read(ref _target);

                    if (cue.Mode == IngestMode.Insert &&
                        !LiveCues.InsertFits(delayNow, cue.Frames, _line.RoomFrames, _format.FrameRate))
                    {
                        Cue(cue, LogLevel.Error, "refused",
                            $"EDL  {cue.Name} was not played: inserting {new Timecode(cue.Frames, _format.FrameRate)} would make the " +
                            $"delay {new Timecode(delayNow + cue.Frames, _format.FrameRate)}, and the delay line has room for " +
                            $"{new Timecode(_line.RoomFrames, _format.FrameRate)}. The recording carried on instead.");
                    }
                    else if (frames > 0 && TakeMedia(cue, late, prepared) is { } media)
                    {
                        media.Length = frames;
                        media.ConsumesRing = cue.Mode != IngestMode.Insert;

                        if (cue.Mode == IngestMode.Insert) Interlocked.Add(ref _target, cue.Frames);

                        playing = media;

                        Cue(cue, LogLevel.Ok, "playing",
                            $"EDL  {cue.Name} to air now ({cue.Mode.ToString().ToLowerInvariant()}" +
                            (cue.Tracks == IngestTracks.VideoOnly ? ", video only" : cue.Tracks == IngestTracks.AudioOnly ? ", audio only" : "") + ", " +
                            $"{new Timecode(frames, _format.FrameRate)}) at recording frame {recording:N0}" +
                            (cue.Mode == IngestMode.Insert
                                ? $"; the delay grows to {new Timecode(Interlocked.Read(ref _target), _format.FrameRate)}."
                                : "."));

                        // The recording frame in hand has not gone out. For an insert it goes
                        // out after the media; for the rest the media has taken its place.
                        continue;
                    }
                    else if (frames > 0)
                        Cue(cue, LogLevel.Error, "failed",
                            $"EDL  {cue.Name} could not be played to air - the recording carried on instead.");
                }

                // ---------------------------------------------------- a deleted scene
                // Black and silence in this frame's place, for this frame only - asked again of
                // the newest EDL every frame, so a deleted scene lengthened or shortened while it
                // is on air ends exactly where it now ends. The recording frame is used up all
                // the same, so the delay does not move.
                LiveCue? blank = LiveCues.BlankAt(recording, cues);

                if (blank?.Id != blanking?.Id)
                {
                    if (blanking is { } ended)
                        Cue(ended, LogLevel.Ok, "done",
                            $"EDL  deleted scene finished on air - back to the recording at frame {recording:N0}.");

                    if (blank is { } starting)
                        Cue(starting, LogLevel.Ok, "playing",
                            $"EDL  deleted scene to air as black and silence at recording frame {recording:N0}, " +
                            $"through frame {starting.EndFrame - 1:N0} ({new Timecode(starting.EndFrame - recording, _format.FrameRate)}); " +
                            "the delay is unchanged.");

                    blanking = blank;
                }

                // ---------------------------------------------------- the recording frame
                bool pushed = blank is null
                    ? PushWithAudio(output, into)
                    : PushBlack(output, black, fileChannels, samples);

                if (!pushed)
                {
                    Report(DelayPhase.Failed, $"{Ports} stopped accepting frames.", written);
                    return;
                }

                onAir = into;
                next ^= 1;
                lastRecording = recording;
                readSeq++;
                Counters.FramesOut++;

                if (action == PaceAction.Skip)
                {
                    Counters.Skips++;
                    readSeq++;
                }

                LiveAir.Shared.SetPosition(new LiveAirPosition(recording, null, 0), Interlocked.Read(ref _target));

                Announce(ref phase, _line.IsSealed ? DelayPhase.Draining : DelayPhase.OnAir,
                    _line.IsSealed
                        ? $"Playing out the last {Math.Max(0, _line.SealedAt - readSeq)} frames."
                        : $"On air on {Where}.",
                    written);

                if (Counters.FramesOut % _format.FrameRate == 0) Report(phase, "", written);
            }
        }
        catch (SdiOutputException ex)
        {
            Report(DelayPhase.Failed, ex.Message, _line.FramesWritten);
        }
        catch (Exception ex)
        {
            Report(DelayPhase.Failed, $"Live Edit's output failed: {ex.Message}", _line.FramesWritten);
        }
        finally
        {
            playing?.Dispose();

            foreach (Task<CueMedia?> task in prepared.Values)
                _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); });

            output?.Dispose();
            SdiPorts.Shared.ReleaseAll(PortOwner);
            _hold.Dispose();
            _line.Release();
        }
    }

    // ------------------------------------------------------------------ cue media

    /// <summary>A cue's decoders, and how far through them the transmitter is.</summary>
    private sealed class CueMedia : IDisposable
    {
        public required LiveCue Cue { get; init; }

        /// <summary>The picture, decoded ahead of the transmitter from the moment the cue is prepared.</summary>
        public FrameReadahead? Frames { get; init; }

        public AudioSource? Audio { get; init; }

        /// <summary>Frames into the media it was opened at.</summary>
        public long StartOffset { get; init; }

        /// <summary>How many frames of media this cue plays.</summary>
        public long Length { get; set; }

        /// <summary>Frames of media sent so far - and so where its sound is read from.</summary>
        public long Taken { get; set; }

        /// <summary>The frame on air now, held back from the reader until the next replaces it.</summary>
        public byte[]? Last { get; set; }

        /// <summary>Times decoding fell behind and the frame on air was held instead.</summary>
        public long Stalls { get; set; }

        public bool ConsumesRing { get; set; }

        public void Dispose()
        {
            Frames?.Dispose();
            Audio?.Dispose();
        }
    }

    /// <summary>Starts the decoders for cues coming up, and lets go of ones taken off the timeline.</summary>
    private void Prepare(long recording, long lookahead, IReadOnlyList<LiveCue> cues,
                         HashSet<string> done, Dictionary<string, Task<CueMedia?>> prepared)
    {
        foreach (LiveCue cue in LiveCues.ToPrepare(recording, lookahead, cues, done))
        {
            if (prepared.ContainsKey(cue.Id)) continue;

            // An insert the transmitter has passed without playing is still inside its own
            // length, so it is still listed - and would be opened again on every frame.
            if (!LiveCues.CanStillFire(cue, recording, done)) continue;

            prepared[cue.Id] = Task.Run(() => Open(cue, 0));

            Cue(cue, LogLevel.Info, "prepared",
                $"EDL  {cue.Name} cued - opening its media, on air in " +
                $"{new Timecode(Math.Max(0, cue.RecordingFrame - recording), _format.FrameRate)}.");
        }

        // Media opened for a cue that will not now play it: taken off the timeline, passed
        // without firing, or reached so late there was nothing of it left. Closed now rather than
        // left as two ffmpegs and a second of decoded frames until the transmission ends. A cue
        // that did take its media is not here: taking it removes it.
        foreach (string id in prepared.Keys
                     .Where(id => !cues.Any(c => c.Id == id && LiveCues.CanStillFire(c, recording, done)))
                     .ToList())
        {
            _ = prepared[id].ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); },
                                          TaskScheduler.Default);
            prepared.Remove(id);
        }
    }

    /// <summary>
    /// The cue's decoders, ready to read from <paramref name="late"/> frames in: the prepared
    /// ones when they are at the start and ready, otherwise opened now.
    /// </summary>
    private CueMedia? TakeMedia(LiveCue cue, long late, Dictionary<string, Task<CueMedia?>> prepared)
    {
        if (prepared.Remove(cue.Id, out Task<CueMedia?>? task))
        {
            if (late == 0)
            {
                // Normally long finished. A slow disk is waited on for a moment, which holds the
                // last frame on air rather than cutting in without the media.
                try { if (task.Wait(TimeSpan.FromSeconds(3)) && task.Result is { } ready) return PreRolled(ready); }
                catch { /* fall through and try again directly */ }

                // Not ready in time, so it is opened again below. The one still opening is closed
                // when it finishes: nothing else knows about it any more, and left alone it kept
                // two ffmpegs and a second of decoded frames until the application went.
                _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); },
                                      TaskScheduler.Default);
            }
            else
            {
                _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); });
            }
        }

        return Open(cue, late) is { } opened ? PreRolled(opened) : null;
    }

    /// <summary>
    /// A cue's media with a little decoded before it cuts in. One prepared on time already has a
    /// second in hand and this costs nothing; one opened at the last moment waits up to a
    /// moment for half a second of picture, holding the frame on air, rather than starting on a
    /// queue that would run dry after its first frame.
    /// </summary>
    private CueMedia PreRolled(CueMedia media)
    {
        media.Frames?.WaitFor(Math.Max(1, _format.FrameRate / 2), TimeSpan.FromSeconds(3));
        return media;
    }

    private CueMedia? Open(LiveCue cue, long late)
    {
        if (cue.MediaPath is not { } path) return null;

        // Frames of the media rather than of the recording: a stretched cue gets through its
        // media faster than the recording goes by.
        // And from where in the file it starts: the rest of an item another was dropped on top of.
        double into = late * cue.Speed + Math.Max(0, cue.SourceOffset);

        TimeSpan? seek = into > 0
            ? TimeSpan.FromSeconds(into / _format.FrameRate)
            : null;

        FrameSource? video = null;
        FrameReadahead? ahead = null;

        try
        {
            // Only the tracks that go to air: no decoder for a picture or a sound nobody will see
            // or hear.
            if (cue.HasVideo)
            {
                video = FrameSource.Open(_ffmpegPath, path, _format, seek, cue.Speed);

                // Decoding ahead from now: by the time the cue is due, its first second is in hand.
                ahead = new FrameReadahead(video, _format.FrameBytes, _format.FrameRate);
            }

            AudioSource? audio = cue.HasAudio
                ? AudioSource.Open(_ffmpegPath, path, _format.FrameRate, -1, seek, cue.Speed)
                : null;

            return new CueMedia { Cue = cue, Frames = ahead, Audio = audio, StartOffset = late };
        }
        catch (Exception ex)
        {
            if (ahead is not null) ahead.Dispose();
            else video?.Dispose();

            ActivityLog.Shared.Error(LogSource.LiveEdit,
                $"EDL  {cue.Name} could not be opened for air: {ex.Message}",
                @event: "liveair.cue.openfailed", file: path);

            return null;
        }
    }

    // ------------------------------------------------------------------ audio

    /// <summary>
    /// A recording frame with every pair of its sound, each on its own channels, at the level set on
    /// it. Which pair is heard is the hardware's choice downstream. See <see cref="RecordingSound"/>.
    /// </summary>
    private bool PushWithAudio(ISdiOutput output, DelayFrameBuffer frame)
    {
        _at = GraphicPosition.Recording(frame.RecordingFrame);
        byte[] picture = Over(frame.Video);

        return _sound.All(frame.Audio, frame.AudioBytes, frame.AudioChannels, Level(frame)) is { } channels
            ? output.PushFrame(picture, channels)
            : output.PushFrame(picture);
    }

    /// <summary>A picture with the graphics showing where air is laid over it - see <see cref="GraphicsCompositor"/>.</summary>
    private byte[] Over(byte[] picture) => _graphics.Apply(picture, _at);

    /// <summary>The picture on air held again, with its graphics; black, without, when there is none.</summary>
    private byte[] Held(DelayFrameBuffer? onAir, byte[] black) => onAir is { } frame ? Over(frame.Video) : black;

    /// <summary>How many channels go out: as many as the recording has, and a pair at least.</summary>
    private int Channels(DelayFrameBuffer? frame) =>
        Math.Clamp(Math.Max(frame?.AudioChannels ?? 0, _line.AudioChannels), 2, 16);

    private double Level(DelayFrameBuffer frame) => AudioEdits.GainDbAt(frame.RecordingFrame, _audioEdits());

    /// <summary>
    /// A frame of a deleted scene: black picture, and silence on every channel for the same frame's
    /// worth of samples, so the sound stays exactly as long as the picture. The level starts from
    /// nothing when the recording comes back, ramped up over its first frame rather than clicking in.
    /// </summary>
    private bool PushBlack(ISdiOutput output, byte[] black, List<short[]> channels, int samples)
    {
        RecordingSound.Fit(channels, Channels(null), samples);
        foreach (short[] channel in channels) Array.Clear(channel);
        _sound.Silenced();

        return output.PushFrame(black, channels);
    }

    /// <summary>
    /// The sound under a frame of a cue: the media's own at the cue's level, on every pair - whichever
    /// pair the hardware has chosen hears the item; or, for a video-only cue, every pair of the
    /// recording going by underneath at the level set on it; or silence, for a video-only insert,
    /// where the recording is waiting and has no sound to give.
    /// </summary>
    private void CueSound(CueMedia job, DelayFrameBuffer? under, short[] left, short[] right, List<short[]> channels, int samples)
    {
        RecordingSound.Fit(channels, Channels(under), samples);

        if (job.Audio is { } sound)
        {
            sound.ReadVideoFrame(left, right, job.Taken);

            if (job.Cue.GainDb != 0) Scale(left, right, left.Length, AudioEdits.Linear(job.Cue.GainDb));

            for (int c = 0; c < channels.Count; c++) Array.Copy(c % 2 == 0 ? left : right, channels[c], samples);
            return;
        }

        foreach (short[] channel in channels) Array.Clear(channel);

        if (under is not { } frame) return;

        RecordingSound.ReadAll(frame.Audio, frame.AudioBytes, frame.AudioChannels, Level(frame), channels);
    }

    private static void Scale(short[] left, short[] right, int samples, double gain)
    {
        for (int i = 0; i < samples; i++)
        {
            left[i] = (short)Math.Clamp(Math.Round(left[i] * gain), short.MinValue, short.MaxValue);
            right[i] = (short)Math.Clamp(Math.Round(right[i] * gain), short.MinValue, short.MaxValue);
        }
    }

    // ------------------------------------------------------------------ reporting

    private void Cue(LiveCue cue, LogLevel level, string what, string message) =>
        ActivityLog.Shared.Write(LogSource.LiveEdit, level, message,
                                 @event: $"liveair.cue.{what}", correlation: cue.Id, file: cue.MediaPath);

    private readonly HoldNotices _holdNotices = new();

    private void Announce(ref DelayPhase phase, DelayPhase now, string message, long buffered)
    {
        if (phase == now) return;

        DelayPhase was = phase;
        phase = now;
        string logged = _holdNotices.Filter(was, now, message);
        Report(now, logged.Length > 0 ? logged : message, buffered, log: logged.Length > 0);
    }

    private void Report(DelayPhase phase, string message, long buffered, bool log = true)
    {
        if (log && message.Length > 0)
        {
            ActivityLog.Shared.Write(
                LogSource.LiveEdit,
                phase switch
                {
                    DelayPhase.Failed => LogLevel.Error,
                    DelayPhase.Holding or DelayPhase.Draining => LogLevel.Warn,
                    DelayPhase.OnAir => LogLevel.Ok,
                    _ => LogLevel.Info,
                },
                $"LIVE  {message}",
                @event: $"liveair.{phase.ToString().ToLowerInvariant()}");
        }

        Status?.Invoke(new DelayStatus(phase, message, buffered, Interlocked.Read(ref _target), Counters.FramesOut));
    }

    public void Dispose() => Stop();
}
