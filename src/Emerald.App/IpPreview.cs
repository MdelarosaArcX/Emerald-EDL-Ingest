using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emerald.Core;
using Emerald.Video;

namespace Emerald.App;

/// <summary>
/// A live look at an IP stream before it is recorded: what <see cref="RxPreview"/> is for the
/// card's receiver, with the same events, so the capture deck shows either the same way.
///
/// An ffmpeg child reads the stream at a quarter of 1080 and twelve frames a second - enough to
/// see that it is there and what is on it - with its sound for the meters and the speaker
/// monitor. MediaMTX lets any number of readers have a stream, but the deck stops this the moment
/// Record is pressed: from then on the recorder's own picture is shown. A stream that stops is
/// tried again every couple of seconds, for as long as the preview is wanted.
/// </summary>
public sealed class IpPreview : IDisposable
{
    private const int Width = 480, Height = 270, Fps = 12;
    private const int SampleRate = 48000;

    /// <summary>Sound handed to the meters in chunks of a 25 fps frame.</summary>
    private const int ChunkSamples = SampleRate / 25;

    private static readonly TimeSpan FirstPictureWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(5);

    private Thread? _worker;
    private CancellationTokenSource? _cts;
    private volatile Process? _ffmpeg;

    public event Action<string, bool>? Status;
    public event Action<WriteableBitmap>? FrameReady;
    public event Action<CaptureFormat?>? FormatChanged;

    /// <summary>The stream's sound, raised on the preview's thread. A handler must not block.</summary>
    public event Action<SdiAudioReader>? Audio;

    private WriteableBitmap? _bitmap;
    private int _inFlight;

    public bool IsRunning => _worker is { IsAlive: true };

    public void Start(IpSource source, string ffmpeg)
    {
        Stop();

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        _worker = new Thread(() => Run(source, ffmpeg, ct)) { IsBackground = true, Name = "IP preview" };
        _worker.Start();
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _ffmpeg?.Kill(); } catch { }

