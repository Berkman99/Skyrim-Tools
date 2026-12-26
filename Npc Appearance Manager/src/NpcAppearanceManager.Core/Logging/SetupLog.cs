using System.Security.Cryptography;
using System.Text;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.Core.Logging;

/// <summary>What a run ran under, for NAM.log: the settings, and the mod list and load order when they changed.</summary>
public static class SetupLog
{
    /// <summary>Every on/off and choice setting (not window sizes or paths), on one line.</summary>
    public static void Settings(AppSettings settings)
    {
        var parts = new object[] { settings, settings.Selected.Pages }.SelectMany(from => from.GetType().GetProperties()
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
            .Where(p => p.PropertyType == typeof(bool) || Nullable.GetUnderlyingType(p.PropertyType)?.IsEnum == true || p.PropertyType.IsEnum
                        || p.Name.EndsWith("Filter", StringComparison.Ordinal))
            .Select(p => $"{p.Name} {p.GetValue(from) ?? "none"}"));
        NamLog.Write("Settings: " + string.Join(", ", parts));
        NamLog.Write($"NAM profile: {settings.PicksProfileInUse?.Name ?? "Default"} (of {settings.PicksProfiles.Count + 1}). Profile you chose for NAM to stay on: "
            + ((settings.Modlist is { } modlist ? settings.FixedProfile(modlist.StartsWith(AppSettings.VortexKey, StringComparison.Ordinal) ? AppSettings.VortexKey : modlist) : null) ?? "none") + ".");
    }

    /// <summary>
    /// The mod list (priority order, + on, - off) and the load order, when NAM.log doesn't have this same list already
    /// (it changed, or its last copy was trimmed away).
    /// </summary>
    private static (string Id, List<string> Mods, List<string> Plugins)? _last;

    /// <summary>What changed from one list to the next: turned on or off, added, removed, moved (and where to).</summary>
    private static IEnumerable<string> Changes(List<string> before, List<string> after, string what)
    {
        static string Name(string item) => item.Length > 0 && item[0] is '+' or '-' && item.Length > 1 ? item[1..] : item;
        var old = before.Select((m, i) => (Name(m), m, i)).GroupBy(x => x.Item1, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var now = after.Select(Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in after)
        {
            var name = Name(item);
            if (!old.TryGetValue(name, out var was)) yield return $"{what} added: {name}";
            else if (was.m != item) yield return $"{(item.StartsWith('+') ? "turned on" : "turned off")}: {name}";
        }
        foreach (var (name, _, _) in old.Values) if (!now.Contains(name)) yield return $"{what} removed: {name}";
        // Moved: the ones outside the longest run that kept its order.
        var kept = after.Select(Name).Where(old.ContainsKey).ToList();
        var order = kept.Select(n => old[n].i).ToList();
        var stay = LongestRising(order).Select(i => kept[i]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < kept.Count; i++)
            if (!stay.Contains(kept[i])) yield return $"{what} moved: {kept[i]} (now {(i == 0 ? "first" : "after " + kept[i - 1])})";
    }

    /// <summary>The positions of the longest rising run in <paramref name="values"/> (not necessarily next to each other).</summary>
    private static IEnumerable<int> LongestRising(List<int> values)
    {
        var tails = new List<int>();
        var previous = new int[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            int lo = 0, hi = tails.Count;
            while (lo < hi) { var mid = (lo + hi) / 2; if (values[tails[mid]] < values[i]) lo = mid + 1; else hi = mid; }
            previous[i] = lo > 0 ? tails[lo - 1] : -1;
            if (lo == tails.Count) tails.Add(i); else tails[lo] = i;
        }
        var result = new List<int>();
        for (var i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = previous[i]) result.Add(i);
        result.Reverse();
        return result;
    }

    public static void ModList(GameSetup setup)
    {
        var mods = setup.AllMods.Where(m => !m.IsGameDataFolder).OrderBy(m => m.Priority).Select(m => (m.IsEnabled ? "+" : "-") + m.Name).ToList();
        var plugins = setup.LoadOrder.Select(k => k.FileName.String).ToList();
        var text = string.Join("\n", mods) + "\n\n" + string.Join("\n", plugins);
        var id = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)))[..10];
        var before = _last;
        _last = (id, mods, plugins);
        if (NamLog.Contains($"(#{id})"))
        {
            NamLog.Write($"Mod list and load order: same as before (#{id}).");
            return;
        }
        // Changed while NAM is open (a mod turned on or off, moved): only what changed, so the log stays small.
        if (before is { } last && NamLog.Contains($"(#{last.Id})"))
        {
            var changes = Changes(last.Mods, mods, "mod").Concat(Changes(last.Plugins, plugins, "plugin")).ToList();
            if (changes.Count <= 200)
            {
                NamLog.Write($"Mod list and load order changed (#{id}), from #{last.Id}: {string.Join("; ", changes)}.");
                return;
            }
        }
        NamLog.Write($"Mod list (#{id}), {mods.Count:N0} mods, lowest priority first, + on, - off:");
        foreach (var chunk in mods.Chunk(10)) NamLog.Write("  " + string.Join(" | ", chunk));
        NamLog.Write($"Load order, {plugins.Count:N0} plugins:");
        foreach (var chunk in plugins.Chunk(10)) NamLog.Write("  " + string.Join(" | ", chunk));
    }
}
