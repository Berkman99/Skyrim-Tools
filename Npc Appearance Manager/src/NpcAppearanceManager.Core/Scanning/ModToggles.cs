namespace NpcAppearanceManager.Core.Scanning;

/// <summary>The face an NPC you didn't pick gets from Pick mods' toggles.</summary>
/// <param name="Choice">Its pick key: a mod's name, or "" for its original.</param>
/// <param name="UseMod">The "Use for its NPCs" mod it comes from (null: none).</param>
/// <param name="SkippedMod">The "Don't use" mod whose face the game would show, skipped (null: none).</param>
public readonly record struct ToggledFace(string Choice, string? UseMod, string? SkippedMod);

/// <summary>
/// Pick mods' toggles. "Use for its NPCs" mods give their faces to their NPCs (the later one in the list wins);
/// otherwise the NPC gets what the game shows, except that no "Don't use" mod's face is ever used.
/// </summary>
public static class ModToggles
{
    public static ToggledFace Decide(NpcEntry entry, IReadOnlyList<string> use, IReadOnlySet<string> dontUse, LookRanking ranking)
    {
        for (var i = use.Count - 1; i >= 0; i--)
            if (entry.Looks.Any(l => l.ModName == use[i])) return new(use[i], use[i], null);
        var shown = entry.DefaultLook;
        if (shown == null || !dontUse.Contains(shown.ModName)) return new(shown?.ModName ?? "", null, null);
        var next = ranking.Winner(entry.Looks.Where(l => l.Source.Mod.IsEnabled && !dontUse.Contains(l.ModName)));
        return new(next?.ModName ?? "", null, shown.ModName);
    }
}
