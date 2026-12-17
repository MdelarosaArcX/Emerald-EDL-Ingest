namespace Emerald.Core;

/// <summary>
/// A picture laid over the programme from Live Edit's Graphics lane: a PNG (with its transparency)
/// or an animated GIF, at a place and size on the 1920x1080 screen, for a stretch of the timeline.
/// </summary>
/// <param name="Id">Stable for the life of the item, so a change to it is recognised as that item changing.</param>
/// <param name="Path">The image file, in the graphics folder.</param>
/// <param name="StartFrame">Its first frame on the ruler (Live Edit's timeline, not the recording's).</param>
/// <param name="Frames">How long it stays up, in ruler frames.</param>
/// <param name="X">Left edge, in programme pixels; may be off the screen.</param>
/// <param name="Y">Top edge, in programme pixels.</param>
/// <param name="Width">Width on the screen, in programme pixels.</param>
/// <param name="Height">Height on the screen, in programme pixels.</param>
/// <param name="FadeInFrames">Frames it takes to fade up from nothing. 0 is a cut.</param>
/// <param name="FadeOutFrames">Frames it takes to fade away at its end. 0 is a cut.</param>
/// <param name="Layer">The lane it is on: a higher one is drawn over a lower one.</param>
/// <param name="Text">
/// Set for a text graphic, typed in Live Edit rather than imported: then <paramref name="Path"/> is
/// empty, and the text is drawn into a picture of its own when it goes to air.
/// </param>
/// <param name="Xml">
/// An XML item, on the XML lane: it shows the XML hot folder's text, whatever it is when air gets
/// there - see <see cref="LiveXml"/>. Its place and look are the XML tab's, not its own, so
/// <paramref name="Path"/> is empty and <paramref name="X"/> to <paramref name="Height"/> are unused.
/// </param>
/// <param name="Opacity">How see-through the whole item is, 0 to 1, on top of its fades: 1 is as the picture is.</param>
public sealed record GraphicItem(
    string Id,
    string Path,
    long StartFrame,
    long Frames,
    int X,
    int Y,
    int Width,
    int Height,
    long FadeInFrames = 0,
    long FadeOutFrames = 0,
    int Layer = 0,
    GraphicText? Text = null,
    bool Xml = false,
    double Opacity = 1)
{
    public long EndFrame => StartFrame + Frames;

    public string Name => Xml ? "XML text" : Text is { } text ? $"Text: {text.Label}" : System.IO.Path.GetFileName(Path);
}

public enum GraphicTextAlign { Left, Center, Right }

/// <summary>
/// What a text graphic says and how it looks. Its own size is the text's size at
/// <see cref="Size"/>; the graphic's width and height stretch that, as they do a picture's.
/// </summary>
/// <param name="Text">The words; a new line starts a new line.</param>
/// <param name="Font">A font family installed on this machine.</param>
/// <param name="Size">The font size, in programme pixels.</param>
/// <param name="Color">#RRGGBB, or #AARRGGBB when it is see-through; see <see cref="Graphics.TryParseColor"/>.</param>
public sealed record GraphicText(
    string Text,
    string Font = "Segoe UI",
    double Size = 72,
    bool Bold = true,
    bool Italic = false,
    string Color = "#FFFFFF",
    GraphicTextAlign Align = GraphicTextAlign.Left)
{
    /// <summary>Its first line, short enough for the lane.</summary>
    public string Label
    {
        get
        {
            string line = Text.Split('\n')[0].Trim('\r', ' ');
            if (line.Length == 0) return "(empty)";
            return line.Length > 32 ? line[..31] + "…" : line;
        }
    }
}

/// <summary>
/// A graphic as the transmitter is given it: one stretch of it over one kind of picture.
///
/// <b>Why it is anchored, not timed.</b> Air is not the ruler. An insert holds the recording
/// back, a deleted scene's cut skips it, and both move what is on air against the clock. So a
/// graphic is pinned to the pictures it was laid over: to frames of the recording
/// (<see cref="CueId"/> null), or, over an ingest item's media, to that cue and how far into it
/// air is (<see cref="CueId"/> set). Where the picture under it changes from one to the other, or
/// a cut breaks the recording's run, Live Edit sends it as several spans of the same item.
///
/// <see cref="ImageOffset"/> and <see cref="ImageFrames"/> place each span within the whole
/// item, so its fades and a GIF's own timing run across the spans as one.
/// </summary>
/// <param name="From">The first anchored position it covers: a recording frame, or the cue offset.</param>
/// <param name="To">One past the last.</param>
/// <param name="Step">Anchored positions per frame of the item: 1 over the recording, the cue's speed over its media.</param>
/// <param name="ImageOffset">Frames of the whole item before this span begins.</param>
/// <param name="ImageFrames">The whole item's length, in frames.</param>
/// <param name="Live">
/// An XML item: the picture, its place and its size are <see cref="LiveXml.Picture"/> as it is on
/// each frame, not <paramref name="Path"/> and the box here.
/// </param>
/// <param name="Opacity">The item's own opacity, 0 to 1, multiplied into its fades.</param>
public sealed record GraphicSpan(
    string Id,
    string Path,
    int Layer,
    string? CueId,
    long From,
    long To,
    double Step,
    long ImageOffset,
    long ImageFrames,
    long FadeIn,
    long FadeOut,
    int X,
    int Y,
    int Width,
    int Height,
    bool Live = false,
    double Opacity = 1);

/// <summary>
/// Where air is, as graphics are matched to it: in an ingest item's picture (<see cref="CueId"/>
/// set, <see cref="CueOffset"/> into it), or in the recording at <see cref="RecordingFrame"/>.
/// </summary>
public readonly record struct GraphicPosition(string? CueId, long CueOffset, long RecordingFrame)
{
    public static GraphicPosition Recording(long frame) => new(null, 0, frame);

    public static GraphicPosition InCue(string cueId, long offset) => new(cueId, offset, -1);
}

