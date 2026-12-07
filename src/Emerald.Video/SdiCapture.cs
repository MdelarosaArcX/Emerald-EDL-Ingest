using Emerald.Core;
using Emerald.Deltacast;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Emerald.Video;

/// <summary>
/// Records an RX channel to disk as segmented A/V files, so the operator can play the
/// result back and measure lip-sync against what was transmitted.
///
/// Video and audio have to land in **one** muxed file for that to be any use, which needs
/// two inputs into a single ffmpeg — and a process has only one stdin. Video goes in on
/// stdin and audio through a Windows named pipe. ffmpeg does not open the second input
/// until the first has produced enough data to identify it, so video is written on its own
/// thread while the pipe connection is still pending; waiting on the connection first
/// deadlocks.
/// </summary>
public sealed class SdiCapture : IDisposable
{
    private const int SampleRate = 48000;

    /// <summary>About a third of a second of slack before frames start being dropped.</summary>
    private const int VideoQueueDepth = 8;
    private const int AudioQueueDepth = 200;

    private readonly object _gate = new();

    private Thread? _worker;
    private CancellationTokenSource? _cts;

    // Held so Stop() can tear the pipes down. Writes to ffmpeg's stdin and to the audio
    // pipe block when the encoder stops draining them, and a blocked write does not observe
    // the cancellation token — closing the streams is what makes it unwind.
    private Process? _ffmpeg;
    private NamedPipeServerStream? _audioPipe;

    public bool IsRunning => _worker is { IsAlive: true };
    public string? LastError { get; private set; }

    /// <summary>
    /// Names this recording, for the record.
    ///
    /// The capture chain had no identifier of any kind, so a line from the deck, a line from the
    /// delay line and a line from the encoder could only be tied together by having happened at
    /// about the same time. Eight hex, the same shape the ingest jobs use, minted when the
    /// recording rolls and carried on everything it says and on its result.
    /// </summary>
    public string SessionId { get; private set; } = "";

    /// <summary>Raised for anything worth putting in the operator's log.</summary>
    public event Action<string, bool>? Message;   // (text, isProblem)

    /// <summary>
    /// A decimated BGRA frame off the receiver, about twelve a second, so the confidence
    /// monitor keeps a picture while this is recording.
    ///
    /// The card allows one open handle per input, so the shell's own preview has to let go
    /// before recording can start — and an operator watching a recording go out wants the
    /// picture most at exactly that moment. Rather than a second claim on the receiver that
    /// cannot be granted, the recorder passes on what it is already reading. The buffer is
    /// reused, so a handler must copy out of it before returning.
    /// </summary>
    public event Action<byte[], int, int>? PreviewFrame;   // (bgra, width, height)

    /// <summary>
    /// Raised once, on the capture thread, when the recording has stopped and ffmpeg has
    /// finalised its files — whether it ran to its frame limit, was stopped, or failed.
    ///
    /// A scheduled ingest cannot poll <see cref="IsRunning"/> for this: the worker exits
    /// well before the encoder has closed its containers, and a file measured in that gap
    /// reads as short or truncated.
    /// </summary>
    public event Action<CaptureResult>? Finished;

    /// <summary>
    /// Raised on the capture thread when a recording runs past midnight and carries on into a
    /// folder of the new day - with that folder's names. The recording has not stopped: the
    /// receiver, the frame count, the delay line and whatever is on air all go on as they were.
    /// Only where the files go has changed, so a handler watching the store for segments should
    /// start watching the new folder.
    /// </summary>
    public event Action<RecordingNames>? Rolled;

    /// <summary>
    /// A broken encoder was replaced and the recording carries on into a new folder, as at midnight
    /// (see <see cref="EncoderRecovery"/>). From the capture thread; must not block.
    /// </summary>
    public event Action<RecordingNames>? EncoderReplaced;

    /// <summary>
    /// Every frame off the receiver, raised on the capture thread.
    ///
    /// <b>The picture is the handler's only until it returns.</b> Its buffer is used again for a
    /// later frame, so a handler that queues the frame for another thread takes a claim on it
    /// first with <see cref="CapturedFrame.Retain"/> and gives it up with
    /// <see cref="CapturedFrame.Release"/> once that thread has read it - as
    /// <see cref="DelayLine.Offer"/> does. The audio array is the handler's own to keep.
    ///
    /// And the contract it shares with <see cref="PreviewFrame"/>: <b>a handler must not
    /// block</b>. This runs inside the slot loop, which is the receiver's clock, and the card has
    /// four slots of headroom. Hand the frame to a queue and return.
    /// </summary>
    public event Action<CapturedFrame>? Frame;

    /// <summary>
    /// The format the receiver actually locked to, raised once, before any frame. The
    /// recording is built from the operator's chosen rate, which is not necessarily what is
    /// on the wire - anything that has to match the receiver exactly needs this instead.
    /// </summary>
    public event Action<CaptureFormat>? FormatDetected;

    /// <summary>
    /// Every slot's embedded audio, de-interleaved into channels, raised on the capture
    /// thread — for meters and for the speaker monitor.
    ///
    /// The reader is handed over rather than a copy, because both of those want the channels
    /// separately and this is the only point at which they exist that way. Its buffers are
    /// reused on the next slot, so a handler reads what it needs and returns; like every other
    /// event here, <b>it must not block</b>.
    /// </summary>
    public event Action<SdiAudioReader>? Audio;

    /// <summary>How many frames have been taken off the receiver so far, for a progress display.</summary>
    public long FramesRecorded => Interlocked.Read(ref _framesRecorded);

    /// <summary>
    /// How many stereo pairs this recording is writing, or 0 when nothing is recording.
    ///
    /// Settled once, before the encoder starts, and fixed for the life of it — the number of
    /// channels on the audio pipe cannot change under ffmpeg. So this is the honest answer to
    /// "which pairs are in the file", and it is not the same question as which pairs are on the
    /// wire now: a pair that arrived after the recording rolled is not being written.
    /// </summary>
    public int PairsRecording => Volatile.Read(ref _pairsRecording);

    private int _pairsRecording;

    /// <summary>
    /// Asks the delay ring how many frames it could not take, for the ledger. Set by whoever
    /// attaches a ring; null when there is none. A function rather than a number so the
    /// recorder never holds a reference to a ring that has been released.
    /// </summary>
    private Func<long>? _delayDrops;

    public void ReportDelayDrops(Func<long>? drops) => Volatile.Write(ref _delayDrops, drops);

    private long _framesRecorded;

