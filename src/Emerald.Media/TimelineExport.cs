using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Emerald.Core;
using Emerald.Video;

namespace Emerald.Media;

/// <summary>
/// One stretch of a marked range as the timeline plays it: the recording, or ingest media.
/// </summary>
/// <param name="Frames">How long it runs.</param>
/// <param name="Recording">
/// The recording's frames for it: what plays, or for media laid over the recording with only one of
/// its tracks, the recording under it, which gives the other. Null under inserted media, and under
/// media laid over with both tracks, where none of the recording is seen or heard.
/// </param>
/// <param name="MediaPath">The ingest file that plays, or null for the recording.</param>
/// <param name="MediaOffset">How far into the file it starts, in frames at the timeline's rate.</param>
/// <param name="Speed">How fast the file plays: above 1 a fit to fill sped up.</param>
/// <param name="MediaVideo">The file's picture goes out.</param>
/// <param name="MediaAudio">The file's sound goes out.</param>
/// <param name="GainDb">The level its sound goes out at.</param>
public sealed record ExportSegment(long Frames, IReadOnlyList<RangePart>? Recording,
                                   string? MediaPath = null, long MediaOffset = 0, double Speed = 1,
                                   bool MediaVideo = false, bool MediaAudio = false, double GainDb = 0)
{
    public bool IsMedia => MediaPath is not null;
}

/// <summary>
/// Exports a marked range as the timeline plays it - the recording and the ingest media in it, one
/// after the other - rather than the recording alone.
///
/// Ingest media is any codec, size and rate, so this cannot be the stream copy a range of the
/// recording alone is: it is rendered. The recording's stretches are cut first exactly as
/// <see cref="RangeExport"/> cuts them (from the masters where there are masters); then every
/// stretch is decoded, the media scaled into the recording's picture and rate, speeded where it
/// was stretched, and the lot joined and encoded once, in the recording's own format - DNxHD in a
/// .mov from masters, H.264 in an .mp4 from proxies. A deleted scene is left out, as it is from
/// any export.
///
/// <b>Sound.</b> As many stereo tracks as the recording has. Ingest media's sound goes out on every
/// one of them, at its level, as it does on air.
/// </summary>
public static class TimelineExport
{
    // Of the whole job: cutting the recording's stretches, rendering, and the low-res copy.
    private const double CutShare = 0.1;
    private const double RenderShare = 0.6;

