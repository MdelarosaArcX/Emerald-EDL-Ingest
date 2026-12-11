using Emerald.Core;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Emerald.Video;

/// <summary>
/// MediaMTX, the server the IP stream of air is sent to and that phones and browsers watch it from,
/// started in the background when the stream is sent to this computer.
///
/// It used to have to be started by hand before turning the IP stream on, and when it was not, the
/// stream simply never appeared - nothing said why. Now the stream starts it: hidden, with the config
/// beside it, tied to Emerald's life (<see cref="ChildProcessJob"/>) so it goes when Emerald does,
/// and started again by the stream's own retry if it stops.
///
/// Left alone when it is already running - started by hand, as a service, or by an earlier Emerald -
/// and never started for an address on another computer, which runs its own.
/// </summary>
public static class MediaMtx
{
    private static readonly object Gate = new();
    private static Process? _process;
    private static bool _saidMissing;
    private static string? _lastError;

    /// <summary>
    /// Starts MediaMTX if <paramref name="url"/> is on this computer and nothing is serving it yet,
    /// and waits briefly for it to take connections. Never throws. Null when it is running (or not
    /// ours to start); otherwise why it is not.
    /// </summary>
    public static string? EnsureFor(string url, CancellationToken ct = default)
    {
        if (!TryParse(url, out Uri? uri) || !IsThisComputer(uri.Host)) return null;

        int? tcpPort = TcpPort(uri);

        lock (Gate)
        {
            if (_process is { HasExited: false }) return null;

            if (_process is { } gone)
            {
                ActivityLog.Shared.Warn(LogSource.Playback,
                    $"MEDIAMTX stopped (exit code {SafeExitCode(gone)})" +
                    (_lastError is null ? "" : $": {_lastError}") + " - starting it again.",
                    @event: "mediamtx.stopped");
                gone.Dispose();
                _process = null;
            }

            // Already there: started by hand, as a service, or by another program on the port.
            if (AlreadyRunning()) return null;
            if (tcpPort is { } p && Listening(p)) return null;

            if (Locate() is not { } exe)
            {
                if (!_saidMissing)
                {
                    _saidMissing = true;
                    ActivityLog.Shared.Warn(LogSource.Playback,
                        "MEDIAMTX was not found beside Emerald (mediamtx\\mediamtx.exe), so the IP stream has " +
                        "nowhere to go on this computer. Put mediamtx.exe and mediamtx.yml in the mediamtx folder.",
                        @event: "mediamtx.missing");
                }

                return "MediaMTX was not found";
            }

            try
            {
                _process = Start(exe);
            }
            catch (Exception ex)
            {
                ActivityLog.Shared.Error(LogSource.Playback, $"MEDIAMTX could not be started: {ex.Message}",
                                         @event: "mediamtx.failed");
                return $"MediaMTX could not be started ({ex.Message})";
            }
        }

        // A moment for it to open its ports, so the first connection finds it rather than waiting
        // for the stream's next try.
        if (tcpPort is { } port)
        {
            for (int i = 0; i < 30 && !ct.IsCancellationRequested; i++)
            {
                if (Listening(port)) break;
                if (ct.WaitHandle.WaitOne(100)) break;
            }
        }

        return null;
    }

    /// <summary>mediamtx.exe: in the mediamtx folder beside Emerald, beside Emerald itself, or on PATH.</summary>
    public static string? Locate()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "mediamtx", "mediamtx.exe"),
            Path.Combine(AppContext.BaseDirectory, "mediamtx.exe"),
        };

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (!string.IsNullOrWhiteSpace(dir))
                candidates.Add(Path.Combine(dir.Trim(), "mediamtx.exe"));

        return candidates.FirstOrDefault(File.Exists);
    }

    private static Process Start(string exe)
    {
        string dir = Path.GetDirectoryName(exe)!;
        string config = Path.Combine(dir, "mediamtx.yml");

        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (File.Exists(config)) info.ArgumentList.Add(config);

        Process p = Process.Start(info) ?? throw new InvalidOperationException("the process did not start");
        ChildProcessJob.Adopt(p);
        MemoryGauges.NameChild(p.Id, "MediaMTX (IP stream server)");

        // Read and kept only for the last error: an output nobody reads fills and stalls it.
        p.OutputDataReceived += (_, e) => Note(e.Data);
        p.ErrorDataReceived += (_, e) => Note(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        ActivityLog.Shared.Ok(LogSource.Playback,
            $"MEDIAMTX started in the background for the IP stream ({exe}).",
            @event: "mediamtx.started");

        return p;
    }

    private static void Note(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (line.Contains("ERR", StringComparison.Ordinal))
            _lastError = line.Length > 160 ? line[..160] + "…" : line.Trim();
    }

    private static bool AlreadyRunning()
    {
        Process[] found = Process.GetProcessesByName("mediamtx");
        foreach (Process p in found) p.Dispose();
        return found.Length > 0;
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; }
        catch { return -1; }
    }

    private static bool TryParse(string url, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host);

    /// <summary>The TCP port to look for it on, where the scheme is a TCP one: RTSP and RTMP. SRT is UDP.</summary>
    internal static int? TcpPort(Uri uri) => uri.Scheme.ToLowerInvariant() switch
    {
        "rtsp" => uri.IsDefaultPort || uri.Port <= 0 ? 554 : uri.Port,
        "rtmp" => uri.IsDefaultPort || uri.Port <= 0 ? 1935 : uri.Port,
        _ => null,
    };

    /// <summary>Whether <paramref name="host"/> is this computer: loopback, its name, or one of its addresses.</summary>
    internal static bool IsThisComputer(string host)
    {
        host = host.Trim('[', ']');

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(host, out IPAddress? address)) return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;

        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.Equals(address));
        }
        catch
        {
            return false;
        }
    }

    private static bool Listening(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(200) && client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
