using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Emerald.Core;

/// <summary>One item placed on Live Edit's ingest lanes, as kept: media, a scene cut or a deleted scene.</summary>
/// <param name="Id">The placement's own id, kept so the transmitter and the edit log know it again.</param>
/// <param name="StartFrame">Where it sits on the ruler, in frames from <see cref="RecordingEdits.Day"/>'s midnight.</param>
/// <param name="Layer">Which ingest layer it is on: 0 is V1.</param>
public sealed record SavedOverlay(string Id, string Path, long StartFrame, double GainDb, IngestPlan? Plan, int Layer = 0);

/// <summary>
/// Everything Live Edit's timeline holds for one capture recording: what was placed on the ingest
/// lanes, the sound's levels and cuts, and the graphics. Kept in the database by recording, so the
/// timeline is as it was left when Live Edit is opened again.
///
/// Every frame here counts from <see cref="Day"/>'s midnight, the way the timeline's do; read back
/// on another day it is moved by whole days (<see cref="MovedTo"/>), exactly as the timeline moves
/// its own edits when the ruler changes day.
/// </summary>
public sealed record RecordingEdits(
    DateTime Day,
    IReadOnlyList<SavedOverlay> Overlays,
    IReadOnlyList<AudioEdit> Audio,
    IReadOnlyList<long> AudioCuts,
    IReadOnlyList<GraphicItem> Graphics,
    int IngestLayers = 1)
{
    public const int Version = 2;

    public static RecordingEdits Empty(DateTime day) => new(day.Date, [], [], [], []);

    [JsonIgnore]
    public bool IsEmpty => Overlays.Count == 0 && Audio.Count == 0 && AudioCuts.Count == 0 && Graphics.Count == 0 && IngestLayers <= 1;

    /// <summary>The same edits counted from <paramref name="day"/>'s midnight instead.</summary>
    public RecordingEdits MovedTo(DateTime day, long framesPerDay)
    {
        long shift = (long)Math.Round((Day.Date - day.Date).TotalDays) * framesPerDay;
        if (shift == 0) return this with { Day = day.Date };

        return new RecordingEdits(
            day.Date,
            Overlays.Select(o => o with
            {
                StartFrame = o.StartFrame + shift,
                Plan = o.Plan is { } plan ? plan with { StartFrame = plan.StartFrame + shift } : null,
            }).ToList(),
            Audio.Select(a => a with { StartFrame = a.StartFrame + shift }).ToList(),
            AudioCuts.Select(c => c + shift).ToList(),
            Graphics.Select(g => g with { StartFrame = g.StartFrame + shift }).ToList(),
            IngestLayers);
    }

    /// <summary>
    /// Which recording an edit at <paramref name="frame"/> belongs to: the one it is in, or else the
    /// nearest - an insert dropped just past a recording's end is still that recording's. Null with
    /// no recordings.
    /// </summary>
    public static string? OwnerOf(long frame, IReadOnlyList<(string Folder, long Start, long Frames)> recordings)
    {
        string? nearest = null;
        long best = long.MaxValue;

        foreach ((string folder, long start, long frames) in recordings)
        {
            long end = start + Math.Max(0, frames);
            if (frame >= start && frame < end) return folder;

            long distance = frame < start ? start - frame : frame - end;
            if (distance < best || (distance == best && string.CompareOrdinal(folder, nearest) > 0))
            {
                best = distance;
                nearest = folder;
            }
        }

        return nearest;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The form written to the database. A muted level (-Infinity) is kept as the word.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>Read back, or null when <paramref name="json"/> is not this.</summary>
    public static RecordingEdits? FromJson(string json)
    {
        try
        {
            RecordingEdits? read = JsonSerializer.Deserialize<RecordingEdits>(json, Options);
            return read is null
                ? null
                : read with
                {
                    Overlays = read.Overlays ?? [],
                    Audio = read.Audio ?? [],
                    AudioCuts = read.AudioCuts ?? [],
                    Graphics = read.Graphics ?? [],
                };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static JsonSerializerOptions JsonOptions => Options;
}

/// <summary>
/// The XML FEED tab's set-up: the hot folder, the file, the wait, and where and how the text is
/// drawn. One for the whole application rather than one per recording - it is set once and
/// changed when it needs to be - and kept in the database (<see cref="EditStore"/>) rather than
/// only in settings.json, which another window holding an older copy could write back over.
/// </summary>
public sealed record XmlFeedSetup(
    string HotFolder = "",
    string FileName = "onair.xml",
    int RefreshSeconds = 0,
    string Select = "",
    int X = 0,
    int Y = 0,
    string Font = "Segoe UI",
    double FontSize = 48,
    bool Bold = true,
    bool Italic = false,
    string Color = "#FFFFFF",
    int Align = 0)
{
    public const string Key = "xml_feed";

    public static XmlFeedSetup From(AppSettings s) => new(
        s.XmlHotFolder, s.XmlFileName, s.XmlRefreshSeconds, s.XmlSelect, s.XmlX, s.XmlY,
        s.XmlFont, s.XmlFontSize, s.XmlBold, s.XmlItalic, s.XmlColor, s.XmlAlign);

    public void ApplyTo(AppSettings s)
    {
        s.XmlHotFolder = HotFolder ?? "";
        s.XmlFileName = FileName ?? "onair.xml";
        s.XmlRefreshSeconds = RefreshSeconds;
        s.XmlSelect = Select ?? "";
        s.XmlX = X;
        s.XmlY = Y;
        s.XmlFont = Font ?? "Segoe UI";
        s.XmlFontSize = FontSize;
        s.XmlBold = Bold;
        s.XmlItalic = Italic;
        s.XmlColor = Color ?? "#FFFFFF";
        s.XmlAlign = Align;
    }
}

/// <summary>
/// Live Edit's own saved work, in the same SQLite file as the log (<see cref="LogDatabase.FileName"/>),
/// in tables of its own:
///
/// <code>
/// liveedit_recording   one row per capture recording: its timeline edits (RecordingEdits, JSON)
/// liveedit_value       one row per named thing kept once: the XML feed's set-up, the pictures' templates
/// </code>
///
/// Its own connection: the log's is written from the activity log's thread, this from Live Edit's,
/// and the file is in WAL mode so neither waits on the other's readers. Every call is under one lock,
/// so a save started in the background and one made on closing do not cross.
/// </summary>
public sealed class EditStore : IDisposable
{
    public const string RecordingTable = "liveedit_recording";
    public const string ValueTable = "liveedit_value";

    private static readonly object InitGate = new();
    private static bool _initialised;
    private static EditStore? _shared;
    private static bool _sharedTried;

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private bool _disposed;

    public EditStore(string path)
    {
        lock (InitGate)
        {
            if (!_initialised) { SQLitePCL.Batteries_V2.Init(); _initialised = true; }
        }

        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);

        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        _db.Open();

        Execute("pragma journal_mode=WAL;");
        Execute("pragma synchronous=NORMAL;");
        Execute("pragma busy_timeout=5000;");

        Execute($@"create table if not exists {RecordingTable} (
            folder text primary key,
            day text not null,
            saved_ms integer not null,
            saved text not null,
            version integer not null,
            items integer not null,
            state text not null);");

        Execute($@"create table if not exists {ValueTable} (
            name text primary key,
            saved_ms integer not null,
            saved text not null,
            value text not null);");
    }

    public string Path { get; }

    /// <summary>
    /// The store in the data folder settings name, opened on first use - or in the default data
    /// folder when that one cannot be. Null when neither can: Live Edit then works as before, with
    /// nothing kept, and says so in the log.
    /// </summary>
    public static EditStore? Shared(AppSettings settings)
    {
        lock (InitGate)
        {
            if (_sharedTried) return _shared;
            _sharedTried = true;

            foreach (string folder in new[] { settings.DataFolderOrDefault, AppSettings.DefaultDataFolder }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    _shared = new EditStore(LogDatabase.PathIn(folder));
                    return _shared;
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    ActivityLog.Shared.Warn(LogSource.LiveEdit,
                        $"Live Edit's edits cannot be kept in {LogDatabase.PathIn(folder)}: {ex.Message}",
                        @event: "liveedit.storefailed", file: LogDatabase.PathIn(folder));
                }
            }

            return null;
        }
    }

    // ------------------------------------------------------------------ recordings

    /// <summary>The edits kept for a recording, or null when there are none (or they cannot be read).</summary>
    public RecordingEdits? LoadRecording(string folder)
    {
        string? json = Scalar($"select state from {RecordingTable} where folder = $folder;", ("$folder", folder));
        return json is null ? null : RecordingEdits.FromJson(json);
    }

    /// <summary>Keeps a recording's edits, replacing what was kept. Empty edits remove its row.</summary>
    public void SaveRecording(string folder, RecordingEdits edits)
    {
        if (edits.IsEmpty)
        {
            Run($"delete from {RecordingTable} where folder = $folder;", ("$folder", folder));
            return;
        }

        DateTimeOffset now = DateTimeOffset.Now;

        Run($@"insert into {RecordingTable} (folder, day, saved_ms, saved, version, items, state)
               values ($folder, $day, $ms, $saved, $version, $items, $state)
               on conflict(folder) do update set day = excluded.day, saved_ms = excluded.saved_ms,
                   saved = excluded.saved, version = excluded.version, items = excluded.items, state = excluded.state;",
            ("$folder", folder),
            ("$day", edits.Day.ToString("yyyy-MM-dd")),
            ("$ms", now.ToUnixTimeMilliseconds()),
            ("$saved", now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")),
            ("$version", RecordingEdits.Version),
            ("$items", edits.Overlays.Count + edits.Audio.Count + edits.AudioCuts.Count + edits.Graphics.Count),
            ("$state", edits.ToJson()));
    }

    /// <summary>The recordings with edits kept, by folder name.</summary>
    public IReadOnlyList<string> Recordings()
    {
        var folders = new List<string>();

        lock (_gate)
        {
            if (_disposed) return folders;

            using SqliteCommand c = _db.CreateCommand();
            c.CommandText = $"select folder from {RecordingTable} order by folder;";
            using SqliteDataReader r = c.ExecuteReader();
            while (r.Read()) folders.Add(r.GetString(0));
        }

        return folders;
    }

    /// <summary>
    /// A file has moved - into the favourites, say: every kept placement of
    /// <paramref name="oldPath"/> becomes one of <paramref name="newPath"/>. Returns how many.
    /// </summary>
    /// <param name="skip">Recordings not to touch: those a window has open and writes itself.</param>
    public int MovePath(string oldPath, string newPath, IReadOnlyCollection<string>? skip = null)
    {
        int moved = 0;

        foreach (string folder in Recordings())
        {
            if (skip is not null && skip.Contains(folder)) continue;

            if (LoadRecording(folder) is not { } edits) continue;

            int here = edits.Overlays.Count(o => string.Equals(o.Path, oldPath, StringComparison.OrdinalIgnoreCase));
            if (here == 0) continue;

            SaveRecording(folder, edits with
            {
                Overlays = edits.Overlays
                    .Select(o => string.Equals(o.Path, oldPath, StringComparison.OrdinalIgnoreCase) ? o with { Path = newPath } : o)
                    .ToList(),
            });
            moved += here;
        }

        return moved;
    }

    // ------------------------------------------------------------------ values kept once

    public T? LoadValue<T>(string name) where T : class
    {
        string? json = Scalar($"select value from {ValueTable} where name = $name;", ("$name", name));
        if (json is null) return null;

        try { return JsonSerializer.Deserialize<T>(json, RecordingEdits.JsonOptions); }
        catch (JsonException) { return null; }
    }

    public void SaveValue<T>(string name, T value)
    {
        DateTimeOffset now = DateTimeOffset.Now;

        Run($@"insert into {ValueTable} (name, saved_ms, saved, value) values ($name, $ms, $saved, $value)
               on conflict(name) do update set saved_ms = excluded.saved_ms, saved = excluded.saved, value = excluded.value;",
            ("$name", name),
            ("$ms", now.ToUnixTimeMilliseconds()),
            ("$saved", now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")),
            ("$value", JsonSerializer.Serialize(value, RecordingEdits.JsonOptions)));
    }

    // ------------------------------------------------------------------ plumbing

    private void Execute(string sql)
    {
        using SqliteCommand c = _db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    private void Run(string sql, params (string Name, object Value)[] args)
    {
        lock (_gate)
        {
            if (_disposed) return;

            using SqliteCommand c = _db.CreateCommand();
            c.CommandText = sql;
            foreach ((string name, object value) in args) c.Parameters.AddWithValue(name, value);
            c.ExecuteNonQuery();
        }
    }

    private string? Scalar(string sql, params (string Name, object Value)[] args)
    {
        lock (_gate)
        {
            if (_disposed) return null;

            using SqliteCommand c = _db.CreateCommand();
            c.CommandText = sql;
            foreach ((string name, object value) in args) c.Parameters.AddWithValue(name, value);
            return c.ExecuteScalar() as string;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _db.Dispose();
        }
    }
}
