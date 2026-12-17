using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>
/// The Graphics tab's own settings for each picture in the graphics folder: the size, place,
/// opacity and fades it goes on the screen with when it is dropped - its template - and whether it
/// is hidden from the list. Kept in the database (EditStore, row graphics_templates), with a copy
/// beside the pictures so they travel with the folder; by file name, so a picture keeps its template
/// however the folder is reached.
/// </summary>
/// <param name="X">Left edge on the 1920x1080 screen; null to centre it on where it is dropped.</param>
/// <param name="Y">Top edge; null with <paramref name="X"/>.</param>
public sealed record GraphicPreset(
    int? Width = null,
    int? Height = null,
    int? X = null,
    int? Y = null,
    double Opacity = 1,
    double FadeInSeconds = 0,
    double FadeOutSeconds = 0,
    bool Hidden = false)
{
    /// <summary>Nothing set: as good as no template at all.</summary>
    public bool IsEmpty => this == new GraphicPreset();
}

public partial class LiveEditWindow
{
    private const string PresetFileName = ".emerald-graphics.json";

    /// <summary>The templates' row in the database (<see cref="EditStore"/>), kept once for every recording.</summary>
    private const string PresetsKey = "graphics_templates";

    private Dictionary<string, GraphicPreset> _presets = new(StringComparer.OrdinalIgnoreCase);
    private bool _presetsRead;

    /// <summary>True while the library editor is being filled in from a picture, so its change events are not edits.</summary>
    private bool _fillingLibrary;

    private static string PresetFile() => Path.Combine(GraphicsFolder(), PresetFileName);

    private Dictionary<string, GraphicPreset> Presets()
    {
        if (_presetsRead) return _presets;
        _presetsRead = true;

        // The database first; the file beside the pictures is what earlier builds kept, taken over once.
        try
        {
            if (Edits()?.LoadValue<Dictionary<string, GraphicPreset>>(PresetsKey) is { } kept)
            {
                _presets = new Dictionary<string, GraphicPreset>(kept, StringComparer.OrdinalIgnoreCase);
                return _presets;
            }
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Warn(LogSource.LiveEdit,
                $"GRAPHICS  the pictures' templates could not be read from the database ({ex.Message}); the file beside them is used.",
                @event: "graphics.presets");
        }

        try
        {
            if (File.Exists(PresetFile()) &&
                JsonSerializer.Deserialize<Dictionary<string, GraphicPreset>>(File.ReadAllText(PresetFile())) is { } read)
            {
                _presets = new Dictionary<string, GraphicPreset>(read, StringComparer.OrdinalIgnoreCase);
                Edits()?.SaveValue(PresetsKey, _presets);
            }
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Warn(LogSource.LiveEdit,
                $"GRAPHICS  the pictures' templates could not be read ({ex.Message}); they start again empty.",
                @event: "graphics.presets", file: PresetFile());
        }

        return _presets;
    }

    private GraphicPreset PresetOf(string path) =>
        Presets().TryGetValue(Path.GetFileName(path), out GraphicPreset? preset) ? preset : new GraphicPreset();

