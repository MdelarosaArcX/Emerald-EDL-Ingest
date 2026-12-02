using Emerald.Core;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Emerald.Video;

/// <summary>
/// An IP stream to record instead of the card's receiver.
///
/// <paramref name="Url"/> is anything ffmpeg can read live: <c>rtsp://</c>, <c>srt://</c>,
/// <c>rtmp://</c>, an <c>https://…m3u8</c> playlist - or a Twitch channel (<c>twitch.tv/name</c>
/// or <c>twitch:name</c>), which is turned into a playlist by streamlink because Twitch's own
/// address needs a token ffmpeg cannot get.
/// </summary>
public sealed record IpSource(string Url, string? StreamlinkPath = null)
{
    public bool IsTwitch =>
        Url.Contains("twitch.tv", StringComparison.OrdinalIgnoreCase) ||
        Url.StartsWith("twitch:", StringComparison.OrdinalIgnoreCase);

    /// <summary>The channel's page, for streamlink.</summary>
    public string TwitchPage
    {
        get
        {
            string u = Url.Trim();
            if (u.StartsWith("twitch:", StringComparison.OrdinalIgnoreCase))
                return "https://www.twitch.tv/" + u[7..].Trim().TrimStart('/');

            return u.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? u : "https://" + u;
        }
    }

    /// <summary>
    /// The address as it may be written down: scheme, host and the first part of the path. A stream
    /// key, a password or a passphrase is usually in the rest, and the record is not the place for it.
    /// </summary>
    public string Shown => Mask(Url);

    /// <summary>The address ffmpeg is given: the URL itself, or a Twitch channel's playlist from streamlink.</summary>
    public string? Resolve(out string? why)
    {
        why = null;
        if (!IsTwitch) return Url.Trim();

        string streamlink = string.IsNullOrWhiteSpace(StreamlinkPath) ? "streamlink" : StreamlinkPath!;

        try
        {
            var info = new ProcessStartInfo(streamlink)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("--stream-url");
            info.ArgumentList.Add(TwitchPage);
            info.ArgumentList.Add("best");

            using Process p = Process.Start(info)!;
            Task<string> output = p.StandardOutput.ReadToEndAsync();
            Task<string> errors = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(20_000))
            {
                try { p.Kill(); } catch { }
                why = "streamlink did not answer for the Twitch channel in 20 s.";
                return null;
            }

            string link = output.Result.Trim().Split('\n').FirstOrDefault(l => l.StartsWith("http"))?.Trim() ?? "";
            if (link.Length > 0) return link;

            string said = (output.Result + " " + errors.Result).Trim();
            why = $"streamlink found no stream for {TwitchPage}" + (said.Length > 0 ? $": {(said.Length > 160 ? said[..160] + "…" : said)}" : " - is the channel live?");
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            why = "a Twitch channel needs streamlink, which is not installed (free, streamlink.github.io) - " +
                  "or set its path in the settings.";
            return null;
        }
    }

    public static string Mask(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "-";

        string u = url.Trim();
        if (u.StartsWith("twitch:", StringComparison.OrdinalIgnoreCase)) return u;

        if (!Uri.TryCreate(u, UriKind.Absolute, out Uri? uri))
            return u.Length > 24 ? u[..24] + "…" : u;

        string port = uri.IsDefaultPort || uri.Port < 0 ? "" : ":" + uri.Port;
        string[] parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string path = parts.Length == 0 ? "" : "/" + parts[0] + (parts.Length > 1 || uri.Query.Length > 0 ? "/…" : "");

        return $"{uri.Scheme}://{uri.Host}{port}{path}";
    }
}

/// <summary>The ffmpeg that reads an IP stream for the recorder and for the deck's preview.</summary>
public static class IpReaderCommand
{
    /// <summary>The most audio tracks read from a stream: the eight pairs a recording can hold.</summary>
    public const int MaxTracks = SdiAudioReader.MaxPairs;

