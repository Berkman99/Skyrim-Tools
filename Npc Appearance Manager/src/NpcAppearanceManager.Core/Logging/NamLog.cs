using System.Text;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.Core.Logging;

/// <summary>
/// NAM.log in NAM's saved-files folder: the one log for NAM and its game part, which adds to the same file each time
/// Skyrim starts. Until NAM has opened it, lines wait in memory (or go in the folder if NAM closes first).
/// </summary>
public static class NamLog
{
    public const string FileName = "NAM.log";

    // Past MaxSize (1.5 MB) the oldest runs go, whole, down to KeepSize, whenever NAM or the game writes to it: the log
    // stays the size of other SKSE logs, and the newest runs are complete.
    internal const long MaxSize = 1_500_000;
    private const int KeepSize = 700_000;

    /// <summary>How every run (NAM, a Save, a game start) begins: trimming cuts only before one of these.</summary>
    public const string RunMark = "==== ";

    private static readonly object Lock = new();
    private static readonly List<string> Waiting = [];
    private static string? _file;

    /// <summary>NAM.log in this folder; lines written so far go in.</summary>
    public static void UseFolder(string folder)
    {
        lock (Lock)
        {
            var file = Path.Combine(folder, FileName);
            if (file.Equals(_file, StringComparison.OrdinalIgnoreCase)) return;
            _file = file;
            try
            {
                Directory.CreateDirectory(folder);
                Trim(file);
            }
            catch { }
            Append(Waiting);
            Waiting.Clear();
        }
    }

    /// <summary>Lines wait again, until <see cref="UseFolder"/> (while NAM.log is moved). False: they already did.</summary>
    internal static bool Hold()
    {
        lock (Lock)
        {
            var open = _file != null;
            _file = null;
            return open;
        }
    }

    /// <summary>For tests: as before a folder is known (lines wait).</summary>
    internal static void ForgetFolder()
    {
        lock (Lock) _file = null;
    }

    public static void Write(string line)
    {
        var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [NAM] {Core.Text.ColorText.Plain(line)}";
        lock (Lock)
        {
            if (_file == null) Waiting.Add(text);
            else Append([text]);
        }
    }

    /// <summary>
    /// Something that failed and that NAM carries on without (a file in use, a broken plugin, say): where in NAM, and the
    /// error with the file it names. Each different one is written once.
    /// </summary>
    public static void Failed(Exception error, string? detail = null,
        [System.Runtime.CompilerServices.CallerMemberName] string member = "",
        [System.Runtime.CompilerServices.CallerFilePath] string file = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var where = $"{Path.GetFileNameWithoutExtension(file)}.{member} line {line}";
        Repeated("Failed " + where, $"Failed in {where}{(detail == null ? "" : $" ({detail})")}: {error.GetType().Name}: {error.Message}");
    }

    /// <summary>All of NAM.log (with lines not written yet).</summary>
    public static string Text()
    {
        lock (Lock)
        {
            var text = new StringBuilder();
            if (_file != null)
                try
                {
                    using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    text.Append(reader.ReadToEnd());
                }
                catch (IOException) { } // expected: no NAM.log yet
                catch (UnauthorizedAccessException) { } // expected: NAM.log can't be read; what's waiting still counts
            foreach (var line in Waiting) text.Append(line).Append('\n');
            return text.ToString();
        }
    }

