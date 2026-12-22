using System.Reflection;
using System.Text;

namespace NpcAppearanceManager.Core.Text;

/// <summary>
/// Every text NAM shows, from "NAM text.nam" (in the NAM project folder): each page starts with "=== PAGE ===", each part of
/// it with "[Section]", each text with "# What it is" and then the text as it shows on screen. "NAM text keys.txt" says which
/// key each of those has, and its spot's color. {name} is where NAM fills in a value; <teal>words</teal> gives words a color (<see cref="ColorText"/>). Both are built in; while the project's text file is there
/// (the Dev copy of NAM), its texts are used instead and an edit shows as soon as it's saved.
/// </summary>
public static partial class NamText
{
    public const string FileName = "NAM text.nam";
    public const string KeysName = "NAM text keys.txt";

    private static readonly object Lock = new();
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> SpotColors = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Dictionary<string, string>> Keys = ParseKeys(ReadBuiltIn(KeysName), SpotColors);
    private static readonly Dictionary<string, string> BuiltIn = Pair(ReadBuiltIn(FileName), log: false);
    private static Dictionary<string, string> _texts = BuiltIn;
    private static FileSystemWatcher? _watcher;
    private static Timer? _reload;

    /// <summary>The project's text file this copy of NAM reads (null: none, NAM's own texts are used).</summary>
    public static string? YourFile { get; private set; }

    /// <summary>Raised (on a background thread) after an edit to <see cref="YourFile"/> was read.</summary>
    public static event Action? Changed;

    static NamText()
    {
        YourFile = FindFile(AppContext.BaseDirectory);
        if (YourFile == null) return;
        Load();
        try
        {
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(YourFile)!, FileName) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            FileSystemEventHandler soon = (_, _) => _reload?.Change(150, Timeout.Infinite); // editors write a file in steps
            _watcher.Changed += soon;
            _watcher.Created += soon;
            _watcher.Renamed += (_, _) => _reload?.Change(150, Timeout.Infinite);
            _reload = new Timer(_ =>
            {
                var before = _texts;
                Load();
                if (_texts.Any(t => before.GetValueOrDefault(t.Key) != t.Value)) Changed?.Invoke();
            });
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception failure) { Logging.NamLog.Failed(failure); }
    }

    /// <summary>The text with this key ("Page / name").</summary>
    public static string Get(string key)
    {
        lock (Lock)
        {
            if (_texts.TryGetValue(key, out var text))
            {
#if DEBUG
                Traced(key, text, null);
#endif
                return text;
            }
            if (Warned.Add(key)) Logging.NamLog.Write($"NAM text: no text \"{key}\" in {KeysName}");
            return key;
        }
    }

    /// <summary>The text with this key, its {values} filled in.</summary>
    public static string Get(string key, params (string Name, object? Value)[] values)
    {
        // In one pass, so a value with braces in it (a mod's name) is left as it is.
        var text = Get(key);
        var filled = new StringBuilder(text.Length + 32);
        var at = 0;
        while (text.IndexOf('{', at) is var open and >= 0 && text.IndexOf('}', open) is var close and >= 0)
        {
            filled.Append(text, at, open - at);
            var name = text.AsSpan(open + 1, close - open - 1);
            var found = false;
            foreach (var (n, value) in values)
                if (name.SequenceEqual(n)) { filled.Append(Convert.ToString(value, System.Globalization.CultureInfo.CurrentCulture)); found = true; break; }
            if (!found) filled.Append(text, open, close - open + 1);
            at = close + 1;
        }
        var shown = filled.Append(text, at, text.Length - at).ToString();
#if DEBUG
        Traced(key, shown, values);
#endif
        return shown;
    }

    private static void Load()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var texts = Pair(File.ReadAllText(YourFile!, Encoding.UTF8), log: true);
                lock (Lock) _texts = texts;
                return;
            }
            catch (IOException failure) { if (attempt == 4) Logging.NamLog.Failed(failure); else Thread.Sleep(100); } // still being written
            catch (Exception failure) { Logging.NamLog.Failed(failure); return; }
        }
    }

    /// <summary>A text file's texts by key. One whose line saying what it is was removed too isn't shown, and NAM.log says which.</summary>
    private static Dictionary<string, string> Pair(string file, bool log)
    {
        var texts = ParseTexts(file, Keys);
        if (log && texts.Count == 0) return _texts; // an editor empties the file for a moment while it saves
#if DEBUG
        if (log)
            lock (Lock)
            {
                foreach (var (key, text) in Unwritten) texts[key] = text;
                _raw = new(texts, StringComparer.Ordinal);
            }
#endif
        foreach (var key in Keys.Values.SelectMany(s => s.Values))
        {
            if (texts.TryGetValue(key, out var text)) texts[key] = ColorText.ForSpot(text, SpotColors.GetValueOrDefault(key));
            else
            {
                texts[key] = "";
                if (!log) continue;
                lock (Lock)
                    if (Warned.Add("missing " + key)) Logging.NamLog.Write($"NAM text: {FileName} has no \"{key}\"; nothing is shown for it");
            }
        }
        return texts;
    }

    /// <summary>
    /// The texts by key: each is the lines after its "# What it is" line. Only pages, sections and "#" lines NAM knows
    /// count as such, so anything else you write is part of your text.
    /// </summary>
    public static Dictionary<string, string> ParseTexts(string file, Dictionary<string, Dictionary<string, string>> keys)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var pages = keys.Keys.Select(k => k[..k.IndexOf(" · ", StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        var page = "";
        Dictionary<string, string>? section = null;
        string? key = null;
        var lines = new List<string>();
        void End()
        {
            // The blank lines around a text aren't part of it; the ones inside it are.
            while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            while (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
            if (key != null) texts[key] = string.Join("\n", lines);
            key = null;
            lines.Clear();
        }
        foreach (var raw in file.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.StartsWith("===") && trimmed.Trim('=', ' ') is var title && pages.Contains(title)) { End(); (page, section) = (title, null); }
            else if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && keys.TryGetValue(page + " · " + trimmed[1..^1].Trim(), out var found)) { End(); section = found; }
            else if (trimmed.StartsWith('#') && section != null && section.TryGetValue(trimmed[1..].Trim(), out var known)) { End(); key = known; }
            else lines.Add(line);
        }
        End();
        return texts;
    }

    /// <summary>Each section's ("PAGE · Section") texts: what it is, and its key ("| gray" after it: the color of its spot on screen).</summary>
    public static Dictionary<string, Dictionary<string, string>> ParseKeys(string file, Dictionary<string, string>? spotColors = null)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        Dictionary<string, string>? section = null;
        foreach (var raw in file.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) sections[line[1..^1].Trim()] = section = new(StringComparer.Ordinal);
            else if (section != null && line.IndexOf(" => ", StringComparison.Ordinal) is > 0 and var at)
            {
                var key = line[(at + 4)..];
                if (key.LastIndexOf(" | ", StringComparison.Ordinal) is > 0 and var bar)
                {
                    spotColors?.TryAdd(key[..bar], key[(bar + 3)..]);
                    key = key[..bar];
                }
                section.Add(line[..at], key);
            }
        }
        return sections;
    }

    /// <summary>The file next to NAM's project: from where NAM runs, up through its folders.</summary>
    private static string? FindFile(string from)
    {
        for (var dir = new DirectoryInfo(from); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, FileName))) return Path.Combine(dir.FullName, FileName);
        return null;
    }

    private static string ReadBuiltIn(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream == null) return "";
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