    /// <summary>
    /// For the deck's preview before recording: a small BGRA picture at a few frames a second on
    /// stdout - only enough to see that the stream is there and what is on it - and every one of
    /// <paramref name="tracks"/> audio tracks as a stereo pair on the pipe, for the meters.
    /// </summary>
    public static IReadOnlyList<string> PreviewArguments(string url, int width, int height, int fps, string pipeName, int tracks)
    {
        var a = Input(url, "+discardcorrupt+nobuffer");

        string video = $"scale={width}:{height}:force_original_aspect_ratio=decrease," +
                       $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:black,fps={fps},format=bgra";

        Outputs(a, video, pipeName, tracks, tracks, resync: false);
        return a;
    }

    /// <summary>
    /// Reads <paramref name="url"/> and gives raw UYVY at <paramref name="format"/> on stdout, and its
    /// sound on the named pipe: the first <paramref name="tracks"/> audio tracks of the stream, each
    /// as a stereo pair in order, padded with silent pairs to <paramref name="pairs"/>. No sound at
    /// all when <paramref name="pairs"/> is 0.
    ///
    /// The picture is fitted inside the raster with black either side (a phone held upright stays
    /// upright), deinterlaced only where it is interlaced, and made exactly the deck's rate. Both
    /// halves are counted from the same zero: the frame rate filter starts at 0 and the sound is
    /// padded from 0, so frame n and sound chunk n are the same moment.
    ///
    /// A stream carrying several languages - an encoder with a track for each - is recorded with
    /// all of them, a pair each, as a feed with several pairs on the card would be. The number of
    /// pairs is fixed for a recording; a stream that comes back with fewer tracks after a drop is
    /// padded with silence, and one with more has the extra left out.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string url, CaptureFormat format, string pipeName, int tracks, int pairs)
    {
        // A second of looking at the stream before reading it, not ffmpeg's five: that is how long
        // every connection, and every reconnection after a drop, shows black.
        var a = Input(url, "+discardcorrupt");

        int w = format.Width, h = format.Height;
        string video = $"bwdif=mode=send_frame:deint=interlaced," +
                       $"scale={w}:{h}:force_original_aspect_ratio=decrease," +
                       $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:black,setsar=1," +
                       $"fps=fps={format.FrameRate}:start_time=0,format=uyvy422";

        Outputs(a, video, pipeName, tracks, pairs, resync: true);
        return a;
    }

    private static List<string> Input(string url, string flags)
    {
        var a = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error", "-y" };

        string lower = url.Trim().ToLowerInvariant();

        // A playlist is read as fast as it downloads; at its own pace, it is live.
        if (lower.StartsWith("http")) a.Add("-re");
        if (lower.StartsWith("rtsp")) a.AddRange(["-rtsp_transport", "tcp"]);

        a.AddRange(["-fflags", flags, "-analyzeduration", "1000000", "-probesize", "1000000", "-i", url.Trim()]);
        return a;
    }

    /// <summary>
    /// The picture to stdout and the sound to the pipe, through one filter graph: each track made
    /// 48 kHz 16-bit stereo (a mono track on both sides), silent pairs after them, and all of them
    /// merged into one run of interleaved channels - CH 1-2 the first track, CH 3-4 the second.
    /// </summary>
    private static void Outputs(List<string> a, string video, string pipeName, int tracks, int pairs, bool resync)
    {
        pairs = Math.Clamp(pairs, 0, MaxTracks);
        tracks = Math.Clamp(tracks, 0, pairs);

        a.AddRange(["-map", "0:v:0", "-vf", video, "-f", "rawvideo", "pipe:1"]);

        // Each track to a pipe of its own, made stereo (a mono track on both sides). Not merged here:
        // a merge waits on the slowest track and the picture waited with it - see TrackMerger.
        string sync = resync ? "aresample=48000:async=1:first_pts=0," : "aresample=48000,";

        for (int t = 0; t < tracks; t++)
            a.AddRange(["-map", $"0:a:{t}", "-af", $"{sync}aformat=sample_fmts=s16:sample_rates=48000:channel_layouts=stereo",
                        "-c:a", "pcm_s16le", "-flush_packets", "1", "-f", "s16le", PipeFor(pipeName, t)]);
    }