    /// <summary>Whether NAM.log has this text (lines not written yet count too).</summary>
    public static bool Contains(string text)
    {
        lock (Lock)
        {
            if (Waiting.Any(l => l.Contains(text, StringComparison.Ordinal))) return true;
            if (_file == null) return false;
            try
            {
                using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Contains(text, StringComparison.Ordinal);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>The start of a run (a Save, a mugshot session): trimming keeps runs whole.</summary>
    public static void Run(string what) => Write(RunMark + what + " ====");

    private static readonly Dictionary<string, int> Repeats = new(StringComparer.Ordinal);

    /// <summary>
    /// A problem that can happen many times: each different one is written once (every face whose mugshot fails, say),
    /// the same one again is only counted, and <see cref="WriteRepeats"/> writes how many times it happened.
    /// </summary>
    public static void Repeated(string kind, string line)
    {
        bool first, capped = false;
        lock (Lock)
        {
            var key = kind + "\n" + line;
            Repeats.TryGetValue(key, out var n);
            first = n == 0;
            // A kind that goes wrong the same way for everything (the mugshot maker broken, say) stops at
            // PerKind different lines; the rest are counted under the kind.
            if (first && Kinds.TryGetValue(kind, out var seen) && seen >= PerKind)
            {
                key = kind + "\n" + kind + ": more different ones";
                Repeats.TryGetValue(key, out n);
                capped = true;
            }
            else if (first) Kinds[kind] = Kinds.GetValueOrDefault(kind) + 1;
            Repeats[key] = n + 1;
        }
        if (first && !capped) Write(line);
    }

    private static readonly HashSet<string> Said = new(StringComparer.Ordinal);

    /// <summary>Something NAM can't use or does without, looked at many times a run: written once.</summary>
    public static void Once(string line)
    {
        lock (Lock) if (!Said.Add(line)) return;
        Write(line);
    }

    private const int PerKind = 50;
    private static readonly Dictionary<string, int> Kinds = new(StringComparer.Ordinal);

    /// <summary>How many times each repeated problem happened (once there was more than one), then counting starts over.</summary>
    public static void WriteRepeats()
    {
        List<(string Kind, int Count)> counts;
        lock (Lock)
        {
            counts = Repeats.Where(r => r.Value > 1 || r.Key.EndsWith(": more different ones", StringComparison.Ordinal)).Select(r => (r.Key, r.Value)).ToList();
            Repeats.Clear();
            Kinds.Clear();
        }
        foreach (var (key, count) in counts) Write($"{key[(key.IndexOf('\n') + 1)..]} ({count:N0} times in all)");
    }

    /// <summary>Lines still waiting go in NAM.log in the saved-files folder (NAM is closing before it opened it).</summary>
    public static void Flush()
    {
        lock (Lock)
        {
            if (_file != null || Waiting.Count == 0) return;
            _file = Path.Combine(StorageLocation.Current, FileName);
            try { Directory.CreateDirectory(StorageLocation.Current); } catch { }
            Append(Waiting);
            Waiting.Clear();
        }
    }

    private static void Append(IEnumerable<string> lines)
    {
        try
        {
            // Shared, as the game part may have the file open at the same time.
            long size;
            using (var stream = new FileStream(_file!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                foreach (var line in lines) writer.WriteLine(line);
                writer.Flush();
                size = stream.Length;
            }
            if (size > MaxSize) Trim(_file!);
        }
        catch { }
    }

    internal static void Trim(string file)
    {
        // Shared, as the game part may have the file open at the same time (it adds its lines at the end).
        using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= MaxSize) return;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        // From the first run that starts in the newest KeepSize bytes (a line with "] ==== " or "] [NAM] ==== ").
        var mark = Encoding.UTF8.GetBytes(RunMark);
        var start = bytes.Length - KeepSize;
        while (start < bytes.Length)
        {
            if (bytes[start - 1] == '\n')
            {
                var end = Array.IndexOf(bytes, (byte)'\n', start);
                var line = bytes.AsSpan(start, (end < 0 ? bytes.Length : end) - start);
                if (line.IndexOf(mark) >= 0) break;
            }
            start++;
        }
        if (start >= bytes.Length) start = bytes.Length - KeepSize; // no run starts there: the newest part, from a line
        while (start < bytes.Length && bytes[start - 1] != '\n') start++;
        stream.SetLength(0);
        stream.Write(bytes, start, bytes.Length - start);
    }
}