    /// <summary>
    /// Records the receiver named in <paramref name="request"/>. Build one with
    /// <see cref="RecordingSetup.TryBuild"/>, which is where a missing ffmpeg or an
    /// impossible codec is caught, so by this point there is nothing left to validate.
    /// </summary>
    public void Start(CaptureRequest request)
    {
        Stop();

        CaptureRequest sanitised = request with { NamePrefix = SanitisePrefix(request.NamePrefix) };

        LastError = null;
        SessionId = Guid.NewGuid().ToString("N")[..8];
        Interlocked.Exchange(ref _framesRecorded, 0);
        Volatile.Write(ref _pairsRecording, 0);

        // Or the last recording's complaints are reported again at the end of this one, and once
        // the list is full this one's are never kept at all.
        lock (_encoderErrors) _encoderErrors.Clear();

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        _worker = new Thread(() => Run(sanitised, ct))
        {
            IsBackground = true,
            Name = "SDI capture",

            // Parked on the card nearly all the time, and when a slot arrives it has four slots
            // of headroom to take it in. Encoders and windows can wait a moment; the receiver cannot.
            Priority = ThreadPriority.AboveNormal,
        };

        _worker.Start();
    }

    public void Stop()
    {
        _cts?.Cancel();

        // Give the loop a moment to notice the token on its own, so the encoder gets a clean
        // end-of-stream and finalises the file properly.
        if (_worker is { IsAlive: true } && !_worker.Join(TimeSpan.FromSeconds(2)))
        {
            // Still going: it is parked in a write the token cannot interrupt. Closing the
            // far end turns that into an exception the worker can unwind from.
            try { _ffmpeg?.StandardInput.BaseStream.Close(); } catch { }
            try { _audioPipe?.Dispose(); } catch { }
            _worker.Join(TimeSpan.FromSeconds(6));
        }

        _cts?.Dispose();
        _cts = null;
        _worker = null;
    }

    // ------------------------------------------------------------------ worker

