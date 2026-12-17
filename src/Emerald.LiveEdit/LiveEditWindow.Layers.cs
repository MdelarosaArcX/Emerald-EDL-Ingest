using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Emerald.Core;

namespace Emerald.LiveEdit;

/// <summary>
/// Ingest layers: the timeline's ingest media on as many layers as the operator adds, V1 at the
/// bottom, each one lane - its picture above, its sound under it - and the higher layer over the
/// lower one on air. See <see cref="IngestLayers"/> for what goes to air.
///
/// <b>Adding and removing.</b> + LAYER adds one on top. The × beside a layer's name removes it when
/// nothing is on it, and the layers above move down one. V1 is always there. How many layers there
/// are is kept with each recording's edits.
///
/// <b>Moving between layers.</b> Drag an item up or down onto another layer: on a higher one it plays
/// over what is under it, which carries on after it. An insert lengthens the whole timeline, so it
/// stays on V1, and nothing on a higher layer may cover one. On one layer items do not overlap: a
/// dragged item stops against its neighbours there, as it always did.
/// </summary>
public partial class LiveEditWindow
{
    /// <summary>The height of one ingest layer: one clip, picture and sound, one block.</summary>
    private const double IngestLayerHeight = 34;

    /// <summary>How many ingest layers the timeline has: 1 is V1 alone.</summary>
    private int _ingestLayers = 1;

    // ------------------------------------------------------------------ what plays

    /// <summary>
    /// The placements as air and the big screen play them: the layers flattened, each lower item a
    /// higher one covers cut around it. In list order, which is the order ties play in.
    /// </summary>
    private IReadOnlyList<AirPiece> AirPieces() => IngestLayers.Flatten(_overlays
        .Where(o => o.Plan is not null)
        .Select(o => new LayeredItem(new IngestItem(o.Path, o.Plan!.Value, o.Id), o.Layer))
        .ToList());

    private Overlay? SourceOf(AirPiece piece) => _overlays.FirstOrDefault(o => o.Id == piece.SourceId);

    // ------------------------------------------------------------------ the bands

    /// <summary>The top of layer <paramref name="layer"/>'s band on the ingest lane, and its height. The top layer is drawn first.</summary>
    private (double Top, double Height) LayerBand(int layer)
    {
        double height = Math.Max(1, IngestCanvas.ActualHeight) / Math.Max(1, _ingestLayers);
        return ((_ingestLayers - 1 - Math.Clamp(layer, 0, _ingestLayers - 1)) * height, height);
    }

    /// <summary>The layer under <paramref name="y"/> on the ingest lane; above or below it, the nearest one.</summary>
    private int LayerAt(double y)
    {
        double height = Math.Max(1, IngestCanvas.ActualHeight) / Math.Max(1, _ingestLayers);
        int fromTop = Math.Clamp((int)Math.Floor(y / height), 0, _ingestLayers - 1);

        return _ingestLayers - 1 - fromTop;
    }

    /// <summary>The ingest lane takes a share of the timeline for each layer it has.</summary>
    private void ShowIngestLanes()
    {
        var want = new GridLength(Math.Max(1, _ingestLayers) * IngestLayerHeight);
        if (IngestRow.Height != want) IngestRow.Height = want;

        if (LayerHeads.RowDefinitions.Count != _ingestLayers) ShowLayerHeads();
    }

    /// <summary>The layers' names beside the ingest lane, the top one first, each above V1 with a ×.</summary>
    private void ShowLayerHeads()
    {
        LayerHeads.Children.Clear();
        LayerHeads.RowDefinitions.Clear();

        for (int row = 0; row < _ingestLayers; row++)
        {
            int layer = _ingestLayers - 1 - row;
            LayerHeads.RowDefinitions.Add(new RowDefinition());

            var name = new TextBlock
            {
                Text = $"V{layer + 1}",
                Foreground = Brush("Accent"),
                FontFamily = Mono,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var sub = new TextBlock
            {
                Text = "INGEST",
                Foreground = Brush("Muted"),
                FontFamily = Mono,
                FontSize = 8.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 1, 0, 0),
            };

            var line = new DockPanel { LastChildFill = false };

            if (layer > 0)
            {
                var remove = new Button
                {
                    Content = "×",
                    Style = (Style)FindResource("GhostButton"),
                    Width = 18,
                    Height = 18,
                    Padding = new Thickness(0),
                    FontSize = 11,
                    Tag = layer,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                remove.Click += RemoveLayer_Click;
                DockPanel.SetDock(remove, Dock.Right);
                line.Children.Add(remove);
            }

            line.Children.Add(name);
            line.Children.Add(sub);

            var cell = new Border
            {
                Style = (Style)LayerHeads.FindResource("LaneHead"),
                Child = line,
            };

            Grid.SetRow(cell, row);
            LayerHeads.Children.Add(cell);
        }

        AddLayerButton.IsEnabled = _ingestLayers < IngestLayers.MaxLayers;
    }

    // ------------------------------------------------------------------ adding and removing

    private void AddLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_ingestLayers >= IngestLayers.MaxLayers)
        {
            Refuse($"The timeline has {IngestLayers.MaxLayers} ingest layers, which is as many as it can have.");
            return;
        }

