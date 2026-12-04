# 5. Video and media processing

Line references are to commit `dd8e4a7`. Unless stated, nothing here was measured on hardware: figures are read or calculated from the code.

## Inputs and outputs

| Direction | Source or destination | Format |
|---|---|---|
| In | SDI receiver | UYVY 8-bit 4:2:2 plus embedded audio |
| In | Media files, through ffmpeg | Anything ffmpeg reads, conformed to the output format |
| In | Audio bed files, through ffmpeg | Playout and cues: 48 kHz stereo after conversion. Recording: encoded at the file's own channel count, and its own rate unless a non-48 kHz output rate is chosen. |
| Out | SDI transmitter | 1080p UYVY plus embedded audio |
| Out | `low\` | H.264 and AAC in MP4 |
| Out | `high\` | DNxHD 145 and AAC in MOV |
| Out | Speakers | 48 kHz stereo, monitoring only |
| In (option) | IP stream, through ffmpeg | RTSP, SRT, RTMP, HLS, or a Twitch channel through streamlink. Made into 1080p UYVY at the deck's rate. Every audio track (up to 8) as a 48 kHz stereo pair: the first CH 1-2, the second CH 3-4. |
| Out (option) | IP stream of air, to MediaMTX | H.264 (on the video card where there is one), an AAC track for every pair on air, and CH 1-2 again as Opus for WebRTC. RTMP: CH 1-2 only. |

## IP streams, in and out

Both are options. **The SDI card stays the default input and the only air output** unless they are switched on. One extra program serves the network side: MediaMTX (free), configured by [tools/mediamtx/mediamtx.yml](../tools/mediamtx/mediamtx.yml).

The ffmpeg processes these run are long-lived: the IP input reader, the capture page's preview, and the IP stream's encoder. Each is put in a kill-on-close job object (`ChildProcessJob`, `src/Emerald.Core/ChildProcessJob.cs`), so it ends with Emerald however Emerald ends. Before this, an encoder was found still running after Emerald had closed.

```mermaid
flowchart LR
    OBS[OBS / phone] -->|SRT or RTMP| MTX[MediaMTX]
    TW[Twitch channel] -->|streamlink link| IPI
    MTX -->|rtsp://.../live| IPI[IpInput: ffmpeg reader]
    IPI --> REG[FrameRegulator] --> CLK[FrameClock, one frame per frame time]
    CLK --> CAP[SdiCapture: recorder, delay line, preview, meters]
    CAP --> AIR[Delay / Live Edit / Playback]
    AIR -->|PushFrame| TAP[WebStreamTap]
    TAP --> CARD[SDI card]
    TAP -->|copy, never waits| WS[WebStream: own clock, ffmpeg] -->|rtsp://.../onair| MTX
    MTX -->|WebRTC :8889, HLS :8880| VIEW[Phones and browsers]
```

### In: the capture deck's Input

- **Input: SDI card / IP stream** on the capture deck. Chosen before recording, locked while recording. Old settings files have no `captureInput` and record from the card.
- `SdiCapture.Run` asks an `ICaptureInput` for each frame. `SdiInput` holds exactly the card calls it always made. `IpInput` stands in for it. Everything after a frame is in hand (encoder, delay line, preview, meters, midnight) is the same code for both.
- **Several audio tracks** (an encoder sending a language on each): the tracks are counted before each connection (`IpReaderCommand.CountAudioTracks`, ffmpeg's own list of the stream). Each is recorded as a pair of its own, in order, mono tracks on both sides, as a card feed with several pairs would be. ffmpeg writes each track to a pipe of its own (`IpReaderCommand.PipeFor`), and `TrackMerger` puts them side by side, frame by frame. Merged inside ffmpeg, the merge waited on the slowest track and held the picture with it: a three-language stream came in at a third of its frame rate. A track that stops does not hold the others for more than a second. The count at the first connection fixes the recording's pairs. A stream that comes back with fewer tracks gets silent pairs in their place; extra ones are left out. The deck's preview meters show every track before recording.
- `IpInput` runs an ffmpeg child (`IpReaderCommand`): the picture is fitted inside 1920x1080 with black either side, deinterlaced only where interlaced, and made exactly the deck's rate (`fps=...:start_time=0`). Sound is resampled to 48 kHz stereo and padded from 0, so frame n and sound chunk n are the same moment. It probes the stream for 1 s, not ffmpeg's 5.
- `FrameRegulator` turns what the network delivers into one frame per tick:
  - It fills a store of a third of a second before taking anything.
  - A frame is ready only when its sound has arrived too. ffmpeg writes the sound a few frames behind the picture.
  - One frame short shows the last picture again. Short for 3 ticks fills the store again.
  - Gone for a second shows black (`ipinput.lost`, then `ipinput.back`). A rush over two thirds of a second lets the oldest frames go.
- `FrameClock` paces the frames with no card: deadlines counted from the start, a high-resolution waitable timer, the last millisecond spun.
- A stream that stops is reconnected by itself, 1 s after ffmpeg stops (`ipinput.reconnect`). A stream with no sound is read again without it, and silence is recorded.
- The format reported is a real 1080p standard (`CaptureFormat.ForIp`), so the delay line and the transmitter take it as they would a receiver's.
- Addresses are written to the log without their stream keys, passwords or passphrases (`IpSource.Mask`).
- A Twitch channel (`twitch:name` or a twitch.tv link) is turned into a playlist by `streamlink --stream-url`, found on PATH or at `streamlinkPath`. It is 5-15 s behind live and can carry Twitch's ads.
- Before recording, the deck shows a live preview of the stream (`IpPreview`): a quarter-size picture at 12 frames a second, and its sound on the meters and the speaker monitor. It retries every 2 s while the stream is away. It stops the moment Record is pressed, and the recorder's own picture is shown from then. It comes back when recording stops.

Measured with a three-language stream (440, 880 and 1320 Hz on three tracks) through MediaMTX: the recording had three pairs with the right tone on each, the picture had no gaps, and the IP stream of air carried three AAC tracks with the same tones over RTSP and HLS, plus Opus for WebRTC.

Measured with ffmpeg sending SRT in place of OBS:
- 750 of 750 frames, one every 40.0 ms (worst 41.8 ms).
- Picture and sound in step in both files.
- A 3 s outage cost about 6 s of black and silence, then went on by itself.
- A portrait 60 fps stream with no sound recorded upright with black sides, with silence.

### Out: the playback deck's IP stream

- **IP stream ON/OFF** on the playback deck, with the address it is sent to and the pages viewers open. Off by default (`webStreamEnabled`).
- The same switch and address are in **Live Edit's Go Live** pop-up ("Also send air to phones and browsers"). Changing either changes both.
  - `WebStream.Current` holds the settings in use.
  - Every window that keeps its own copy of the settings (Live Edit does) takes them from `WebStream.Configured`, so a later save from that window does not undo a change made elsewhere.
- Every air output is opened by `AirOutputs.Open`: the straight delay (`DelayTransmitter`), Live Edit's air (`LiveAirTransmitter`) and the playback deck (`PlayoutService`). It wraps the card's output in `WebStreamTap`.
  - The tap sends each frame to the card first, then offers the same frame to `WebStream`, which copies it and returns.
  - A full store lets a web frame go. Air is never slowed.
  - **The store is bounded even when nothing takes from it.** `FrameRegulator` lets the oldest frame go at the push once it holds twice its queue, not only at the pull. Before 2 December only the pull trimmed it, so an encoder that stopped taking frames left every air frame in memory, about 100 MB a second: an ffmpeg stuck connecting to a server that took the connection and never answered did exactly that for 2 min 45 s, 12 GB, until memory ran out.
  - **A stuck encoder is started again.** `WebStream` ends an ffmpeg that has taken no frame for 10 s and starts another (`webstream.down`, said once). The same store is reused, so the restarts cost nothing. Measured against a server that never answers: 2 minutes, a restart every 13 s, memory flat at 70 MB.
  - Only one output feeds the stream at a time.
- `WebStream` runs one encoder for the whole run of air, on its own `FrameClock`. Through a change of output, it shows the last picture for half a second, then black. Viewers keep one unbroken stream.
- `WebStreamCommand`:
  - H.264 on NVIDIA or Intel where there is one, otherwise libx264 `veryfast zerolatency`.
  - A keyframe every second, no B-frames.
  - An AAC track for **every pair on air**, CH 1-2 first, so a player lists the languages and the viewer picks one. In VLC: **Audio → Audio Track**. Browsers' HLS and WebRTC pages play CH 1-2.
  - CH 1-2 again as Opus, for WebRTC, which takes only Opus.
  - The number of pairs follows air: a change of it (another recording on air) restarts the stream, and players reconnect.
  - RTMP carries one track only: CH 1-2 as AAC.
  - RTSP to MediaMTX by default; SRT or RTMP by the address's scheme.
  - If MediaMTX or the encoder stops, it starts again every 3 s (`webstream.down`).
- `airWithoutCard`: no SDI board. `SoftClockOutput` paces air by the computer's clock, and air is the IP stream alone. Not tried on a machine without a card.
- **IP only.** Go Live and tidal lock can go out with no TX port chosen. `AirOutputs.Open` then opens `SoftClockOutput` for that transmission, whatever `airWithoutCard` says, and no card port is held. The IP stream is the only way air goes out, so:
  - choosing IP only (or unticking the last port) switches the IP stream on, and it cannot be switched off while IP only is chosen or on air (Go Live dialog, playback deck);
  - `LiveAirTransmitter` refuses to start with no port and the IP stream off;
  - with a port chosen, the IP stream stays optional, as before.
  - A machine with no board with a TX port is IP only, with nothing else to choose.
- Viewers see the same frames and the same edits as air, arriving later: WebRTC under a second, low-latency HLS 1-3 s. Nothing over IP arrives at the same moment as SDI.

Measured, sent as UDP MPEG-TS, no card:
- Received H.264 High, AAC and Opus.
- The picture levels match what was sent, second by second.
- The tone measures -15.3 dB, exactly what was sent.
- Air's pace stayed at 40.0 ms (worst 42.5 ms) with the stream on.

**The whole chain, through MediaMTX v1.21.4 with [tools/mediamtx/mediamtx.yml](../tools/mediamtx/mediamtx.yml), on one PC:**
- "OBS" (ffmpeg) sent SRT to MediaMTX.
- Emerald recorded it from `rtsp://127.0.0.1:8554/live`: 750 of 750 frames.
- A 5 s delay line fed the real `DelayTransmitter`, with no card (`SoftClockOutput`).
- Air went out as the IP stream to `rtsp://127.0.0.1:8554/onair`, and was watched three ways.

