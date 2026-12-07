using System.IO;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;

namespace Emerald.Core;

/// <summary>
/// The words of an XML file dropped in Live Edit's XML hot folder, as they go on the screen.
///
/// Read safely: no DTD and no external entities, so a file can neither reach out to another file
/// or the network nor blow up in memory - it is text from outside, dropped by another system.
/// </summary>
public static class XmlFeed
{
    /// <summary>Longest file read, so a wrong file dropped in the folder cannot take the memory.</summary>
    public const int MaxBytes = 4 << 20;

    /// <summary>Longest text put on the screen.</summary>
    public const int MaxChars = 4000;

    /// <summary>
    /// The text in <paramref name="xml"/>, one line for each element that has some, in the order
    /// they are in the file.
    /// </summary>
    /// <param name="select">
    /// Which of it: empty for all of it; an element's name (any case) for every element of that
    /// name; or an XPath starting with <c>/</c> for exactly those nodes.
    /// </param>
    /// <exception cref="XmlException">Not well-formed XML, or the XPath is not one.</exception>
    public static string Read(string xml, string? select = null)
    {
        using var reader = XmlReader.Create(new StringReader(xml), Settings());
        return Read(reader, select);
    }

    /// <summary>
    /// The text of a file's bytes, as <see cref="Read(string, string?)"/>. From the bytes, so the
    /// encoding the file declares (UTF-8, UTF-16, ISO-8859-1...) is the one it is read in.
    /// </summary>
    public static string Read(byte[] file, string? select = null)
    {
        using var reader = XmlReader.Create(new MemoryStream(file, writable: false), Settings());
        return Read(reader, select);
    }

    private static XmlReaderSettings Settings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxBytes,
    };

    private static string Read(XmlReader reader, string? select)
    {
        XDocument doc = XDocument.Load(reader, LoadOptions.None);

        string want = (select ?? "").Trim();
        IEnumerable<string> lines;

        if (want.Length == 0)
        {
            lines = doc.DescendantNodes().OfType<XText>().Select(t => t.Value);
        }
        else if (want.StartsWith('/'))
        {
            object found;

            try { found = doc.XPathEvaluate(want); }
            catch (XPathException ex) { throw new XmlException($"\"{want}\" is not an XPath: {ex.Message}", ex); }

            lines = found switch
            {
                IEnumerable<object> nodes => nodes.Select(n => n switch
                {
                    XElement e => e.Value,
                    XAttribute a => a.Value,
                    XText t => t.Value,
                    _ => n.ToString() ?? "",
                }),
                bool or double or string => [Convert.ToString(found, System.Globalization.CultureInfo.InvariantCulture) ?? ""],
                _ => [],
            };
        }
        else
        {
            lines = doc.Descendants()
                .Where(e => string.Equals(e.Name.LocalName, want, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Value);
        }

        string text = string.Join("\n", lines
            .SelectMany(l => l.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0));

        return text.Length > MaxChars ? text[..MaxChars] : text;
    }

    /// <summary>
    /// A file name as typed, made into the one name the hot folder takes: no folder part, and
    /// ending in .xml. False when nothing usable was typed.
    /// </summary>
    public static bool TryFileName(string? typed, out string name)
    {
        name = Path.GetFileName((typed ?? "").Trim());

        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;

        if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) name += ".xml";

        return name.Length > 4;
    }

    /// <summary>Whether a file is the hot folder's file: that name exactly (any case), and nothing else.</summary>
    public static bool IsTheFile(string path, string fileName) =>
        string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The XML text as air shows it now: a picture of the words, and where it goes.
/// </summary>
/// <param name="Path">The PNG of the text, drawn at its own size.</param>
/// <param name="Text">The words, for the log and the screens.</param>
public sealed record XmlPicture(string Path, int X, int Y, int Width, int Height, string Text);

/// <summary>One change of the XML text: on air from <see cref="At"/> (UTC), <see cref="Picture"/> is what shows (null: nothing).</summary>
public sealed record XmlChange(DateTime At, XmlPicture? Picture);

