using System.Windows.Threading;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>
/// The timeline kept in the database, one recording at a time (<see cref="EditStore"/>): what is
/// placed on the ingest lanes, deleted scenes and scene cuts, the sound's levels and cuts, and the
/// graphics. Close Live Edit and open it again and the timeline is as it was left.
///
/// <b>Read</b> when a recording first shows on the ruler: its kept edits are put back beside
/// whatever is already there (nothing is put back twice - placements and graphics are known by
/// their ids).
///
/// <b>Written</b> a couple of seconds after anything changes, on changing day, and on closing. Each
/// edit belongs to one recording: the one it was read from, or for a new one the recording it is
/// in, or the nearest - an insert dropped just past a recording's end is that recording's. Only
/// recordings whose edits have been read are ever written, so a recording not yet looked at this
/// time can never be overwritten with nothing.
///
/// XML items are not kept here: the XML lane follows the feed as it runs, and the feed's set-up is
/// kept once for the whole application (<see cref="XmlFeedSetup"/>).
/// </summary>
public partial class LiveEditWindow
{
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(2);

    private EditStore? _editStore;
    private bool _editStoreTried;

    /// <summary>Recordings whose kept edits have been read this time, so may be written.</summary>
    private readonly HashSet<string> _editsLoaded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Which recording each placement and graphic belongs to, by id.</summary>
    private readonly Dictionary<string, string> _editOwner = new();

    /// <summary>What was last written for each recording, in the day it was written in.</summary>
    private readonly Dictionary<string, RecordingEdits> _editsSaved = new(StringComparer.OrdinalIgnoreCase);

    private DispatcherTimer? _saveTimer;
    private Task _saving = Task.CompletedTask;
    private bool _saveFailedSaid;

    private EditStore? Edits()
    {
        if (!_editStoreTried)
        {
            _editStoreTried = true;
            _editStore = EditStore.Shared(_settings);
        }

        return _editStore;
    }

