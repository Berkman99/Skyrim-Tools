using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>What a mod with faces does, worked out from the NPCs its faces belong to.</summary>
public enum ModRole
{
    /// <summary>No usable looks.</summary>
    None,
    /// <summary>Only changes NPCs that come from Skyrim or other mods.</summary>
    Overhaul,
    /// <summary>Only has faces for NPCs it adds itself.</summary>
    NpcMod,
    /// <summary>Adds NPCs and changes others' (e.g. Lawless).</summary>
    Both,
}

/// <summary>
/// Every NPC's ID names the plugin that adds it, so for each look a mod offers we know whether the NPC is the mod's
/// own or someone else's. A mod's role follows from that.
/// </summary>
public static class ModRoles
{
    public static void Assign(GameSetup setup, IReadOnlyDictionary<string, ModDetails> mods, IEnumerable<NpcLook> looks)
    {
        foreach (var group in looks.GroupBy(l => l.Source))
        {
            if (!mods.TryGetValue(group.Key.Mod.Name, out var details)) continue;
            details.OwnLooks = group.Count(l => IsOwn(setup, l));
            details.OthersLooks = group.Count() - details.OwnLooks;
        }
        foreach (var details in mods.Values)
            details.Role = (details.OwnLooks, details.OthersLooks) switch
            {
                (0, 0) => ModRole.None,
                (0, _) => ModRole.Overhaul,
                (_, 0) => ModRole.NpcMod,
                _ => ModRole.Both,
            };
    }

    /// <summary>The NPC is added by the look's own mod (one of its plugins created the NPC).</summary>
    public static bool IsOwn(GameSetup setup, NpcLook look) =>
        look.Source.Plugins.Any(p => p.FileName.Equals(look.Npc.ModKey.FileName.String, StringComparison.OrdinalIgnoreCase)) ||
        setup.PluginOwner(look.Npc.ModKey.FileName) == look.Source.Mod;
}

/// <summary>
/// Which look the game shows when several mods give an NPC a face, by the game's own rules: loose face files beat
/// archived ones; among loose files the highest MO2 priority wins; among archives the one whose plugin loads last.
/// </summary>
public sealed class LookRanking
{
    private readonly Dictionary<string, int> _loadOrderIndex = new(StringComparer.OrdinalIgnoreCase);

    public LookRanking(GameSetup setup)
    {
        for (int i = 0; i < setup.LoadOrder.Count; i++) _loadOrderIndex[setup.LoadOrder[i].FileName.String] = i;
    }

    /// <summary>The winning look among <paramref name="looks"/>, or null when there are none.</summary>
    public NpcLook? Winner(IEnumerable<NpcLook> looks) => looks.Where(l => l.Faces.HasNif).MaxBy(Rank);

    /// <summary>The look the game would show for an NPC without <paramref name="modName"/> (null: its original).</summary>
    public NpcLook? WinnerWithout(NpcEntry entry, string modName) =>
        Winner(entry.Looks.Where(l => l.ModName != modName && l.Source.Mod.IsEnabled));

    /// <summary>
    /// The face the game shows among <paramref name="looks"/> (of mods that are on), and why, for NAM.log: its rank, and the faces it beat or tied
    /// with (a tie: the game's pick between them isn't known for sure, NAM takes the first in MO2's order).
    /// </summary>
    public (NpcLook? Winner, string Why) Explain(IEnumerable<NpcLook> looks)
    {
        var all = looks.Where(l => l.Faces.HasNif).ToList();
        var faces = all.Where(l => l.Source.Mod.IsEnabled).ToList();
        var off = all.Count - faces.Count > 0 ? $" ({all.Count - faces.Count} faces from mods that are off don't count)" : "";
        var winner = faces.MaxBy(Rank);
        if (winner == null) return (null, "no mod that's on has a face for it: the game shows its original" + off);
        var tied = faces.Where(l => l != winner && Rank(l) == Rank(winner)).ToList();
        return (winner, $"the game shows it: {Why(winner)}" + (tied.Count > 0
            ? $"; TIED with {string.Join(", ", tied.Select(l => l.ModName))} (NAM takes the first)"
            : faces.Count > 1 ? $"; beats {string.Join(", ", faces.Where(l => l != winner).Select(l => $"{l.ModName} ({Why(l)})"))}" : "") + off);
    }

    /// <summary>Why a face ranks where it does, by the game's rules.</summary>
    public string Why(NpcLook look) => (look.Source.Mod.IsEnabled ? "" : "mod is off, so it doesn't count; ") + Rule(look);

    private string Rule(NpcLook look)
    {
        if (look.Faces.NifLoosePath != null) return $"loose face file, MO2 priority {look.Source.Mod.Priority}";
        var archive = Path.GetFileName(look.Faces.NifArchive!);
        var owner = look.Source.Plugins.Select(p => p.FileName).FirstOrDefault(p => ArchiveHelper.IsOwnedBy(archive, p));
        return owner == null ? $"face in {archive}, which none of its plugins loads (ranks last)"
            : _loadOrderIndex.TryGetValue(owner, out var index) ? $"face in {archive}, loaded by {owner} at load order #{index}"
            : $"face in {archive}, whose plugin {owner} isn't in the load order (the game doesn't load it)";
    }

    private (int, int) Rank(NpcLook look)
    {
        if (look.Faces.NifLoosePath != null) return (1, look.Source.Mod.Priority);
        var archive = Path.GetFileName(look.Faces.NifArchive!);
        var owner = look.Source.Plugins.Select(p => p.FileName).FirstOrDefault(p => ArchiveHelper.IsOwnedBy(archive, p));
        return (0, owner != null ? _loadOrderIndex.GetValueOrDefault(owner, -1) : -1);
    }
}
