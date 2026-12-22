#if DEBUG
using System.Text;
using System.Text.RegularExpressions;

namespace NpcAppearanceManager.Core.Text;

/// <summary>Editing the texts from inside NAM. Only in the Dev copy: a release build has none of this.</summary>
public static partial class NamText
{
    /// <summary>A text: its place in the file, what it is, and the color of its spot on screen (null: white, or one that changes).</summary>
    public sealed record Entry(string Key, string Page, string Section, string Label, string? SpotColor);

    /// <summary>A text that was read, as it's shown.</summary>
    public readonly record struct Use(string Key, string Shown);

    [ThreadStatic] private static List<Use>? _trace;
    private static Dictionary<string, string> _raw = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, HashSet<string>> SeenParts = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Unwritten = new(StringComparer.Ordinal);
    private static readonly object WriteLock = new();
    private static Timer? _write;

    public static IReadOnlyList<Entry> Entries => LazyEntries.Value;

    // Read when they're first needed: the texts themselves (the other half of this class) must be there already.
    private static readonly Lazy<IReadOnlyList<Entry>> LazyEntries = new(() => [.. Keys.SelectMany(s =>
    {
        var cut = s.Key.IndexOf(" · ", StringComparison.Ordinal);
        return s.Value.Select(t => new Entry(t.Value, s.Key[..cut], s.Key[(cut + 3)..], t.Key, SpotColors.GetValueOrDefault(t.Value)));
    })]);

    private static readonly Lazy<Dictionary<string, Entry>> LazyByKey = new(() => Entries.ToDictionary(e => e.Key, StringComparer.Ordinal));

    public static Entry EntryOf(string key) => LazyByKey.Value[key];

    /// <summary>The texts <paramref name="read"/> asks for.</summary>
    public static List<Use> Trace(Action read)
    {
        var before = _trace;
        var uses = _trace = [];
        try { read(); }
        finally { _trace = before; }
        return uses;
    }

    private static void Traced(string key, string shown, (string Name, object? Value)[]? values)
    {
        if (_trace == null) return;
        _trace.Add(new(key, shown));
        if (values == null) return;
        lock (Lock)
        {
            if (!SeenParts.TryGetValue(key, out var parts)) SeenParts[key] = parts = [];
            foreach (var (name, _) in values) parts.Add(name);
        }
    }

    /// <summary>The text as it's written in the file, color tags and {values} included.</summary>
    public static string Raw(string key)
    {
        lock (Lock) return _raw.GetValueOrDefault(key) ?? BuiltInRaw.Value.GetValueOrDefault(key, "");
    }

    /// <summary>The names of the values NAM fills in for this text.</summary>
    public static IReadOnlyList<string> Parts(string key)
    {
        lock (Lock)
            return [.. PartName().Matches(BuiltInRaw.Value.GetValueOrDefault(key, "") + _raw.GetValueOrDefault(key, "")).Select(m => m.Groups[1].Value)
                .Concat(SeenParts.GetValueOrDefault(key) ?? []).Distinct()];
    }

    private static readonly Lazy<Dictionary<string, string>> BuiltInRaw = new(() => ParseTexts(ReadBuiltIn(FileName), Keys));

    [GeneratedRegex(@"\{([^{}\n]+)\}")]
    private static partial Regex PartName();

    /// <summary>The texts that read like this once their values are filled in, the closest first.</summary>
    public static List<string> Like(string shown)
    {
        Dictionary<string, string> texts;
        lock (Lock) texts = _texts;
        return [.. texts.Select(t => (t.Key, t.Value, Words: PartName().Replace(t.Value, "").Count(char.IsLetter))).Where(t => t.Words >= 4)
            .OrderByDescending(t => t.Words)
            .Where(t => Regex.IsMatch(shown, "^" + string.Join(".+?", PartName().Split(t.Value).Where((_, i) => i % 2 == 0).Select(Regex.Escape)) + "$", RegexOptions.Singleline))
            .Select(t => t.Key)];
    }

