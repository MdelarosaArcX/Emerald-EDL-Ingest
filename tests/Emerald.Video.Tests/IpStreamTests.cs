using Emerald.Core;
using Emerald.Deltacast;
using Emerald.Video;
using System.Diagnostics;
using Xunit;

namespace Emerald.Video.Tests;

/// <summary>
/// The IP stream, in and out: frames from a network evened out to one per tick, the clock that
/// paces them without a card, addresses written down without their keys, the ffmpeg commands, and
/// the tap on air that must never hold air up.
/// </summary>
public sealed class IpStreamTests
{
    private const int Bytes = 64;

    private static byte[] Frame(FrameRegulator r, byte mark)
    {
        byte[] f = r.Rent();
        f[0] = mark;
        return f;
    }

    private static FrameRegulator Regulator(int prebuffer = 3, int maxQueue = 6, int hold = 4) =>
        new(Bytes, prebuffer, maxQueue, hold);

    [Fact]
    public void Nothing_is_taken_until_the_store_is_filled_and_then_one_frame_a_tick_in_order()
    {
        FrameRegulator r = Regulator();
        int gen = r.Reset();

        // Before anything: black, not a frame.
        Assert.Equal(RegulatedKind.Black, r.Pull().Kind);

        r.PushVideo(gen, 0, Frame(r, 10));
        r.PushVideo(gen, 1, Frame(r, 11));
        Assert.Equal(RegulatedKind.Black, r.Pull().Kind);

        r.PushVideo(gen, 2, Frame(r, 12));

        for (byte want = 10; want <= 12; want++)
        {
            RegulatedFrame f = r.Pull();
            Assert.Equal(RegulatedKind.Fresh, f.Kind);
            Assert.Equal(want, f.Video[0]);
        }
    }

    [Fact]
    public void A_frame_late_shows_the_last_again_and_a_stream_gone_goes_to_black()
    {
        FrameRegulator r = Regulator(prebuffer: 1, hold: 4);
        int gen = r.Reset();

        r.PushVideo(gen, 0, Frame(r, 7));
        Assert.Equal(7, r.Pull().Video[0]);

        // Late: the same picture, and silence.
        RegulatedFrame again = r.Pull();
        Assert.Equal(RegulatedKind.Repeated, again.Kind);
        Assert.Equal(7, again.Video[0]);
        Assert.Null(again.Audio);

        // Still away past the hold: black.
        for (int i = 0; i < 3; i++) Assert.Equal(RegulatedKind.Repeated, r.Pull().Kind);
        RegulatedFrame black = r.Pull();
        Assert.Equal(RegulatedKind.Black, black.Kind);
        Assert.Equal(0x80, black.Video[0]);
        Assert.Equal(0x10, black.Video[1]);

        // Back: the picture again.
        r.PushVideo(gen, 1, Frame(r, 8));
        Assert.Equal(RegulatedKind.Fresh, r.Pull().Kind);
    }

    [Fact]
    public void A_rush_lets_the_oldest_go_so_the_delay_does_not_grow()
    {
        FrameRegulator r = Regulator(prebuffer: 2, maxQueue: 4);
        int gen = r.Reset();

        for (byte i = 0; i < 10; i++) r.PushVideo(gen, i, Frame(r, i));

        RegulatedFrame f = r.Pull();
        Assert.Equal(6, f.Video[0]);      // 0-5 let go; 7, 8 and 9 still waiting
        Assert.Equal(6, r.Dropped);
    }

