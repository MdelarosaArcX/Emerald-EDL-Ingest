using Emerald.Core;
using System.Collections.Concurrent;

namespace Emerald.Video;

/// <summary>
/// Lays Live Edit's graphics over the frames going to air: PNGs with their transparency, and GIFs
/// animated at their own pace, at the place and size set on the Graphics lane, faded in and out.
///
/// <b>Never in place.</b> The frame handed in may be the output's shared black, which is read-only
/// by contract, or a frame that is pushed again on a hold - blended into twice it would darken
/// with every repeat - or a decode buffer about to go back to its pool. So the picture is copied
/// into this compositor's own buffer and blended there. The outputs copy what they are given
/// before PushFrame returns, so one buffer reused every frame is enough. With nothing showing the
/// frame is handed back untouched: no copy, and nothing to pay for a programme without graphics.
///
/// <b>Prepared off air.</b> Reading a file, scaling it and turning it into the programme's colours
/// is far more than a frame's time. Every graphic in the EDL is prepared on a background task as
/// soon as it arrives - minutes before air reaches it, normally, since an edit cannot be made
/// inside the no edit zone. One that is not ready when air reaches it is left off until it is,
/// and said once; a file that cannot be read is said once and never stops air.
///
/// <b>XML items follow the feed.</b> Their picture is not in the EDL: it is the XML text on air at
/// this moment by the clock - <see cref="LiveXml.At"/> now - and a new file is given its moment when
/// it is read: <see cref="LiveXml.Lead"/> later while live. Each change is prepared a few seconds
/// before its moment; one not ready in time leaves the text before it on, never a blank frame.
///
/// <b>The blend.</b> Each image pixel is kept as its BT.709 limited-range Y, U and V, already
/// multiplied by its alpha, and its alpha. Luma is blended per pixel; chroma per pair, as UYVY
/// carries it, from the two image pixels over that pair weighted by their alpha.
/// </summary>
public sealed class GraphicsCompositor
{
    /// <summary>The most memory the prepared frames of one image may take. A GIF beyond it is refused.</summary>
    public const long MaxPreparedBytes = 768L << 20;

    private readonly Func<IReadOnlyList<GraphicSpan>> _spans;
    private readonly int _width;
    private readonly int _height;
    private readonly int _frameRate;
    private readonly ConcurrentDictionary<Key, Task<Prepared?>> _prepared = new();
    private readonly HashSet<string> _said = new();
    private IReadOnlyList<GraphicSpan>? _seen;
    private byte[]? _scratch;

    // The XML text: its pictures being prepared, and the last one ready with the place it was for.
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<Key, Task<Prepared?>> _live = new();
    private Prepared? _liveReady;
    private XmlPicture? _liveReadyFor;

    /// <summary>How far ahead of air a change of the XML text is got ready.</summary>
    public static readonly TimeSpan LiveLookahead = TimeSpan.FromSeconds(6);

    internal readonly record struct Key(string Path, int Width, int Height);

