using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Emerald.Video;

/// <summary>
/// A PNG or GIF read whole: every frame as premultiplied BGRA at the image's own size, with how
/// long each is shown. A PNG is one frame; a GIF is all of its frames, already put together the
/// way a browser shows them, so frame N is the whole picture at that moment and not just the part
/// of it the file changed.
///
/// Read with WPF's decoders, which need no thread of their own: the bitmaps are frozen and only
/// their bytes are kept, so the result can be used from any thread.
/// </summary>
public sealed class GraphicImage
{
    /// <summary>How long a GIF frame is shown when the file says 0 or 1 hundredths: what browsers do.</summary>
    public const int DefaultDelayMs = 100;

    public int Width { get; }
    public int Height { get; }

    /// <summary>Premultiplied BGRA, Width x Height, row after row with no padding.</summary>
    public IReadOnlyList<byte[]> Frames { get; }

    /// <summary>How long each frame is shown, in milliseconds.</summary>
    public IReadOnlyList<int> DelaysMs { get; }

    public bool Animated => Frames.Count > 1;

    /// <summary>One run of all the frames, in milliseconds.</summary>
    public int LoopMs { get; }

    private readonly int[] _startsMs;

    public GraphicImage(int width, int height, IReadOnlyList<byte[]> frames, IReadOnlyList<int> delaysMs)
    {
        Width = width;
        Height = height;
        Frames = frames;
        DelaysMs = delaysMs;

        _startsMs = new int[frames.Count];
        int at = 0;

        for (int i = 0; i < frames.Count; i++)
        {
            _startsMs[i] = at;
            at += Math.Max(1, i < delaysMs.Count ? delaysMs[i] : DefaultDelayMs);
        }

        LoopMs = Math.Max(1, at);
    }

    /// <summary>The frame showing <paramref name="ms"/> after the image came up, looping.</summary>
    public int FrameAt(long ms)
    {
        if (Frames.Count <= 1) return 0;

        long t = ((ms % LoopMs) + LoopMs) % LoopMs;
        int i = Array.BinarySearch(_startsMs, (int)t);

        return i >= 0 ? i : Math.Max(0, ~i - 1);
    }

    /// <summary>Reads <paramref name="path"/>. Throws when it is not a picture WPF can read.</summary>
    public static GraphicImage Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        if (decoder.Frames.Count == 0) throw new InvalidDataException($"{Path.GetFileName(path)} has no picture in it.");