The picture stepped its grey level every second, so each viewer's first sight of a step could be timed against the moment Emerald recorded it.

| | Behind the sender / behind air |
|---|---|
| OBS to Emerald's recording | about 1.0 s behind the sender |
| Edge, WebRTC page (`:8889/onair`) | median 0.8 s behind air (0.5 to 1.4 s) |
| Edge, HLS page (`:8880/onair`, low-latency HLS) | median 2.1 s (0.9 to 3.1 s) |
| ffmpeg reading HLS | median 1.5 s |

- MediaMTX received 3 tracks: H264, AAC and Opus.
- WebRTC takes H264 and Opus. "skipping track 2 (MPEG-4 Audio)" in its log is expected.
- HLS carries all three tracks. Edge played it.

**Not yet tried:** real phones (iPhone Safari with the HLS page, Android), OBS and Larix themselves, other computers on the network, and a real SDI card with the stream on.

## Recording flowchart

```mermaid
flowchart TD
    A["SdiCapture.Start"] --> B["Create the recording's low and high folders"]
    B --> C["RxLease.Acquire: displaces preview"]
    C -- "RxBusyException" --> E0["Fail: receiver busy, or cannot open"]
    C --> D["VHD_OpenBoardHandle, VHD_OpenStreamHandle JOINED"]
    D -- "SDK error" --> E0
    D --> E{"Signal within about 2 s?"}
    E -- "No" --> E1["Fail: no signal"]
    E -- "Yes" --> F["CaptureFormat.FromStandard"]
    F --> G{"Output supports raster?"}
    G -- "No" --> E2["Fail: raster refused"]
    G -- "Yes" --> H["Raise FormatDetected"]
    H -- "Handler throws" --> E0
    H --> I["Set properties, VHD_StartStream"]
    I --> J["DetectPairs: read and discard 2 s of slots"]
    J --> K["Encoder.Open: start ffmpeg"]
    K --> S{"Stop or frame limit?"}
    S -- "No" --> Q{"Midnight frame?"}
    Q -- "Yes" --> R["Swap to next day's encoder, if it opened"]
    Q -- "No" --> L["Lock slot"]
    R --> L
    L -- "Lock fails" --> S
    L --> M["Copy video, OfferVideo"]
    M --> N["Read audio, interleave, OfferAudio"]
    N --> O["Raise Frame for the ring"]
    O --> P["Unlock slot"]
    P --> X{"Once a second: encoder exited?"}
    X -- "No" --> S
    X -- "Yes" --> T["Drain, Finish: close ffmpeg"]
    S -- "Yes" --> T
    T --> U["Close stream and board, dispose lease"]
    E0 --> U
    E1 --> U
    E2 --> U
    U --> V["Raise Finished"]
```

## Capture in order

`SdiCapture.Run`, `src/Emerald.Video/SdiCapture.cs:194`:

1. **Folders** (`:215`). Created by hand, because ffmpeg's segment muxer does not create directories.
2. **Lease** (`:231`). `RxLease.Acquire(board, rx, "recording")`.
3. **Open** (`:239`). Board and stream with `VHD_SDI_STPROC_JOINED`, so slots carry audio. Error 18 becomes "already open in another application - close dCARE".
4. **Detect** (`:262`). Up to 20 tries, 100 ms apart.
5. **Format** (`:277`, table at `:1098`). Unknown standards are assumed to be 1920x1080.
6. **Raster check** (`:284`). DNxHD accepts 1920x1080, 1440x1080 and 1280x720, so PAL and NTSC are refused.
7. **`FormatDetected`** (`:295`), before any frame.
8. **Properties** (`:298`). YUV422_8, slaved transfer, queue depth 4, 200 ms IO timeout (short, so a lost signal is noticed quickly).
9. **Audio pairs** (`:321`). `DetectPairs` reads slots for a full 2 seconds and discards them. The count fixes the encoder's channel layout.
10. **Encoder** (`:345`).
11. **Slot loop** (`:392`):
    - Lock a slot. On failure, count it and `continue`. If no frame has arrived more than 3 seconds after the loop began, `Fail` is called once ("no slots arriving"). This sets `LastError`, so the recording reports as failed even if frames arrive later.
    - **A signal lost mid-recording records black.** `SdiInput` (`src/Emerald.Video/CaptureInput.cs`) treats 600 ms with no frame, after the first, as a lost signal (`capture.signallost`). It stops the stream and hands out black frames with no sound, so the encoder, the delay line and Live Edit go on getting a frame every frame time:
      - The frames already missed before the loss was certain (about 15 at 25 fps) are made up first, one between each tick, so the recording stays as long as the time it has run (`SignalGap`).
      - Black then goes on at the frame rate on a `FrameClock`.
      - Once a second the standard is read again, as the preview does. When it is the recording's own, the stream is started again and the wire's frames take over (`capture.signalback`). A source that comes back in another format stays black, said once (`capture.signalother`): one recording has one format.
      - Measured on TX1 looped into RX1, a 5 s cut in a 20 s recording: 500 frames, 140 of them black and silent, none dropped, picture on both sides, both files 500 frames long.
    - Copy the video into a new array (`:471`), and call `encoder.OfferVideo`. A refusal is a dropped frame.
    - Convert a preview if due, and raise `PreviewFrame`.
    - If the pipe is attached or anything subscribes to `Frame` or `Audio`: read and interleave audio, raise `Audio` with the reader, then substitute silence if the slot was empty. `OfferAudio` runs only once ffmpeg has attached the pipe. Slots before that are paid back later, up to 3 a slot, by repeating the current chunk.
    - Raise `Frame` with video, audio and frame number.
    - Unlock.
    - Once a second: update `PipelineState` and check `Ffmpeg.HasExited`.
    - At most once per 5 s: log drops and add a `DropMark`. Every 30 s: log a `REC` line.
12. **Finish** (`:646`). Drain, report the closing lip-sync figure, then `finally` closes everything and raises `Finished` last.

### Encoder pipes

`SdiCapture.Encoder` (`:780`) is one ffmpeg with two inputs:

| Input | Transport | Writer thread | Queue |
|---|---|---|---|
| Video | ffmpeg stdin, raw UYVY | `capture video writer` | 8 frames |
| Audio | Named pipe `\\.\pipe\edlcap_<pid>_<guid>`, raw PCM | `capture audio writer` | 200 chunks |

**Why two threads and two transports:**

- A process has one stdin.
- ffmpeg opens input 1 only after identifying input 0, so waiting for the pipe connection first would deadlock.
- ffmpeg will not drain more video until it has matching audio, so one writer thread would also deadlock.

**Lip sync.** The pipes carry no timestamps. Alignment is only "how many of each were written". `CaptureSync.AudioChunksDue` (`src/Emerald.Core/CaptureSync.cs`) allows audio only up to the video count, catching up by at most 3 chunks a slot. So a dropped picture drops its sound.

### Audio capture