    [Fact]
    public void Each_frame_keeps_its_own_sound_however_the_two_arrive()
    {
        FrameRegulator r = Regulator(prebuffer: 1, maxQueue: 3);
        int gen = r.Reset();

        // Sound ahead of the picture, and a rush that drops frames 0 and 1.
        for (long s = 0; s < 6; s++) r.PushAudio(gen, s, [(byte)(100 + s)]);
        for (byte i = 0; i < 5; i++) r.PushVideo(gen, i, Frame(r, i));

        RegulatedFrame f = r.Pull();
        Assert.Equal(2, f.Video[0]);
        Assert.Equal(102, f.Audio![0]);

        Assert.Equal(103, r.Pull().Audio![0]);

        // A frame whose sound has not come: silence, and the sound is not used for a later frame.
        r.PushVideo(gen, 9, Frame(r, 9));
        Assert.Equal(4, r.Pull().Video[0]);
        RegulatedFrame nine = r.Pull();
        Assert.Equal(RegulatedKind.Fresh, nine.Kind);
        Assert.Equal(9, nine.Video[0]);
        Assert.Null(nine.Audio);
    }

    [Fact]
    public void A_frame_waits_for_its_sound_rather_than_going_out_silent()
    {
        FrameRegulator r = Regulator(prebuffer: 2, maxQueue: 8);
        int gen = r.Reset();

        // Pictures 0-5 in, sound only for 0-1 so far: two frames are ready, not six.
        for (byte i = 0; i < 6; i++) r.PushVideo(gen, i, Frame(r, i));
        r.PushAudio(gen, 0, [100]);
        r.PushAudio(gen, 1, [101]);

        Assert.Equal(101 - 1, r.Pull().Audio![0]);
        Assert.Equal(101, r.Pull().Audio![0]);

        // Frame 2's sound has not come: the last picture again, and frame 2 keeps its place.
        RegulatedFrame waiting = r.Pull();
        Assert.Equal(RegulatedKind.Repeated, waiting.Kind);

        r.PushAudio(gen, 2, [102]);
        RegulatedFrame two = r.Pull();
        Assert.Equal(2, two.Video[0]);
        Assert.Equal(102, two.Audio![0]);
    }

    [Fact]
    public void A_stream_whose_sound_stops_goes_on_by_its_picture()
    {
        FrameRegulator r = Regulator(prebuffer: 1, maxQueue: 4);
        int gen = r.Reset();

        r.PushAudio(gen, 0, [1]);
        for (byte i = 0; i < 10; i++) r.PushVideo(gen, i, Frame(r, i));

        RegulatedFrame f = r.Pull();
        Assert.Equal(RegulatedKind.Fresh, f.Kind);
        Assert.Null(f.Audio);
    }

    [Fact]
    public void A_new_connection_throws_away_the_old_and_ignores_its_stragglers()
    {
        FrameRegulator r = Regulator(prebuffer: 1);
        int old = r.Reset();
        r.PushVideo(old, 0, Frame(r, 1));

        int gen = r.Reset();
        Assert.Equal(0, r.Queued);

        r.PushVideo(old, 1, Frame(r, 2));
        Assert.Equal(0, r.Queued);

        r.PushVideo(gen, 0, Frame(r, 3));
        Assert.Equal(3, r.Pull().Video[0]);
    }

    [Fact]
    public void Buffers_go_round_rather_than_being_made_every_frame()
    {
        FrameRegulator r = Regulator(prebuffer: 1);
        int gen = r.Reset();
        var seen = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < 200; i++)
        {
            byte[] f = r.Rent();
            seen.Add(f);
            r.PushVideo(gen, i, f);
            r.Pull();
        }

