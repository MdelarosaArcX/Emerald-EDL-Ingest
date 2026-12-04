using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Emerald.Core;

/// <summary>One persisted audio track. Offsets are per-language and survive a restart.</summary>
public sealed class AudioTrackSetting
{
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("offsetMs")] public int OffsetMs { get; set; }
    [JsonPropertyName("isDefault")] public bool IsDefault { get; set; }

    /// <summary>
    /// Which audio stream of the source this track is, among the audio streams alone. -1 is
    /// "the file's own single track", which is what a separate .wav bed is; 0 and above name
    /// a language embedded in the message's media.
    /// </summary>
    [JsonPropertyName("stream")] public int Stream { get; set; } = -1;

    [JsonPropertyName("streamDetail")] public string StreamDetail { get; set; } = "";

    /// <summary>This language's trim in decibels, applied on the way to the card.</summary>
    [JsonPropertyName("gainDb")] public double GainDb { get; set; }
}

/// <summary>User-visible configuration, persisted to %APPDATA%\Emerald\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>
    /// The timecode API. Defaults to this computer's own address, so a fresh install points at the
    /// machine it is installed on rather than at one site's network.
    /// </summary>
    [JsonPropertyName("timecodeApiUrl")] public string TimecodeApiUrl { get; set; } = DefaultTimecodeApiUrl;

    /// <summary>The timecode API on this computer: its LAN IPv4 address, port 8888.</summary>
    public static string DefaultTimecodeApiUrl => $"http://{LocalAddress.IPv4}:8888/api/timecode";

    /// <summary>The fixed address earlier builds defaulted to, moved to <see cref="DefaultTimecodeApiUrl"/> on load.</summary>
    public const string FormerDefaultTimecodeApiUrl = "http://10.0.0.31:8888/api/timecode";
    [JsonPropertyName("captureBoardIndex")] public uint CaptureBoardIndex { get; set; }
    [JsonPropertyName("capturePort")] public string CapturePort { get; set; } = "RX0";

    /// <summary>
    /// What the capture deck records: <c>"sdi"</c>, the card's receiver, as always and by default, or
    /// <c>"ip"</c>, an IP stream (<see cref="IpInputUrl"/>). Settings from before this was offered
    /// have nothing here and record from the card.
    /// </summary>
    [JsonPropertyName("captureInput")] public string CaptureInput { get; set; } = "sdi";

    /// <summary>The IP stream the deck records when <see cref="CaptureInput"/> is "ip": rtsp://, srt://, rtmp://, an https://…m3u8, or twitch:channel.</summary>
    [JsonPropertyName("ipInputUrl")] public string IpInputUrl { get; set; } = "";

    /// <summary>streamlink, for a Twitch channel; empty looks for it on PATH.</summary>
    [JsonPropertyName("streamlinkPath")] public string StreamlinkPath { get; set; } = "";

    /// <summary>What is on air is sent as an IP stream too, for phones and browsers. Off by default.</summary>
    [JsonPropertyName("webStreamEnabled")] public bool WebStreamEnabled { get; set; }

    /// <summary>Where the IP stream of air is sent: MediaMTX, on this computer by default.</summary>
    [JsonPropertyName("webStreamUrl")] public string WebStreamUrl { get; set; } = "rtsp://127.0.0.1:8554/onair";

    [JsonPropertyName("webStreamBitrateKbps")] public int WebStreamBitrateKbps { get; set; } = 4500;

    /// <summary>MediaMTX's WebRTC page port (under a second behind air).</summary>
    [JsonPropertyName("webStreamWebRtcPort")] public int WebStreamWebRtcPort { get; set; } = 8889;

    /// <summary>MediaMTX's HLS port. 8880 rather than its own 8888, which the timecode API uses on this computer.</summary>
    [JsonPropertyName("webStreamHlsPort")] public int WebStreamHlsPort { get; set; } = 8880;

    /// <summary>No SDI board for air: outputs are paced by the computer's clock and air is the IP stream alone.</summary>
    [JsonPropertyName("airWithoutCard")] public bool AirWithoutCard { get; set; }

    /// <summary>
    /// The pages viewers open, from the address the stream is sent to: WebRTC first (under a
    /// second behind air), HLS second (a few seconds, plays everywhere). A stream sent to this
    /// computer is watched at its network address.
    /// </summary>
    [JsonIgnore]
    public (string WebRtc, string Hls) WebStreamViewers
    {
        get
        {
            string host = LocalAddress.IPv4, path = "onair";

            if (Uri.TryCreate(WebStreamUrl.Trim(), UriKind.Absolute, out Uri? uri))
            {
                if (!uri.IsLoopback && uri.Host.Length > 0) host = uri.Host;

                string first = uri.AbsolutePath.Trim('/');
                if (first.Length > 0) path = first;
            }

            return ($"http://{host}:{WebStreamWebRtcPort}/{path}", $"http://{host}:{WebStreamHlsPort}/{path}");
        }
    }

    /// <summary>The deck records an IP stream rather than the card.</summary>
    [JsonIgnore] public bool CaptureFromIp => string.Equals(CaptureInput, "ip", StringComparison.OrdinalIgnoreCase);
    [JsonPropertyName("playbackBoardIndex")] public uint PlaybackBoardIndex { get; set; }
    [JsonPropertyName("playbackPort")] public string PlaybackPort { get; set; } = "TX0";
    [JsonPropertyName("startTimecode")] public string StartTimecode { get; set; } = "00:00:00:00";
    [JsonPropertyName("som")] public string Som { get; set; } = "";
    [JsonPropertyName("eom")] public string Eom { get; set; } = "";

    /// <summary>"blackScreen" or "freezeLastFrame".</summary>
    [JsonPropertyName("postPlay")] public string PostPlay { get; set; } = "blackScreen";
    [JsonPropertyName("mediaSource")] public string MediaSource { get; set; } = "";

    /// <summary>Optional override; when empty, ffmpeg is looked up next to the app, on PATH, then C:\ffmpeg\bin.</summary>
    [JsonPropertyName("ffmpegPath")] public string FfmpegPath { get; set; } = "";

    /// <summary>
    /// The store recordings went to before high-res and low-res had folders of their own: the
    /// masters in its high\ folder and the proxies in its low\ folder. Still read, so a machine
    /// set up before the change records where it always did; empty means the default store.
    /// </summary>
    [JsonPropertyName("captureFolder")] public string CaptureFolder { get; set; } = "";

    /// <summary>Where the DNxHD masters go. Empty means the high\ folder of <see cref="CaptureFolder"/>.</summary>
    [JsonPropertyName("highResFolder")] public string HighResFolder { get; set; } = "";

    /// <summary>Where the H.264 proxies go. Empty means the low\ folder of <see cref="CaptureFolder"/>.</summary>
    [JsonPropertyName("lowResFolder")] public string LowResFolder { get; set; } = "";

    /// <summary>Rate the recorder falls back to when the receiver reports no standard.</summary>
    [JsonPropertyName("captureFrameRate")] public int CaptureFrameRate { get; set; } = 25;

    /// <summary>Names the files a recording writes, in place of <see cref="RecordingSequence.DefaultPrefix"/>.</summary>
    [JsonPropertyName("recordingTitle")] public string RecordingTitle { get; set; } = "";

    /// <summary>The operator's note about what is being recorded.</summary>
    [JsonPropertyName("recordingDescription")] public string RecordingDescription { get; set; } = "";

    /// <summary>HH:MM:SS:FF to stop a recording after, or empty to record until stopped.</summary>
    [JsonPropertyName("recordingDuration")] public string RecordingDuration { get; set; } = "";

    /// <summary>
    /// The most the capture store may grow to, in gigabytes. Zero is no limit.
    ///
    /// Past it, the oldest recordings are deleted to make room for the newest — a rolling
    /// window rather than a recording that stops when the disk fills. Off by default, because
    /// deleting an operator's recordings is not something to start doing on their behalf.
    /// </summary>
    [JsonPropertyName("recordingStorageLimitGb")] public int RecordingStorageLimitGb { get; set; }

    /// <summary>
    /// The most the high-res folder may hold, in gigabytes; zero is no limit. Past it, the oldest
    /// master goes, with the proxies it holds. Unset on a machine set up before high and low had
    /// limits of their own, and then taken from <see cref="RecordingStorageLimitGb"/>, since the
    /// masters are nearly all of the bytes.
    /// </summary>
    [JsonPropertyName("highResLimitGb")] public int? HighResLimitGb { get; set; }

    /// <summary>The most the low-res folder may hold, in gigabytes; zero is no limit. Past it, the oldest proxies go.</summary>
    [JsonPropertyName("lowResLimitGb")] public int? LowResLimitGb { get; set; }

    // How recordings are encoded. Read through RecordingProfile, which is what both the
    // capture deck and the EDL record with, so a value here is never handed to ffmpeg
    // without first being checked against the list the deck offers.

    /// <summary>
    /// Bitrate of the H.264 proxy. 0 leaves rate control to the encoder, which is how Emerald
    /// recorded before this was settable. The ProRes master is quality-driven and has none.
    /// </summary>
    [JsonPropertyName("recordingVideoBitrateKbps")] public int RecordingVideoBitrateKbps { get; set; }
    [JsonPropertyName("recordingAudioBitrateKbps")] public int RecordingAudioBitrateKbps { get; set; } = 192;
    [JsonPropertyName("recordingAudioSampleRate")] public int RecordingAudioSampleRate { get; set; } = 48000;

    /// <summary>Encode the proxy on the video card when it can, and on the CPU when it cannot.</summary>
    [JsonPropertyName("recordingGpuProxy")] public bool RecordingGpuProxy { get; set; } = true;

    /// <summary>
    /// How long each recorded segment runs.
    ///
    /// Thirty seconds rather than two minutes. The segment length is also how long a recording
    /// is unreadable for: ffmpeg writes the index last, so the segment being written cannot be
    /// played, probed or exported until it closes. At two minutes that meant up to two minutes
    /// of the most recent material was out of reach in Live Edit — which is the material anybody
    /// looking at a live plant actually wants.
    ///
    /// The cost is four times as many files and four times as many closing boundaries, which is
    /// cheap: a day is 2,880 segments per profile rather than 720.
    /// </summary>
    [JsonPropertyName("recordingSegmentSeconds")] public int RecordingSegmentSeconds { get; set; } = DefaultSegmentSeconds;

    public const int DefaultSegmentSeconds = 30;

    /// <summary>
    /// True once an operator has picked the segment length on the capture deck. From then on it
    /// is a decision rather than a leftover default, and <see cref="Migrate"/> leaves it alone -
    /// otherwise choosing two minutes would be quietly undone the next time the settings loaded,
    /// because two minutes is also what the old default was.
    /// </summary>
    [JsonPropertyName("recordingSegmentChosen")] public bool RecordingSegmentChosen { get; set; }

    /// <summary>
    /// The segment length written into every settings file before the default changed.
    ///
    /// Like <see cref="RecordingSequence.FormerDefaultPrefix"/>, this is not a choice anybody
    /// made: it was saved the first time the deck opened. A changed default reaches only a
    /// machine with no settings file, so without this every machine that has ever run Emerald
    /// would keep two-minute segments for good — which is also two minutes before the newest
    /// material can be played, probed or exported.
    ///
    /// There was no control for this on the deck then, so nobody could have chosen it. There is
    /// now, and a choice made there is marked by <see cref="RecordingSegmentChosen"/>.
    /// </summary>
    public const int FormerDefaultSegmentSeconds = 120;

    /// <summary>
    /// Whether this machine serves its monitoring to other machines on the network.
    ///
    /// Off unless asked for. Nothing listens, no port is open, and a plant that never wants
    /// this is exactly as it was.
    /// </summary>
    /// <summary>
    /// Every TX port the delayed feed goes out of, as names separated by a bar.
    ///
    /// Names rather than indices because a settings file outlives a board being moved to another
    /// slot. <see cref="PlaybackPort"/> is kept alongside it as the first of them, so anything
    /// that still expects a single port finds one.
    /// </summary>
    [JsonPropertyName("playbackPorts")] public string PlaybackPorts { get; set; } = "";

    /// <summary>
    /// The playback deck's tidal lock goes out as the IP stream only, through no TX port. Kept
    /// apart from <see cref="PlaybackPorts"/> so the ports chosen before are still there when the
    /// card is used again.
    /// </summary>
    [JsonPropertyName("playbackIpOnly")] public bool PlaybackIpOnly { get; set; }

    // What Live Edit last went live with, so the Go Live box opens on it. Kept apart from the
    // playback deck's, because the two are separate transmissions and commonly on separate ports.
    [JsonPropertyName("liveBoardIndex")] public uint LiveBoardIndex { get; set; }

    /// <summary>TX port names, separated by a bar, as <see cref="PlaybackPorts"/>.</summary>
    [JsonPropertyName("livePorts")] public string LivePorts { get; set; } = "";

    /// <summary>Go Live last went out as the IP stream only, through no TX port.</summary>
    [JsonPropertyName("liveIpOnly")] public bool LiveIpOnly { get; set; }

    // Live Edit's XML tab: a hot folder, the one file name it takes, how long to wait before a new
    // file is shown, and where and how its text is drawn.

    /// <summary>The folder watched for the XML file. Empty: not watching.</summary>
    [JsonPropertyName("xmlHotFolder")] public string XmlHotFolder { get; set; } = "";

    /// <summary>The only file in the hot folder that is read. Anything else dropped there is left alone.</summary>
    [JsonPropertyName("xmlFileName")] public string XmlFileName { get; set; } = "onair.xml";

    /// <summary>Seconds from a new file being dropped to its text showing, on the big screen and on air.</summary>
    [JsonPropertyName("xmlRefreshSeconds")] public int XmlRefreshSeconds { get; set; }

    /// <summary>Which text: empty for all of it, an element name, or an XPath starting with /.</summary>
    [JsonPropertyName("xmlSelect")] public string XmlSelect { get; set; } = "";

    /// <summary>Top left of the text on the 1920x1080 screen, in pixels: the top left corner by default.</summary>
    [JsonPropertyName("xmlX")] public int XmlX { get; set; }
    [JsonPropertyName("xmlY")] public int XmlY { get; set; }

    [JsonPropertyName("xmlFont")] public string XmlFont { get; set; } = "Segoe UI";
    [JsonPropertyName("xmlFontSize")] public double XmlFontSize { get; set; } = 48;
    [JsonPropertyName("xmlBold")] public bool XmlBold { get; set; } = true;
    [JsonPropertyName("xmlItalic")] public bool XmlItalic { get; set; }

    /// <summary>#RRGGBB, or #AARRGGBB when see-through.</summary>
    [JsonPropertyName("xmlColor")] public string XmlColor { get; set; } = "#FFFFFF";

    /// <summary>0 left, 1 centre, 2 right: how the lines sit against each other.</summary>
    [JsonPropertyName("xmlAlign")] public int XmlAlign { get; set; }

    [JsonPropertyName("liveDelaySeconds")] public int LiveDelaySeconds { get; set; } = 120;

    /// <summary>Whether Go Live last started a set delay behind, or from the first segment.</summary>
    [JsonPropertyName("liveDelayStart")] public DelayStart LiveDelayStart { get; set; }

    /// <summary>
    /// Whether the capture deck keeps a delay filling for as long as it records, so tidal lock
    /// and Go Live go to air the moment they are asked rather than after a delay of black.
    ///
    /// On by default. It costs what a tidal lock always cost while it ran - a ring of raw frames
    /// on disk, about six gigabytes a minute at 1080p25, written as it records - but now for the
    /// whole recording. Off puts back the old behaviour: the delay starts filling when armed.
    /// </summary>
    [JsonPropertyName("keepDelayReady")] public bool KeepDelayReady { get; set; } = true;

    /// <summary>
    /// The most memory the delay may take, in GB: its ring of raw frames and what inserts add to it,
    /// compressed, together. 0 is automatic: half of the machine's memory, so the recorder's
    /// encoders, Live Edit and Windows always have the rest. A delay that does not fit under it is
    /// held on disk instead, and said.
    /// </summary>
    [JsonPropertyName("delayRamLimitGb")] public int DelayRamLimitGb { get; set; }

    /// <summary>
    /// Set once <see cref="Migrate"/> has turned <see cref="KeepDelayReady"/> back on. Delay ready
    /// used to be the largest use of memory in the application, so machines had it off; since the
    /// ring is written ahead to disk it costs a few hundred megabytes, and it is what lets tidal
    /// lock and Go Live go to air the moment they are armed. Turned on once; an operator who
    /// turns it off again afterwards is not overruled.
    /// </summary>
    [JsonPropertyName("delayReadyRevisited")] public bool DelayReadyRevisited { get; set; }

    /// <summary>
    /// Draws every window in software instead of on the graphics card.
    ///
    /// For a machine whose graphics driver has got into a state where WPF's hardware path
    /// presents nothing - every window comes up plain white while the application behind it runs
    /// normally. Restarting the driver or the machine is the cure; this is the way to keep working
    /// until then, at the cost of some CPU for the previews. Off by default. The environment
    /// variable EMERALD_SOFTWARE_RENDER=1 does the same without editing this file.
    /// </summary>
    [JsonPropertyName("softwareRendering")] public bool SoftwareRendering { get; set; }

    /// <summary>The extra the delay ring holds for inserts to grow the delay into.</summary>
    [JsonPropertyName("liveHeadroomSeconds")] public int LiveHeadroomSeconds { get; set; } = 300;

    /// <summary>
    /// Whether the EDL records the receiver by itself while a message is on air.
    ///
    /// <b>Off unless asked for, and that default is the point of this setting.</b> The EDL used
    /// to start a recording of its own every time playout began — no toggle, no mention of it on
    /// the page — writing the same receiver into the same store as the capture deck under the
    /// older flat naming. Two recorders, two schemes, one folder: a store with a recording in it
    /// that nobody had started, at roughly 1.8 GB of master every two minutes.
    ///
    /// The feature itself is defensible — what lands on disk lines up with what was transmitted —
    /// so it is kept and made a choice rather than removed.
    /// </summary>
    [JsonPropertyName("edlRecordWhileOnAir")] public bool EdlRecordWhileOnAir { get; set; }

    [JsonPropertyName("monitorApi")] public bool MonitorApi { get; set; }

    /// <summary>The port the monitoring is served on when it is on.</summary>
    [JsonPropertyName("monitorApiPort")] public int MonitorApiPort { get; set; } = MonitorServer.DefaultPort;

    /// <summary>The language tracks, in list order — which is also their engine track index.</summary>
    [JsonPropertyName("audioTracks")] public List<AudioTrackSetting> AudioTracks { get; set; } = new();

    // The Ingest Controller's last state. Kept here with everything else rather than in a
    // file of its own: an operator's board, port and preroll are the same kind of thing as
    // the capture deck's, and one settings file is one place to look.

    [JsonPropertyName("ingestBoardIndex")] public uint IngestBoardIndex { get; set; }
    [JsonPropertyName("ingestPort")] public string IngestPort { get; set; } = "RX0";

    /// <summary>
    /// The timecode stamped into the head of an ingested clip. 01:00:00:00 by default:
    /// broadcast media conventionally starts an hour in, which leaves room to mark ahead of
    /// the first frame without going negative.
    /// </summary>
    [JsonPropertyName("ingestSom")] public string IngestSom { get; set; } = "01:00:00:00";

    /// <summary>How long an ingest records for, measured from the start timecode.</summary>
    [JsonPropertyName("ingestDuration")] public string IngestDuration { get; set; } = "00:15:00:00";

    /// <summary>Where ingested clips are written. Empty means the Emerald media store.</summary>
    [JsonPropertyName("ingestDirectory")] public string IngestDirectory { get; set; } = "";

    /// <summary>
    /// Where ingest media lives: Live Edit's exports, the Ingest Controller's clips and anything
    /// dropped in by hand, one folder per capture recording, each with high\ and low\. Empty means
    /// the store's ingest folder (StorePaths.Exports). Set from Live Edit's Ingest tab; read fresh
    /// from disk with <see cref="SavedIngestMediaFolder"/>, because the deck and Live Edit each hold
    /// their own copy of the settings.
    /// </summary>
    [JsonPropertyName("ingestMediaFolder")] public string IngestMediaFolder { get; set; } = "";

    // What IngestMediaFolder was when this copy was loaded, so Save can tell a change made here
    // from a stale copy that would put an older value back over one Live Edit saved.
    private string _ingestMediaFolderAsLoaded = "";

    /// <summary>The operator's standing note, carried between ingests.</summary>
    [JsonPropertyName("ingestMetadata")] public string IngestMetadata { get; set; } = "";

    /// <summary>"duration" or "eom" — which of the pair the operator is driving.</summary>
    [JsonPropertyName("ingestTimingMode")] public string IngestTimingMode { get; set; } = "duration";

    /// <summary>
    /// Where the tidal lock delay ring is written. Empty means a local folder under
    /// %LOCALAPPDATA%, which is the right default: the ring needs a fast local disk and has
    /// no business on a network share or in a synced folder.
    /// </summary>
    [JsonPropertyName("tidalLockRingFolder")] public string TidalLockRingFolder { get; set; } = "";

    /// <summary>
    /// Runs the Ingest Controller against simulated boards and a simulated recorder, so the
    /// queue and the UI can be worked on where there is no card. Off unless asked for.
    /// </summary>
    [JsonPropertyName("ingestMockMode")] public bool IngestMockMode { get; set; }

    /// <summary>
    /// Where earlier builds wrote the activity record as files. The record is now in the
    /// database (<see cref="DataFolder"/>); old files here are deleted by the retention.
    /// </summary>
    [JsonPropertyName("logFolder")] public string LogFolder { get; set; } = "";

    /// <summary>
    /// How many days of the record (log lines and resource samples) to keep in the database.
    /// Zero keeps today only; negative keeps everything.
    /// </summary>
    [JsonPropertyName("logRetentionDays")] public int LogRetentionDays { get; set; } = 14;

    /// <summary>
    /// For a developer: writes what the application is using to the database's
    /// <c>resource_process</c> table every ten seconds. Off unless asked for here or with EMERALD_MEMORY_LOG=1.
    /// </summary>
    [JsonPropertyName("memoryDiagnostics")] public bool MemoryDiagnostics { get; set; }

    /// <summary>
    /// Where the databases go: <c>emerald.db</c> (the log, recordings and resource samples) and
    /// <c>ingest.db</c>. Empty means %APPDATA%\Emerald, beside settings.json. The installer asks.
    /// </summary>
    [JsonPropertyName("dataFolder")] public string DataFolder { get; set; } = "";

    public static string DefaultDataFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Emerald");

    public string DataFolderOrDefault =>
        string.IsNullOrWhiteSpace(DataFolder) ? DefaultDataFolder : DataFolder.Trim();

    /// <summary>
    /// The ingest database in the data folder. The first time a data folder other than the
    /// default is used, an ingest.db already in the default folder is copied across, so the
    /// schedule is not lost by moving the data.
    /// </summary>
    public string IngestDatabasePath()
    {
        string path = Path.Combine(DataFolderOrDefault, "ingest.db");
        string old = Path.Combine(DefaultDataFolder, "ingest.db");

        try
        {
            if (!File.Exists(path) && File.Exists(old) &&
                !string.Equals(Path.GetFullPath(path), Path.GetFullPath(old), StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(DataFolderOrDefault);
                File.Copy(old, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return path;
    }

    /// <summary>Where earlier builds wrote the record as files. Swept by retention; nothing new goes there.</summary>
    public static string DefaultLogFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Emerald", "logs");

    /// <summary>Where the record actually goes, honouring the override when there is one.</summary>
    public string LogFolderOrDefault =>
        string.IsNullOrWhiteSpace(LogFolder) ? DefaultLogFolder : LogFolder;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static string AppDataFile(string folder) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        folder, "settings.json");

    private static string FilePath => AppDataFile("Emerald");

    /// <summary>Where the pre-Emerald EDL Generator kept the same settings.</summary>
    private static string LegacyFilePath => AppDataFile("EdlGenerator");

    public static AppSettings Load()
    {
        try
        {
            // Carry the operator's board, port, media source and audio tracks across the
            // rename, so the first Emerald launch is not a blank slate.
            string path = File.Exists(FilePath) ? FilePath
                        : File.Exists(LegacyFilePath) ? LegacyFilePath
                        : "";

            if (path.Length > 0)
            {
                AppSettings loaded = Migrate(
                    JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options)
                    ?? new AppSettings());

                loaded._ingestMediaFolderAsLoaded = loaded.IngestMediaFolder;
                return loaded;
            }
        }
        catch
        {
            // A corrupt or unreadable settings file is never worth blocking startup over.
        }
        return new AppSettings();
    }

    /// <summary>
    /// Brings a settings file written by an older Emerald up to date.
    ///
    /// Only values that were defaults rather than decisions. A changed default reaches a fresh
    /// install and nothing else, so without this the only machines running the current behaviour
    /// would be ones that had never run Emerald before.
    ///
    /// Not saved here: loading is not the moment to write, and the next ordinary Save carries it.
    /// </summary>
    public static AppSettings Migrate(AppSettings settings)
    {
        // The old fixed default was one site's address, not a decision: it becomes this computer's.
        if (string.IsNullOrWhiteSpace(settings.TimecodeApiUrl) ||
            settings.TimecodeApiUrl.Trim() == FormerDefaultTimecodeApiUrl)
            settings.TimecodeApiUrl = DefaultTimecodeApiUrl;

        if (!settings.RecordingSegmentChosen &&
            settings.RecordingSegmentSeconds == FormerDefaultSegmentSeconds)
            settings.RecordingSegmentSeconds = DefaultSegmentSeconds;

        // One limit for the whole store becomes the high-res limit: the masters are nearly all
        // of the bytes, so it keeps the store about the size it was.
        settings.HighResLimitGb ??= Math.Max(0, settings.RecordingStorageLimitGb);
        settings.LowResLimitGb ??= 0;

        if (!settings.DelayReadyRevisited)
        {
            settings.KeepDelayReady = true;
            settings.DelayReadyRevisited = true;
        }

        return settings;
    }

    /// <summary>
    /// The store folders as last saved, read fresh from the file - "" for each one not set, null
    /// when the file cannot be read just now.
    ///
    /// For a window that loaded its settings earlier and must still look where the recording
    /// actually goes: the deck saves the folders the moment they are set or a recording starts.
    /// </summary>
    public static (string Capture, string High, string Low)? SavedStoreFolders()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));

            string Get(string name) =>
                doc.RootElement.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? ""
                    : "";

            return (Get("captureFolder"), Get("highResFolder"), Get("lowResFolder"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the high-res and low-res folders into the saved settings and nothing else, so a
    /// window holding an older copy of the rest does not put it back over what another saved.
    /// </summary>
    public static void SaveStoreFolders(string high, string low)
    {
        // A file there but unreadable just now would load as every setting at its default, and
        // saving that would wipe the rest. The deck saves everything when it closes anyway.
        if (File.Exists(FilePath) && SavedStoreFolders() is null) return;

        AppSettings saved = Load();
        if (saved.HighResFolder == high && saved.LowResFolder == low) return;

        saved.HighResFolder = high;
        saved.LowResFolder = low;
        saved.Save();
    }

    /// <summary>The ingest media folder as last saved, read fresh from the file; "" when not set or unreadable.</summary>
    public static string SavedIngestMediaFolder() => SavedString("ingestMediaFolder") ?? "";

    /// <summary>
    /// Writes the ingest media folder into the saved settings and nothing else, like
    /// <see cref="SaveStoreFolders"/>.
    /// </summary>
    public static void SaveIngestMediaFolder(string folder)
    {
        if (File.Exists(FilePath) && SavedStoreFolders() is null) return;

        AppSettings saved = Load();
        if (saved.IngestMediaFolder == folder) return;

        saved.IngestMediaFolder = folder;
        saved.Save();
    }

    private static string? SavedString(string name)
    {
        try
        {
            if (!File.Exists(FilePath)) return null;

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));

            return doc.RootElement.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void Save()
    {
        // Not changed by this copy: keep whatever is on disk, which another window may have set
        // since this copy was loaded. The deck saves everything when it closes, and would otherwise
        // put the ingest folder back to what it was when the deck opened.
        if (IngestMediaFolder == _ingestMediaFolderAsLoaded && SavedString("ingestMediaFolder") is { } onDisk)
            IngestMediaFolder = onDisk;

        _ingestMediaFolderAsLoaded = IngestMediaFolder;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            // Whole or not at all: Live Edit reads this file while the deck writes it (see
            // SavedCaptureFolder), and half a file read back as every setting at its default.
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Losing preferences is not worth an error dialog on shutdown.
        }
    }
}
