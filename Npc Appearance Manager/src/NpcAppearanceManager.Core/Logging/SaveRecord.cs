using NpcAppearanceManager.Core.Settings;
using System.Text;
using System.Text.RegularExpressions;

namespace NpcAppearanceManager.Core.Logging;

/// <summary>
/// What the last Save wrote for each NPC: every file with the mod it came from (or why it was left to the game), and
/// everything the game part gets for its look. Read from what Save hands the game part, so a value added later is in it
/// too. NAM.log gets it for NPCs you open (now or later); the rest is kept beside NAM.log until you open the NPC, so
/// the log stays small.
/// </summary>
public static class SaveRecord
{
    public const string FileName = "Last Save per NPC.txt";

    private static string PathIn(string folder) => System.IO.Path.Combine(folder, FileName);

    /// <summary>Keeps the last Save's record of each NPC (by its FormKey), in place of the one before. Each picks profile has its own, in <paramref name="folder"/>.</summary>
    public static void Store(IReadOnlyDictionary<string, List<string>> byNpc, string folder)
    {
        var text = new StringBuilder();
        foreach (var (npc, lines) in byNpc)
        {
            text.Append("== ").Append(npc).Append('\n');
            foreach (var line in lines) text.Append(line).Append('\n');
        }
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(PathIn(folder), text.ToString(), new UTF8Encoding(false));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            NamLog.Failed(failure, "keeping what Save wrote for each NPC");
        }
    }

    /// <summary>What the last Save wrote for this NPC (none: it wasn't in it).</summary>
    public static List<string> Of(string npc, string folder)
    {
        var lines = new List<string>();
        try
        {
            var path = PathIn(folder);
            if (!File.Exists(path)) return lines;
            var mine = false;
            foreach (var line in File.ReadLines(path))
            {
                if (line.StartsWith("== ", StringComparison.Ordinal)) { if (mine) break; mine = line[3..] == npc; }
                else if (mine) lines.Add(line);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            NamLog.Failed(failure, "reading what Save wrote for an NPC");
        }
        return lines;
    }

    /// <summary>
    /// The NPCs you opened in NAM, kept beside NAM.log (NAM.log's own lines go when it's trimmed): Save and the game part
    /// write their full records for these.
    /// </summary>
    public const string OpenedFileName = "Opened NPCs.txt";

    private static string OpenedPath => System.IO.Path.Combine(StorageLocation.Current, OpenedFileName);

    /// <summary>You opened this NPC (its FormKey) in NAM.</summary>
    public static void Open(string npc)
    {
        try
        {
            if (File.Exists(OpenedPath) && File.ReadLines(OpenedPath).Contains(npc)) return;
            Directory.CreateDirectory(StorageLocation.Current);
            File.AppendAllText(OpenedPath, npc + "\n", new UTF8Encoding(false));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            NamLog.Failed(failure, "keeping the NPCs you opened");
        }
    }

    /// <summary>The NPCs you opened in NAM (their FormKeys): the list kept beside NAM.log, and NAM.log's own lines.</summary>
    public static HashSet<string> Opened()
    {
        var opened = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(OpenedPath)) opened.UnionWith(File.ReadLines(OpenedPath).Where(l => l.Length > 0));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            NamLog.Failed(failure, "reading the NPCs you opened");
        }
        foreach (Match m in Regex.Matches(NamLog.Text(), @"\] You opened .*? \(([^()]+)\)(?: \(#|: same as before)"))
            opened.Add(m.Groups[1].Value);
        return opened;
    }

    /// <summary>
    /// What Save handed the game part ("[[looks]]" blocks of "key = value" lines), one line per block: "look: race = …; …".
    /// </summary>
    public static IEnumerable<string> Blocks(string written)
    {
        string? kind = null;
        var values = new List<string>();
        foreach (var raw in written.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[[", StringComparison.Ordinal))
            {
                if (kind != null) yield return $"{kind}: {string.Join("; ", values)}";
                kind = line.Trim('[', ']');
                values.Clear();
            }
            else if (line.Length > 0 && kind != null) values.Add(line);
        }
        if (kind != null) yield return $"{kind}: {string.Join("; ", values)}";
    }
}
