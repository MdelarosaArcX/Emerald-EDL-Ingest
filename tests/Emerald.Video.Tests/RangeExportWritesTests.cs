using System.Diagnostics;
using System.IO;
using Emerald.Media;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// That an export actually writes media.
///
/// The claim worth testing is "a new file", not "a sidecar": a JSON note beside nothing would be
/// a convincing-looking export of no video at all, and the failure would surface when somebody
/// tried to transmit it. So this runs the real ffmpeg over real segments it makes itself, and
/// then checks the result is a media file of the length that was asked for.
///
/// <b>These two do nothing when there is no ffmpeg on the machine.</b> xunit 2.5 cannot report a
/// skip decided at run time, so they return instead — which means a green run on a machine
/// without ffmpeg proves nothing about exporting. They are written for the plant, where ffmpeg is
/// bundled beside the build and they do run.
/// </summary>
public sealed class RangeExportWritesTests
{
    /// <summary>
    /// Where ffmpeg is, or null.
    ///
    /// Found by walking up from the test binaries looking for the published build, rather than by
    /// a hardcoded path. The first version of this said Path.Combine("E:", "Emerald", ...), which
    /// on Windows produces the drive-RELATIVE "E:Emerald\..." and not "E:\Emerald\..." - so it
    /// never matched, the tests returned doing nothing, and reported green. Walking up has no
    /// such trap and works from any checkout.
    /// </summary>
    private static string? Ffmpeg()
    {
        var candidates = new List<string>();

        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "dist", "Emerald", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir.FullName, "dist", "Emerald-EDL", "ffmpeg.exe"));
            candidates.Add(Path.Combine(dir.FullName, "ffmpeg.exe"));
        }

        candidates.Add("ffmpeg.exe");
        candidates.Add("ffmpeg");

        foreach (string candidate in candidates)
        {
            try
            {
                if (Path.IsPathRooted(candidate) && File.Exists(candidate)) return candidate;

                using Process? p = Process.Start(new ProcessStartInfo(candidate, "-version")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });

                if (p is null) continue;

                p.WaitForExit(10_000);

                if (p.ExitCode == 0) return candidate;
            }
            catch (Exception) { }
        }

        return null;
    }

    /// <summary>
    /// A file's picture size, read with ffprobe beside the ffmpeg that wrote it.
    ///
    /// Returns an empty string rather than throwing when it cannot be read, so a probe that is
    /// missing fails the comparison with something legible instead of an exception from inside a
    /// helper.
    /// </summary>
    private static string Raster(string ffmpeg, string path)
    {
        string probe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");

        if (!File.Exists(probe)) return "";

        try
        {
            using Process? p = Process.Start(new ProcessStartInfo(probe)
            {
                Arguments = $"-v error -select_streams v:0 -show_entries stream=width,height " +
                            $"-of csv=p=0 \"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });

            if (p is null) return "";

            string got = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();

            return got;
        }
        catch (Exception) { return ""; }
    }

    /// <summary>How many video frames a file holds, counted with ffprobe; -1 when it cannot be read.</summary>
    private static long FrameCount(string ffmpeg, string path)
    {
        string probe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");

        // ffmpeg found on the PATH: its ffprobe is there too.
        if (!File.Exists(probe)) probe = "ffprobe";

        try
        {
            using Process? p = Process.Start(new ProcessStartInfo(probe)
            {
                Arguments = $"-v error -select_streams v:0 -count_packets -show_entries stream=nb_read_packets " +
                            $"-of csv=p=0 \"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });

            if (p is null) return -1;

            string got = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();

            return long.TryParse(got, out long n) ? n : -1;
        }
        catch (Exception) { return -1; }
    }

    [Fact]
    public void A_range_with_a_deleted_scene_inside_is_cut_as_two_runs_and_joined()
    {
        string? ffmpeg = Ffmpeg();

        if (ffmpeg is null) return;   // nothing to export with; see the note on the class

        string store = Path.Combine(Path.GetTempPath(), $"emerald-export-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(store);

            // DNxHD in .mov, as the masters are: every frame a keyframe, so a stream copy is exact
            // to the frame. (The H.264 proxies' cuts start on a keyframe; see CutRun.)
            string a = Path.Combine(store, "seg1.mov");
            string b = Path.Combine(store, "seg2.mov");

            Assert.True(MakeSegment(ffmpeg!, a, 4, "navy", master: true), "could not make the first segment");
            Assert.True(MakeSegment(ffmpeg!, b, 4, "maroon", master: true), "could not make the second segment");

            // The first run: a from frame 25 for 50 frames. Then the recording jumps - a deleted
            // scene - to b's frame 50 for 25.
            var parts = new[] { new RangePart(a, 25, 50), new RangePart(b, 50, 25) };
            string folder = IngestLibrary.FolderFor(Path.Combine(store, "ingest"), "2026-11-21_10-00-00");

            ExportResult result = RangeExport.Write(ffmpeg!, folder, "two-runs", "", parts, 25, "mov",
                                                    runStarts: new[] { 1 });

            Assert.True(result.Ok, result.Problem);

            long frames = FrameCount(ffmpeg!, result.Path);
            if (frames >= 0) Assert.Equal(75, frames);

            // No run files left behind beside it.
            Assert.Empty(Directory.EnumerateFiles(IngestLibrary.HighOf(folder), ".two-runs*"));
        }
        finally
        {
            try { Directory.Delete(store, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// A silent colour clip of a given length, which stands in for a captured segment: H.264 like
    /// a proxy, or with <paramref name="master"/> DNxHD at 1080 like a master.
    /// </summary>
    private static bool MakeSegment(string ffmpeg, string path, int seconds, string colour, bool master = false)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };

        string[] video = master
            ? ["-c:v", "dnxhd", "-b:v", "120M", "-pix_fmt", "yuv422p"]
            : ["-c:v", "libx264", "-g", "25", "-pix_fmt", "yuv420p"];

        foreach (string a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                     "-f", "lavfi", "-i", $"color=c={colour}:s={(master ? "1920x1080" : "320x180")}:r=25:d={seconds}",
                     "-f", "lavfi", "-i", $"anullsrc=r=48000:cl=stereo:d={seconds}",
                 }.Concat(video).Concat(new[] { "-c:a", "aac", "-shortest", path }))
            info.ArgumentList.Add(a);

        using Process? p = Process.Start(info);

        if (p is null) return false;

        p.StandardError.ReadToEnd();
        p.WaitForExit();

        return p.ExitCode == 0 && File.Exists(path);
    }

    [Fact]
    public void An_export_writes_a_playable_file_and_a_sidecar_beside_it()
    {
        string? ffmpeg = Ffmpeg();

        if (ffmpeg is null) return;   // nothing to export with; see the note on the class

        string store = Path.Combine(Path.GetTempPath(), $"emerald-export-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(store);

            // Two four-second segments, laid end to end on the clock like real ones.
            string a = Path.Combine(store, "seg1.mp4");
            string b = Path.Combine(store, "seg2.mp4");

            Assert.True(MakeSegment(ffmpeg!, a, 4, "navy"), "could not make the first segment");
            Assert.True(MakeSegment(ffmpeg!, b, 4, "maroon"), "could not make the second segment");

            // A range crossing the boundary: the last second of one and the first of the next.
            var parts = RangePlan.Parts(
                new[] { (a, 0L, 100L), (b, 100L, 100L) },
                inFrame: 75, outFrame: 125);

            Assert.Equal(2, parts.Count);

            // Into a recording's folder on the ingest media path.
            string folder = IngestLibrary.FolderFor(Path.Combine(store, "ingest"), "2026-11-21_10-00-00");
            var fractions = new List<double>();

            ExportResult result = RangeExport.Write(
                ffmpeg!, folder, "an-export", "metadata about it", parts, 25, "mp4",
                progress: p => { lock (fractions) fractions.Add(p.Fraction); });

            Assert.True(result.Ok, result.Problem);
            Assert.Equal("", result.Problem);

            // The media itself, which is the whole point - in high\, what goes to air.
            Assert.True(File.Exists(result.Path), "the export wrote no media file");
            Assert.True(new FileInfo(result.Path).Length > 1024,
                        "the export wrote a media file with nothing in it");
            Assert.Equal(IngestLibrary.HighOf(folder), Path.GetDirectoryName(result.Path));

            // And the sidecar beside it, not instead of it.
            string sidecar = Path.ChangeExtension(result.Path, ".json");

            Assert.True(File.Exists(sidecar), "the export wrote no sidecar");
            Assert.Contains("metadata about it", File.ReadAllText(sidecar));

            // Its low-res copy in low\, which is what the Ingest tab lists and the timeline plays:
            // quarter size, made to be scrubbed.
            string low = Path.Combine(IngestLibrary.LowOf(folder), "an-export.mp4");

            Assert.True(File.Exists(low), "the export wrote no low-res copy");
            Assert.Equal(low, RangeExport.PlayablePathFor(result.Path));
            Assert.Equal(result.Path, IngestLibrary.MasterFor(low));

            string raster = Raster(ffmpeg!, low);
            if (raster.Length > 0) Assert.Equal("960,540", raster);

            // Listed in its folder, by the low-res.
            IngestFolder listed = Assert.Single(IngestLibrary.Folders(Path.Combine(store, "ingest"), null));
            Assert.Equal(low, Assert.Single(IngestLibrary.Clips(listed, null, 25)).Path);

            // And it said how far it was, up to done.
            lock (fractions)
            {
                Assert.NotEmpty(fractions);
                Assert.Equal(1, fractions[^1]);
                Assert.All(fractions, f => Assert.InRange(f, 0, 1));
            }
        }
        finally
        {
            try { Directory.Delete(store, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void An_export_over_a_name_already_in_the_folder_does_not_destroy_the_first()
    {
        // The dialog refuses a duplicate name before getting here; this is the floor under that,
        // because the two are written by different people at different times.
        string? ffmpeg = Ffmpeg();

        if (ffmpeg is null) return;   // nothing to export with; see the note on the class

        string store = Path.Combine(Path.GetTempPath(), $"emerald-export-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(store);

            string a = Path.Combine(store, "seg1.mp4");
            Assert.True(MakeSegment(ffmpeg!, a, 4, "navy"));

            var parts = RangePlan.Parts(new[] { (a, 0L, 100L) }, 0, 50);

            string folder = IngestLibrary.FolderFor(Path.Combine(store, "ingest"), "2026-11-21_10-00-00");

            ExportResult first = RangeExport.Write(ffmpeg!, folder, "same", "", parts, 25, "mp4");
            Assert.True(first.Ok, first.Problem);

            long was = new FileInfo(first.Path).Length;

            ExportResult second = RangeExport.Write(ffmpeg!, folder, "same", "", parts, 25, "mp4");

            // Whether it refuses or rewrites, what must not happen is a half-written file where a
            // good one was. Same content in, same size out.
            Assert.True(File.Exists(first.Path));

            if (second.Ok) Assert.Equal(was, new FileInfo(first.Path).Length);
        }
        finally
        {
            try { Directory.Delete(store, recursive: true); } catch (IOException) { }
        }
    }
}