/// <summary>
/// The XML hot folder's text, as it has changed: every new file read, and every change of its
/// place or look, each with the moment (UTC, by the clock) it goes on air. Set by Live Edit; read by
/// the transmitter on every frame an XML item is on air.
///
/// <b>On air a set time after it is ready.</b> While something is live, a change goes on air
/// <see cref="Lead"/> after it is made - a point inside Live Edit's 10 second no edit zone, so it is
/// on the timeline ahead of air before air takes it, and on air at that second, not a programme
/// delay later. With nothing live it is the text at once. Timed by the clock, as air is played out
/// by it, so the second it goes on air is the second it was given.
/// </summary>
public static class LiveXml
{
    /// <summary>How long after a change is made, while live, it goes on air.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromSeconds(5);

    /// <summary>How long changes are kept: more than any day's work.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(30);

    /// <summary>The most changes kept, so a feed changing many times a second cannot grow without end.</summary>
    public const int MaxChanges = 50_000;

    private static readonly object Gate = new();
    private static XmlChange[] _history = [];

    /// <summary>The newest text - what is on air now, or will be within <see cref="Lead"/>; null for nothing.</summary>
    public static XmlPicture? Picture
    {
        get
        {
            XmlChange[] history = Volatile.Read(ref _history);
            return history.Length == 0 ? null : history[^1].Picture;
        }
        set => Set(value, OnAirFrom(DateTime.UtcNow));
    }

    /// <summary>When a change made at <paramref name="now"/> goes on air: <see cref="Lead"/> later while live, at once otherwise.</summary>
    public static DateTime OnAirFrom(DateTime now) =>
        LiveAir.Shared.State is LiveAirState.Off or LiveAirState.Failed ? now : now + Lead;

    /// <summary>Every change kept, oldest first.</summary>
    public static IReadOnlyList<XmlChange> History => Volatile.Read(ref _history);

    /// <summary>
    /// Records a change that goes on air at <paramref name="at"/> (UTC). Never before the last one:
    /// a change made while live and then one made after air stopped keep their order.
    /// </summary>
    public static void Set(XmlPicture? picture, DateTime at)
    {
        lock (Gate)
        {
            XmlChange[] old = _history;

            if (old.Length > 0 && old[^1].Picture == picture) return;
            if (old.Length > 0 && at < old[^1].At) at = old[^1].At;

            // Whatever is older than the time kept goes - except the last of it, which is what
            // shows until the first change kept.
            DateTime before = at - KeepFor;
            int from = 0;
            while (from < old.Length - 1 && old[from + 1].At <= before) from++;
            from = Math.Max(from, old.Length + 1 - MaxChanges);

            var history = new XmlChange[old.Length - from + 1];
            Array.Copy(old, from, history, 0, old.Length - from);
            history[^1] = new XmlChange(at, picture);

            Volatile.Write(ref _history, history);
        }

        Changed?.Invoke();
    }

    /// <summary>The text on air at <paramref name="time"/> (UTC): the newest change on air by then. Null before any.</summary>
    public static XmlPicture? At(DateTime time) => ChangeAt(time)?.Picture;

    /// <summary>The newest change on air by <paramref name="time"/>; null when there was none yet.</summary>
    public static XmlChange? ChangeAt(DateTime time)
    {
        XmlChange[] history = Volatile.Read(ref _history);

        int lo = 0, hi = history.Length - 1, found = -1;

        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (history[mid].At <= time) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        return found < 0 ? null : history[found];
    }

    /// <summary>The first change after <paramref name="time"/>, for getting it ready before air reaches it.</summary>
    public static XmlChange? After(DateTime time)
    {
        XmlChange[] history = Volatile.Read(ref _history);

        int lo = 0, hi = history.Length - 1, found = -1;

        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (history[mid].At > time) { found = mid; hi = mid - 1; }
            else lo = mid + 1;
        }

        return found < 0 ? null : history[found];
    }

    /// <summary>Forgets every change. For tests.</summary>
    public static void Clear()
    {
        lock (Gate) Volatile.Write(ref _history, []);
        Changed?.Invoke();
    }

    /// <summary>Raised on the thread that made the change.</summary>
    public static event Action? Changed;
}