    /// <summary>Changes a text: on screen now, in <see cref="YourFile"/> a moment later.</summary>
    public static void Edit(string key, string text)
    {
        lock (Lock)
        {
            _raw = new(_raw, StringComparer.Ordinal) { [key] = text };
            _texts = new(_texts, StringComparer.Ordinal) { [key] = ColorText.ForSpot(text, SpotColors.GetValueOrDefault(key)) };
            Unwritten[key] = text;
        }
        (_write ??= new Timer(_ => WriteEdits())).Change(400, Timeout.Infinite);
        Changed?.Invoke();
    }

    /// <summary>Puts the edits that aren't in the file yet in it.</summary>
    public static void WriteEdits()
    {
        lock (WriteLock)
        {
            KeyValuePair<string, string>[] edits;
            lock (Lock) edits = [.. Unwritten];
            if (edits.Length == 0 || YourFile == null) return;
            try
            {
                var bytes = File.ReadAllBytes(YourFile);
                var bom = bytes is [0xEF, 0xBB, 0xBF, ..];
                var file = Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
                foreach (var (key, text) in edits) file = Put(file, LazyByKey.Value[key], text, Keys);
                // The new file takes the old one's place in one step: it's never half written.
                var next = YourFile + ".new";
                File.WriteAllText(next, file, new UTF8Encoding(bom));
                File.Move(next, YourFile, overwrite: true);
                lock (Lock)
                    foreach (var (key, text) in edits)
                        if (Unwritten.GetValueOrDefault(key) == text) Unwritten.Remove(key);
            }
            catch (Exception failure)
            {
                Logging.NamLog.Failed(failure);
                _write?.Change(2000, Timeout.Infinite); // the file is in use: again in a moment
            }
        }
    }

    /// <summary>The file with this text under its "# What it is" line (put back if that line was deleted); the rest stays as it is.</summary>
    public static string Put(string file, Entry entry, string text, Dictionary<string, Dictionary<string, string>> keys)
    {
        var lineEnd = file.Contains("\r\n") ? "\r\n" : "\n";
        var lines = file.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var pages = keys.Keys.Select(k => k[..k.IndexOf(" · ", StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        var place = entry.Page + " · " + entry.Section;
        string page = "", section = "";
        int label = -1, end = -1, sectionEnd = -1;
        var endsSection = true;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            var isPage = line.StartsWith("===") && pages.Contains(line.Trim('=', ' '));
            var isSection = !isPage && line.StartsWith('[') && line.EndsWith(']') && keys.ContainsKey(page + " · " + line[1..^1].Trim());
            var isLabel = line.StartsWith('#') && keys.TryGetValue(section, out var labels) && labels.ContainsKey(line[1..].Trim());
            if (!isPage && !isSection && !isLabel) continue;
            if (label >= 0 && end < 0) (end, endsSection) = (i, !isLabel);
            if (!isLabel && section == place && sectionEnd < 0) sectionEnd = i;
            if (isPage) (page, section) = (line.Trim('=', ' '), "");
            else if (isSection) section = page + " · " + line[1..^1].Trim();
            else if (label < 0 && section == place && line[1..].Trim() == entry.Label) label = i;
        }
        // A line of the text that looks like one of the file's own lines would end the text there: an invisible sign keeps it a part of it.
        var own = text.Split('\n').Select(l => l.Trim() is var t && t.Length > 0 && (t[0] == '#' || t[0] == '[' || t.StartsWith("===")) ? "\u200B" + l : l).ToList();
        if (string.IsNullOrWhiteSpace(text)) own = [];
        if (label >= 0)
        {
            var last = end < 0;
            if (last) end = lines.Count;
            own.AddRange(Enumerable.Repeat("", last ? 1 : endsSection ? 2 : 1));
            lines.RemoveRange(label + 1, end - label - 1);
            lines.InsertRange(label + 1, own);
        }
        else
        {
            own.Insert(0, "# " + entry.Label);
            own.AddRange(["", ""]);
            if (section == place && sectionEnd < 0) sectionEnd = lines.Count;
            if (sectionEnd < 0)
            {
                own.InsertRange(0, ["", "==================== " + entry.Page + " ====================", "", "[" + entry.Section + "]", ""]);
                sectionEnd = lines.Count;
            }
            lines.InsertRange(sectionEnd, own);
        }
        return string.Join(lineEnd, lines);
    }
}
#endif