    /// <summary>One image made ready for air: per frame, premultiplied Y, U, V and alpha at its size on screen.</summary>
    internal sealed class Prepared(int width, int height, Plane[] frames, GraphicImage image)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public Plane[] Frames { get; } = frames;
        public GraphicImage Image { get; } = image;
    }

    internal sealed class Plane(ushort[] y, ushort[] u, ushort[] v, byte[] a)
    {
        public ushort[] Y { get; } = y;
        public ushort[] U { get; } = u;
        public ushort[] V { get; } = v;
        public byte[] A { get; } = a;
    }

    /// <param name="spans">Read every frame: the graphics of the newest EDL revision taken.</param>
    /// <param name="clock">Now, UTC, for the XML text on air now. The system clock unless a test gives one.</param>
    public GraphicsCompositor(Func<IReadOnlyList<GraphicSpan>> spans, int width, int height, int frameRate,
                              Func<DateTime>? clock = null)
    {
        _spans = spans;
        _clock = clock ?? (() => DateTime.UtcNow);
        _width = width;
        _height = height;
        _frameRate = Math.Max(1, frameRate);
    }

    /// <summary>
    /// <paramref name="frame"/> with whatever graphics are showing at <paramref name="at"/> laid
    /// over it: a buffer of this compositor's own, or <paramref name="frame"/> itself when none are.
    /// Null <paramref name="at"/> is a frame with no place in the timeline (black while filling).
    /// </summary>
    public byte[] Apply(byte[] frame, GraphicPosition? at)
    {
        IReadOnlyList<GraphicSpan> spans = _spans();

        if (!ReferenceEquals(spans, _seen))
        {
            _seen = spans;
            PrepareAll(spans);
        }

        if (at is not { } position || spans.Count == 0 || frame.Length < _width * _height * 2) return frame;

        List<GraphicShowing> showing = Graphics.At(spans, position);

        if (showing.Count == 0) return frame;

        byte[]? into = null;

        foreach (GraphicShowing graphic in showing)
        {
            GraphicSpan span = graphic.Span;
            Prepared? prepared;
            int x = span.X, y = span.Y;

            if (span.Live)
            {
                if (Live() is not { } live) continue;
                (prepared, x, y) = live;
            }
            else if (Ready(span) is { } ready) prepared = ready;
            else continue;

            if (into is null)
            {
                _scratch ??= new byte[frame.Length];
                if (_scratch.Length != frame.Length) _scratch = new byte[frame.Length];

                Buffer.BlockCopy(frame, 0, _scratch, 0, frame.Length);
                into = _scratch;
            }

            long ms = graphic.ImageFrame * 1000L / _frameRate;
            Plane plane = prepared.Frames[Math.Min(prepared.Frames.Length - 1, prepared.Image.FrameAt(ms))];
            int opacity = (int)Math.Round(graphic.Opacity * 255);

            Blend(into, _width, _height, plane, prepared.Width, prepared.Height, x, y, opacity);
        }

        return into ?? frame;
    }

    /// <summary>
    /// The XML text's picture and where it goes, now. The next change is started preparing
    /// <see cref="LiveLookahead"/> before its moment; one not ready then leaves the last on, at its
    /// own place. A move alone needs no new picture, so it is followed on its moment.
    /// </summary>
    private (Prepared Picture, int X, int Y)? Live()
    {
        DateTime t = _clock();
        XmlPicture? now = LiveXml.At(t);

        if (now is null)
        {
            // Nothing then: no file read yet, or one with no text. Not the text before.
            _liveReady = null;
            _liveReadyFor = null;
            return null;
        }

        Key? current = Usable(now) ? new Key(now.Path, now.Width, now.Height) : null;
        Key? upcoming = null;

        if (LiveXml.After(t) is { Picture: { } next } change && change.At - t <= LiveLookahead && Usable(next))
            upcoming = new Key(next.Path, next.Width, next.Height);

        // Only what is on now and what comes next is kept in hand.
        foreach (Key old in _live.Keys.Where(k => k != current && k != upcoming).ToList()) _live.Remove(old);

        if (upcoming is { } soon && !_live.ContainsKey(soon)) _live[soon] = Task.Run(() => Prepare(soon));

        if (current is { } key)
        {
            if (!_live.TryGetValue(key, out Task<Prepared?>? task)) _live[key] = task = Task.Run(() => Prepare(key));

            if (task is { IsCompletedSuccessfully: true, Result: { } done })
            {
                _liveReady = done;
                _liveReadyFor = now;
            }
            else if (task is { IsFaulted: true } failed)
            {
                SayLive("missing", LogLevel.Error, now,
                    $"GRAPHICS  the XML text could not be shown on air: {failed.Exception?.GetBaseException().Message} " +
                    "The text before it stays.");
            }
        }

        if (_liveReady is null || _liveReadyFor is null) return null;

        // The picture on air is the newest one: then at the newest place too.
        bool same = _liveReadyFor.Path == now.Path && _liveReadyFor.Width == now.Width && _liveReadyFor.Height == now.Height;
        XmlPicture at = same ? now : _liveReadyFor;

        return (_liveReady, at.X, at.Y);
    }

    private static bool Usable(XmlPicture picture) => picture.Path.Length > 0 && picture.Width > 0 && picture.Height > 0;

    private void SayLive(string what, LogLevel level, XmlPicture picture, string message)
    {
        if (!_said.Add($"{what}|{picture.Path}")) return;

        ActivityLog.Shared.Write(LogSource.LiveEdit, level, message, @event: $"graphics.xml{what}", file: picture.Path);
    }

    /// <summary>Starts preparing every image in the list not already in hand, and lets go of the ones no longer in it.</summary>
    private void PrepareAll(IReadOnlyList<GraphicSpan> spans)
    {
        // Not the XML items': their picture is the live one, prepared as it changes.
        var wanted = spans.Where(s => !s.Live).Select(KeyOf).Where(k => k.Width > 0 && k.Height > 0).ToHashSet();

        foreach (Key key in wanted)
            _prepared.GetOrAdd(key, k => Task.Run(() => Prepare(k)));

        foreach (Key key in _prepared.Keys)
            if (!wanted.Contains(key)) _prepared.TryRemove(key, out _);
    }

    private static Key KeyOf(GraphicSpan span) => new(span.Path, span.Width, span.Height);

    private Prepared? Ready(GraphicSpan span)
    {
        if (!_prepared.TryGetValue(KeyOf(span), out Task<Prepared?>? task))
            return null;

        if (!task.IsCompleted)
        {
            Say(span, "notready", LogLevel.Warn,
                $"GRAPHICS  {Path.GetFileName(span.Path)} was not ready when air reached it - it is left off until it is.");
            return null;
        }

        if (task.IsCompletedSuccessfully && task.Result is { } prepared) return prepared;

        string why = task.Exception?.GetBaseException().Message ?? "it could not be prepared.";
        Say(span, "missing", LogLevel.Error,
            $"GRAPHICS  {Path.GetFileName(span.Path)} cannot be shown on air: {why} Air carries on without it.");

        return null;
    }

    private void Say(GraphicSpan span, string what, LogLevel level, string message)
    {
        if (!_said.Add($"{what}|{span.Path}|{span.Width}x{span.Height}")) return;

        ActivityLog.Shared.Write(LogSource.LiveEdit, level, message, @event: $"graphics.{what}", file: span.Path);
    }

    /// <summary>Reads, scales and converts one image. On a background task.</summary>
    internal static Prepared? Prepare(Key key) => Prepare(key.Path, key.Width, key.Height);

    internal static Prepared Prepare(string path, int width, int height)
    {
        GraphicImage image = GraphicImage.Load(path);

        long bytes = (long)width * height * 7 * image.Frames.Count;

        if (bytes > MaxPreparedBytes)
            throw new InvalidDataException(
                $"at {width}x{height} its {image.Frames.Count} frames would take {bytes >> 20:N0} MB - make it smaller or shorter.");

        var planes = new Plane[image.Frames.Count];

        for (int i = 0; i < planes.Length; i++)
            planes[i] = ToPlane(GraphicImage.Scale(image.Frames[i], image.Width, image.Height, width, height), width, height);

        return new Prepared(width, height, planes, image);
    }

    /// <summary>
    /// Premultiplied BGRA to premultiplied BT.709 limited range. The colour, multiplied by its alpha,
    /// is what premultiplied BGRA already holds, so no division is needed: Y·A = 16·A + the matrix
    /// applied to the premultiplied values.
    /// </summary>
    internal static Plane ToPlane(byte[] bgra, int width, int height)
    {
        int n = width * height;
        var y = new ushort[n];
        var u = new ushort[n];
        var v = new ushort[n];
        var a = new byte[n];

        for (int i = 0; i < n; i++)
        {
            int b = bgra[i * 4], g = bgra[i * 4 + 1], r = bgra[i * 4 + 2], alpha = bgra[i * 4 + 3];

            a[i] = (byte)alpha;
            if (alpha == 0) continue;

            r = Math.Min(r, alpha);
            g = Math.Min(g, alpha);
            b = Math.Min(b, alpha);

            y[i] = (ushort)Math.Clamp(16 * alpha + Luma(r, g, b), 16 * alpha, 235 * alpha);
            u[i] = (ushort)Math.Clamp(128 * alpha + Cb(r, g, b), 16 * alpha, 240 * alpha);
            v[i] = (ushort)Math.Clamp(128 * alpha + Cr(r, g, b), 16 * alpha, 240 * alpha);
        }

        return new Plane(y, u, v, a);
    }

    // BT.709, studio range, ×255 so the result is already in units of value·alpha.
    private static int Luma(int r, int g, int b) => (187 * r + 629 * g + 63 * b) * 255 >> 10;
    private static int Cb(int r, int g, int b) => (-103 * r - 347 * g + 450 * b) * 255 >> 10;
    private static int Cr(int r, int g, int b) => (450 * r - 409 * g - 41 * b) * 255 >> 10;

    /// <summary>
    /// Lays one prepared frame over a UYVY picture at (x, y), clipped to the picture, at
    /// <paramref name="opacity"/> of 255.
    /// </summary>
    internal static unsafe void Blend(byte[] uyvy, int width, int height, Plane plane, int w, int h, int x, int y, int opacity)
    {
        if (opacity <= 0) return;

        opacity = Math.Min(255, opacity);

        int top = Math.Max(0, y), bottom = Math.Min(height, y + h);
        int left = Math.Max(0, x) & ~1, right = Math.Min(width, x + w);

        if (top >= bottom || left >= right) return;

        fixed (byte* frame = uyvy)
        fixed (ushort* py = plane.Y, pu = plane.U, pv = plane.V)
        fixed (byte* pa = plane.A)
        {
            for (int sy = top; sy < bottom; sy++)
            {
                int iy = sy - y;
                byte* row = frame + (long)sy * width * 2;
                int imageRow = iy * w;

                for (int sx = left; sx < right; sx += 2)
                {
                    int i0 = sx - x, i1 = i0 + 1;
                    bool in0 = i0 >= 0 && i0 < w, in1 = sx + 1 < width && i1 >= 0 && i1 < w;

                    int a0 = in0 ? pa[imageRow + i0] : 0;
                    int a1 = in1 ? pa[imageRow + i1] : 0;

                    if ((a0 | a1) == 0) continue;

                    byte* pair = row + sx * 2;

                    int ya0 = in0 ? py[imageRow + i0] : 0, ya1 = in1 ? py[imageRow + i1] : 0;
                    int ua = (in0 ? pu[imageRow + i0] : 0) + (in1 ? pu[imageRow + i1] : 0);
                    int va = (in0 ? pv[imageRow + i0] : 0) + (in1 ? pv[imageRow + i1] : 0);

                    if (opacity < 255)
                    {
                        a0 = a0 * opacity / 255;
                        a1 = a1 * opacity / 255;
                        ya0 = ya0 * opacity / 255;
                        ya1 = ya1 * opacity / 255;
                        ua = ua * opacity / 255;
                        va = va * opacity / 255;
                    }

                    // Luma per pixel: under·(1 − α) + image·α, the image already times α.
                    if (a0 > 0) pair[1] = (byte)((pair[1] * (255 - a0) + ya0 + 127) / 255);
                    if (a1 > 0) pair[3] = (byte)((pair[3] * (255 - a1) + ya1 + 127) / 255);

                    // Chroma for the pair, from both its pixels: their alpha together, out of 510.
                    int sum = a0 + a1;
                    pair[0] = (byte)((pair[0] * (510 - sum) + ua + 255) / 510);
                    pair[2] = (byte)((pair[2] * (510 - sum) + va + 255) / 510);
                }
            }
        }
    }
}