    private void StartSavingEdits()
    {
        _saveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SaveEvery };
        _saveTimer.Tick += (_, _) => SaveEdits(wait: false);
        _saveTimer.Start();
    }

    /// <summary>The recordings on the ruler now, by folder, with where each starts and how long it runs.</summary>
    private List<(string Folder, long Start, long Frames)> RulerRecordings() =>
        _recordings.Where(r => r.Key.Length > 0).Select(r => (r.Key, r.Value.Start, r.Value.Frames)).ToList();

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// After each layout of the ruler: any recording on it not read yet has its kept edits put back.
    /// </summary>
    private void LoadSavedEdits()
    {
        if (Edits() is not { } store) return;

        int overlays = 0, graphics = 0, sounds = 0;
        var from = new List<string>();

        foreach (string folder in _recordings.Keys.Where(k => k.Length > 0).ToList())
        {
            if (!_editsLoaded.Add(folder)) continue;

            RecordingEdits? kept;

            try
            {
                kept = store.LoadRecording(folder);
            }
            catch (Exception ex)
            {
                _editsLoaded.Remove(folder);
                ActivityLog.Shared.Warn(LogSource.LiveEdit,
                    $"The edits kept for {folder} could not be read: {ex.Message}", @event: "liveedit.restorefailed");
                continue;
            }

            if (kept is null) continue;

            _editsSaved[folder] = kept;

            RecordingEdits here = kept.MovedTo(_day, _oneDay);
            int before = overlays + graphics + sounds;

            foreach (SavedOverlay saved in here.Overlays)
            {
                _editOwner[saved.Id] = folder;
                if (_overlays.Any(o => o.Id == saved.Id)) continue;

                _overlays.Add(new Overlay
                {
                    Id = saved.Id,
                    Path = saved.Path,
                    StartFrame = saved.StartFrame,
                    GainDb = saved.GainDb,
                    Plan = saved.Plan,
                    Layer = Math.Clamp(saved.Layer, 0, IngestLayers.MaxLayers - 1),
                });
                overlays++;
            }

            foreach (GraphicItem item in here.Graphics.Where(g => !g.Xml))
            {
                _editOwner[item.Id] = folder;
                if (_graphicItems.Any(g => g.Id == item.Id)) continue;

                _graphicItems.Add(item);
                graphics++;
            }

            List<AudioEdit> audio = _audioEdits.ToList();

            foreach (AudioEdit edit in here.Audio)
            {
                if (audio.Contains(edit)) continue;
                audio.Add(edit);
                sounds++;
            }

            _audioEdits = audio.OrderBy(a => a.StartFrame).ToList();

            foreach (long cut in here.AudioCuts)
                if (_audioCuts.Add(cut)) sounds++;

            // As many layers as any recording on the ruler was left with, and room for every item kept.
            int layers = Math.Max(here.IngestLayers, here.Overlays.Select(o => o.Layer + 1).DefaultIfEmpty(1).Max());
            _ingestLayers = Math.Clamp(Math.Max(_ingestLayers, layers), 1, IngestLayers.MaxLayers);

            if (overlays + graphics + sounds > before) from.Add(folder);
        }

        if (from.Count == 0) return;

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"RESTORED  {overlays} placed item(s), {graphics} graphic(s) and {sounds} sound edit(s) kept for " +
            $"{string.Join(", ", from)}.",
            @event: "liveedit.restored");

        LayerText.Text = $"Restored the edits kept for {string.Join(", ", from)}.";
        LayerText.Foreground = Brush("Tc");

        ShowIngestLanes();
        PushCues("restored from the database");
        FollowAudioLevel(force: true);
        ShowGraphicsPreview(force: true);
    }

    // ------------------------------------------------------------------ writing

    /// <summary>
    /// The timeline as it stands, split by recording, for every recording that may be written. A
    /// recording that is not on the ruler just now keeps the sound edits it had: those are placed
    /// by where they are on a recording, and it is not here to say.
    /// </summary>
    private Dictionary<string, RecordingEdits> EditsByRecording()
    {
        List<(string Folder, long Start, long Frames)> ruler = RulerRecordings();
        List<(string Folder, long Start, long Frames)> open = ruler.Where(r => _editsLoaded.Contains(r.Folder)).ToList();

        var overlays = new Dictionary<string, List<SavedOverlay>>(StringComparer.OrdinalIgnoreCase);
        var graphics = new Dictionary<string, List<GraphicItem>>(StringComparer.OrdinalIgnoreCase);
        var audio = new Dictionary<string, List<AudioEdit>>(StringComparer.OrdinalIgnoreCase);
        var cuts = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);

        foreach (string folder in _editsLoaded)
        {
            overlays[folder] = new();
            graphics[folder] = new();
            audio[folder] = new();
            cuts[folder] = new();
        }

        string? Owner(string id, long frame)
        {
            if (_editOwner.TryGetValue(id, out string? owner)) return owner;
            if (RecordingEdits.OwnerOf(frame, open) is not { } found) return null;

            _editOwner[id] = found;
            return found;
        }

        foreach (Overlay overlay in _overlays)
            if (Owner(overlay.Id, overlay.Plan?.StartFrame ?? overlay.StartFrame) is { } owner && overlays.TryGetValue(owner, out var list))
                list.Add(new SavedOverlay(overlay.Id, overlay.Path, overlay.StartFrame, overlay.GainDb, overlay.Plan, overlay.Layer));

        foreach (GraphicItem item in _graphicItems.Where(g => !g.Xml))
            if (Owner(item.Id, item.StartFrame) is { } owner && graphics.TryGetValue(owner, out var list))
                list.Add(item);

        foreach (AudioEdit edit in _audioEdits)
            if (RecordingEdits.OwnerOf(edit.StartFrame, open) is { } owner)
                audio[owner].Add(edit);

        foreach (long cut in _audioCuts)
            if (RecordingEdits.OwnerOf(cut, open) is { } owner)
                cuts[owner].Add(cut);

        var result = new Dictionary<string, RecordingEdits>(StringComparer.OrdinalIgnoreCase);

        foreach (string folder in _editsLoaded)
        {
            IReadOnlyList<AudioEdit> sound = audio[folder];
            IReadOnlyList<long> soundCuts = cuts[folder];

            if (!ruler.Any(r => string.Equals(r.Folder, folder, StringComparison.OrdinalIgnoreCase)) &&
                _editsSaved.TryGetValue(folder, out RecordingEdits? was))
            {
                RecordingEdits moved = was.MovedTo(_day, _oneDay);
                sound = moved.Audio;
                soundCuts = moved.AudioCuts;
            }

            result[folder] = new RecordingEdits(_day.Date, overlays[folder], sound, soundCuts, graphics[folder], _ingestLayers);
        }

        return result;
    }

    /// <summary>
    /// Writes every recording whose edits have changed since they were last written. In the
    /// background unless <paramref name="wait"/>, which is for closing and changing day.
    /// </summary>
    private void SaveEdits(bool wait)
    {
        if (Edits() is not { } store || _editsLoaded.Count == 0) return;
        if (!wait && !_saving.IsCompleted) return;

        var changed = new List<(string Folder, RecordingEdits Edits, string Json)>();

        foreach ((string folder, RecordingEdits edits) in EditsByRecording())
        {
            string json = edits.ToJson();

            // Only the day moving changes nothing worth a write.
            if (_editsSaved.TryGetValue(folder, out RecordingEdits? was) &&
                was.MovedTo(_day, _oneDay).ToJson() == json)
                continue;

            if (!_editsSaved.ContainsKey(folder) && edits.IsEmpty) continue;

            changed.Add((folder, edits, json));
        }

        if (changed.Count == 0) return;

        foreach ((string folder, RecordingEdits edits, string json) in changed)
        {
            _editsSaved[folder] = edits;
        }

        void Write()
        {
            foreach ((string folder, RecordingEdits edits, _) in changed)
                store.SaveRecording(folder, edits);
        }

        void Failed(Exception ex)
        {
            // Written again at the next change; said once, not every two seconds.
            foreach ((string folder, _, _) in changed)
            {
                _editsSaved.Remove(folder);
            }

            if (_saveFailedSaid) return;
            _saveFailedSaid = true;

            ActivityLog.Shared.Warn(LogSource.LiveEdit,
                $"Live Edit's edits could not be kept in the database: {ex.Message}",
                @event: "liveedit.savefailed", file: store.Path);
        }

        if (wait)
        {
            try { _saving.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }

            try { Write(); _saveFailedSaid = false; }
            catch (Exception ex) { Failed(ex); }
            return;
        }

        // Waited on as the write alone: its follow-up runs on this thread, which a wait would block.
        _saving = Task.Run(Write);
        _saving.ContinueWith(t =>
        {
            if (t.Exception?.GetBaseException() is { } ex) Failed(ex);
            else _saveFailedSaid = false;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// Placements about to be let go of, long aired: they are written first, and the recordings they
    /// belong to are not written again this time - what is kept for them stays as it is.
    /// </summary>
    private void KeepForgottenEdits(IEnumerable<Overlay> forgotten)
    {
        SaveEdits(wait: true);

        foreach (Overlay overlay in forgotten)
            if (_editOwner.TryGetValue(overlay.Id, out string? owner))
            {
                _editsLoaded.Remove(owner);
                _editsSaved.Remove(owner);
            }
    }

    private void StopSavingEdits()
    {
        _saveTimer?.Stop();
        SaveEdits(wait: true);
    }
}
