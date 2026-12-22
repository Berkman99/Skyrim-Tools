using System.Text.RegularExpressions;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Scanning;

namespace NpcAppearanceManager.Core.Logging;

/// <summary>
/// What NAM believes, compared with what's there: nothing fails when NAM is wrong about something, so each thing that
/// doesn't match goes in NAM.log with what NAM has, what's there, and which. They only read; nothing changes.
/// </summary>
public static class MatchChecks
{
    public const string Mark = "Doesn't match: ";

    /// <summary>The mod manager NAM reads, and the one that's running.</summary>
    internal static string? Manager(ModManager used, string? iniUsed, IReadOnlyList<string> runningMo2)
    {
        if (runningMo2.Count == 0) return null; // expected: nothing to compare
        var running = string.Join(", ", runningMo2);
        if (used != ModManager.Mo2) return $"{Mark}Mod Organizer is running ({running}), but NAM is set to {(used == ModManager.Vortex ? "Vortex" : "no mod manager")}.";
        return iniUsed == null ? $"{Mark}Mod Organizer is running ({running}), but NAM has no Mod Organizer instance to read." : null;
    }

    /// <summary>The profile's mods and plugins, and the ones NAM took in.</summary>
    internal static IEnumerable<string> Profile(GameSetup setup)
    {
        if (setup.MissingMods.Count > 0)
            yield return $"{Mark}{setup.MissingMods.Count:N0} mods are on in the profile \"{setup.ProfileName}\" but their folders aren't there: {Some(setup.MissingMods)}.";
        if (!setup.IsMo2) yield break;
        var owned = Owned(setup);
        var fromData = setup.LoadOrder.Select(k => k.FileName.String)
            .Where(p => owned.Contains(p) && !OriginalSources.IsGamePlugin(p) && setup.PluginOwner(p) == null).ToList();
        if (fromData.Count > 0) yield return $"{Mark}{fromData.Count:N0} plugins of installed mods are read as Skyrim's own files: {Some(fromData)}.";
    }

    /// <summary>Your mods when NAM read them, and now, when NAM noticed no change.</summary>
    public static string? Mods(ModsState read, ModsState now, string why)
    {
        var changed = read.ChangedTo(now);
        return changed.Count == 0 ? null : $"{Mark}your mods changed, but NAM still shows them as they were: {Some(changed)}. Why: {why}.";
    }

    /// <summary>The faces listed for each NPC: the same one twice, or an original named after a plugin that's an installed mod's.</summary>
    internal static IEnumerable<string> Faces(GameSetup setup, NpcIndex index)
    {
        var owned = setup.IsNoManager ? [] : Owned(setup);
        var twice = new List<string>();
        var nameless = new List<string>();
        var again = new List<string>();
        var plugins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var npc in index.Npcs)
        {
            // A mod's SkyPatcher lines can give an NPC another mod's face with changes: the same file, but another look.
            var files = npc.Looks.Append(npc.Original).OfType<NpcLook>().Distinct().Where(l => l.SkyPatcher == null)
                .Select(l => (l.ModName, File: l.Faces.NifLoosePath ?? (l.Faces.NifArchive is { } archive ? $"{archive}|{l.FaceNpc}" : null))).Where(l => l.File != null);
            foreach (var same in files.GroupBy(f => f.File, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                twice.Add($"{npc.DisplayName} ({npc.FormKey}): {string.Join(" and ", same.Select(s => s.ModName))}");
            if (owned.Contains(npc.OriginalName) && !OriginalSources.IsGamePlugin(npc.OriginalName))
            {
                plugins.Add(npc.OriginalName);
                var its = npc.Looks.FirstOrDefault(l => l.Source.Mod.TopPlugins.Contains(npc.OriginalName, StringComparer.OrdinalIgnoreCase));
                if (its != null) again.Add($"{npc.DisplayName} ({npc.FormKey}): {its.ModName} and {npc.OriginalName}");
                else nameless.Add($"{npc.DisplayName} ({npc.FormKey}): {npc.OriginalName}");
            }
        }
        if (twice.Count > 0) yield return $"{Mark}{twice.Count:N0} NPCs have the same face listed twice: {Some(twice)}.";
        // Why: where NAM read the plugin from, and the mod that has it.
        string Why() => "Why: " + Some(plugins.Select(p =>
        {
            var mods = setup.AllMods.Where(m => !m.IsGameDataFolder && m.TopPlugins.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
            return $"{p} is read from {setup.ResolvePluginPath(p) ?? "nowhere"}, not from {string.Join(" or ", mods.Select(m => $"{m.Name} ({(m.IsEnabled ? "on" : "off")})"))}";
        }).ToList()) + (setup.DataShowsOtherProfile ? $". Mod Organizer is on the profile \"{setup.Mo2!.SelectedProfile}\", so Data shows that profile's mods, not \"{setup.ProfileName}\"'s" : "");
        if (again.Count > 0) yield return $"{Mark}{again.Count:N0} NPCs have the same mod's face listed twice, the second as their original: {Some(again)}. {Why()}.";
        if (nameless.Count > 0) yield return $"{Mark}{nameless.Count:N0} NPCs have a plugin's name as their original, though an installed mod has that plugin: {Some(nameless)}. {Why()}.";
    }

    private static readonly Regex Target = new("^target = \"(.+)\"", RegexOptions.Compiled);

    /// <summary>The NPCs you set a face for, and the ones in the list Save wrote (read back from the file).</summary>
    internal static string? Saved(IEnumerable<string> list, IEnumerable<FormKey> yours, IReadOnlyList<string> warnings)
    {
        var saved = list.Select(l => Target.Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lost = yours.Where(n => !saved.Contains(Build.PicksWriter.Key(n))).ToList();
        if (lost.Count == 0) return null; // expected: every one is in
        return $"{Mark}{lost.Count:N0} NPCs you set a face for aren't in what was saved: " +
            Some(lost.Select(n => $"{n} ({warnings.FirstOrDefault(w => w.Contains(n.ToString(), StringComparison.OrdinalIgnoreCase)) ?? "no reason given"})").ToList()) + ".";
    }

    /// <summary>After a setup was read, or couldn't be (null).</summary>
    public static void Setup(ModManager used, GameSetup? setup) => Run(() =>
        new[] { Manager(used, setup?.Mo2?.IniPath, Mo2Detector.RunningMo2()) }.Concat(setup == null ? [] : Profile(setup)));

    public static void Listed(GameSetup setup, NpcIndex index) => Run(() => Faces(setup, index));

    public static void Saved(string listFile, IReadOnlyCollection<FormKey> yours, IReadOnlyList<string> warnings) =>
        Run(() => [Saved(File.ReadLines(listFile), yours, warnings)]);

    // In the background: NAM never waits for them.
    private static void Run(Func<IEnumerable<string?>> check) => Last = Task.Run(() =>
    {
        try { foreach (var line in check()) if (line != null) NamLog.Write(line); }
        catch (Exception failure) { NamLog.Failed(failure); }
    });

    /// <summary>The one under way, for tests.</summary>
    internal static Task Last { get; private set; } = Task.CompletedTask;

    private static HashSet<string> Owned(GameSetup setup) =>
        setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.TopPlugins).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string Some(IReadOnlyList<string> all) =>
        string.Join("; ", all.Take(20)) + (all.Count > 20 ? $"; and {all.Count - 20:N0} more" : "");
}