    /// <summary>Where track <paramref name="track"/>'s sound comes out: a pipe of its own.</summary>
    public static string PipeFor(string pipeName, int track) => $@"\\.\pipe\{TrackPipe(pipeName, track)}";

    /// <summary>The name of track <paramref name="track"/>'s pipe, for the server end.</summary>
    public static string TrackPipe(string pipeName, int track) => $"{pipeName}_{track}";

    /// <summary>
    /// How many audio tracks the stream at <paramref name="url"/> carries, from ffmpeg's own account
    /// of it, or null when it could not be opened in time. Read before each connection, because the
    /// sound pipe has to know how many pairs it carries before anything flows.
    /// </summary>
    public static int? CountAudioTracks(string ffmpeg, string url, TimeSpan wait, CancellationToken ct = default)
    {
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // Opened and described, nothing written: ffmpeg says what is in it and stops. At its ordinary
        // level of talk - the list of streams is not an error, and at "error" it is not said at all.
        foreach (string arg in Input(url, "+discardcorrupt")) info.ArgumentList.Add(arg == "error" ? "info" : arg);

        try
        {
            using var p = System.Diagnostics.Process.Start(info)!;
            Task<string> said = p.StandardError.ReadToEndAsync();

            using CancellationTokenRegistration stop = ct.Register(() => { try { p.Kill(); } catch { } });

            if (!p.WaitForExit((int)wait.TotalMilliseconds))
            {
                try { p.Kill(); } catch { }
                return null;
            }

            return AudioTracksIn(said.Result);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The audio streams ffmpeg listed for input 0, or null when it listed none of any kind.</summary>
    public static int? AudioTracksIn(string ffmpegSaid)
    {
        int audio = 0, any = 0;

        foreach (string line in ffmpegSaid.Split('\n'))
        {
            string l = line.Trim();
            if (!l.StartsWith("Stream #0:", StringComparison.Ordinal)) continue;

            any++;
            if (l.Contains(": Audio:", StringComparison.Ordinal)) audio++;
        }

        return any == 0 ? null : audio;
    }
}

/// <summary>
/// An IP stream in the receiver's place. An ffmpeg child reads it; <see cref="FrameRegulator"/>
/// evens it out; <see cref="FrameClock"/> gives the frames out one per frame time, as the card's
/// slots would. A stream that stops shows its last picture for a second and then black, and is
/// reconnected by itself; the recording goes on through it.
/// </summary>
internal sealed class IpInput : ICaptureInput
{
    private const int SampleRate = 48000;

    /// <summary>How long one connection may take to give its first picture before it is tried again.</summary>
    private static readonly TimeSpan FirstPictureWait = TimeSpan.FromSeconds(20);

    /// <summary>How long a recording waits for the stream's first picture before it starts in black without it.</summary>
    internal static TimeSpan StartWait = TimeSpan.FromSeconds(10);

    /// <summary>Nothing from ffmpeg for this long and it is started again.</summary>
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(5);

    private readonly IpSource _source;
    private readonly string _ffmpeg;
    private readonly int _rate;
    private readonly string _session;
    private readonly Action<string, bool> _say;

    private CaptureFormat? _format;
    private FrameRegulator? _regulator;
    private FrameClock? _clock;

    /// <summary>The pairs this recording has: the stream's audio tracks when it first connected. Fixed from then on.</summary>
    private int _pairs;

    private Thread? _reader;
    private readonly CancellationTokenSource _stop = new();
    private Process? _ffmpegProcess;
    private bool _noAudio;
    private long _lastData;
    private string? _lastError;

    private RegulatedFrame _current;
    private bool _lost;
    private long _saidAt;
    private long _saidRepeated, _saidDropped;

    public IpInput(IpSource source, string ffmpeg, int frameRate, string session, Action<string, bool> say)
    {
        _source = source;
        _ffmpeg = ffmpeg;
        _rate = frameRate;
        _session = session;
        _say = say;
    }

    public string Name => "the IP stream";

    public CaptureFormat? Open(CancellationToken ct, out string? problem)
    {
        problem = null;

        _format = CaptureFormat.ForIp(_rate);

        // A third of a second in hand, at most two thirds, and a second of the last picture
        // before black.
        int prebuffer = Math.Max(2, _format.FrameRate / 3);
        _regulator = new FrameRegulator(_format.FrameBytes, prebuffer, prebuffer * 2, _format.FrameRate);

        Info($"IP INPUT connecting to {_source.Shown} - made into {_format.Name}.", "ipinput.connecting");

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "IP input reader" };
        _reader.Start();

        var waited = Stopwatch.StartNew();
        while (_regulator.Queued == 0)
        {
            if (ct.IsCancellationRequested) { problem = "stopped before the IP stream gave a picture."; return null; }

            if (waited.Elapsed > StartWait)
            {
                // Recording starts anyway, in black and silence, as it carries on through a stream
                // that stops: the reader keeps connecting, and the picture comes in when it does.
                // The recording has one pair of sound unless the stream has said otherwise by now.
                Interlocked.CompareExchange(ref _pairs, 1, 0);
                _lost = true;

                ActivityLog.Shared.Warn(LogSource.Capture,
                    $"IP INPUT no picture from {_source.Shown} after {StartWait.TotalSeconds:F0} s" +
                    (_lastError is { } e ? $" ({e})" : "") +
                    " - recording black and silence until it comes. Check the address if it never does.",
                    @event: "ipinput.lost", correlation: _session);
                _say("IP stream: no picture yet - recording black until it comes.", true);

                return _format;
            }

            Thread.Sleep(50);
        }

        ActivityLog.Shared.Ok(LogSource.Capture,
            $"IP INPUT receiving {_source.Shown}" +
            (_noAudio ? " - it carries no sound; silence is recorded."
             : _pairs == 1 ? " - one audio track, recorded as CH 1-2."
             : $" - {_pairs} audio tracks, recorded as CH 1-2 to CH {_pairs * 2 - 1}-{_pairs * 2}, a pair each."),
            @event: "ipinput.connected", correlation: _session);

        return _format;
    }

    public void Configure() { }

    public string? Start()
    {
        _clock = new FrameClock(_format!.FrameRate);
        _saidAt = Environment.TickCount64;
        return null;
    }

    /// <summary>A pair for each of the stream's audio tracks, as it had when it first connected; one when it has none.</summary>
    public int DetectPairs(SdiAudioReader audio, CancellationToken ct) => Math.Max(1, _pairs);

    public bool Lock()
    {
        _clock!.Wait();
        _current = _regulator!.Pull();

        if (_current.Kind == RegulatedKind.Black && !_lost)
        {
            _lost = true;
            ActivityLog.Shared.Warn(LogSource.Capture,
                $"IP INPUT LOST - no picture from {_source.Shown}; recording black and silence until it is back.",
                @event: "ipinput.lost", correlation: _session);
            _say("IP stream: no picture - recording black until it is back.", true);
        }
        else if (_current.Kind == RegulatedKind.Fresh && _lost)
        {
            _lost = false;
            ActivityLog.Shared.Ok(LogSource.Capture, $"IP INPUT BACK - picture from {_source.Shown} again.",
                @event: "ipinput.back", correlation: _session);
            _say("IP stream: picture back.", false);
        }

        // Every half minute, if the network cost anything: frames shown twice, frames let go.
        if (Environment.TickCount64 - _saidAt > 30_000)
        {
            _saidAt = Environment.TickCount64;
            long repeated = _regulator.Repeated, dropped = _regulator.Dropped;

            if (repeated != _saidRepeated || dropped != _saidDropped)
            {
                ActivityLog.Shared.Info(LogSource.Capture,
                    $"IP INPUT {repeated - _saidRepeated} frame(s) shown again while the stream was late, " +
                    $"{dropped - _saidDropped} let go when it came in a rush, in the last 30 s " +
                    $"({repeated} and {dropped} so far).",
                    @event: "ipinput.stats", correlation: _session,
                    detail: $"fresh {_regulator.Fresh}\nrepeated {repeated}\nblack {_regulator.Blacks}\n" +
                            $"dropped {dropped}\nrefills {_regulator.Underruns}\nclock slips {_clock.Slipped}");

                _saidRepeated = repeated;
                _saidDropped = dropped;
            }
        }

        return true;
    }

    public bool Picture(out IntPtr buffer, out uint size)
    {
        buffer = Marshal.UnsafeAddrOfPinnedArrayElement(_current.Video, 0);
        size = (uint)_current.Video.Length;
        return true;
    }

    /// <summary>The frame's sound; none on black, which also lets the meters fall rather than hold the last level.</summary>
    public int ReadAudio(SdiAudioReader audio) =>
        audio.Load(_current.Audio ?? [], _current.Audio?.Length ?? 0, Math.Max(1, _pairs) * 2);

    public void Unlock() { }

    // ------------------------------------------------------------------ the reader

    private void ReadLoop()
    {
        CancellationToken ct = _stop.Token;

        while (!ct.IsCancellationRequested)
        {
            string? url = Resolve(out string? why);

            if (url is null)
            {
                _lastError = why;
                _say($"IP stream: {why}", true);
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) return;
                continue;
            }

            // How many tracks it has now. The first connection settles the recording's pairs; later
            // ones are fitted to them.
            int? found = IpReaderCommand.CountAudioTracks(_ffmpeg, url, TimeSpan.FromSeconds(10), ct);
            if (ct.IsCancellationRequested) return;

            // Unless the recording already started without it, in black, with one pair.
            if (Interlocked.CompareExchange(ref _pairs, Math.Clamp(found ?? 1, 1, IpReaderCommand.MaxTracks), 0) == 0 &&
                found == 0)
                _noAudio = true;

            int tracks = _noAudio || found == 0 ? 0 : Math.Min(found ?? 1, _pairs);

            int generation = _regulator!.Reset();
            bool hadAudio = !_noAudio;

            try { ReadOnce(url, generation, tracks, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _lastError = ex.Message; }

            if (ct.IsCancellationRequested) return;

            // It has no sound: straight back, without it.
            if (hadAudio && _noAudio) continue;

            ActivityLog.Shared.Warn(LogSource.Capture,
                $"IP INPUT the stream from {_source.Shown} stopped" + (_lastError is { } e ? $" ({e})" : "") +
                " - connecting again in 1 s.",
                @event: "ipinput.reconnect", correlation: _session);

            if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(1))) return;
        }
    }

    private string? Resolve(out string? why) => _source.Resolve(out why);

    private void ReadOnce(string url, int generation, int tracks, CancellationToken ct)
    {
        CaptureFormat format = _format!;
        FrameRegulator regulator = _regulator!;
        string pipeName = $"emerald_ip_{_session}_{generation}";
        bool withAudio = !_noAudio && tracks > 0;

        // A pipe for each track, put side by side by the merger as they arrive.
        NamedPipeServerStream[] pipes = withAudio
            ? Enumerable.Range(0, tracks).Select(t => new NamedPipeServerStream(IpReaderCommand.TrackPipe(pipeName, t),
                  PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1 << 18, 0)).ToArray()
            : [];

        var merger = new TrackMerger(Math.Max(1, tracks), _pairs, SampleRate / format.FrameRate,
                                     (seq, chunk) => regulator.PushAudio(generation, seq, chunk));

        var info = new ProcessStartInfo(_ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in IpReaderCommand.Arguments(url, format, pipeName, tracks, withAudio ? _pairs : 0)) info.ArgumentList.Add(a);

        using Process ff = Process.Start(info) ?? throw new InvalidOperationException("Could not start ffmpeg for the IP stream.");
        ChildProcessJob.Adopt(ff);
        _ffmpegProcess = ff;
        MemoryGauges.NameChild(ff.Id, "IP input reader");

        ff.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;

            string line = e.Data.Trim();
            _lastError = Short(line);

            // A stream with no sound: ffmpeg refuses an output for sound it does not have. Read
            // again without it, and silence is recorded.
            if (line.Contains("matches no streams", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase))
                _noAudio = true;
        };
        ff.BeginErrorReadLine();

        Interlocked.Exchange(ref _lastData, Environment.TickCount64);

        // Nothing for too long: ffmpeg is stopped, and the loop connects again.
        using var watchdog = new Timer(_ =>
        {
            long quiet = Environment.TickCount64 - Interlocked.Read(ref _lastData);
            long allowed = regulator.Fresh == 0 && regulator.Queued == 0 ? (long)FirstPictureWait.TotalMilliseconds : (long)Stall.TotalMilliseconds;

            if (quiet > allowed) { try { ff.Kill(); } catch { } }
        }, null, 1000, 1000);

        using CancellationTokenRegistration onStop = ct.Register(() => { try { ff.Kill(); } catch { } });

        var sound = new List<Thread>();

        for (int t = 0; t < pipes.Length; t++)
        {
            int track = t;
            var thread = new Thread(() => ReadSound(pipes[track], track, merger, ct)) { IsBackground = true, Name = $"IP input sound {track + 1}" };
            thread.Start();
            sound.Add(thread);
        }

        Stream picture = ff.StandardOutput.BaseStream;
        long seq = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[] frame = regulator.Rent();

                try
                {
                    picture.ReadExactly(frame, 0, format.FrameBytes);
                }
                catch
                {
                    regulator.Return(frame);
                    break;
                }

                Interlocked.Exchange(ref _lastData, Environment.TickCount64);
                regulator.PushVideo(generation, seq++, frame);
            }
        }
        finally
        {
            try { if (!ff.HasExited) ff.Kill(); } catch { }
            try { ff.WaitForExit(3000); } catch { }

            foreach (NamedPipeServerStream p in pipes) { try { p.Dispose(); } catch { } }
            foreach (Thread t in sound) t.Join(2000);

            _ffmpegProcess = null;
        }
    }

    /// <summary>One track's sound, a frame's worth of stereo at a time, to the merger.</summary>
    private void ReadSound(NamedPipeServerStream pipe, int track, TrackMerger merger, CancellationToken ct)
    {
        try
        {
            pipe.WaitForConnectionAsync(ct).Wait(ct);

            long seq = 0;
            int bytes = SampleRate / _format!.FrameRate * 4;

            while (!ct.IsCancellationRequested)
            {
                var chunk = new byte[bytes];
                pipe.ReadExactly(chunk, 0, chunk.Length);
                merger.Add(track, seq++, chunk);
            }
        }
        catch
        {
            // The pipe closed: ffmpeg stopped, or this connection is over.
        }
    }

    private static string Short(string text) => text.Length > 160 ? text[..160] + "…" : text;

    private void Info(string text, string @event) =>
        ActivityLog.Shared.Info(LogSource.Capture, text, @event: @event, correlation: _session);

    public void Dispose()
    {
        _stop.Cancel();
        try { _ffmpegProcess?.Kill(); } catch { }

        _reader?.Join(5000);
        _clock?.Dispose();
        _stop.Dispose();
    }
}