    private void Run(CaptureRequest request, CancellationToken ct)
    {
        string folder = request.Folder;

        // The card's receiver, or an IP stream standing in for it. Everything after a frame is in
        // hand is the same for both.
        ICaptureInput? input = null;
        // The encoder writing the files, and the next day's once it is being started - kept
        // out here so however the recording ends, both are closed.
        Encoder? encoder = null;
        Task<Encoder?>? upcoming = null;
        Task<Encoder?>? replacement = null;
        SdiAudioReader? audio = null;

        // Reported to Finished once the encoder has closed its files.
        long framesTaken = 0;
        bool reachedLimit = false;
        CaptureFormat? recordedFormat = null;

        try
        {
            if (request.Store is null) Directory.CreateDirectory(folder);

            // Both halves of the per-recording folder, before the encoder is started: the
            // segment muxer does not create directories and fails on the first segment if the
            // folder is not there - which looks exactly like a recording that never rolled.
            if (!request.SingleFile && request.Names is { } naming)
            {
                foreach (RecordingOutput output in RecordingProfile.Outputs)
                    Directory.CreateDirectory(
                        Path.Combine(request.Paths.For(output), naming.Folder));
            }

            input = request.Ip is { } ip
                ? new IpInput(ip, request.FfmpegPath, request.FrameRate, SessionId, Say)
                : new SdiInput(request.BoardIndex, request.RxChannel, request.FrameRate, SessionId, Say);

            if (input.Open(ct, out string? openProblem) is not { } format)
            {
                Fail($"Capture: {openProblem}");
                return;
            }

            recordedFormat = format;

            // Before the encoder is built, because a codec that cannot take this raster fails
            // several frames in and takes both files with it — one ffmpeg writes the pair. A
            // refusal here is a sentence the operator can act on; a refusal there is a process
            // that dies and a recording that was never made.
            foreach (RecordingOutput output in RecordingProfile.Outputs)
            {
                if (output.Supports(format.Width, format.Height)) continue;

                Fail($"Capture: {output.Refuses(format.Width, format.Height)}");
                return;
            }

            // Announced before any frame, so anything that has to match the receiver exactly
            // - a delay line sizing its ring - can be built from what is really on the wire
            // rather than from the rate the operator picked.
            try { FormatDetected?.Invoke(format); }
            catch (Exception ex) { Fail($"Capture: {ex.Message}"); return; }

            input.Configure();

            // Before the stream starts, while nothing is waiting to be taken off the receiver.
            request = ChooseProxyEncoder(request, format);

            (int proxyWidth, int proxyHeight) = RecordingProfile.HalfRaster(format);

            Report($"Capture: {input.Name} locked to {format.Name}, recording {request.Profile.SegmentSeconds}s proxy " +
                   $"and {RecordingProfile.MasterSegmentSeconds / 60} min master segments to {folder} - {proxyWidth}x{proxyHeight} {request.Profile.GpuEncoder?.Label ?? RecordingProfile.LowRes.VideoLabel} proxy " +
                   $"and {RecordingProfile.HighRes.VideoLabel} master");

            if (input.Start() is { } startProblem) { Fail($"Capture: {startProblem}"); return; }

            audio = new SdiAudioReader(SdiAudioReader.MaxChannels, format.FrameRate);

            // How many stereo pairs the feed is carrying has to be settled before the encoder
            // starts, because the number of channels on the audio pipe is fixed for the life
            // of the process. So the first slots are read for their audio alone, before a
            // frame is recorded. A feed on channels 1-2 records exactly as it always did.
            int pairs = request.AudioPairs ?? input.DetectPairs(audio, ct);
            pairs = Math.Clamp(pairs, 1, SdiAudioReader.MaxPairs);

            Volatile.Write(ref _pairsRecording, pairs);

            // The audio selection that decides what is in the file, and the only one that cannot
            // be changed afterwards — the channel count is fixed for the life of the encoder.
            // Tagged, because "which pairs did that recording capture" has to be answerable
            // from the record rather than by opening a segment.
            ActivityLog.Shared.Ok(LogSource.Capture,
                pairs == 1
                    ? $"AUDIO recording 1 pair (CH 1-2) as one track" +
                      (request.AudioPairs is null ? ", detected from the wire." : ", pinned by the operator.")
                    : $"AUDIO recording {pairs} pairs (CH 1-{pairs * 2}) as {pairs} tracks" +
                      (request.AudioPairs is null ? ", detected from the wire." : ", pinned by the operator."),
                @event: "capture.audio.pairs",
                correlation: SessionId,
                detail: $"pairs {pairs}\nchannels 1-{pairs * 2}\n" +
                        $"chosen {(request.AudioPairs is null ? "detected" : "pinned")}");

            Report(pairs == 1
                ? "Capture: audio on channels 1-2."
                : $"Capture: audio on {pairs} pairs (channels 1-{pairs * 2}), one track each.");

            encoder = Encoder.Open(this, request, format, pairs, ct);
            _ffmpeg = encoder.Ffmpeg;
            _audioPipe = encoder.Pipe;

            int recordChannels = pairs * 2;

            // One recording's worth of frame buffers, used round and round. See FramePool.
            var pool = new FramePool(format.FrameBytes);

            using IDisposable poolIdle = MemoryGauges.Register("Capture", "frame buffers idle in the pool", () => pool.WaitingBytes);
            using IDisposable poolMade = MemoryGauges.Register("Capture", "frame buffers allocated this recording", () => pool.Made, "count");
            using IDisposable poolFault = MemoryGauges.Register("Capture", "frame buffers released twice (must be 0)", () => pool.OverReleased, "count");

            int silenceBytes = SampleRate / format.FrameRate * recordChannels * 2;
            var interleaved = new byte[silenceBytes * 4];

            // Preview tap. Two buffers used alternately, so the frame being handed to the UI
            // is never the one being written; converting every slot would cost a core for a
            // picture nobody is measuring.
            int previewWidth = UyvyPreview.OutputWidth(format.Width);
            int previewHeight = UyvyPreview.OutputHeight(format.Height);
            int previewEvery = UyvyPreview.ConvertEvery(format.FrameRate);
            var previewBuffers = new[]
            {
                UyvyPreview.CreateBuffer(format.Width, format.Height),
                UyvyPreview.CreateBuffer(format.Width, format.Height),
            };
            int previewNext = 0;

            long dropped = 0;
            long droppedSaid = 0;
            long droppedSaidAt = 0;

            // Midnight. A recording that runs on past it hands over to a folder of the new day,
            // without stopping: the receiver, the frame count and the delay line all carry on,
            // and only the encoder changes. See RollOver below.
            DateTime? dayStarted = !request.SingleFile && request.Names is { } rolledNames
                ? RecordingSequence.FolderStartedAt(rolledNames.Folder)
                : null;

            long? rollAt = dayStarted is { } ds ? RecordingSequence.FramesToNextDay(ds, format.FrameRate) : null;
            DateTime nextDay = dayStarted?.Date.AddDays(1) ?? DateTime.MaxValue;

            long frames = 0;
            int lockFailures = 0;
            bool warnedNoSlots = false;
            var started = Stopwatch.StartNew();
            var encoderWatch = new EncoderWatch(format.FrameRate);

            // A broken encoder - one that has exited, or stopped taking frames - is replaced without
            // stopping the recording, the way midnight replaces it: a new one started off this
            // thread into a folder of its own, named for the exact frame it takes over at, so Live
            // Edit places it to the frame. Only for a recording into per-recording folders.
            var recovery = new EncoderRecovery(
                canReplace: !request.SingleFile && request.Names is not null && dayStarted is not null,
                folderStart: dayStarted ?? DateTime.Now, frameRate: format.FrameRate);

            Report($"Capture: stream started on {input.Name}, waiting for slots...");

            // Frames off the receiver are the clock a frame limit is counted on. A wall-clock
            // stop would end the file a frame or two either side of where the operator asked,
            // and on an ingest that is the difference between catching the last word and not.
            while (!ct.IsCancellationRequested &&
                   (request.FrameLimit is not { } limit || frames < limit))
            {
                if (rollAt is { } at)
                {
                    // The new day's encoder is started ten seconds ahead and off this thread:
                    // starting ffmpeg takes long enough that doing it here, on the receiver's
                    // clock, would cost frames at exactly the moment the handover is meant to
                    // be seamless.
                    if (upcoming is null && frames >= at - format.FrameRate * 10L)
                    {
                        CaptureRequest forDay = request with
                        {
                            Names = RecordingSequence.Next(nextDay, request.NamePrefix),
                        };

                        upcoming = Task.Run(() => OpenForDay(forDay, format, pairs, ct));
                    }

                    if (frames >= at && upcoming is not null)
                    {
                        // Long since finished in practice. Waited on only if ffmpeg was slow to
                        // start, which costs a few frames here rather than the handover.
                        Encoder? next = upcoming.GetAwaiter().GetResult();
                        upcoming = null;

                        if (next is not null)
                        {
                            Encoder old = encoder;

                            encoder = next;
                            _ffmpeg = next.Ffmpeg;
                            _audioPipe = next.Pipe;

                            // Off this thread: closing it flushes its last segment, which can take
                            // a moment the receiver does not have.
                            _ = Task.Run(old.Finish);

                            // A new encoder: whatever was wrong with the old one went with it.
                            recovery.Replaced(nextDay, at);
                            encoderWatch = new EncoderWatch(format.FrameRate);
                            lock (_encoderErrors) _encoderErrors.Clear();

                            Report($"Capture: midnight - the recording carries on into folder " +
                                   $"{next.Names?.Folder}, at frame {frames} " +
                                   $"({new Timecode(frames, format.FrameRate)} in).");

                            try { Rolled?.Invoke(next.Names!.Value); }
                            catch { /* a subscriber that throws must not stop a recording */ }
                        }

                        rollAt = at + RecordingSequence.FramesToNextDay(nextDay, format.FrameRate);
                        nextDay = nextDay.AddDays(1);
                    }
                }

                // A broken encoder's replacement: started when the fault was seen (below), taken over
                // on the frame its folder is named for.
                if (upcoming is null && replacement is null &&
                    recovery.Plan(frames, rollAt, out DateTime newStart, out long takeOverAt))
                {
                    CaptureRequest forNew = request with { Names = RecordingSequence.Next(newStart, request.NamePrefix) };

                    ActivityLog.Shared.Warn(LogSource.Capture,
                        $"Capture: starting a new encoder, to take over at {new Timecode(takeOverAt, format.FrameRate)} " +
                        $"in folder {forNew.Names!.Value.Folder}. The recording and air carry on.",
                        @event: "capture.encoderreplacing", correlation: SessionId);

                    replacement = Task.Run(() => OpenForDay(forNew, format, pairs, ct, "a new encoder"));
                }

                if (replacement is { } pending && frames >= recovery.TakeOverAt)
                {
                    replacement = null;

                    if (!pending.IsCompleted)
                    {
                        // Not ready at the frame its folder is named for: taking over late would put
                        // everything it records early on Live Edit's ruler. Given up, and tried again
                        // with longer to start.
                        _ = pending.ContinueWith(t =>
                        {
                            if (!t.IsCompletedSuccessfully || t.Result is not { } late) return;
                            late.Finish();
                            late.RemoveIfEmpty(request.Paths);
                        }, TaskScheduler.Default);

                        recovery.TooSlow();
                    }
                    else if (pending.IsCompletedSuccessfully && pending.Result is { } fresh)
                    {
                        Encoder broken = encoder;

                        encoder = fresh;
                        _ffmpeg = fresh.Ffmpeg;
                        _audioPipe = fresh.Pipe;

                        // Off this thread, and given up on after a few seconds: it is broken.
                        _ = Task.Run(broken.Finish);

                        Timecode from = new(recovery.BrokeAt, format.FrameRate), to = new(frames, format.FrameRate);
                        recovery.Replaced(recovery.NewFolderStart, frames);
                        encoderWatch = new EncoderWatch(format.FrameRate);
                        lock (_encoderErrors) _encoderErrors.Clear();

                        ActivityLog.Shared.Ok(LogSource.Capture,
                            $"Capture: RECORDING AGAIN from {to}, into folder {fresh.Names?.Folder} - a new encoder took over. " +
                            $"Nothing from {from} to {to} is in the files; air and the delay were not affected.",
                            @event: "capture.encoderreplaced", correlation: SessionId,
                            detail: $"folder {fresh.Names?.Folder}\nmissing from frame {recovery.BrokeAt}\nrecording again at frame {frames}");
                        Message?.Invoke($"Capture: recording again from {to} - a new encoder took over.", false);

                        try { EncoderReplaced?.Invoke(fresh.Names!.Value); }
                        catch { /* a subscriber that throws must not stop a recording */ }
                    }
                    else
                    {
                        recovery.Failed();
                    }
                }

                if (!input.Lock())
                {
                    lockFailures++;

                    if (!warnedNoSlots && frames == 0 && started.Elapsed > TimeSpan.FromSeconds(3))
                    {
                        warnedNoSlots = true;
                        Fail($"Capture: no slots arriving from {input.Name} after {lockFailures} lock timeouts.");
                    }

                    continue;
                }

                FrameLease? picture = null;

                try
                {
                    // The frame and its audio, held until both are in hand: the tap wants
                    // them together, and they are only genuinely the same frame while this
                    // slot is locked.
                    byte[]? tapVideo = null;
                    int tapVideoBytes = 0;

                    if (input.Picture(out IntPtr buffer, out uint size))
                    {
                        int take = Math.Min(format.FrameBytes, (int)size);

                        // This loop's own claim on the buffer, given up when the slot is.
                        picture = pool.Rent(take);

                        byte[] copy = picture.Buffer;
                        Marshal.Copy(buffer, copy, 0, take);

                        // The same array goes to both consumers. Neither writes to it, so the
                        // delay line costs no second copy of a four-megabyte frame.
                        tapVideo = copy;
                        tapVideoBytes = take;

                        // Never block the slot loop: a stalled encoder must cost frames, not
                        // back up into the receiver and cause overruns.
                        //
                        // Counted, not just dropped. The audio for this slot is written only if
                        // this frame was - see the audio block below - because the two pipes
                        // carry no timestamps and their alignment is nothing more than how many
                        // of each were written.
                        bool taken = encoder.OfferVideo(picture);
                        if (!taken) dropped++;

                        EncoderState encoderState = encoderWatch.Note(taken);
                        if (encoderState == EncoderState.Stalled) recovery.Break(frames - EncoderWatch.StallSeconds * (long)format.FrameRate);

                        ReportEncoderState(encoderState, frames, format.FrameRate, recovery.CanReplace);

                        if (PreviewFrame is not null && size >= (uint)format.FrameBytes &&
                            frames % previewEvery == 0)
                        {
                            UyvyPreview.ToBgra(buffer, format.Width, previewBuffers[previewNext],
                                               previewWidth, previewHeight);

                            PreviewFrame.Invoke(previewBuffers[previewNext], previewWidth, previewHeight);
                            previewNext ^= 1;
                        }

                        frames++;
                        Interlocked.Exchange(ref _framesRecorded, frames);
                        if (frames == 1) Report("Capture: first frame received.");
                    }

                    // ffmpeg only opens the audio pipe once video has identified input 0.
                    bool pipeReady = encoder.PipeReady;

                    // Audio is extracted for whoever wants it. It used to be pulled only once
                    // ffmpeg had attached its pipe, which is fine for a recording that starts
                    // when the encoder is ready — but a delay line needs the audio that came
                    // with frame zero, and the encoder attaches a few frames in.
                    Action<CapturedFrame>? tap = Frame;
                    Action<SdiAudioReader>? listener = Audio;
                    byte[]? tapAudio = null;
                    int tapAudioBytes = 0;
                    bool audioReal = false;

                    if (pipeReady || tap is not null || listener is not null)
                    {
                        int samples = input.ReadAudio(audio);
                        int bytes = samples > 0 ? audio.Interleave(interleaved, recordChannels) : 0;
                        audioReal = bytes > 0;

                        // Meters and the speaker monitor read the de-interleaved channels
                        // directly, before anything is copied for the encoder — this is the
                        // only place the audio exists as separate channels, and both of them
                        // want it that way round.
                        if (listener is not null)
                        {
                            try { listener.Invoke(audio); }
                            catch { /* a meter that throws must not stop a recording */ }
                        }

                        // A frame's worth of audio goes out even when the slot carried none —
                        // black during a cue has no embedded audio, and a muxer starved on one
                        // input stops draining the other, which deadlocks the whole capture.
                        // Silence keeps the two inputs advancing together, and a transmitter
                        // needs continuous audio for the same reason.
                        if (bytes <= 0)
                        {
                            bytes = silenceBytes;
                            Array.Clear(interleaved, 0, bytes);
                        }

                        var chunk = new byte[bytes];
                        Buffer.BlockCopy(interleaved, 0, chunk, 0, bytes);

                        // As much audio as there is video, and no more.
                        //
                        // Normally one chunk: this slot's picture went to the encoder, so its
                        // sound follows. None when the picture was dropped - a frame of sound
                        // with no picture behind it is exactly what walks lip sync, 40 ms at a
                        // time, and over an hour of a busy encoder that is seconds. More than one
                        // only when a previous slot's audio could not be queued, which this then
                        // pays back.
                        if (pipeReady) encoder.OfferAudio(chunk);

                        tapAudio = chunk;
                        tapAudioBytes = bytes;
                    }

                    // Last, with both halves of the frame in hand. The handler must not block:
                    // this is the receiver's clock.
                    if (tap is not null && tapVideo is not null)
                    {
                        try
                        {
                            tap.Invoke(new CapturedFrame(tapVideo, tapVideoBytes,
                                                         tapAudio, tapAudioBytes, audioReal,
                                                         frames - 1, picture, recordChannels));
                        }
                        catch
                        {
                            // A subscriber that throws must not take the recording down with it.
                        }
                    }
                }
                finally
                {
                    input.Unlock();

                    // Whoever queued the frame holds it now. With nobody left, it is the next frame's.
                    picture?.Release();
                }

                // Once a second, the counts go where the monitoring page reads them: what came
                // off the receiver, and what did not make it to the encoder or the ring.
                if (frames % format.FrameRate == 0)
                {
                    PipelineState.Shared.SetRecorded(frames, dropped, _delayDrops?.Invoke() ?? 0);

                    // An encoder that has exited takes both files with it, and the loop would
                    // otherwise carry on dropping every frame until somebody pressed Stop - ten
                    // minutes of nothing recorded, said only at the end. Stopped here instead,
                    // so the operator hears about it within a second and can record again.
                    bool exited;
                    try { exited = encoder.Ffmpeg.HasExited; } catch (InvalidOperationException) { exited = false; }

                    if (exited && recovery.CanReplace)
                    {
                        // Replaced rather than stopped: see EncoderRecovery. Said once, when it is first seen.
                        if (!recovery.Broken)
                        {
                            string? reason;
                            lock (_encoderErrors) reason = _encoderErrors.LastOrDefault();

                            ActivityLog.Shared.Error(LogSource.Capture,
                                $"Capture: the encoder stopped at {new Timecode(frames, format.FrameRate)}" +
                                (reason is null ? "" : $" ({reason})") +
                                " - a new one is being started, and the recording carries on. Air is not affected.",
                                @event: "capture.encoderstopped", correlation: SessionId);
                            Message?.Invoke("Capture: the encoder stopped - starting a new one.", true);
                        }

                        recovery.Break(frames);
                    }
                    else if (exited)
                    {
                        Fail($"Capture: the encoder stopped at frame {frames} " +
                             $"({new Timecode(frames, format.FrameRate)}) - nothing after that point was " +
                             "recorded, so the recording has been stopped. The reason follows.");
                        break;
                    }
                }

                // A drop is said the moment it happens, not thirty seconds later in a count. At
                // most one line every five seconds, so a disk that is falling over does not
                // fill the record with the news that it is still falling over.
                if (dropped > droppedSaid && Environment.TickCount64 - droppedSaidAt > 5000)
                {
                    // Marked on the timeline as well as written down. A log line answers "did we
                    // lose anything"; a mark answers "where", which is the question asked when
                    // somebody is looking at the material either side of it.
                    DropMarks.Shared.Add(DateTime.Now, (int)(dropped - droppedSaid), DropKind.Capture);

                    // The alignment is said alongside the drops, because "frames were lost" and
                    // "the recording is out of sync" are two different questions and the second
                    // is the one that matters when watching it back. Dropping a frame costs a
                    // moment of picture; it no longer costs lip sync, and the figure proves it.
                    long imbalance = CaptureSync.Imbalance(encoder.VideoIn, encoder.AudioIn);

                    ActivityLog.Shared.Warn(LogSource.Capture,
                        $"DROP  {dropped - droppedSaid} frame(s) not encoded at frame {frames} " +
                        $"({new Timecode(frames, format.FrameRate)}) - the encoder could not keep up " +
                        $"({dropped} dropped so far). " +
                        (imbalance == 0
                            ? "Picture and sound are still in step - the audio for a dropped frame " +
                              "is dropped with it."
                            : $"Sound is {imbalance} frame(s) " +
                              $"({CaptureSync.DriftMs(encoder.VideoIn, encoder.AudioIn, format.FrameRate):F0} ms) " +
                              "out of step with picture."),
                        @event: "capture.dropped", correlation: SessionId,
                        detail: $"frame {frames}\ndropped now {dropped - droppedSaid}\n" +
                                $"dropped total {dropped}\nvideo frames encoded {encoder.VideoIn}\n" +
                                $"audio frames encoded {encoder.AudioIn}\nimbalance {imbalance}");

                    droppedSaid = dropped;
                    droppedSaidAt = Environment.TickCount64;
                }

                // The frame count is the recorder's own, so this is exact: the frames actually
                // taken off the receiver, not an elapsed time. Dropped ones are said separately.
                if (frames > 0 && frames % (format.FrameRate * 30) == 0)
                {
                    Report($"REC   {request.NamePrefix} - {new Timecode(frames, format.FrameRate)} " +
                           $"({frames} frames{(dropped > 0 ? $", {dropped} dropped" : "")})");

                    // Off this thread: asking a drive a question is not something to do on the
                    // receiver's clock.
                    StorePaths store = request.Paths;
                    _ = Task.Run(() => CheckDisk(store, encoderWatch));
                }
            }

            framesTaken = frames;
            reachedLimit = request.FrameLimit is { } wanted && frames >= wanted;

            encoder.Drain();
            string tally = dropped > 0 ? frames + " frames, " + dropped + " dropped" : frames + " frames";

            // The closing word on sync, said whether or not anything was dropped. "in step" after
            // a recording is the sentence somebody wants before they trust the file, and a line
            // that only appeared when something was wrong could not be told from the check not
            // running at all.
            long finalImbalance = CaptureSync.Imbalance(encoder.VideoIn, encoder.AudioIn);

            Report($"Capture: stopped after {new Timecode(frames, format.FrameRate)} ({tally}). " +
                   $"{encoder.VideoIn} video and {encoder.AudioIn} audio frames encoded - " +
                   (finalImbalance == 0
                       ? "picture and sound in step."
                       : $"OUT OF STEP by {finalImbalance} frame(s) " +
                         $"({CaptureSync.DriftMs(encoder.VideoIn, encoder.AudioIn, format.FrameRate):F0} ms)."));

            lock (_encoderErrors)
                foreach (string e in _encoderErrors.Take(5)) Fail("Capture encoder: " + e);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // Torn down mid-write; nothing to report.
            _ = ex;
        }
        catch (Exception ex)
        {
            Fail($"Capture failed: {ex.Message}");
        }
        finally
        {
            encoder?.Finish();

            // A replacement still starting when the recording ended: closed, and its empty folders taken away.
            if (replacement is { } spare)
            {
                StorePaths store = request.Paths;

                _ = spare.ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || t.Result is not { } unused) return;
                    unused.Finish();
                    unused.RemoveIfEmpty(store);
                }, TaskScheduler.Default);
            }

            // A next day's encoder that was started but never handed a frame - the recording
            // stopped in the last seconds before midnight. Closed, and its empty folders taken
            // away, so the store does not grow a day that holds nothing.
            if (upcoming is not null)
            {
                try { upcoming.Wait(TimeSpan.FromSeconds(5)); } catch { }

                if (upcoming.IsCompletedSuccessfully && upcoming.Result is { } unused)
                {
                    unused.Finish();
                    unused.RemoveIfEmpty(request.Paths);
                }
                else if (!upcoming.IsCompleted)
                {
                    // Still opening after five seconds. Closed whenever it does open, or its
                    // ffmpeg would sit waiting on its input until the application went.
                    StorePaths store = request.Paths;

                    _ = upcoming.ContinueWith(t =>
                    {
                        if (!t.IsCompletedSuccessfully || t.Result is not { } late) return;

                        late.Finish();
                        late.RemoveIfEmpty(store);
                    }, TaskScheduler.Default);
                }
            }

            input?.Dispose();

            _ffmpeg = null;
            _audioPipe = null;

            audio?.Dispose();

            // Nothing is being written any more, so nothing may claim a pair is in a file.
            Volatile.Write(ref _pairsRecording, 0);

            // Last, and only once the encoder has exited: by here the containers are closed,
            // so a caller may measure the files it was promised.
            try
            {
                Finished?.Invoke(new CaptureResult(
                    Request: request,
                    Frames: framesTaken,
                    ReachedFrameLimit: reachedLimit,
                    Format: recordedFormat,
                    Error: LastError,
                    SessionId: SessionId));
            }
            catch
            {
                // A subscriber that throws must not take the capture thread down with it.
            }
        }
    }

    /// <summary>
    /// Keeps a caller-supplied name to what a filename can hold. An operator's title is
    /// free text, and ffmpeg is handed the result as a path.
    /// </summary>
    public static string SanitisePrefix(string namePrefix)
    {
        var clean = new string((namePrefix ?? "")
            .Trim()
            .Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == '%' ? '_' : c)
            .ToArray());

        return clean.Length == 0 ? RecordingSequence.DefaultPrefix : clean[..Math.Min(clean.Length, 60)];
    }

    private readonly List<string> _encoderErrors = new();

    /// <summary>
    /// Says that the encoder has stopped taking frames, and that it has started again.
    ///
    /// Not a <see cref="Fail"/>, and the recording is not stopped. The loop this runs in also
    /// feeds the delay line, so stopping here would take whatever is on air off it a delay later,
    /// because of a fault in the files. The operator is told, and decides.
    /// </summary>
    private void ReportEncoderState(EncoderState state, long frame, int frameRate, bool replacing)
    {
        if (state == EncoderState.Running) return;

        Timecode at = new(frame, frameRate);

        if (state == EncoderState.Recovered)
        {
            ActivityLog.Shared.Warn(LogSource.Capture,
                $"Capture: the encoder is taking frames again at {at}. Nothing between the stall and here was recorded.",
                @event: "capture.encoderrecovered", correlation: SessionId);
            Message?.Invoke($"Capture: the encoder is taking frames again at {at}.", true);
            return;
        }

        string? reason;
        lock (_encoderErrors) reason = _encoderErrors.LastOrDefault();

        string text = $"Capture: NOT RECORDING - the encoder has taken no frames for " +
                      $"{EncoderWatch.StallSeconds} s, at {at}. " +
                      (reason is null ? "It gave no reason. " : $"It said: {reason} ") +
                      (replacing
                          ? "A new encoder is being started; the recording and air carry on. If it happens again, check the disk and the memory."
                          : "Anything on air carries on. Check the disk, then stop and record again.");

        ActivityLog.Shared.Error(LogSource.Capture, text, @event: "capture.encoderstalled", correlation: SessionId);
        Message?.Invoke(text, true);
    }

    /// <summary>
    /// Warns while there is still time to act. A full disk is the one thing that has ended a
    /// recording on this plant: ffmpeg stays alive with its output dead, and takes no more frames.
    /// </summary>
    private void CheckDisk(StorePaths store, EncoderWatch watch)
    {
        // Both drives when the masters and the proxies are on different ones: whichever has
        // less room left is the one that will stop the recording.
        long free = long.MaxValue;
        string folder = store.High;

        foreach (string candidate in store.All)
        {
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(candidate));
                if (string.IsNullOrEmpty(root)) continue;

                long left = new DriveInfo(root).AvailableFreeSpace;
                if (left < free) { free = left; folder = candidate; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        if (free == long.MaxValue) return;

        if (!watch.NoteDiskSpace(free)) return;

        string text = $"Capture: only {free / (1L << 30)} GB is free where this recording is going ({folder}). " +
                      "It will stop writing when the disk is full.";

        ActivityLog.Shared.Warn(LogSource.Capture, text, @event: "capture.lowdisk", correlation: SessionId);
        Message?.Invoke(text, true);
    }

    /// <summary>
    /// The encoder for the next day's folder, started ahead of midnight. Null when it could not
    /// be: the recording then carries on in the old day's folder rather than stopping, and says so.
    /// </summary>
    private Encoder? OpenForDay(CaptureRequest request, CaptureFormat format, int pairs, CancellationToken ct,
                                string what = "the new day's folder")
    {
        try
        {
            // The segment muxer does not create directories - see the same step in Run.
            foreach (RecordingOutput output in RecordingProfile.Outputs)
                Directory.CreateDirectory(
                    Path.Combine(request.Paths.For(output), request.Names!.Value.Folder));

            return Encoder.Open(this, request, format, pairs, ct);
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Warn(LogSource.Capture,
                $"Capture: could not start {what} in folder {request.Names?.Folder} ({ex.Message}). " +
                "The recording carries on in the folder it is in.",
                @event: "capture.rollfailed", correlation: SessionId);
            return null;
        }
    }

    /// <summary>
    /// One ffmpeg and the two pipes into it: what a recording writes its files through.
    ///
    /// A recording has one of these at a time, except across midnight, when the next day's is
    /// started a few seconds early and the frames simply start going to it. That is why it is an
    /// object rather than a handful of locals: the receiver loop has to be able to swap it.
    ///
    /// Video and audio are written by separate threads. A frame is far larger than a pipe
    /// buffer, so a video write blocks until ffmpeg drains it — and ffmpeg will not drain more
    /// video until it has the matching audio to interleave. Writing both from one thread
    /// deadlocks after a handful of frames.
    /// </summary>
    private sealed class Encoder
    {
        private readonly SdiCapture _owner;
        private readonly Task _connect;
        private readonly BlockingCollection<FrameLease> _video = new(VideoQueueDepth);
        private readonly BlockingCollection<byte[]> _audio = new(AudioQueueDepth);
        private readonly Thread _videoWriter;
        private readonly Thread _audioWriter;
        private bool _pipeReady;
        private int _finished;

        public Process Ffmpeg { get; }
        public NamedPipeServerStream Pipe { get; }
        public RecordingNames? Names { get; }

        /// <summary>
        /// Frames of each actually handed to this encoder. These two numbers are its files' lip
        /// sync: the pipes carry no timestamps, so ffmpeg takes one video frame and one frame's
        /// worth of samples to be the same length of time, and nothing else aligns them. They
        /// must come out equal.
        /// </summary>
        public long VideoIn { get; private set; }
        public long AudioIn { get; private set; }

        private Encoder(SdiCapture owner, Process ffmpeg, NamedPipeServerStream pipe,
                        RecordingNames? names, CancellationToken ct)
        {
            _owner = owner;
            Ffmpeg = ffmpeg;
            Pipe = pipe;
            Names = names;
            _connect = pipe.WaitForConnectionAsync(ct);

            Stream videoOut = ffmpeg.StandardInput.BaseStream;

            _videoWriter = new Thread(() =>
            {
                try
                {
                    foreach (FrameLease frame in _video.GetConsumingEnumerable())
                    {
                        // Released whether or not the write went through: a pipe that has gone
                        // must not keep the frame.
                        try { videoOut.Write(frame.Buffer, 0, frame.Buffer.Length); }
                        finally { frame.Release(); }
                    }
                }
                catch { /* torn down */ }
                finally { try { videoOut.Close(); } catch { } }
            })
            { IsBackground = true, Name = "capture video writer" };

            _audioWriter = new Thread(() =>
            {
                try { foreach (byte[] b in _audio.GetConsumingEnumerable()) pipe.Write(b, 0, b.Length); }
                catch { /* torn down */ }
                finally { try { pipe.Dispose(); } catch { } }
            })
            { IsBackground = true, Name = "capture audio writer" };

            _videoWriter.Start();
            _audioWriter.Start();
        }

        public static Encoder Open(SdiCapture owner, CaptureRequest request, CaptureFormat format,
                                   int pairs, CancellationToken ct)
        {
            string pipeName = $"edlcap_{Environment.ProcessId}_{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1,
                                                 PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            try
            {
                Process ffmpeg = owner.StartEncoder(request, pipeName, format, pairs);
                return new Encoder(owner, ffmpeg, pipe, request.SingleFile ? null : request.Names, ct);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        /// <summary>True once ffmpeg has opened the audio pipe, which it does only after video has identified input 0.</summary>
        public bool PipeReady
        {
            get
            {
                if (!_pipeReady && _connect.IsCompleted)
                {
                    _pipeReady = true;
                    _owner.Report("Capture: encoder attached to the audio pipe.");
                }

                return _pipeReady;
            }
        }

        /// <summary>
        /// One frame of picture, if there is room for it. Never blocks: a stalled encoder must
        /// cost frames, not back up into the receiver and cause overruns.
        /// </summary>
        public bool OfferVideo(FrameLease frame)
        {
            // The queue's claim, taken before the writer can see the frame and given straight
            // back if there was no room for it.
            frame.Retain();

            bool taken;

            try { taken = _video.TryAdd(frame); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { taken = false; }

            if (!taken)
            {
                frame.Release();
                return false;
            }

            VideoIn++;
            return true;
        }

        /// <summary>
        /// As much audio as there is video, and no more.
        ///
        /// Normally one chunk: this slot's picture went to the encoder, so its sound follows.
        /// None when the picture was dropped - a frame of sound with no picture behind it is
        /// exactly what walks lip sync, 40 ms at a time, and over an hour of a busy encoder that
        /// is seconds. More than one only when a previous slot's audio could not be queued, which
        /// this then pays back - with the same bytes each time, because what matters is that the
        /// streams stay the same length, and a repeated frame of sound is a far smaller fault
        /// than a permanent offset.
        /// </summary>
        public void OfferAudio(byte[] chunk)
        {
            int due = CaptureSync.AudioChunksDue(VideoIn, AudioIn);

            for (int i = 0; i < due; i++)
            {
                if (!_audio.TryAdd(i == 0 ? chunk : (byte[])chunk.Clone())) break;

                AudioIn++;
            }
        }

        /// <summary>No more frames: lets the writers empty their queues into ffmpeg and stop.</summary>
        public void Drain()
        {
            try { _video.CompleteAdding(); } catch (ObjectDisposedException) { }
            try { _audio.CompleteAdding(); } catch (ObjectDisposedException) { }

            _videoWriter.Join(TimeSpan.FromSeconds(5));
            _audioWriter.Join(TimeSpan.FromSeconds(5));
        }

        /// <summary>
        /// Closes it down: drains, closes both inputs so ffmpeg finalises its files, and waits for
        /// it to exit. Safe to call twice, and from any thread.
        /// </summary>
        public void Finish()
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;

            Drain();

            try { Ffmpeg.StandardInput.BaseStream.Close(); } catch { }
            try { Pipe.Dispose(); } catch { }
            try { if (!Ffmpeg.HasExited) Ffmpeg.WaitForExit(5000); } catch { }
            try { if (!Ffmpeg.HasExited) Ffmpeg.Kill(true); } catch { }
            Ffmpeg.Dispose();

            _video.Dispose();
            _audio.Dispose();
        }

        /// <summary>Takes away this encoder's folders if it never wrote anything into them.</summary>
        public void RemoveIfEmpty(StorePaths store)
        {
            if (Names is not { } names) return;

            foreach (RecordingOutput output in RecordingProfile.Outputs)
            {
                string dir = Path.Combine(store.For(output), names.Folder);

                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// Settles what encodes the proxy, once a recording, so a card that cannot do it costs the
    /// proxy its GPU rather than costing the recording its files.
    /// </summary>
    private CaptureRequest ChooseProxyEncoder(CaptureRequest request, CaptureFormat format)
    {
        if (!request.Profile.GpuProxy)
        {
            Report("Capture: proxy on the CPU, as chosen.");
            return request;
        }

        ProxyEncoder? encoder = GpuEncoder.Choose(request.FfmpegPath, format, request.Profile.ProxyBitrateKbps,
                                                  out string account);

        Report(encoder is null
            ? $"Capture: proxy on the CPU - {account}"
            : $"Capture: proxy on the video card, {encoder.Label} - {account}");

        return request with { Profile = request.Profile with { GpuEncoder = encoder } };
    }

    private Process StartEncoder(CaptureRequest request, string pipeName, CaptureFormat format, int audioPairs)
    {
        var info = new ProcessStartInfo(request.FfmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // The command itself is the profile's to compose: the deck offers those choices and
        // the EDL records with whatever they were left on.
        foreach (string a in request.Profile.EncoderArguments(
                     format, pipeName, request.Folder, request.NamePrefix, SampleRate,
                     request.SingleFile, request.StartTimecode, request.ExtraAudio, audioPairs,
                     request.SingleFile ? null : request.Names, request.Paths))
            info.ArgumentList.Add(a);

        Process ff = Process.Start(info) ?? throw new InvalidOperationException("Could not start ffmpeg for capture.");

        MemoryGauges.NameChild(ff.Id, "capture encoder");

        // Kept, not discarded: a silent encoder failure is otherwise indistinguishable from
        // a working recording that happens to produce an empty file.
        ff.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_encoderErrors) { if (_encoderErrors.Count < 20) _encoderErrors.Add(e.Data.Trim()); }
        };
        ff.BeginErrorReadLine();
        return ff;
    }

    // Narration goes two places: to whoever owns this recorder, as it always has, and to the
    // application record. The window still decides what to put on screen; the record keeps it
    // whether a window is open or not, which is the half that was missing.
    private void Report(string text)
    {
        ActivityLog.Shared.Info(LogSource.Capture, text, correlation: SessionId);
        Message?.Invoke(text, false);
    }

    /// <summary>For the input to speak through: on screen, and in the record if it is a problem.</summary>
    private void Say(string text, bool problem) => Message?.Invoke(text, problem);

    private void Fail(string text)
    {
        LastError = text;
        ActivityLog.Shared.Error(LogSource.Capture, text, correlation: SessionId);
        Message?.Invoke(text, true);
    }

    public void Dispose() => Stop();
}

/// <summary>
/// How a recording ended. Raised on the capture thread once ffmpeg has finalised its
/// files, so a handler must not call <see cref="SdiCapture.Stop"/> — that thread is the
/// one Stop waits for.
/// </summary>
/// <param name="ReachedFrameLimit">
/// True when the recording ran the whole length it was asked for. False means it was
/// stopped early or failed, which for a scheduled ingest is a short clip, not a good one.
/// </param>
public sealed record CaptureResult(
    CaptureRequest Request,
    long Frames,
    bool ReachedFrameLimit,
    CaptureFormat? Format,
    string? Error,
    string SessionId = "")
{
    public bool Succeeded => Error is null && Frames > 0;
}

/// <summary>
/// One frame off the receiver, with the audio that arrived in the same slot.
///
/// Video and audio are picked up inside a single lock on the slot, so the two genuinely
/// belong to each other - which is the whole reason a delay line can be fed from here rather
/// than by pairing up two streams after the fact.
/// </summary>
/// <param name="AudioReal">
/// False when the slot carried no embedded audio and silence was substituted. The silence is
/// sent either way, because a transmitter needs continuous audio, but the distinction is
/// worth reporting rather than quietly transmitting nothing.
/// </param>
/// <param name="AudioChannels">
/// Channels interleaved in <paramref name="Audio"/>: two for every pair the recording takes. Zero is not
/// said, and read as two.
/// </param>
public readonly record struct CapturedFrame(
    byte[] Video, int VideoBytes,
    byte[]? Audio, int AudioBytes, bool AudioReal,
    long Sequence,
    FrameLease? Lease = null,
    int AudioChannels = 0)
{
    /// <summary>
    /// Takes a claim on the picture, so it stays this frame's after the handler returns. Matched
    /// by one <see cref="Release"/>. Nothing to do for a frame that owns its array outright.
    /// </summary>
    public void Retain() => Lease?.Retain();

    /// <summary>Gives up a claim taken with <see cref="Retain"/>.</summary>
    public void Release() => Lease?.Release();
}

/// <summary>
/// Raster and rate of whatever the RX is locked to, plus the SDI standard it came from.
///
/// <see cref="Standard"/> is kept because raster and rate alone do not identify a format:
/// 1080i50 and 1080p25 are both 1920x1080 counted at 25, and anything deciding whether a
/// frame may be transmitted has to be able to tell them apart. Losing that distinction is
/// how interlaced fields end up going out as progressive.
/// </summary>
public sealed record CaptureFormat(string Name, int Width, int Height, int FrameRate, uint Standard = uint.MaxValue)
{
    /// <summary>Used when the format did not come from the SDK's standard table.</summary>
    public const uint UnknownStandard = uint.MaxValue;

    public int FrameBytes => Width * Height * 2;

    /// <summary>True for the two standards the SDK reports as interlaced.</summary>
    public bool IsInterlaced => Standard is 2 or 3;

    /// <summary>VHD_VIDEOSTANDARD values, from VideoMasterHD_Sdi.h.</summary>
    public static CaptureFormat FromStandard(uint std, int fallbackRate) => std switch
    {
        0 => new("1080p25", 1920, 1080, 25, std),
        1 => new("1080p30", 1920, 1080, 30, std),
        2 => new("1080i50", 1920, 1080, 25, std),
        3 => new("1080i60", 1920, 1080, 30, std),
        4 => new("720p50", 1280, 720, 50, std),
        5 => new("720p60", 1280, 720, 60, std),
        6 => new("PAL", 720, 576, 25, std),
        7 => new("NTSC", 720, 486, 30, std),
        8 => new("1080p24", 1920, 1080, 24, std),
        9 => new("1080p60", 1920, 1080, 60, std),
        10 => new("1080p50", 1920, 1080, 50, std),
        _ => new($"standard {std}", 1920, 1080, fallbackRate, std),
    };

    /// <summary>
    /// What an IP stream is made into: 1080 progressive at the rate the deck is set to, the same
    /// standard a receiver would report, so the delay and the transmitter take it as they would a
    /// card's. Rates with no 1080p standard come in at 25.
    /// </summary>
    public static CaptureFormat ForIp(int frameRate) => frameRate switch
    {
        24 => FromStandard(8, 24),
        30 => FromStandard(1, 30),
        50 => FromStandard(10, 50),
        60 => FromStandard(9, 60),
        _ => FromStandard(0, 25),
    };
}