`SdiAudioReader` asks the card for up to 16 mono channels, at 48 kHz in 16-bit samples, and interleaves them. A failed read steps the request down from 16 to 12, 8, 4, then 2. The encoder gets `pairs × 2` channels, with each pair split into its own AAC track by the filter graph when there is more than one. See [hardware](06_HARDWARE_INTEGRATION.md#audio-on-the-wire).

## ffmpeg commands

All paths go through `ProcessStartInfo.ArgumentList`, so there is no shell quoting. `Ffmpeg.Locate` (`src/Emerald.Video/Ffmpeg.cs:16`) searches the configured path, then beside the executable, then `PATH`, then `C:\ffmpeg\bin`, then `C:\Program Files\ffmpeg\bin`.

### Recording

Built by `RecordingProfile.EncoderArguments`, `src/Emerald.Video/RecordingProfile.cs:274`.

Inputs:

```
-hide_banner -loglevel error -nostdin
-f rawvideo -pix_fmt uyvy422 -s {W}x{H} -r {FrameRate} -i pipe:0
-f s16le -ar {inputSampleRate} -ac {pairs*2} -i \\.\pipe\{pipeName}
-stream_loop -1 -i {bedPath}          (once per added bed)
```

Filter graph, only if needed (`:515`):

```
-filter_complex {chains joined with ;}
[1:a]pan=stereo|c0=c{p*2}|c1=c{p*2+1},asplit=2[p{p}o0][p{p}o1]     (each pair, when pairs > 1)
[{i+2}:a]{bedFilters},asplit=2[b{i}o0][b{i}o1]                      (each adjusted bed)
```

Bed filters (`:555`): `adelay={ms}:all=1` for a positive offset, `atrim=start={s},asetpts=N/SR/TB` for a negative one, `volume={gain}dB`, or `anull`.

Each output, proxy first:

```
-map 0:v:0
-map 1:a:0  or  -map [p{p}o{out}]
-map {i+2}:a:0  or  -map [b{i}o{out}]
-c:v {libx264|hevc_nvenc|h264_nvenc|hevc_qsv|h264_qsv|dnxhd}
-preset p4 -no-scenecut 1 -forced-idr 1 -rc vbr     (NVIDIA)
-preset medium                              (Intel)
-profile:v {main|high} -bf 0 -g {max(1,rate/2)}     (GPU: main for HEVC, high for H.264)
-tag:v hvc1                                 (GPU, HEVC)
-cq {30 HEVC|28 H.264} -b:v 0               (NVIDIA, automatic bitrate)
-global_quality {28 HEVC|25 H.264}          (Intel, automatic bitrate)
-b:v {k}k -maxrate {k}k -bufsize {k*2}k     (GPU, only if a bitrate is chosen)
-threads 6                                  (libx264)
-threads 8 -thread_type slice               (master)
-b:v 145M                                   (master)
-preset veryfast -profile:v high -bf 0 -g {max(1,rate/2)} -sc_threshold 0     (libx264)
-b:v {k}k -maxrate {k}k -bufsize {k*2}k     (libx264, only if a bitrate is chosen)
-pix_fmt {yuv420p|nv12|yuv422p}             (nv12 for Intel)
-c:a aac -b:a {AudioBitrateKbps}k
-ar {AudioSampleRate}                       (only if not 48000)
-metadata:s:a:{p} title=...   -disposition:a:{p} {default|0}          (each pair, only if pairs > 1 or beds exist)
-metadata:s:a:{pairs+i} title={label}   -disposition:a:{pairs+i} 0    (each bed)
-shortest                                   (only if beds exist)
-timecode {HH:MM:SS:FF}                     (single file with a start timecode)
```

Then one of three destinations:

```
-f segment -segment_time {proxy s | 300} -segment_format {mp4|mov} -reset_timestamps 1
    -segment_start_number {start} {root}\{low|high}\{folder}\{prefix}_{MMddyyHHmm}_%d.{ext}

-f {mp4|mov} {root}\{low|high}\{prefix}.{ext}       (single file, no -y, refuses to overwrite)

-f segment -segment_time {s} -segment_format {mp4|mov} -reset_timestamps 1
    -strftime 1 {root}\{low|high}\{prefix}_%Y-%m-%d_%H-%M-%S.{ext}     (legacy: no Names given; only tests reach it)
```

`{root}\low` and `{root}\high` stand for the low-res and high-res folders (`StorePaths.Low` and `StorePaths.High`, `src/Emerald.Video/StorePaths.cs`). Each can be chosen apart, on a drive of its own. `StorePaths.Under(root)` gives the old layout, `low` and `high` inside one folder, and every caller that still has one folder goes through it.

Worked example: 1080p25, one audio pair, default settings.

```
ffmpeg -hide_banner -loglevel error -nostdin -filter_threads 2
 -f rawvideo -pix_fmt uyvy422 -s 1920x1080 -r 25 -i pipe:0
 -f s16le -ar 48000 -ac 2 -i \\.\pipe\edlcap_<pid>_<guid>
 -map 0:v:0 -map 1:a:0 -c:v libx264 -threads 6 -preset veryfast -profile:v high -bf 0 -g 12 -sc_threshold 0
   -pix_fmt yuv420p -c:a aac -b:a 192k
   -f segment -segment_time 30 -segment_format mp4 -reset_timestamps 1 -segment_start_number 1
   <root>\low\<folder>\media_MMddyyHHmm_%d.mp4
 -map 0:v:0 -map 1:a:0 -c:v dnxhd -threads 8 -thread_type slice -b:v 145M -pix_fmt yuv422p -c:a aac -b:a 192k
   -f segment -segment_time 300 -segment_format mov -reset_timestamps 1 -segment_start_number 1
   <root>\high\<folder>\media_MMddyyHHmm_%d.mov
```

Why these flags:

| Flag | Reason in the code |
|---|---|
| `-threads`, `-thread_type slice`, `-filter_threads` | ffmpeg's defaults follow the CPU count. On 40 logical CPUs, the command without these limits peaked at 3,775 MB with 191 threads and dropped frames from frame 22. With them it peaked at 360 MB with 40 threads and dropped none (two 20-second runs of each, synthetic picture, no card). DNxHD output was identical by MD5. |
| `-r` on raw input | Raw video has no timestamps |
| `-g rate/2`, `-sc_threshold 0` | A keyframe every half second so the proxy seeks. The comment records an 11-second gap before this. |
| `-bf 0` | No frame reordering, for backward stepping |
| `veryfast` | Keeps CABAC and motion search, unlike `ultrafast` |
| `pan`, not `channelsplit` | The channel layout of raw PCM is a guess |
| `asplit` | A filter output can be mapped only once |
| `-reset_timestamps 1` | Each segment starts at zero |
| `-segment_time` per output | The proxy takes the deck's segment length; the master is always `RecordingProfile.MasterSegmentSeconds` (300 s). Changing the deck setting never changes the master. |
| No `-strftime` on segments | Under it `%d` means day of month, so every segment overwrites one file (`src/Emerald.Core/RecordingSequence.cs:27`) |

### Decoding for air

`FrameSource.Open`, `src/Emerald.Video/FrameSource.cs:67`:

```
-hide_banner -loglevel error -nostdin
[-accurate_seek -ss {seconds:F3}]
-threads 4 -i {mediaPath} -an
-vf [setpts=PTS/{speed},]scale={W}:{H}:force_original_aspect_ratio=decrease,pad={W}:{H}:(ow-iw)/2:(oh-ih)/2:color=black,fps={rate}
-pix_fmt uyvy422 -f rawvideo pipe:1
```

This letterboxes, conforms the rate and drops audio. There is no deinterlacer in the chain.

`AudioSource.Open`, `src/Emerald.Video/AudioSource.cs:96`:

```
-hide_banner -loglevel error -nostdin
[-ss {seconds:F3}]
-i {mediaPath}
[-af {atempo=2,...|atempo=0.5,...}atempo={rest}]          (chained above 2 or below 0.5)
[-map 0:a:{streamIndex}]
-vn -ar 48000 -ac 2 -f s16le pipe:1
```

`AudioSource` keeps a rolling 3-second buffer per channel and decodes up to 1.5 seconds ahead. `ReadFrame` takes a position **in samples** and returns silence for anything not decoded, so a live offset change needs no ffmpeg restart.

### Other commands

| Purpose | Location | Arguments |
|---|---|---|
| Probe | `src/Emerald.Media/MediaProbe.cs:170` | `ffprobe -v error -print_format json -show_format -show_streams {path}` |
| Export (below-normal CPU, very low disk priority) | `src/Emerald.Media/RangeExport.cs:165` | `ffmpeg -hide_banner -loglevel error -nostdin -y -f concat -safe 0 -i {list} -ss {from} -t {length} -c copy -avoid_negative_ts make_zero {output}` |
| Export preview (the same priorities) | `src/Emerald.Media/RangeExport.cs:299` | `ffmpeg -hide_banner -loglevel error -nostdin -y -i {export} -c:v libx264 -preset veryfast -profile:v high -crf 20 -pix_fmt yuv420p -bf 0 -g {max(1,rate/2)} -sc_threshold 0 -c:a aac -b:a 192k {name}.preview.mp4` |
| Waveform (the same priorities; one at a time; cached on disk) | `src/Emerald.Media/Waveform.cs:123` | `ffmpeg -v error -nostdin -i {path} -vn -ac 1 -ar 8000 -f s16le -acodec pcm_s16le -` |
| Thumbnail | `src/Emerald.App/ClipThumbnails.cs:73` | `ffmpeg -hide_banner -loglevel error -nostdin -y -threads 2 -ss 1 -i {clip} -frames:v 1 -vf scale=294:-1 {cache}.png` |

**Listing the store.** `MediaLibrary.List` does not start ffprobe for the recorder's own segments. `MediaCodec.ReadSegment` reads the same facts from the container when the file has one H.264 or HEVC video track and at most one AAC track. Anything else, including a recording with several audio tracks, a timecode track, a file outside a recording folder or the segment still being written, goes to ffprobe. Measured on a store of 686 proxies during a recording: a fresh process listed it in about 0.3 s, against 10.9 s before, and the 685 closed segments gave the same fields and lengths as ffprobe. The disk cache was already warm for the after figures. A file deleted during a listing is now skipped. Before, it ended the listing, and on a store at its size limit the first listing could come back empty.

**Reading the store gently.** The recording drive is often one spinning disk, where more readers mean more seeking, not more speed. So:

- `StoreIndex` opens 2 files at a time (it was 6).
- `MediaLengths` (`src/Emerald.Media/MediaLengths.cs`) reads each finished file's picture length once for the whole app, keyed on path, length and write time. `StoreIndex` and `StorageWarden` share it, so a master is not opened twice.
- `BackgroundPriority.Apply` (`src/Emerald.Core/BackgroundPriority.cs`) puts the waveform, export and export-preview ffmpegs at below-normal CPU priority and very low I/O priority (`NtSetInformationProcess`, `ProcessIoPriority` 0). Windows then serves the recorder's writes first. It is best effort, and never used for anything that feeds the air.
- Waveforms are kept on disk once read. See [waveforms](#waveforms).

### Waveforms

`src/Emerald.Media/Waveform.cs`. A waveform is read by decoding a whole file's sound, which reads the whole file.

- **Disk cache.** `<data folder>\peaks\`, one `.peaks` file per file, named by a hash of its path, length and write time. 50 peaks a second, one byte a peak, so a 30-second segment is about 1.5 KB. A file that changes is read again.
- **Kept while used.** Reading a cached waveform touches the file. `SweepCache` runs at startup and deletes `.peaks` files not used for `max(30, logRetentionDays)` days.
- **One at a time.** Live Edit runs one waveform ffmpeg at a time (it was two).
- **Every track in one read.** `Waveform.Tracks` mixes each track to mono and reads them side by side, so four tracks cost one pass over the file. Each has its own `.peaks` file.
- **Overlays.** An overlay's waveform is read from its `.preview.mp4` when there is one, not from a DNxHD export of gigabytes.

## Recording profile

`src/Emerald.Video/RecordingProfile.cs:99`. One ffmpeg writes both outputs in one pass.

| | `LowRes`, proxy | `HighRes`, master |
|---|---|---|
| Folder and container | Low-res folder (`low` in the old layout), MP4 | High-res folder (`high` in the old layout), MOV |
| Video | H.264 High or HEVC Main, 4:2:0, **full raster**, on the video card or the CPU | dnxhd, 145 Mb/s, yuv422p, always on the CPU |
| Audio | AAC | AAC |

**Proxy encoder.** The Capture deck's **Proxy encoder** setting (`recordingGpuProxy`) offers *Auto (GPU if installed)*, the default on every installation, and *CPU only*. `GpuEncoder.Choose` settles the encoder once per recording, before the receiver stream starts, and the encoder started for the next day's folder uses the same choice. It takes these steps:

1. Read the display adapters from the registry and pick out NVIDIA and Intel. On a machine with both, NVIDIA is tried first.
2. Ask Media Foundation for an HEVC decoder. Without one, HEVC isn't tried, because every viewer in the application plays the proxy through `MediaElement`.
3. Try each candidate in order with two black frames and the recording's own options: HEVC then H.264. The first that works is used.
4. If none works, or no card is found, use `libx264`.

The log line that starts `Capture: proxy on` gives the encoder and the reason.

- **This plant today: `libx264`.** The RTX 3060 is found, but the installed ffmpeg (2026-07-23 build) needs NVIDIA driver 610 or newer and the driver is 560.94. After a driver update it would choose H.264 on the card.
- **HEVC can't be played here.** Media Foundation reports 0 HEVC decoders, and `MediaElement` fails on an HEVC proxy with "Cannot find the media file". An installed decoder is what would make HEVC eligible. Store-packaged decoders are not counted, so one may be missed. That leaves the proxy on H.264, which plays. Playback of an HEVC proxy with a decoder installed has not been tested.
- **Intel has not been run.** This plant has no Intel graphics. The Quick Sync options, quality values and keyframe spacing are untested, and only the failure path has been seen ("Error creating a MFX session"), which falls through as intended.
- **AMD** cards are not used. The proxy goes on the CPU.
- **ffmpeg 6.1.1 can't record here.** With the 8-frame queue it stops taking frames after about 10, with any encoder, because it waits for more audio than the recorder sends. It was used only to measure NVENC, with `-probesize 32 -analyzeduration 0` added on the audio input.
- **Measured.** Recorder's arguments under ffmpeg 6.1.1, synthetic picture, 20 s runs at 1080p25, 0 frames dropped in all of them: `libx264` about 5.3 cores and 361 MB; `h264_nvenc` about 2.4 cores and 435 MB; `hevc_nvenc` about 2.4 cores and 418 MB.
- **Size and quality.** On real 10-second segments, against `libx264` at 3,601 kb/s on the same 4 segments (SSIM 0.9892 on average): `h264_nvenc` at level 28 was 3,427 kb/s (0.9899), and `hevc_nvenc` at level 30 was 2,672 kb/s (0.9884). HEVC saves less than usual here because the proxy has no B-frames and a keyframe every half second.
- **Risk.** Both files come from one ffmpeg, so a GPU fault that ends that process stops both, the same as any other encoder exit. This has not been tested. *CPU only* removes that dependency.

Defaults: automatic proxy bitrate, 192 kb/s audio, 48 kHz, 30-second proxy segments, 5-minute master segments. Choices are limited to lists (`:166`), so an unlisted value in settings falls back to the default and never reaches ffmpeg:

| Setting | Offered values |
|---|---|
| Proxy bitrate | Auto (0), 1500, 3000, 5000, 8000 kb/s |
| Audio bitrate | 128, 192, 256, 320 kb/s |
| Sample rate | 48000, 44100, 32000 Hz |
| Proxy segment length | 10, 15, 30, 60, 120, 300 s. 600 was removed so a proxy is never longer than a master; a saved 600 falls back to 30. The master is fixed at 300 s. |

A title of `capture` silently becomes `media` (`RecordingSequence.cs:65`). `SanitisePrefix` replaces invalid characters and `%`, and caps the prefix at 60 characters.

## File segmentation

- Each recording has a folder stamped `yyyy-MM-dd_HH-mm-ss` when Record was pressed.
- Files are `<prefix>_<MMddyyHHmm>_<N>`, where N starts at 1 per folder and is not padded.
- A segment's position on the timeline is the folder's start plus the length of the segments before it, worked out by `StoreIndex.LayEndToEnd` (`src/Emerald.Media/StoreIndex.cs`). Proxies and masters are each laid out on their own lengths.
- **Master and proxy are cut at different lengths.** The master runs 5 minutes and the proxy 10 s to 5 min, so one master holds several proxies, and a proxy can straddle two masters. A proxy is given the masters its span of the clock falls in (`CapturedClip.Masters`). Recordings made when both were cut alike still pair one to one, because that is the same rule.
- **Why the split.** The proxy is cut short so the newest material can be played soon after it is recorded. The master is only read by an export, which can wait. Cut at the proxy's length, a 10 s proxy also meant 8,640 masters a day, each listed and tracked.
- The newest master is open for up to 5 minutes. While it is, `HasMaster` is false for the proxies inside it and the Capture Media list says "master in-progress".

An open segment has no index until it closes, so the player cannot read it. `HeldPicture` covers that gap from the ring.

## Midnight rollover

Segmented recordings only (`src/Emerald.Video/SdiCapture.cs:375`, `:395`).

- `RecordingSequence.FramesToNextDay` computes the frame at which folder start plus frames recorded reaches 00:00:00.
- Ten seconds ahead, `OpenForDay` starts the next encoder on a task, because starting ffmpeg on the slot loop would cost frames.
- At that frame, `encoder` swaps, `old.Finish` runs on a task, and `Rolled` is raised.
- The new folder is `yyyy-MM-dd_00-00-00` and numbering restarts at 1.
- The receiver, frame count and rings carry on.
- If `OpenForDay` fails, `capture.rollfailed` is logged and the recording stays in the old folder until the next midnight.

The count starts from the folder stamp, while frame 0 comes at least 2 seconds later because of `DetectPairs`. So the new folder's "00:00:00" picture is captured at least 2 seconds after real midnight. The timeline stays self-consistent but sits behind the station clock. This is a [verified issue](11_TECHNICAL_ASSESSMENT.md).

## Delay line

A ring of raw frames in a memory-mapped file: `src/Emerald.Video/DelayLine.cs`.

- **Location:** `tidalLockRingFolder`, default `%LOCALAPPDATA%\Emerald\delay`, named `tidal-<pid>-<guid>.ring`. A folder on the same drive as either recording folder is refused: `App.TidalLockRingFolder` uses the default instead and logs `delay.samedisk` once (unless the default is on that drive too).
- **Write load:** while a delay is held the ring takes roughly 80 to 100 MB/s of writes (measured on the plant machine, 420 s ready line on C:). That is inherent to holding that much picture. Only a shorter delay and headroom, or **Delay ready** Off, reduce it. Creating the ring takes milliseconds: it does not zero-fill the file first (tested).
- **Memory:** about 4 s of the ring stays in the working set, plus up to 15 s for a reader close behind the writer. A flusher thread writes the ring to its file half a second behind the writer, so nothing piles up as dirty memory, and a transmitter a delay behind reads its frames back from the standby cache. `FlushedThrough` and the Memory gauge "ring not yet on disk" show how far behind the disk is.
- **Disk:** the ring file is sparse (`FSCTL_SET_SPARSE`), so it takes disk only for the frames it holds, not its whole length. The flusher thread gives back the space of frames nothing will read again (`ReleaseBehind`, `FSCTL_SET_ZERO_DATA`): everything older than the line's keep distance plus 2 s, but never at or past a transmitter's `DelayHold` (each transmitter holds its read position, including while it plays an insert), never a frame not yet written to disk, and never within 5 s of the writer's next slots. A line keeps its delay (`TargetFrames`); the ready line keeps only the longest delay a transmitter could start with (`ShellWindow.ReadyKeepFrames`: the larger of `liveDelaySeconds`, the deck's delay and Live Edit's resolved delay), not the headroom for inserts. A read of a given-back frame is `Lapped`. At the default 120 s delay with 300 s headroom the ready line takes about 13 GB of C: instead of 41 GB; while Live Edit holds the picture back for inserts it grows by what is held, and shrinks again after. Free space for the whole length is still checked when the ring is made (`Validate`). Measured with a 1080p25 ring on C: (10 s delay, 50 s headroom, 6.2 GB long): about 1.2 to 1.4 GB on disk, flat, every read correct.
- **Layout:** 4096-byte header with magic `EMLDLY01`, then slots at `header + seq % SlotCount * stride`. Each slot has a 64-byte header, video and audio.
- **Audio capacity:** one frame of all 16 channels and 64 samples over. The channel count is in the slot's flags.
- **Free-space guard:** requires size plus 2,000,000,000 bytes, for the whole length, although a sparse ring takes much less.

Sizes at 1080p25 (stride 4,182,016 bytes, 50 guard slots):

| Holds | Slots | File size |
|---|---|---|
| 60 s | 1,550 | 6.04 GiB |
| 120 s | 3,050 | 11.9 GiB |
| 300 s | 7,550 | 29.4 GiB |
| 420 s (default ready ring) | 10,550 | 41.1 GiB |

**Writing.** `Offer` runs on the capture thread and never waits: a full 8-frame queue counts as a drop. The `tidal delay writer` thread sets the slot's sequence to -1, copies the data and writes the sequence last.

**Reading.** `TryRead` (`:524`) is lock-free. It checks the sequence, copies into the caller's buffer, applies a memory barrier and re-checks. A mismatch means the frame was overwritten during the read (`Lapped`).

**Pacing.** `DelayPacer.Decide` (`src/Emerald.Video/DelayPacer.cs:65`) is a pure function evaluated in this order:

| # | Condition | Action |
|---|---|---|
| 1 | Sealed and read at or past the end | Finish |
| 2 | Writer has lapped the reader | Resync |
| 3 | Nothing to read, not sealed, stalled 10 s | Fail |
| 4 | Nothing to read otherwise | Fill if below target, else Repeat |
| 5 | Written below target | Fill |
| 6 | Lag above target plus deadband | Skip |
| 7 | Lag below target minus deadband | Repeat |
| 8 | Otherwise | Advance |

The deadband is half a second of frames, at least 1.

Rules 1, 3 and 4 are reached in steady state only when the target is at or below the deadband. With a longer delay, once `written` stops, rule 7 returns Repeat before the reader arrives at the end, so the line neither finishes nor fails. See [A2](11_TECHNICAL_ASSESSMENT.md). `StalledMs` is 0 until the first frame is written, so a line that never receives a frame does not fail either.

**Which formats:** `DelayFormats.TryMatch` allows only progressive 1080 at standards 0, 1, 8, 9 and 10, because there is no scaler in this path.

## Playback and output flowchart

```mermaid
flowchart TD
    subgraph OnScreen["On screen: Live Edit"]
        A1["Proxy file"] --> A2["MediaElement PlayerA or PlayerB"]
        A3["Open segment"] --> A4["HeldPicture reads ring"]
        A5["Live preview"] --> A6["RecordingPicture"]
    end
    subgraph Delayed["SDI output: delayed"]
        B0{"LiveAirTransmitter only: cue media playing?"}
        B0 -- "Yes" --> B7["Cue media: FrameReadahead, or ring or black picture for an audio-only cue. Pacer not consulted."]
        B0 -- "No" --> B2["DelayPacer.Decide"]
        B2 -- "Fill or Resync" --> B3["Black"]
        B2 -- "Repeat" --> B5["Last frame, muted"]
        B2 -- "Finish or Fail" --> B10["Thread ends"]
        B2 -- "Advance or Skip" --> B1["DelayLine.TryRead"]
        B1 -- "EndOfLine" --> B10
        B1 -- "Lapped or NotYetWritten: no push" --> B0
        B1 -- "Ok" --> B4{"LiveAirTransmitter only: LiveCues.Due?"}
        B4 -- "Cut: read position jumps, no push" --> B0
        B4 -- "Media opened: starts next pass, no push" --> B0
        B4 -- "None, or could not open" --> B6{"LiveAirTransmitter only: LiveCues.BlankAt?"}
        B6 -- "Yes" --> B8["Black and silence"]
        B6 -- "No" --> B9["Ring frame with audio. Level ramp in LiveAirTransmitter only."]
    end
    subgraph Playout["SDI output: EDL"]
        C1["FrameSource"] --> C2["AdvanceBeds, gain and offset"]
        C2 --> C3["PushFrame"]
    end
    B3 --> TX["SdiOutput or SdiOutputFan: VHD_LockSlotHandle paces the loop"]
    B5 --> TX
    B7 --> TX
    B8 --> TX
    B9 --> TX
    C3 --> TX
    TX --> Wire["SDI TX port"]
```

The transmitters use no software timer. `PushFrame` blocks until the card frees a slot, and that is what paces the loop.

### DelayTransmitter

`src/Emerald.Video/DelayTransmitter.cs`. Startup sets `readSeq = max(0, written - target)`, so a ring already holding the delay goes straight to air. Each pass acts on the pacer's decision, as in the flowchart. Each time another second's worth of frames has gone out, it publishes frame counts and, at most once per 5 s, logs `delay.trouble` and adds a `DropMark` for repeats or skips since the last line. Nothing is published while it is sending only fill or repeats.

### LiveAirTransmitter

`src/Emerald.Video/LiveAirTransmitter.cs`. It has the same pacing loop. It does not publish to `PipelineState`, log `delay.trouble`, add a `DropMark` or announce segments, so its repeats and skips reach only `Counters`. It also refuses to start on a failed port hold, and adds:

- **A moving target.** Inserts add to it, cuts subtract.
- **The EDL.** `CuesForAir` is read at the top of every pass, even while filling. That read is the acknowledgement.
- **Cues.** `LiveCues.Due` chooses. Replace, overlay and fit-to-fill consume the ring underneath, while insert does not, so the recording waits.
- **Preparation.** `Prepare` opens decoders 6 seconds ahead on tasks. `PreRolled` waits for half a second of decoded frames.
- **Blanks.** `LiveCues.BlankAt` is checked on every frame against the newest list, so a changed end takes effect on the next frame.
- **Levels.** A per-frame linear gain ramp from `AudioEdits`.
- **Graphics.** Every picture with a place in the timeline goes through `GraphicsCompositor.Apply` just before `PushFrame`. Fill and deleted-scene black do not. See [Graphics on air](#graphics-on-air).

### Graphics on air

Live Edit's Graphics lane (PNG, GIF and text) is laid over air by `src/Emerald.Video/GraphicsCompositor.cs`.

**Text reaches air as a PNG.** A text graphic keeps its words and look on the item (`GraphicText`). `TextGraphic` (`src/Emerald.Video/TextGraphic.cs`) draws it with WPF. Live Edit's big screen shows that drawing stretched to the graphic's size. For air, Live Edit draws it into a PNG at exactly the graphic's width and height, so it is never a small picture stretched. The PNG goes in `graphics/text/` and the span carries that path like any picture's.
- **Why a file, not text in the compositor:** WPF draws text only on an STA thread, and the compositor prepares pictures on background tasks. Live Edit's UI thread is STA.
- **Never rewritten while air may read it.** The file is named after a hash of everything drawn (words, font, size, style, colour, alignment, width, height), so a change makes a new file and the same look reuses the old one. Files are made only when the EDL is sent. Live Edit deletes ones unused for a day, and never one on air now.

**XML items follow the feed, 5 seconds after it is ready** (Live Edit's XML FEED tab; `src/Emerald.LiveEdit/LiveEditWindow.Xml.cs`, `src/Emerald.Core/XmlFeed.cs`).
- Their spans carry `Live = true` and no path. The EDL says only when they show. What they show comes from `LiveXml`, a history of changes, each with the moment (UTC) it goes on air: a new file read (after the tab's wait), or a change of place or look.
- That moment is `LiveXml.OnAirFrom`: `LiveXml.Lead` (5 s) after the change while live (`LiveAir` not Off or Failed), at once otherwise. 5 s is inside Live Edit's 10 s no edit zone, so the change is on the timeline ahead of the on-air marker before air takes it.
- Timed by the clock, not by when the frame on air was recorded. Air is played out by the clock, so the second given is the second it goes on air. Until 3 December it followed the programme delay, which put it on air a delay later and drifted by seconds.
- Live Edit draws the text into a PNG in `graphics/text/` in the same way as a text graphic, and adds the change.
- For each frame the compositor takes the change on air now (`LiveXml.At(UtcNow)`), and prepares the next one 6 s before its moment (`GraphicsCompositor.LiveLookahead`), so it is on its own frame. One not ready in time leaves the text before it on, never a blank frame. A move alone needs no new picture. A change to no text (a file with no text) shows nothing.
- Live Edit's big screen, while live, takes the text as far from now as the playhead is from the on-air marker; with nothing live, the text now.
- The history keeps 30 hours (`LiveXml.KeepFor`) and at most 50,000 changes, in memory.
- The file is read with `DtdProcessing.Prohibit` and no resolver (no XXE, no entity expansion), at most 4 MB, in the encoding it declares, off the UI thread.
- Measured in Live Edit off-screen with a real hot folder: the first file read in about 110 ms; an overwrite with a 2 s wait showed after about 2.1 s; armed for Go Live, an overwrite was read 90 ms after the drop and given its on-air moment 4.97 s after that; other files in the folder ignored; a broken file logged with the text before kept. In the compositor with a set clock: the text before stays until the change's second, and the change is on that very frame.

**How it reaches the transmitter:**
- Live Edit sends graphics with the EDL as `GraphicSpan`s (`src/Emerald.Core/Graphics.cs`), as it sends levels. `LiveAir.Submit` swaps them whole, and the transmitter reads `LiveAir.Graphics` every frame.
- Each span is pinned to the pictures it was laid over: to recording frames, or to a cue's id and its offset into the cue's media. Live Edit splits a graphic where the picture under it changes (recording, ingest item, or across a cut). `ImageOffset` and `ImageFrames` keep fades and GIF timing running across the spans as one.
- `Graphics.FirstDifference` lets `LiveAir.Submit` refuse a change behind air. A longer or shorter end counts as a change only from where the shorter one starts fading, so an end can be extended while the graphic is on air.

**How it is drawn:**
- **Prepared off air.** Every image in the EDL is read (`GraphicImage`, WPF decoders; GIF frames put together with their disposal), scaled (halved by averaging, then bilinear) and converted once, on a background task. Each pixel is kept as BT.709 limited-range Y, U and V premultiplied by alpha, plus alpha. An image not ready when air reaches it is left off until it is (`graphics.notready`). One that cannot be read is logged once (`graphics.missing`) and never stops air. One image's frames may take at most 768 MB.
- **Never in place.** The frame handed in may be the output's shared black, a frame pushed again on a hold, or a decode buffer going back to its pool. So it is copied into the compositor's own buffer and blended there. The outputs copy the frame before `PushFrame` returns, so one buffer is reused. With nothing showing, the frame is returned untouched: no copy and no cost.
- **The blend.** Luma per pixel: `under·(255−α)/255 + Y·α/255`. Chroma per UYVY pair, from both image pixels over the pair weighted by their alpha, out of 510. Fade opacity scales alpha.
- **Cost, measured:** a full-screen 1920x1080 semi-transparent picture takes about 6 ms a frame on this machine; a logo far less.
- **Held frames** (a receiver pause, a decode stall) keep the graphic that was showing.

**Measured end to end** (grey stream → MediaMTX → Emerald recording → 3 s delay → transmitter with a red PNG over recording frames 150-400 with 1 s fades → IP stream → recorded back): the graphic was on air for 250 frames with even 25-frame ramps, and nowhere else on the screen changed.

### PlayoutService

See [the EDL workflow](04_SYSTEM_WORKFLOW.md#edl-generator-composing-and-playing-out).

## Media processing workflow

```mermaid
flowchart LR
    Rec["Recorder writes segments"] --> Watch["SegmentWatch polls: mvhd present means closed"]
    Watch --> LogSeg["capture.segment and capture.master log lines"]
    Rec --> Warden["StorageWarden: a master with the proxies it holds, oldest first"]
    Warden --> Ledger["PruneLedger records what went"]
    Rec --> List["StoreIndex.Refresh: reads only new or just-closed files"]
    Ledger --> List
    List --> Probe["Container read of own segments, ffprobe otherwise, 2 at a time, lengths shared through MediaLengths"]
    List --> Pair["Masters laid out on their own lengths"]
    Probe --> Starts["LayEndToEnd works out segment starts"]
    Pair --> Starts
    Starts --> Place["Live Edit Place: timeline"]
    Place --> Wave["Waveform: ffmpeg at 8 kHz mono, low priority, cached in memory and in the peaks folder"]
    Place --> Export["RangeExport: concat, stream copy"]
    Export --> Sidecar["name.json and name.preview.mp4"]
    Ingest["Ingest job: single file"] --> Reg["MediaLibraryRegistrar: verifies the files"]
    Reg --> Row["IngestSchedulerService: SaveRecording, SQLite row"]
```

Export uses masters only if every segment in the range has one, otherwise proxies. DNxHD is all-intra, so a master export is frame-exact. A proxy export starts at a keyframe.

- **Masters are cut at their own offsets.** `RangePlan.FromMasters` plans the cut on the recording's masters as laid out on the clock, narrowed to the span its proxies cover.
- **An open master is waited for.** If the range reaches into the master still being written, Live Edit waits for it to close (at most 5 minutes) and then cuts from it. See [the Live Edit guide](13_LIVE_EDIT_GUIDE.md#export-a-range).
- **The capture deck announces proxies and masters apart.** `SegmentWatch` reports a proxy as soon as it closes (`capture.segment`) and a master when it closes (`capture.master`). A proxy no longer waits for a master.

## Timecode handling

- **Station clock:** `TimecodeService` polls every 500 ms and free-wheels on a `Stopwatch` between polls. Small errors correct at most 1 frame per poll. Larger ones snap.
- **No timecode travels with frames.** Ring slots carry a frame number. Segments have no timecode track; they are placed from the folder name.
- **Single-file ingest** writes `-timecode` from the job's SOM.
- **Drop-frame is not implemented.** 29.97 is treated as 30.

## Buffering

At 1080p25:

| Stage | Depth | Reference |
|---|---|---|
| RX card slots | 4 | `src/Emerald.Video/SdiCapture.cs:303` |
| Encoder video queue | 8 frames, 320 ms | `src/Emerald.Video/SdiCapture.cs:28` |
| Encoder audio queue | 200 chunks, 8 s | `src/Emerald.Video/SdiCapture.cs:29` |
| Ring hand-off queue | 8 frames | `src/Emerald.Video/DelayLine.cs:205` |
| Ring | Delay + headroom + guard | `src/Emerald.Video/DelayLine.cs:120` |
| Cue video read-ahead | 1 s plus 2 buffers | `src/Emerald.Video/LiveAirTransmitter.cs:612` |
| Cue and bed audio | Up to 1.5 s ahead in 3 s | `src/Emerald.Video/AudioSource.cs:29` |
| TX card slots | 4 | `src/Emerald.Deltacast/SdiOutput.cs:12` |
| Speakers | 2 queued, of 8 buffers | `src/Emerald.Video/SpeakerOutput.cs:30` |

## Synchronisation

| Where | How audio and video stay together |
|---|---|
| Recording | Equal counts of frames and audio chunks per encoder |
| Ring | A slot holds both, so sync is structural. A skip loses both and a repeat is mute. |
| Cues | Separate decoders. The position passed to `ReadFrame` has a [verified fault](11_TECHNICAL_ASSESSMENT.md). |
| Playout | Picture and each bed advance frame by frame on one thread |
| Speakers | Queue depth is capped at 80 ms, dropping when the clocks drift |

## Error recovery

| Stage | Failure | Behaviour |
|---|---|---|
| Setup | Bad folder, ffmpeg or bed | Sentence, nothing opened |
| RX open | Lease, handle, no signal, raster | `Fail` and return |
| Slot lock | Timeout | Retry until stopped. Before the first frame and after 3 s, one `Fail`, which marks the result failed. After the first frame, silent. |
| Encoder slow | Queue full | Frame and its audio dropped, logged, recording continues |
| Encoder stalled | No frame taken for 10 s, process still alive (for example a full disk, or memory run out) | `EncoderWatch` raises one error with ffmpeg's last message (`capture.encoderstalled`), and the encoder is **replaced** (below). The recording is not stopped, so the delay line and anything on air carry on. |
| Disk low | Under 10 GB free, checked every 30 s on both recording drives; the one with less room is reported | One warning, repeated only if the space returns and goes again |
| Encoder dead | Process exit | Detected within about a second (`capture.encoderstopped`), and the encoder is **replaced** (below). A recording into one file (the EDL's, an ingest's) still stops, as before. |
| Encoder replaced | After either of the two above | `EncoderRecovery`: a new encoder is started off the slot loop into a folder of its own, named for a whole second about 3 s ahead, and takes over on exactly that frame (`capture.encoderreplacing`, `capture.encoderreplaced`), as midnight's does. So Live Edit places its files to the frame. Frames between the fault and the takeover are in no file; the log names them. Not ready in time: given up and the next given twice as long (up to 24 s). Could not start: tried again 10 s later. Not within 15 s of midnight, whose own new encoder does it. The shell moves its segment watch to the new folder (`capture.newencoder`). The broken encoder's open segment is lost if it cannot finish its file. Measured on TX1 looped into RX1, a 60 s recording: encoder killed at 8 s, new one recording from 12 s; that one frozen at 30 s, new one from 44 s; 1500 frames, no error, the last folder exactly 400 frames. |
| Midnight encoder | Open fails | Stays in old folder, tries again next midnight |
| Ring create | No space or IO | `DelayLineException`, lock fails, recording continues |
| Ring write | Exception | `Fault` set, ring seals, recording continues |
| TX underrun | Receiver stops | Delay of 0.5 s or less: the reader catches the writer, mute repeat, Fail after 10 s stalled. Longer delay: plays on until lag falls half a second below target, then mute repeat indefinitely. Fail is not reached. |
| TX lapped | Overwritten | Resync, one black frame |
| TX card | Push fails | Thread ends, no restart |
| Cue open | Throw or null | Logged, the recording carries on |
| Cue decode slow | | Hold last frame, muted, insert target grows by one |
| Bed file bad, playout or cue | | Silence, `playout.audiofailed` |
| Bed file missing, recording | | Sentence at setup, nothing opened |
| Bed file present but unreadable, recording | | ffmpeg exits: as "Encoder dead" |