    public static ExportResult Write(string ffmpegPath, string folder, string name, string metadata,
                                     IReadOnlyList<ExportSegment> segments, int frameRate, bool masters,
                                     Action<ExportProgress>? progress = null, CancellationToken cancel = default)
    {
        if (segments.Count == 0 || segments.Sum(s => s.Frames) <= 0) return new ExportResult(false, "", "The range covers no media.");
        if (name.Length == 0) return new ExportResult(false, "", "The export has no name.");

        string high = IngestLibrary.HighOf(folder);
        string extension = masters ? RecordingProfile.HighRes.Extension : RecordingProfile.LowRes.Extension;
        string output = Path.Combine(high, $"{name}.{extension}");
        var temps = new List<string>();

        try
        {
            Directory.CreateDirectory(high);
            Directory.CreateDirectory(IngestLibrary.LowOf(folder));

            // The recording's stretches, each cut exactly on its own.
            var cuts = new string?[segments.Count];
            int toCut = segments.Count(s => s.Recording is { Count: > 0 });
            int cut = 0;

            for (int i = 0; i < segments.Count; i++)
            {
                if (segments[i].Recording is not { Count: > 0 } parts) continue;

                string piece = Path.Combine(high, $".{name}.seg{i}{Path.GetExtension(parts[0].Path)}");
                temps.Add(piece);

                int done = cut;
                FfmpegOutcome outcome = RangeExport.CutRun(ffmpegPath, high, $".{name}.seg{i}", parts, frameRate, piece,
                    f => progress?.Invoke(new ExportProgress($"cutting the recording, part {done + 1} of {toCut}",
                                                             (done + f) / Math.Max(1, toCut) * CutShare)), cancel, allTracks: true);

                if (outcome.Cancelled) return Cancelled(output);
                if (!outcome.Ok || !File.Exists(piece))
                    return new ExportResult(false, "", outcome.Problem.Length > 0 ? outcome.Problem : "ffmpeg cut nothing from the recording.");

                cuts[i] = piece;
                cut++;
            }

            // The recording's picture and tracks are what the export is made in.
            string? ffprobe = MediaProbe.LocateFfprobe(ffmpegPath);
            var cutInfo = new MediaInfo?[segments.Count];
            for (int i = 0; i < segments.Count; i++)
                if (cuts[i] is { } piece) cutInfo[i] = MediaProbe.Probe(ffprobe, piece, frameRate);

            MediaInfo? recording = cutInfo.FirstOrDefault(c => c is not null);

            int width = recording is { Width: > 0 } r ? r.Width : 1920;
            int height = recording is { Height: > 0 } r2 ? r2.Height : 1080;

            // As many tracks as the recording has - the most, should the range run over two recordings.
            int tracks = Math.Max(1, cutInfo.Max(c => c?.Audio.Count ?? 0));

            var media = new MediaInfo?[segments.Count];
            for (int i = 0; i < segments.Count; i++)
                if (segments[i].MediaPath is { } path) media[i] = MediaProbe.Probe(ffprobe, path, frameRate);

            List<string> args = Render(segments, cuts, cutInfo, media, frameRate, width, height, tracks, masters, high, name, temps, output);

            double seconds = segments.Sum(s => s.Frames) / (double)frameRate;

            FfmpegOutcome rendered = FfmpegRun.Run(ffmpegPath, args, seconds,
                f => progress?.Invoke(new ExportProgress("putting the timeline together", CutShare + f * RenderShare)), cancel);

            if (rendered.Cancelled) return Cancelled(output);
            if (!rendered.Ok || !File.Exists(output))
                return new ExportResult(false, "", rendered.Problem.Length > 0 ? rendered.Problem : "ffmpeg wrote nothing.");

            File.WriteAllText(
                Path.ChangeExtension(output, ".json"),
                JsonSerializer.Serialize(new
                {
                    name,
                    metadata,
                    exported = DateTimeOffset.Now,
                    frameRate,
                    frames = segments.Sum(s => s.Frames),
                    timeline = segments.Select(s => s.IsMedia
                        ? (object)new { media = s.MediaPath, from = s.MediaOffset, s.Frames, s.Speed, video = s.MediaVideo, audio = s.MediaAudio, gainDb = s.GainDb }
                        : new { recording = s.Recording?.Select(p => new { p.Path, p.FromFrame, p.Frames }), s.Frames }),
                }, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            FfmpegOutcome low = IngestProxy.Make(ffmpegPath, output, IngestLibrary.LowPathFor(output), frameRate,
                f => progress?.Invoke(new ExportProgress("making the low-res copy", CutShare + RenderShare + f * (1 - CutShare - RenderShare))), cancel);

            if (low.Cancelled)
            {
                try { File.Delete(Path.ChangeExtension(output, ".json")); } catch (IOException) { }
                return Cancelled(output);
            }

            if (!low.Ok) return new ExportResult(true, output, $"The low-res copy was not made: {low.Problem}");

            progress?.Invoke(new ExportProgress("done", 1));
            return new ExportResult(true, output, "");
        }
        catch (Exception ex)
        {
            return new ExportResult(false, "", ex.Message);
        }
        finally
        {
            foreach (string temp in temps)
                try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static ExportResult Cancelled(string output)
    {
        try { File.Delete(output); } catch (IOException) { }
        return new ExportResult(false, "", "Called off.");
    }

    /// <summary>
    /// The ffmpeg command that decodes every stretch, makes each the same picture, rate and tracks,
    /// and joins them into <paramref name="output"/>.
    /// </summary>
    internal static List<string> Render(IReadOnlyList<ExportSegment> segments, IReadOnlyList<string?> cuts, IReadOnlyList<MediaInfo?> cutInfo,
                                        IReadOnlyList<MediaInfo?> media, int rate, int width, int height, int tracks,
                                        bool masters, string high, string name, List<string> temps, string output)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" };
        var graph = new StringBuilder();
        var joined = new StringBuilder();
        int inputs = 0;

        string pixels = masters ? RecordingProfile.HighRes.PixelFormat : RecordingProfile.LowRes.PixelFormat;
        string fit = $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format={pixels}";
        const string Stereo = "aresample=48000,aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo";

        for (int s = 0; s < segments.Count; s++)
        {
            ExportSegment segment = segments[s];
            long frames = segment.Frames;
            string length = Seconds(frames / (double)rate);

            int? recording = null, file = null;

            if (cuts[s] is { } piece)
            {
                args.AddRange(["-i", piece]);
                recording = inputs++;
            }

            // Ingest media from where it starts, for as long as it plays and a little more.
            bool mediaVideo = segment.MediaVideo && media[s] is not { Width: <= 0 };
            bool mediaAudio = segment.MediaAudio && media[s] is not { HasAudio: false };

            if (segment.MediaPath is { } path && (mediaVideo || mediaAudio))
            {
                if (segment.MediaOffset > 0) args.AddRange(["-ss", Seconds(segment.MediaOffset / (double)rate)]);
                args.AddRange(["-t", Seconds(frames * segment.Speed / rate + 1), "-i", path]);
                file = inputs++;
            }

            // The picture: the media's, the recording's, or black.
            string video = mediaVideo && file is { } f
                ? $"[{f}:v:0]setpts=(PTS-STARTPTS)/{Number(segment.Speed)},fps={rate},{fit}"
                : recording is { } r
                    ? $"[{r}:v:0]setpts=PTS-STARTPTS,fps={rate},{fit}"
                    : $"color=c=black:s={width}x{height}:r={rate},setsar=1,format={pixels}";

            graph.Append($"{video},tpad=stop_mode=clone:stop={frames},trim=end_frame={frames},setpts=PTS-STARTPTS[v{s}];");
            joined.Append($"[v{s}]");

            // The sound, on every track: the media's on all of them; the recording's track by track.
            if (mediaAudio && file is { } fa)
            {
                graph.Append($"[{fa}:a:0]asetpts=PTS-STARTPTS,{Tempo(segment.Speed)}{Stereo},volume={Number(segment.GainDb)}dB," +
                             $"apad,atrim=end={length},asetpts=PTS-STARTPTS");
                Split(graph, s, tracks);
            }
            else if (recording is { } ra)
            {
                // A track the stretch does not have is silence; a stretch not probed is taken to have them all.
                int has = cutInfo[s] is { } info ? info.Audio.Count : tracks;

                for (int t = 0; t < tracks; t++)
                    graph.Append(t < has
                        ? $"[{ra}:a:{t}]asetpts=PTS-STARTPTS,{Stereo},apad,atrim=end={length},asetpts=PTS-STARTPTS[a{s}_{t}];"
                        : $"anullsrc=r=48000:cl=stereo,atrim=end={length},aformat=sample_fmts=fltp[a{s}_{t}];");
            }
            else
            {
                graph.Append($"anullsrc=r=48000:cl=stereo,atrim=end={length},aformat=sample_fmts=fltp");
                Split(graph, s, tracks);
            }

            for (int t = 0; t < tracks; t++) joined.Append($"[a{s}_{t}]");
        }

        graph.Append(joined).Append($"concat=n={segments.Count}:v=1:a={tracks}[vout]");
        for (int t = 0; t < tracks; t++) graph.Append($"[aout{t}]");

        // Long timelines make a long graph: past what a command line holds, it goes in a file.
        string filter = graph.ToString();

        if (filter.Length < 16_000)
        {
            args.AddRange(["-filter_complex", filter]);
        }
        else
        {
            string script = Path.Combine(high, $".{name}.graph.txt");
            File.WriteAllText(script, filter, new UTF8Encoding(false));
            temps.Add(script);
            args.AddRange(["-/filter_complex", script]);
        }

        args.AddRange(["-map", "[vout]"]);
        for (int t = 0; t < tracks; t++) args.AddRange(["-map", $"[aout{t}]"]);

        args.AddRange(["-r", rate.ToString(CultureInfo.InvariantCulture)]);

        if (masters)
        {
            RecordingOutput format = RecordingProfile.HighRes;
            args.AddRange(["-c:v", format.VideoCodec, "-pix_fmt", format.PixelFormat]);
            if (format.VideoBitrate is { } bitrate) args.AddRange(["-b:v", bitrate]);
            if (format.Threads > 0) args.AddRange(["-threads", format.Threads.ToString(CultureInfo.InvariantCulture)]);
            if (format.ThreadType is { } threadType) args.AddRange(["-thread_type", threadType]);
        }
        else
        {
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
                           "-bf", "0", "-g", Math.Max(1, rate / 2).ToString(CultureInfo.InvariantCulture), "-movflags", "+faststart"]);
        }

        args.AddRange(["-c:a", RecordingProfile.AudioCodec, "-b:a", "192k", output]);
        return args;
    }

    /// <summary>A stereo sound one track wide, shared out to every track.</summary>
    private static void Split(StringBuilder graph, int s, int tracks)
    {
        if (tracks == 1)
        {
            graph.Append($"[a{s}_0];");
            return;
        }

        graph.Append($",asplit={tracks}");
        for (int t = 0; t < tracks; t++) graph.Append($"[a{s}_{t}]");
        graph.Append(';');
    }

    /// <summary>
    /// The sound sped up or slowed down with the picture, its pitch kept. One atempo takes 0.5 to 100,
    /// so a slower one is a chain of halves.
    /// </summary>
    internal static string Tempo(double speed)
    {
        if (Math.Abs(speed - 1) < 0.0001 || speed <= 0) return "";

        var chain = new StringBuilder();

        while (speed < 0.5)
        {
            chain.Append("atempo=0.5,");
            speed /= 0.5;
        }

        while (speed > 100)
        {
            chain.Append("atempo=100,");
            speed /= 100;
        }

        chain.Append($"atempo={Number(speed)},");
        return chain.ToString();
    }

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