        Remember("adding a layer");
        _ingestLayers++;

        ActivityLog.Shared.Info(LogSource.LiveEdit, $"LAYER  V{_ingestLayers} added; the timeline has {_ingestLayers} ingest layers.",
                                @event: "liveedit.layeradded");

        LayerText.Text = $"V{_ingestLayers} added on top. Drag ingest media onto it to lay it over what is under it.";
        LayerText.Foreground = Brush("Tc");

        ShowIngestLanes();
        Draw();
        Focus();
    }

    private void RemoveLayer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not int layer || layer <= 0 || layer >= _ingestLayers) return;

        int on = _overlays.Count(o => o.Plan is not null && o.Layer == layer);

        if (on > 0)
        {
            Refuse($"V{layer + 1} has {on} item{(on == 1 ? "" : "s")} on it. Move or delete {(on == 1 ? "it" : "them")} first, " +
                   "then remove the layer.");
            return;
        }

        // The layers above move down one, which changes nothing that plays: the order is the same.
        Remember($"removing V{layer + 1}");

        foreach (Overlay overlay in _overlays.Where(o => o.Layer > layer)) overlay.Layer--;
        _ingestLayers--;

        ActivityLog.Shared.Info(LogSource.LiveEdit, $"LAYER  V{layer + 1} removed; the timeline has {_ingestLayers} ingest layer(s).",
                                @event: "liveedit.layerremoved");

        LayerText.Text = $"V{layer + 1} removed.";
        LayerText.Foreground = Brush("Tc");

        PushCues("a layer removed");
        ShowIngestLanes();
        Draw();
        Focus();
    }

    // ------------------------------------------------------------------ the rules

    /// <summary>
    /// Why <paramref name="item"/> cannot sit on <paramref name="layer"/> over <c>[from, to)</c> of the
    /// ruler, or null when it can. Asked of the timeline as it will be: without the item where it
    /// was, which - an insert lifted off V1 - may have been lengthening it.
    ///
    /// An insert stays on V1. Above V1 anything with a picture may lie over the recording, media laid
    /// over it, or inserted media; not over a deleted scene or a cut, which are about the recording
    /// itself, and not over an item air is playing now, which plays to its end as it was sent.
    /// </summary>
    private string? StackProblem(Overlay item, IngestPlan plan, int layer, long from, long to)
    {
        if (layer <= 0) return null;

        if (plan.Mode == IngestMode.Insert)
            return $"{item.Name} is an insert: it makes the whole timeline longer, so it stays on V1. Place it as Overlay " +
                   "or Replace to lay it on a higher layer.";

        if (!IngestLayers.CanStack(plan))
            return plan.HasVideo
                ? $"{item.Name} cannot go on a layer above V1."
                : $"{item.Name} is sound only. Above another item it would take that item's picture away too, so it stays on V1.";

        List<IngestItem> items = IngestItems().Where(i => i.Id != item.Id).ToList();
        long? air = LiveAir.Shared.State is LiveAirState.OnAir or LiveAirState.Draining ? OnAirFrame() : null;

        foreach (Overlay other in _overlays.Where(o => !ReferenceEquals(o, item) && o.Id != item.Id && o.Plan is not null))
        {
            IngestPlan p = other.Plan!.Value;
            long oFrom = IngestTimeline.RulerStart(new IngestItem(other.Path, p, other.Id), items);
            long oTo = oFrom + p.Frames;

            if (p.Mode == IngestMode.Cut ? oFrom > from && oFrom < to : !(from < oTo && to > oFrom)) continue;

            if (p.Mode == IngestMode.Blank)
                return $"{item.Name} would cover a deleted scene. Place it either side of the deleted scene.";

            if (p.Mode == IngestMode.Cut)
                return $"{item.Name} would run over a scene cut. Place it either side of the cut.";

            // What it covers below is cut round it, and air cannot cut what it is playing.
            if (other.Layer < layer && air is { } a && a >= oFrom && a < oTo)
                return $"{other.Name} is on air now and plays to its end as it was sent, so nothing can be laid over it " +
                       $"until it has finished. Place {item.Name} after {Stamp(oTo)}.";
        }

        return null;
    }

    /// <summary>The nearest items either side of <c>[from, to)</c> on one layer, which a dragged item stops against.</summary>
    private (long PrevEnd, long NextStart) NeighboursOn(int layer, Overlay except, long from, long to)
    {
        List<IngestItem> items = IngestItems();
        long prevEnd = 0, nextStart = _dayFrames;

        foreach (Overlay other in _overlays.Where(o => o.IsMedia && o.Layer == layer && !ReferenceEquals(o, except)))
        {
            (long oFrom, long oTo) = RulerSpan(other, items);

            if (oTo <= from) prevEnd = Math.Max(prevEnd, oTo);
            else if (oFrom >= to) nextStart = Math.Min(nextStart, oFrom);
            else
            {
                // Overlapping where it is now: nowhere to go between them on this layer.
                prevEnd = Math.Max(prevEnd, oTo);
                nextStart = Math.Min(nextStart, oFrom);
            }
        }

        return (prevEnd, nextStart);
    }

}
