using System.Text;

namespace NpcAppearanceManager.Core.Environment;

public enum ModListState { Enabled, Disabled, Unmanaged }

public sealed record ModListEntry(string Name, ModListState State)
{
    public bool IsSeparator => Name.EndsWith("_separator", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads and edits the text files inside an MO2 profile folder.</summary>
public static class ProfileFiles
{
    /// <summary>
    /// Reads modlist.txt. MO2 writes it highest-priority first; the returned list keeps that order.
    /// </summary>
    public static List<ModListEntry> ReadModList(string profileDir)
    {
        var path = Path.Combine(profileDir, "modlist.txt");
        var result = new List<ModListEntry>();
        if (!File.Exists(path)) return result;
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.TrimEnd();
            if (line.Length < 2 || line.StartsWith('#')) continue;
            var state = line[0] switch
            {
                '+' => ModListState.Enabled,
                '-' => ModListState.Disabled,
                '*' => ModListState.Unmanaged,
                _ => (ModListState?)null,
            };
            if (state != null) result.Add(new ModListEntry(line[1..], state.Value));
        }
        return result;
    }

    /// <summary>Reads plugins.txt: every listed plugin in order, with its active flag.</summary>
    public static List<(string Plugin, bool Active)> ReadPlugins(string profileDir)
    {
        var path = Path.Combine(profileDir, "plugins.txt");
        var result = new List<(string, bool)>();
        if (!File.Exists(path)) return result;
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            bool active = line.StartsWith('*');
            result.Add((active ? line[1..] : line, active));
        }
        return result;
    }

    /// <summary>Backup suffix shown in MO2's "Restore backup" lists, e.g. "NAM 2026-10-22 14.30.00".</summary>
    public static string BackupSuffix(DateTime time) => "NAM " + time.ToString("yyyy-MM-dd HH.mm.ss");

    /// <summary>
    /// Backs up the profile's lists so MO2's own "Restore backup" can undo the change. MO2 restores the plugin
    /// list together with loadorder.txt and lockedorder.txt, so all of those get a backup (empty if missing).
    /// </summary>
    internal static void WriteBackups(string profileDir, DateTime time)
    {
        var suffix = "." + BackupSuffix(time);
        foreach (var name in new[] { "modlist.txt", "plugins.txt", "loadorder.txt", "lockedorder.txt" })
        {
            var path = Path.Combine(profileDir, name);
            if (File.Exists(path)) File.Copy(path, path + suffix, overwrite: true);
            else if (name != "modlist.txt") File.WriteAllText(path + suffix, "", new UTF8Encoding(false));
        }
    }

    /// <summary>
    /// Turns a mod on in an MO2 profile. It has no plugin, so where it sits doesn't matter; a new one goes on top.
    /// A backup of the mod list is made first when it changes.
    /// </summary>
    public static void EnableMod(string profileDir, string modName)
    {
        var modlistPath = Path.Combine(profileDir, "modlist.txt");
        var lines = File.Exists(modlistPath) ? File.ReadAllLines(modlistPath, Encoding.UTF8).ToList() : [];
        int at = lines.FindIndex(l => l.Length > 1 && l[1..].Equals(modName, StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && lines[at].StartsWith('+')) return;
        WriteBackups(profileDir, DateTime.Now);
        if (at >= 0) lines[at] = "+" + modName;
        else lines.Insert(lines.TakeWhile(l => l.StartsWith('#')).Count(), "+" + modName);
        File.WriteAllLines(modlistPath, lines, new UTF8Encoding(false));
    }
}