        return decoder is GifBitmapDecoder && decoder.Frames.Count > 1 ? Gif(decoder) : Still(decoder.Frames[0]);
    }

    private static GraphicImage Still(BitmapSource frame)
    {
        (byte[] pixels, int w, int h) = Pixels(frame);

        return new GraphicImage(w, h, [pixels], [0]);
    }

    /// <summary>Premultiplied BGRA bytes of a bitmap, at its own pixel size.</summary>
    private static (byte[] Pixels, int Width, int Height) Pixels(BitmapSource source)
    {
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var pixels = new byte[w * h * 4];

        bgra.CopyPixels(pixels, w * 4, 0);

        return (pixels, w, h);
    }

    /// <summary>
    /// A GIF's frames put together on its canvas. Each frame of the file is only the rectangle that
    /// changed, laid over what was there; after it is shown it is left, cleared, or undone,
    /// as its disposal says.
    /// </summary>
    private static GraphicImage Gif(BitmapDecoder decoder)
    {
        int width = Query<ushort>(decoder.Metadata as BitmapMetadata, "/logscrdesc/Width") is { } w and > 0
            ? w : decoder.Frames[0].PixelWidth;
        int height = Query<ushort>(decoder.Metadata as BitmapMetadata, "/logscrdesc/Height") is { } h and > 0
            ? h : decoder.Frames[0].PixelHeight;

        var canvas = new byte[width * height * 4];
        var frames = new List<byte[]>();
        var delays = new List<int>();

        foreach (BitmapFrame frame in decoder.Frames)
        {
            var meta = frame.Metadata as BitmapMetadata;
            int left = Query<ushort>(meta, "/imgdesc/Left") ?? 0;
            int top = Query<ushort>(meta, "/imgdesc/Top") ?? 0;
            int delay = (Query<ushort>(meta, "/grctlext/Delay") ?? 0) * 10;
            int disposal = Query<byte>(meta, "/grctlext/Disposal") ?? 0;

            byte[]? before = disposal == 3 ? (byte[])canvas.Clone() : null;

            (byte[] part, int pw, int ph) = Pixels(frame);
            Over(canvas, width, height, part, pw, ph, left, top);

            frames.Add((byte[])canvas.Clone());
            delays.Add(delay <= 10 ? DefaultDelayMs : delay);

            if (disposal == 2) Clear(canvas, width, height, left, top, pw, ph);
            else if (before is not null) canvas = before;
        }

        return new GraphicImage(width, height, frames, delays);
    }

    private static T? Query<T>(BitmapMetadata? meta, string query) where T : struct
    {
        try { return meta?.GetQuery(query) is T value ? value : null; }
        catch { return null; }
    }

    /// <summary>Premultiplied <paramref name="part"/> laid over <paramref name="canvas"/> at (x, y), clipped.</summary>
    private static void Over(byte[] canvas, int cw, int ch, byte[] part, int pw, int ph, int x, int y)
    {
        for (int row = 0; row < ph; row++)
        {
            int cy = y + row;
            if (cy < 0 || cy >= ch) continue;

            for (int col = 0; col < pw; col++)
            {
                int cx = x + col;
                if (cx < 0 || cx >= cw) continue;

                int s = (row * pw + col) * 4, d = (cy * cw + cx) * 4;
                int a = part[s + 3];

                if (a == 255)
                {
                    Buffer.BlockCopy(part, s, canvas, d, 4);
                }
                else if (a > 0)
                {
                    int keep = 255 - a;
                    for (int c = 0; c < 4; c++) canvas[d + c] = (byte)(part[s + c] + canvas[d + c] * keep / 255);
                }
            }
        }
    }

    private static void Clear(byte[] canvas, int cw, int ch, int x, int y, int w, int h)
    {
        for (int cy = Math.Max(0, y); cy < Math.Min(ch, y + h); cy++)
        {
            int from = Math.Max(0, x), to = Math.Min(cw, x + w);
            if (to > from) Array.Clear(canvas, (cy * cw + from) * 4, (to - from) * 4);
        }
    }

    /// <summary>
    /// Premultiplied BGRA scaled to <paramref name="dw"/> x <paramref name="dh"/>: halved by
    /// averaging while it is more than twice too big, so a large picture made small does not
    /// shimmer, then bilinear the rest of the way.
    /// </summary>
    public static byte[] Scale(byte[] src, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return src;

        while (sw >= dw * 2 && sh >= dh * 2 && sw > 1 && sh > 1)
            (src, sw, sh) = Halve(src, sw, sh);

        if (sw == dw && sh == dh) return src;

        var dst = new byte[dw * dh * 4];
        double fx = (double)sw / dw, fy = (double)sh / dh;

        for (int y = 0; y < dh; y++)
        {
            double sy = Math.Max(0, (y + 0.5) * fy - 0.5);
            int y0 = Math.Min(sh - 1, (int)sy), y1 = Math.Min(sh - 1, y0 + 1);
            int wy = (int)((sy - y0) * 256);

            for (int x = 0; x < dw; x++)
            {
                double sx = Math.Max(0, (x + 0.5) * fx - 0.5);
                int x0 = Math.Min(sw - 1, (int)sx), x1 = Math.Min(sw - 1, x0 + 1);
                int wx = (int)((sx - x0) * 256);

                int p00 = (y0 * sw + x0) * 4, p01 = (y0 * sw + x1) * 4, p10 = (y1 * sw + x0) * 4, p11 = (y1 * sw + x1) * 4;
                int d = (y * dw + x) * 4;

                for (int c = 0; c < 4; c++)
                {
                    int top = src[p00 + c] * (256 - wx) + src[p01 + c] * wx;
                    int bottom = src[p10 + c] * (256 - wx) + src[p11 + c] * wx;
                    dst[d + c] = (byte)((top * (256 - wy) + bottom * wy + (1 << 15)) >> 16);
                }
            }
        }

        return dst;
    }

    private static (byte[], int, int) Halve(byte[] src, int sw, int sh)
    {
        int w = sw / 2, h = sh / 2;
        var dst = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int a = ((2 * y) * sw + 2 * x) * 4, b = a + sw * 4, d = (y * w + x) * 4;

                for (int c = 0; c < 4; c++)
                    dst[d + c] = (byte)((src[a + c] + src[a + 4 + c] + src[b + c] + src[b + 4 + c] + 2) >> 2);
            }

        return (dst, w, h);
    }
}