/// <summary>One graphic showing now: the span, the item's own frame, and how opaque it is, 0 to 1.</summary>
public readonly record struct GraphicShowing(GraphicSpan Span, long ImageFrame, double Opacity);

/// <summary>The rules for graphics, kept here so Live Edit's preview and the transmitter cannot disagree.</summary>
public static class Graphics
{
    /// <summary>The image files the Graphics tab takes.</summary>
    public static readonly string[] Extensions = [".png", ".gif"];

    public static bool IsImage(string path) =>
        Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a colour typed as hex: #RGB, #RRGGBB or #AARRGGBB, the # optional, any case. Gives
    /// it back as 0xAARRGGBB and in the one spelling stored: #RRGGBB, or #AARRGGBB when it is not
    /// fully opaque, upper case.
    /// </summary>
    public static bool TryParseColor(string? text, out uint argb, out string normal)
    {
        argb = 0;
        normal = "";

        string hex = (text ?? "").Trim().TrimStart('#');

        if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}"));
        if (hex.Length == 6) hex = "FF" + hex;

        if (hex.Length != 8 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out argb))
            return false;

        normal = (argb >> 24) == 0xFF ? $"#{argb & 0xFFFFFF:X6}" : $"#{argb:X8}";
        return true;
    }

    /// <summary>
    /// How opaque an item is at <paramref name="imageFrame"/> of its <paramref name="frames"/>:
    /// rising over the fade in, falling over the fade out, whole between. Each frame is taken at
    /// its middle, so a one-frame fade is half way and the first and last frames are never fully gone.
    /// </summary>
    public static double Opacity(long imageFrame, long frames, long fadeIn, long fadeOut)
    {
        if (imageFrame < 0 || imageFrame >= frames) return 0;

        double up = fadeIn > 0 ? (imageFrame + 0.5) / fadeIn : 1;
        double down = fadeOut > 0 ? (frames - imageFrame - 0.5) / fadeOut : 1;

        return Math.Clamp(Math.Min(up, down), 0, 1);
    }

    /// <summary>
    /// The graphics showing at <paramref name="at"/>, lowest layer first so the last drawn is the
    /// top. Spans over a cue match only while air is in that cue's picture; spans over the
    /// recording only while air is on the recording.
    /// </summary>
    public static List<GraphicShowing> At(IReadOnlyList<GraphicSpan> spans, GraphicPosition at)
    {
        var showing = new List<GraphicShowing>();

        foreach (GraphicSpan span in spans)
        {
            long position = span.CueId is null ? at.RecordingFrame : at.CueOffset;

            if (span.CueId != at.CueId) continue;
            if (span.CueId is null && at.RecordingFrame < 0) continue;
            if (position < span.From || position >= span.To) continue;

            long imageFrame = span.ImageOffset + (long)Math.Floor((position - span.From) / Math.Max(0.0001, span.Step));
            double opacity = Opacity(imageFrame, span.ImageFrames, span.FadeIn, span.FadeOut) * Math.Clamp(span.Opacity, 0, 1);

            if (opacity > 0) showing.Add(new GraphicShowing(span, imageFrame, opacity));
        }

        showing.Sort((a, b) => a.Span.Layer.CompareTo(b.Span.Layer));

        return showing;
    }

    /// <summary>
    /// The first recording frame at which two lists of graphics would put a different picture on
    /// air, or null when they would not. So playback can refuse a change that comes too late.
    ///
    /// <b>A longer or shorter end is only a change from where it ends.</b> Extending a graphic
    /// already on air must be allowed: the frames it has shown are the same in both, and so is
    /// everything up to where the shorter version starts fading out. A new fade out is the same:
    /// a change from where the earlier of the two fades starts. Only spans over the
    /// recording are counted; over an ingest item's media there is no recording frame to name.
    /// </summary>
    public static long? FirstDifference(IReadOnlyList<GraphicSpan> before, IReadOnlyList<GraphicSpan> after)
    {
        long? first = null;

        void At(long frame) => first = first is { } f ? Math.Min(f, frame) : frame;

        var old = before.Where(s => s.CueId is null).ToDictionary(Key);
        var now = after.Where(s => s.CueId is null).ToDictionary(Key);

        foreach ((string key, GraphicSpan a) in old)
        {
            if (!now.TryGetValue(key, out GraphicSpan? b)) { At(a.From); continue; }
            if (a == b) continue;

            // Only the end or the fade out moved: the same as Live Edit's own rule - a change from
            // where the earlier of the two starts fading, not from the start. Counting a new fade
            // out from the start refused it once the graphic was on air, though Live Edit allowed
            // it, and every revision after it was refused too: air kept the old graphic.
            if (a with { To = b.To, ImageFrames = b.ImageFrames, FadeOut = b.FadeOut } == b)
                At(Math.Min(FadeStart(a), FadeStart(b)));
            else
                At(Math.Min(a.From, b.From));
        }

        foreach ((string key, GraphicSpan b) in now)
            if (!old.ContainsKey(key)) At(b.From);

        return first;
    }

    private static string Key(GraphicSpan span) => $"{span.Id}|{span.From}";

    /// <summary>Where a span starts to differ from the same span cut shorter: its fade out, or its end.</summary>
    private static long FadeStart(GraphicSpan span)
    {
        long steady = Math.Max(0, span.ImageFrames - span.FadeOut - span.ImageOffset);

        return Math.Clamp(span.From + (long)Math.Floor(steady * span.Step), span.From, span.To);
    }
}