        Assert.True(seen.Count <= 3, $"{seen.Count} buffers made");
    }

    [Fact]
    public void The_clock_keeps_time_without_drifting()
    {
        using var clock = new FrameClock(25);
        var watch = Stopwatch.StartNew();
        double worst = 0, last = 0;

        for (int i = 0; i < 50; i++)
        {
            clock.Wait();
            double now = watch.Elapsed.TotalMilliseconds;
            worst = Math.Max(worst, now - last);
            last = now;
        }

        // Two seconds of frames in two seconds, give or take a frame, none much later than due.
        Assert.InRange(watch.Elapsed.TotalMilliseconds, 1960, 2080);
        Assert.True(worst < 80, $"a tick came {worst:F0} ms after the last");
    }

    [Theory]
    [InlineData("rtmp://live.example.com/app/SECRETKEY", "rtmp://live.example.com/app/…")]
    [InlineData("srt://10.0.0.5:8890?streamid=read:live&passphrase=hunter22", "srt://10.0.0.5:8890")]
    [InlineData("rtsp://user:pw@10.0.0.5:8554/live", "rtsp://10.0.0.5:8554/live")]
    [InlineData("twitch:somechannel", "twitch:somechannel")]
    public void An_address_is_written_down_without_its_key(string url, string shown)
    {
        Assert.Equal(shown, IpSource.Mask(url));
        Assert.DoesNotContain("SECRET", IpSource.Mask(url));
        Assert.DoesNotContain("hunter", IpSource.Mask(url));
    }

    [Theory]
    [InlineData("twitch:somechannel", "https://www.twitch.tv/somechannel")]
    [InlineData("https://www.twitch.tv/somechannel", "https://www.twitch.tv/somechannel")]
    [InlineData("twitch.tv/somechannel", "https://twitch.tv/somechannel")]
    public void A_twitch_channel_is_known_and_given_to_streamlink_as_its_page(string url, string page)
    {
        var source = new IpSource(url);
        Assert.True(source.IsTwitch);
        Assert.Equal(page, source.TwitchPage);
        Assert.False(new IpSource("srt://host:1").IsTwitch);
    }

    [Fact]
    public void The_reader_makes_the_deck_s_format_with_sound_on_the_pipe()
    {
        CaptureFormat format = CaptureFormat.ForIp(25);
        Assert.Equal(1920, format.Width);
        Assert.Equal(0u, format.Standard);   // 1080p25: what the delay and the transmitter take

        string line = string.Join(" ", IpReaderCommand.Arguments("rtsp://h:8554/live", format, "p1", tracks: 1, pairs: 1));

        Assert.Contains("-rtsp_transport tcp", line);
        Assert.Contains("fps=fps=25:start_time=0", line);
        Assert.Contains("format=uyvy422", line);
        Assert.Contains("-f rawvideo pipe:1", line);
        Assert.Contains(@"\\.\pipe\p1_0", line);
        Assert.Contains("first_pts=0", line);

        string silent = string.Join(" ", IpReaderCommand.Arguments("https://h/x.m3u8", format, "p1", tracks: 0, pairs: 0));
        Assert.Contains("-re", silent);
        Assert.DoesNotContain("pipe\\p1", silent);
        Assert.DoesNotContain("0:a:", silent);
    }

    [Fact]
    public void Every_audio_track_of_a_stream_is_read_to_a_pipe_of_its_own()
    {
        string line = string.Join(" ", IpReaderCommand.Arguments("srt://h:8890", CaptureFormat.ForIp(25), "p1", tracks: 3, pairs: 3));

        Assert.Contains(@"-map 0:a:0 ", line);
        Assert.Contains(@"-map 0:a:2 ", line);
        Assert.DoesNotContain("0:a:3", line);
        Assert.Contains(@"\\.\pipe\p1_0", line);
        Assert.Contains(@"\\.\pipe\p1_2", line);
        Assert.Contains("channel_layouts=stereo", line);          // a mono track on both sides

        // Not merged inside ffmpeg: a merge held the picture back to the slowest track.
        Assert.DoesNotContain("amerge", line);
        Assert.DoesNotContain("-filter_complex", line);

        // More tracks than the recording's pairs: the extra are left out.
        Assert.DoesNotContain("0:a:1", string.Join(" ", IpReaderCommand.Arguments("srt://h", CaptureFormat.ForIp(25), "p1", tracks: 3, pairs: 1)));
    }

    [Fact]
    public void The_tracks_are_put_side_by_side_frame_by_frame_whatever_order_they_arrive_in()
    {
        var out_ = new List<(long Seq, byte[] Chunk)>();
        var merger = new TrackMerger(tracks: 2, pairs: 3, samples: 2, (s, c) => out_.Add((s, c)));

        static byte[] Stereo(short l, short r) => [.. BitConverter.GetBytes(l), .. BitConverter.GetBytes(r), .. BitConverter.GetBytes(l), .. BitConverter.GetBytes(r)];

        merger.Add(1, 0, Stereo(30, 40));       // the second track first
        Assert.Empty(out_);
        merger.Add(0, 0, Stereo(10, 20));

        (long seq, byte[] chunk) = Assert.Single(out_);
        Assert.Equal(0, seq);
        Assert.Equal(2 * 6 * 2, chunk.Length);  // two samples, three pairs
        short Ch(int sample, int channel) => BitConverter.ToInt16(chunk, (sample * 6 + channel) * 2);
        Assert.Equal(10, Ch(1, 0));
        Assert.Equal(20, Ch(1, 1));
        Assert.Equal(30, Ch(1, 2));
        Assert.Equal(40, Ch(1, 3));
        Assert.Equal(0, Ch(1, 4));              // the pair the stream does not have: silent
    }

    [Fact]
    public void A_track_that_stops_does_not_hold_the_others()
    {
        var sent = new List<long>();
        var merger = new TrackMerger(tracks: 2, pairs: 2, samples: 1, (s, _) => sent.Add(s));

        for (long s = 0; s <= TrackMerger.MaxAhead; s++) merger.Add(0, s, new byte[4]);

        // The first goes on without the silent track, rather than everything waiting for it.
        Assert.Equal([0L], sent);

        // And a late part of a frame already gone is not sent twice.
        merger.Add(1, 0, new byte[4]);
        Assert.Equal([0L], sent);
    }

    [Fact]
    public void The_tracks_are_counted_from_what_ffmpeg_says_the_stream_holds()
    {
        const string said = """
            Input #0, mpegts, from 'srt://h:8890':
              Duration: N/A, start: 1.4, bitrate: N/A
              Stream #0:0[0x100]: Video: h264 (High), yuv420p, 1280x720, 30 fps
              Stream #0:1[0x101](eng): Audio: aac (LC), 48000 Hz, stereo, fltp
              Stream #0:2[0x102](spa): Audio: aac (LC), 48000 Hz, stereo, fltp
              Stream #0:3[0x103]: Data: bin_data
            At least one output file must be specified
            """;

        Assert.Equal(2, IpReaderCommand.AudioTracksIn(said));
        Assert.Equal(0, IpReaderCommand.AudioTracksIn("  Stream #0:0: Video: h264, 1280x720"));
        Assert.Null(IpReaderCommand.AudioTracksIn("rtsp://h/x: Connection refused"));
    }

    [Fact]
    public void Counting_the_tracks_asks_ffmpeg_to_list_them()
    {
        if (Ffmpeg.Locate(null) is not { } ffmpeg) return;

        string file = Path.Combine(Path.GetTempPath(), $"emerald-tracks-{Guid.NewGuid():N}.ts");
        var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg,
            "-hide_banner -loglevel error -y -f lavfi -i testsrc=size=64x48:rate=25:duration=1 " +
            "-f lavfi -i sine=duration=1 -f lavfi -i sine=frequency=880:duration=1 -map 0:v -map 1:a -map 2:a " +
            $"-c:v libx264 -c:a aac \"{file}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        make.WaitForExit(30000);

        try
        {
            Assert.Equal(2, IpReaderCommand.CountAudioTracks(ffmpeg, file, TimeSpan.FromSeconds(20)));
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public void The_preview_reads_a_small_picture_with_its_sound_for_the_meters()
    {
        string line = string.Join(" ", IpReaderCommand.PreviewArguments("rtsp://h:8554/stream1", 480, 270, 12, "pv", tracks: 2));
        Assert.Contains(@"\\.\pipe\pv_1", line);

        Assert.Contains("-rtsp_transport tcp", line);
        Assert.Contains("scale=480:270:force_original_aspect_ratio=decrease", line);
        Assert.Contains("fps=12,format=bgra", line);
        Assert.Contains("-f rawvideo pipe:1", line);
        Assert.Contains(@"\\.\pipe\pv_0", line);
        Assert.Contains("-y", line);

        Assert.DoesNotContain(@"pipe\pv", string.Join(" ", IpReaderCommand.PreviewArguments("rtsp://h/x", 480, 270, 12, "pv", tracks: 0)));
    }

    [Fact]
    public void Settings_changed_in_one_window_are_carried_into_another_s_copy()
    {
        var live = new AppSettings { WebStreamEnabled = true, WebStreamUrl = "rtsp://10.0.0.2:8554/onair", WebStreamBitrateKbps = 3000 };
        WebStreamSettings s = WebStreamSettings.From(live);

        Assert.True(s.Enabled);
        Assert.Equal("rtsp://10.0.0.2:8554/onair", s.Url);

        var other = new AppSettings();
        s.WriteTo(other);
        Assert.True(other.WebStreamEnabled);
        Assert.Equal(3000, other.WebStreamBitrateKbps);
    }

    [Theory]
    [InlineData(24, 8u)]
    [InlineData(30, 1u)]
    [InlineData(50, 10u)]
    [InlineData(29, 0u)]
    public void An_ip_stream_comes_in_as_a_1080_progressive_standard(int rate, uint standard)
    {
        CaptureFormat f = CaptureFormat.ForIp(rate);
        Assert.Equal(standard, f.Standard);
        Assert.False(f.IsInterlaced);
        Assert.Equal(1080, f.Height);
    }

    [Fact]
    public void The_stream_out_has_h264_aac_and_opus_and_suits_the_address()
    {
        VideoFormat f = VideoFormats.Default;

        string rtsp = string.Join(" ", WebStreamCommand.Arguments(f, "w1", "rtsp://127.0.0.1:8554/onair", 4500, null));
        Assert.Contains("-c:v libx264", rtsp);
        Assert.Contains("-bf 0", rtsp);
        Assert.Contains("-g 25", rtsp);
        Assert.Contains("-c:a aac", rtsp);
        Assert.Contains("-c:a:1 libopus", rtsp);
        Assert.Contains("-f rtsp -rtsp_transport tcp rtsp://127.0.0.1:8554/onair", rtsp);

        // RTMP carries one audio track, and not Opus.
        string rtmp = string.Join(" ", WebStreamCommand.Arguments(f, "w1", "rtmp://h/live/k", 4500, null, pairs: 3));
        Assert.Contains("-f flv", rtmp);
        Assert.DoesNotContain("libopus", rtmp);
        Assert.DoesNotContain("[p1]", rtmp);
        Assert.Contains("-f mpegts", string.Join(" ", WebStreamCommand.Arguments(f, "w1", "srt://h:8890", 4500, null)));

        string gpu = string.Join(" ", WebStreamCommand.Arguments(f, "w1", "rtsp://h/x", 4500, ProxyEncoder.H264Nvenc));
        Assert.Contains("h264_nvenc", gpu);
        Assert.DoesNotContain("hevc", gpu);
    }

    [Fact]
    public void Every_pair_on_air_goes_out_as_a_track_of_its_own_with_ch_1_2_again_for_webrtc()
    {
        string line = string.Join(" ", WebStreamCommand.Arguments(VideoFormats.Default, "w1", "rtsp://h:8554/onair", 4500, null, pairs: 3));

        Assert.Contains("-f s16le -ar 48000 -ac 6", line);
        Assert.Contains("asplit=4[s0][s1][s2][s3]", line);
        Assert.Contains("[s0]pan=stereo|c0=c0|c1=c1[p0]", line);
        Assert.Contains("[s1]pan=stereo|c0=c2|c1=c3[p1]", line);
        Assert.Contains("[s2]pan=stereo|c0=c4|c1=c5[p2]", line);
        Assert.Contains("[s3]pan=stereo|c0=c0|c1=c1[opus]", line);
        Assert.Contains("-map [p0] -map [p1] -map [p2] -map [opus]", line);
        Assert.Contains("-c:a:3 libopus", line);
        Assert.Contains("title=CH 5-6", line);
    }

    [Fact]
    public void Air_s_channels_are_laid_side_by_side_a_pair_at_a_time()
    {
        short[] Ch(short v) => Enumerable.Repeat(v, 4).ToArray();

        byte[] four = WebStream.Interleave([Ch(1), Ch(2), Ch(3), Ch(4)], 4, 2);
        Assert.Equal(4 * 4 * 2, four.Length);
        Assert.Equal(3, BitConverter.ToInt16(four, (1 * 4 + 2) * 2));   // sample 1, CH 3

        // Fewer channels than pairs: silence where there are none; one channel is both sides.
        byte[] mono = WebStream.Interleave([Ch(7)], 4, 2);
        Assert.Equal(7, BitConverter.ToInt16(mono, 2));
        Assert.Equal(0, BitConverter.ToInt16(mono, 4));

        Assert.All(WebStream.Interleave(null, 4, 1), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Sound_from_a_stream_loads_into_the_meters_as_it_would_off_the_card()
    {
        using var reader = new SdiAudioReader(SdiAudioReader.MaxChannels, 25);
        var bytes = new byte[1920 * 4];

        for (int s = 0; s < 1920; s++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(s * 4), (short)(s + 1));
            BitConverter.TryWriteBytes(bytes.AsSpan(s * 4 + 2), (short)-(s + 1));
        }

        Assert.Equal(1920, reader.Load(bytes, bytes.Length, 2));
        Assert.Equal(1, reader.PairsPresent());
        Assert.Equal(5, reader.Channels[0][4]);
        Assert.Equal(-5, reader.Channels[1][4]);

        // Interleaved for a two-pair recording: the second pair silent, in its place.
        var into = new byte[1920 * 8];
        Assert.Equal(1920 * 8, reader.Interleave(into, 4));
        Assert.Equal(5, BitConverter.ToInt16(into, 4 * 8));
        Assert.Equal(0, BitConverter.ToInt16(into, 4 * 8 + 4));
    }

    /// <summary>An air output that takes a frame every 40 ms, as a card does.</summary>
    private sealed class SlowCard(VideoFormat format) : ISdiOutput
    {
        public int Pushed;
        public VideoFormat Format => format;
        public bool PushFrame(byte[] frame, IReadOnlyList<short[]>? audioChannels = null) { Pushed++; return true; }
        public byte[] BlackFrame() => new byte[format.FrameBytes];
        public void Dispose() { }
    }

    [Fact]
    public void The_tap_hands_every_frame_to_air_and_returns_at_once_even_with_the_stream_off()
    {
        var card = new SlowCard(VideoFormats.Default);
        var tap = new WebStreamTap(card);
        var frame = new byte[VideoFormats.Default.FrameBytes];

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) Assert.True(tap.PushFrame(frame, [new short[1920], new short[1920]]));

        Assert.Equal(100, card.Pushed);
        Assert.True(watch.ElapsedMilliseconds < 500, $"{watch.ElapsedMilliseconds} ms for 100 frames");
        Assert.Same(card, AirOutputs.Card(tap));
    }

    [Fact]
    public void Without_a_card_air_is_paced_by_the_clock()
    {
        using var output = new SoftClockOutput(VideoFormats.Default);
        byte[] black = output.BlackFrame();

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 26; i++) output.PushFrame(black);

        Assert.InRange(watch.Elapsed.TotalMilliseconds, 960, 1080);
        Assert.Equal(0x10, black[1]);
    }
}