    private void SavePreset(string path, GraphicPreset preset)
    {
        string name = Path.GetFileName(path);

        if (preset.IsEmpty) Presets().Remove(name);
        else Presets()[name] = preset;

        try
        {
            Edits()?.SaveValue(PresetsKey, Presets());
        }
        catch (Exception ex)
        {
            Refuse($"The template for {name} could not be saved: {ex.Message}");
            return;
        }

        // A copy beside the pictures as well, so they travel with the folder. Hidden, and Windows
        // refuses to write over a hidden file: it is shown for the write and hidden again. That
        // refusal is what lost every template change after the first.
        try
        {
            string file = PresetFile();

            if (File.Exists(file))
                File.SetAttributes(file, File.GetAttributes(file) & ~(FileAttributes.Hidden | FileAttributes.ReadOnly));

            File.WriteAllText(file, JsonSerializer.Serialize(Presets(), new JsonSerializerOptions { WriteIndented = true }));
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.Hidden);
        }
        catch (Exception ex)
        {
            ActivityLog.Shared.Warn(LogSource.LiveEdit,
                $"GRAPHICS  the templates were kept in the database, but the copy beside the pictures could not be written: {ex.Message}",
                @event: "graphics.presets", file: PresetFile());
        }
    }

    // ------------------------------------------------------------------ placing with a template

    /// <summary>
    /// Where and how a picture dropped at <paramref name="centre"/> (null: no particular point)
    /// goes on the screen: its template where it has one, and otherwise its own size - made smaller
    /// to fit when it is bigger than the screen, and kept on it. A picture larger than the screen
    /// dropped at its own size was mostly off it, and could look as if it had not been put on at all.
    /// </summary>
    private (int X, int Y, int W, int H) PlaceFor(string path, int realW, int realH, Point? centre, GraphicPreset preset)
    {
        int w = realW, h = realH;

        if (preset.Width is { } pw && preset.Height is { } ph && pw > 0 && ph > 0)
        {
            w = pw;
            h = ph;
        }
        else if (w > 1920 || h > 1080)
        {
            double scale = Math.Min(1920.0 / w, 1080.0 / h);
            w = Math.Max(1, (int)Math.Round(w * scale));
            h = Math.Max(1, (int)Math.Round(h * scale));
        }

        if (preset.X is { } px && preset.Y is { } py) return (px, py, w, h);

        Point c = centre ?? new Point(960, 540);
        int x = (int)Math.Round(c.X - w / 2.0), y = (int)Math.Round(c.Y - h / 2.0);

        // Wholly on the screen when it fits on it.
        if (w <= 1920) x = Math.Clamp(x, 0, 1920 - w);
        if (h <= 1080) y = Math.Clamp(y, 0, 1080 - h);

        return (x, y, w, h);
    }

    // ------------------------------------------------------------------ the list

    /// <summary>The pictures to list: all of them, or without the hidden ones.</summary>
    private bool ListsPicture(string path) => GraphicsShowHidden.IsChecked == true || !PresetOf(path).Hidden;

    /// <summary>What the list says under a picture's name: its kind and size, and its template.</summary>
    private string DetailWithPreset(GraphicFile file, string detail)
    {
        GraphicPreset preset = PresetOf(file.Path);
        var notes = new List<string>();

        if (preset.Hidden) notes.Add("hidden");
        if (preset.Width is { } w && preset.Height is { } h) notes.Add($"goes on at {w} x {h}");
        if (preset.Opacity < 1) notes.Add($"{Math.Round(preset.Opacity * 100)}%");

        return notes.Count == 0 ? detail : $"{detail}  -  {string.Join(", ", notes)}";
    }

    private GraphicFile? PickedPicture => GraphicsList.SelectedItem as GraphicFile;

    private void GraphicsShowHidden_Changed(object sender, RoutedEventArgs e) => LoadGraphics();

    private void GraphicsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowLibraryEditor();
        ShowMonitorPicture();
    }

    /// <summary>The selected picture's template in the editor under the list, or the editor put away.</summary>
    private void ShowLibraryEditor()
    {
        if (PickedPicture is not { } file)
        {
            GraphicsLibraryEditor.Visibility = Visibility.Collapsed;
            return;
        }

        GraphicPreset preset = PresetOf(file.Path);
        (int x, int y, int w, int h) = PlaceFor(file.Path, file.Width, file.Height, null, preset);

        _fillingLibrary = true;
        try
        {
            GraphicsLibraryEditor.Visibility = Visibility.Visible;
            LibraryName.Text = file.Name;
            // Not a box being dragged or typed in: that one is the value.
            SetBox(LibraryW, w);
            SetBox(LibraryH, h);
            SetBox(LibraryOpacity, Math.Round(preset.Opacity * 100));
            LibraryHideButton.Content = preset.Hidden ? "Show" : "Hide";
            LibraryHideButton.ToolTip = preset.Hidden
                ? "List this picture again"
                : "Keep the picture but leave it out of the list. Show hidden lists it again.";
            LibraryInfo.Text = preset.X is { } px && preset.Y is { } py
                ? $"Own size {file.Width} x {file.Height}. Goes on at {px}, {py}."
                : $"Own size {file.Width} x {file.Height}. Goes on centred where it is dropped.";
        }
        finally
        {
            _fillingLibrary = false;
        }
    }

    /// <summary>The size or opacity typed or dragged in the editor: saved as the picture's template at once.</summary>
    private void LibraryValue_Changed(object sender, RoutedEventArgs e)
    {
        if (_fillingLibrary || PickedPicture is not { } file) return;

        GraphicPreset preset = PresetOf(file.Path);
        (_, _, int w, int h) = PlaceFor(file.Path, file.Width, file.Height, null, preset);

        int newW = Math.Max(1, (int)Math.Round(LibraryW.Value));
        int newH = Math.Max(1, (int)Math.Round(LibraryH.Value));

        // Keep shape: the other side follows, from the size it had.
        if (LibraryKeepShape.IsChecked == true && w > 0 && h > 0)
        {
            double aspect = w / (double)h;

            _fillingLibrary = true;
            try
            {
                if (ReferenceEquals(sender, LibraryW)) LibraryH.Value = newH = Math.Max(1, (int)Math.Round(newW / aspect));
                else if (ReferenceEquals(sender, LibraryH)) LibraryW.Value = newW = Math.Max(1, (int)Math.Round(newH * aspect));
            }
            finally
            {
                _fillingLibrary = false;
            }
        }

        SavePreset(file.Path, preset with
        {
            Width = newW,
            Height = newH,
            Opacity = Math.Clamp(LibraryOpacity.Value / 100.0, 0, 1),
        });

        RefreshPickedDetail(file);
    }

    /// <summary>Back to the picture's own size and fully solid, placed where it is dropped.</summary>
    private void LibraryReset_Click(object sender, RoutedEventArgs e)
    {
        if (PickedPicture is not { } file) return;

        SavePreset(file.Path, new GraphicPreset(Hidden: PresetOf(file.Path).Hidden));
        RefreshPickedDetail(file);
        ShowLibraryEditor();
    }

    private void LibraryHide_Click(object sender, RoutedEventArgs e)
    {
        if (PickedPicture is not { } file) return;

        GraphicPreset preset = PresetOf(file.Path);
        SavePreset(file.Path, preset with { Hidden = !preset.Hidden });

        ActivityLog.Shared.Info(LogSource.LiveEdit,
            $"GRAPHICS  {file.Name} {(preset.Hidden ? "listed again" : "hidden from the list")}.",
            @event: "graphics.hidden", file: file.Path);

        LoadGraphics();
    }

    /// <summary>
    /// Deletes the picture file, after asking. Not while it is anywhere on the timeline: air would
    /// lose it. Hiding it is the way to tidy the list without losing a picture still in use.
    /// </summary>
    private void LibraryDelete_Click(object sender, RoutedEventArgs e)
    {
        if (PickedPicture is not { } file) return;

        int using_ = _graphicItems.Count(g => g.Text is null && !g.Xml &&
                                             string.Equals(g.Path, file.Path, StringComparison.OrdinalIgnoreCase));

        if (using_ > 0)
        {
            Refuse($"{file.Name} is on the timeline {using_} time(s), so it cannot be deleted. Take it off the timeline first, or Hide it.");
            return;
        }

        if (MessageBox.Show(this, $"Delete {file.Name} from the graphics folder?\n\nThe file itself is deleted.",
                            "Delete picture", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        try
        {
            File.Delete(file.Path);
        }
        catch (Exception ex)
        {
            Refuse($"{file.Name} could not be deleted: {ex.Message}");
            return;
        }

        SavePreset(file.Path, new GraphicPreset());
        lock (_graphicInfo) _graphicInfo.Remove(file.Path);

        ActivityLog.Shared.Info(LogSource.LiveEdit, $"GRAPHICS  {file.Name} deleted from the graphics folder.",
                                @event: "graphics.deleted", file: file.Path);

        LoadGraphics();
    }

    /// <summary>
    /// The selected graphic's place, size, opacity and fades kept as its picture's template, so
    /// the next time that picture is dropped it goes on just like this.
    /// </summary>
    private void GraphicSavePreset_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGraphic is not { Text: null, Xml: false } g) return;

        SavePreset(g.Path, PresetOf(g.Path) with
        {
            Width = g.Width,
            Height = g.Height,
            X = g.X,
            Y = g.Y,
            Opacity = g.Opacity,
            FadeInSeconds = g.FadeInFrames / (double)_rate,
            FadeOutSeconds = g.FadeOutFrames / (double)_rate,
        });

        LayerText.Text = $"{g.Name} will go on at {g.Width} x {g.Height}, at {g.X}, {g.Y}, " +
                         $"{Math.Round(g.Opacity * 100)}% from now on.";
        LayerText.Foreground = Brush("Ok");

        if (_showingGraphics) LoadGraphics();
    }

    /// <summary>The row's detail line again after its template changed, without reading the folder.</summary>
    private void RefreshPickedDetail(GraphicFile file)
    {
        int at = _graphicFiles.IndexOf(file);
        if (at < 0) return;

        GraphicFile fresh = file.WithDetail(DetailWithPreset(file, file.BaseDetail));
        _graphicFiles[at] = fresh;
        GraphicsList.SelectedItem = fresh;
    }
}
