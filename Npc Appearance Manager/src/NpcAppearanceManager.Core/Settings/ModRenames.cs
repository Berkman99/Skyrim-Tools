namespace NpcAppearanceManager.Core.Settings;

/// <summary>
/// Keeps what you set for a whole mod (teal and red mods, "Use own skin", add-on answers, hidden mods, FaceFinder's mugshots turned off) when you rename the mod. These name
/// it by its folder; like a pick (Scanning.PickKeys) they also remember its Nexus number, and follow it to its new name.
/// Several of your mods can come from one Nexus page, so NAM also remembers which mods of that page you had: only when one of
/// them is gone and one new one is there is it the same mod renamed. Anything else stays as it is, never a guess.
/// </summary>
public static class ModRenames
{
    /// <summary>Notes the Nexus numbers of the mods something is set for, and which mods of their pages are installed.</summary>
    /// <param name="mods">Every installed mod, on or off.</param>
    public static void Note(ProfileSelections picks, InstalledMods mods)
    {
        var pages = new HashSet<int>();
        foreach (var name in SetMods(picks))
        {
            if (mods.IdOf(name) is { } id) picks.KnownModIds[name] = id;
            if (picks.KnownModIds.TryGetValue(name, out var known)) pages.Add(known);
        }
        picks.PageMods = pages.SelectMany(p => mods.OfPage(p).Select(m => (Name: m, Page: p)))
            .ToDictionary(m => m.Name, m => m.Page, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>After your mods were read: what's set for a mod you renamed goes to its new name. Returns the renamed ones.</summary>
    public static IReadOnlyList<(string From, string To)> Follow(ProfileSelections picks, InstalledMods mods)
    {
        var set = SetMods(picks);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Only upper and lower case changed: the same folder.
        foreach (var name in set)
            if (mods.NameAsInstalled(name) is { } now && now != name) renamed[name] = now;
        if (picks.PageMods is { } before)
            foreach (var page in set.Where(n => picks.KnownModIds.ContainsKey(n)).GroupBy(n => picks.KnownModIds[n]))
            {
                var gone = page.Concat(before.Where(m => m.Value == page.Key).Select(m => m.Key))
                    .Where(n => !mods.Has(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var added = mods.OfPage(page.Key).Where(n => !before.ContainsKey(n) && !set.Contains(n)).ToList();
                if (gone.Count == 1 && added.Count == 1 && set.Contains(gone[0])) renamed[gone[0]] = added[0];
            }
        if (renamed.Count > 0) Rename(picks, renamed);
        Note(picks, mods);
        return renamed.Select(r => (r.Key, r.Value)).ToList();
    }

    /// <summary>The mods something is set for as a whole.</summary>
    private static HashSet<string> SetMods(ProfileSelections p) =>
        p.UseMods.Concat(p.UseOrderKept).Concat(p.DontUseMods).Concat(p.OwnSkinMods).Concat(p.HiddenMods).Concat(p.NoFaceFinderMods)
            .Concat(p.AddOns.Concat(p.AddOnsAsked).Concat(p.AddOnsLikelyNot).SelectMany(a => a.Split('|', 2)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void Rename(ProfileSelections p, IReadOnlyDictionary<string, string> renamed)
    {
        string Now(string mod) => renamed.TryGetValue(mod, out var now) ? now : mod;
        string Both(string pair) => string.Join('|', pair.Split('|', 2).Select(Now));
        static List<string> Each(List<string> list, Func<string, string> now) => list.Select(now).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        p.UseMods = Each(p.UseMods, Now);
        p.UseOrderKept = Each(p.UseOrderKept, Now);
        p.DontUseMods = Each(p.DontUseMods, Now);
        p.OwnSkinMods = Each(p.OwnSkinMods, Now);
        p.HiddenMods = Each(p.HiddenMods, Now);
        p.NoFaceFinderMods = Each(p.NoFaceFinderMods, Now);
        p.AddOns = Each(p.AddOns, Both);
        p.AddOnsAsked = Each(p.AddOnsAsked, Both);
        p.AddOnsLikelyNot = Each(p.AddOnsLikelyNot, Both);
        if (p.LastPickedMod is { } last) p.LastPickedMod = Now(last);
        foreach (var (key, fit) in p.OwnSkinChecked.ToList())
        {
            var parts = key.Split('|', 2); // "mod|NPC"
            if (parts.Length != 2 || !renamed.TryGetValue(parts[0], out var now)) continue;
            p.OwnSkinChecked.Remove(key);
            p.OwnSkinChecked[now + "|" + parts[1]] = fit;
        }
        foreach (var from in renamed.Keys) p.KnownModIds.Remove(from);
        // A rename alone is no unsaved change: what was saved last names the mod by its new name too.
        if (p.SavedPicks is { } saved) p.SavedPicks = SavedText.Sort(saved.Split('\n').Select(l => SavedText.Rename(l, Now, Both)));
    }

    /// <summary>The lines of <see cref="ProfileSelections.SavedPicks"/> that name a whole mod.</summary>
    public static class SavedText
    {
        public static string Use(int place, string mod) => $"use {place:D4} {mod}";
        public static string DontUse(string mod) => "don't use " + mod;
        public static string AddOn(string pair) => "add-on " + pair;
        public static string OwnSkin(string mod) => "own skin " + mod;

        public static string Sort(IEnumerable<string> lines) => string.Join("\n", lines.Order(StringComparer.Ordinal));

        internal static string Rename(string line, Func<string, string> mod, Func<string, string> pair)
        {
            string? After(string start) => line.StartsWith(start, StringComparison.Ordinal) ? line[start.Length..] : null;
            if (After("use ") is { Length: > 5 } use) return "use " + use[..5] + mod(use[5..]);
            if (After("don't use ") is { } dontUse) return DontUse(mod(dontUse));
            if (After("add-on ") is { } addOn) return AddOn(pair(addOn));
            return After("own skin ") is { } ownSkin ? OwnSkin(mod(ownSkin)) : line;
        }
    }
}

/// <summary>The installed mods' names and Nexus numbers, looked up quickly.</summary>
public sealed class InstalledMods
{
    private readonly Dictionary<string, (string Name, int? Id)> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<int, string> _byPage;

    public InstalledMods(IEnumerable<(string Name, int? NexusId)> mods)
    {
        foreach (var mod in mods) _byName.TryAdd(mod.Name, mod);
        _byPage = _byName.Values.Where(m => m.Id != null).ToLookup(m => m.Id!.Value, m => m.Name);
    }

    public bool Has(string name) => _byName.ContainsKey(name);
    public int? IdOf(string name) => _byName.TryGetValue(name, out var mod) ? mod.Id : null;
    public string? NameAsInstalled(string name) => _byName.TryGetValue(name, out var mod) ? mod.Name : null;
    public IEnumerable<string> OfPage(int id) => _byPage[id];
}