        _worker?.Join(TimeSpan.FromSeconds(3));
        _cts?.Dispose();
        _cts = null;
        _worker = null;
    }

    public void Dispose() => Stop();

    // ------------------------------------------------------------------ worker

    private void Run(IpSource source, string ffmpeg, CancellationToken ct)
    {
        bool noAudio = false;

        while (!ct.IsCancellationRequested)
        {
            Report($"IP stream {source.Shown} - connecting...", false, log: false);

            string? url = source.Resolve(out string? why);
            string? stopped;

            if (url is null)
            {
                stopped = why;
            }
            else
            {
                // Every audio track it carries, for the meters: a pair each.
                int tracks = IpReaderCommand.CountAudioTracks(ffmpeg, url, TimeSpan.FromSeconds(10), ct) ?? 1;
                if (ct.IsCancellationRequested) return;

                bool hadAudio = !noAudio;
                stopped = ReadOnce(url, ffmpeg, Math.Min(tracks, IpReaderCommand.MaxTracks), ref noAudio, ct, out bool gotPicture);

                if (ct.IsCancellationRequested) return;
                if (hadAudio && noAudio && !gotPicture) continue;   // no sound: straight back without it
            }

            ReportFormat(null);

            // A problem on the deck's status line, which writes a sentence down once, not every retry.
            Report($"IP stream {source.Shown}: no picture" + (stopped is null ? "" : $" - {stopped}") + ". Trying again...",
                   true, log: false);

            if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2))) return;
        }
    }

    /// <summary>One connection, until it stops. Why it stopped, if ffmpeg said.</summary>
    private string? ReadOnce(string url, string ffmpeg, int tracks, ref bool noAudio, CancellationToken ct, out bool gotPicture)
    {
        gotPicture = false;
        string pipeName = $"emerald_ippv_{Environment.ProcessId}_{Guid.NewGuid():N}"[..44];
        bool withAudio = !noAudio && tracks > 0;

        // A pipe for each track, put side by side for the meters.
        NamedPipeServerStream[] pipes = withAudio
            ? Enumerable.Range(0, tracks).Select(t => new NamedPipeServerStream(IpReaderCommand.TrackPipe(pipeName, t),
                  PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1 << 18, 0)).ToArray()
            : [];

        var reader = new SdiAudioReader(SdiAudioReader.MaxChannels, 25);
        var merger = new TrackMerger(Math.Max(1, tracks), Math.Max(1, tracks), ChunkSamples, (_, chunk) =>
        {
            lock (reader)
            {
                reader.Load(chunk, chunk.Length, Math.Max(1, tracks) * 2);

                try { Audio?.Invoke(reader); }
                catch { /* a meter that throws must not stop the preview */ }
            }
        });

        var info = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in IpReaderCommand.PreviewArguments(url, Width, Height, Fps, pipeName, withAudio ? tracks : 0)) info.ArgumentList.Add(a);

        using Process ff = Process.Start(info) ?? throw new InvalidOperationException("Could not start ffmpeg for the IP preview.");
        ChildProcessJob.Adopt(ff);
        _ffmpeg = ff;
        MemoryGauges.NameChild(ff.Id, "IP preview");

        string? lastError = null;
        bool sawNoAudio = false;
        ff.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            string line = e.Data.Trim();
            lastError = line.Length > 160 ? line[..160] + "…" : line;

            if (line.Contains("matches no streams", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase))
                sawNoAudio = true;
        };
        ff.BeginErrorReadLine();

        long lastData = Environment.TickCount64;
        bool any = false;

        using var watchdog = new Timer(_ =>
        {
            long allowed = (long)(Volatile.Read(ref any) ? Stall : FirstPictureWait).TotalMilliseconds;
            if (Environment.TickCount64 - Interlocked.Read(ref lastData) > allowed) { try { ff.Kill(); } catch { } }
        }, null, 1000, 1000);

        var sound = new List<Thread>();
        for (int t = 0; t < pipes.Length; t++)
        {
            int track = t;
            var thread = new Thread(() => ReadSound(pipes[track], track, merger, ct)) { IsBackground = true, Name = $"IP preview sound {track + 1}" };
            thread.Start();
            sound.Add(thread);
        }

        Stream picture = ff.StandardOutput.BaseStream;
        var buffers = new[] { new byte[Width * Height * 4], new byte[Width * Height * 4] };
        int next = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { picture.ReadExactly(buffers[next]); }
                catch { break; }

                Interlocked.Exchange(ref lastData, Environment.TickCount64);

                if (!any)
                {
                    Volatile.Write(ref any, true);
                    gotPicture = true;
                    ReportFormat(new CaptureFormat("IP stream", Width, Height, Fps));
                    Report("IP stream - live preview" +
                           (!withAudio ? ", no sound" : tracks > 1 ? $", {tracks} audio tracks (CH 1-2 to CH {tracks * 2 - 1}-{tracks * 2})" : "") +
                           ". Recording starts when Record is pressed.", false, log: false);
                }

                if (Publish(buffers[next])) next ^= 1;
            }
        }
        finally
        {
            try { if (!ff.HasExited) ff.Kill(); } catch { }
            try { ff.WaitForExit(2000); } catch { }
            foreach (NamedPipeServerStream p in pipes) { try { p.Dispose(); } catch { } }
            foreach (Thread t in sound) t.Join(1000);
            lock (reader) reader.Dispose();
            _ffmpeg = null;
        }

        if (sawNoAudio) noAudio = true;
        return lastError;
    }

    private static void ReadSound(NamedPipeServerStream pipe, int track, TrackMerger merger, CancellationToken ct)
    {
        try
        {
            pipe.WaitForConnectionAsync(ct).Wait(ct);

            long seq = 0;

            while (!ct.IsCancellationRequested)
            {
                var chunk = new byte[ChunkSamples * 4];
                pipe.ReadExactly(chunk);
                merger.Add(track, seq++, chunk);
            }
        }
        catch
        {
            // The pipe closed: ffmpeg stopped, or the preview did.
        }
    }

    /// <summary>To the UI thread, at most one frame in flight - as <see cref="RxPreview"/> does, for the same reasons.</summary>
    private bool Publish(byte[] bgra)
    {
        if (Interlocked.Exchange(ref _inFlight, 1) == 1) return false;

        if (Application.Current?.Dispatcher is not { } dispatcher)
        {
            _inFlight = 0;
            return false;
        }

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                _bitmap ??= new WriteableBitmap(Width, Height, 96, 96, PixelFormats.Bgra32, null);
                _bitmap.WritePixels(new Int32Rect(0, 0, Width, Height), bgra, Width * 4, 0);
                FrameReady?.Invoke(_bitmap);
            }
            finally
            {
                Volatile.Write(ref _inFlight, 0);
            }
        }, DispatcherPriority.Render);

        return true;
    }

    private void Report(string text, bool problem, bool log = true)
    {
        if (log) ActivityLog.Shared.Write(LogSource.Preview, problem ? LogLevel.Warn : LogLevel.Info, text);
        Application.Current?.Dispatcher.BeginInvoke(() => Status?.Invoke(text, problem));
    }

    private void ReportFormat(CaptureFormat? format) =>
        Application.Current?.Dispatcher.BeginInvoke(() => FormatChanged?.Invoke(format));
}
