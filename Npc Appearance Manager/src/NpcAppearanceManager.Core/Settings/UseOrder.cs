namespace NpcAppearanceManager.Core.Settings;

/// <summary>
/// Pick mods' Loadorder spots kept for teal mods you turn off: like a mod you untick in MO2, one made teal again goes back
/// where it was (right below the teal mod it was below), not to the bottom.
/// </summary>
public static class UseOrder
{
    /// <summary>
    /// <paramref name="remembered"/> made to follow <paramref name="useMods"/> (the teal mods, in order): each mod that isn't
    /// teal anymore stays right below the teal mod it was below (or at the top), and moves with it.
    /// </summary>
    public static List<string> Follow(IReadOnlyList<string> remembered, IReadOnlyList<string> useMods)
    {
        var teal = useMods.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var below = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var top = new List<string>();
        string? anchor = null;
        foreach (var mod in remembered)
        {
            if (teal.Contains(mod)) anchor = mod;
            else if (anchor == null) top.Add(mod);
            else (below.TryGetValue(anchor, out var list) ? list : below[anchor] = []).Add(mod);
        }
        var result = new List<string>(top);
        foreach (var mod in useMods)
        {
            result.Add(mod);
            if (below.TryGetValue(mod, out var list)) result.AddRange(list);
        }
        return result;
    }

    /// <summary>Where a mod made teal goes among <paramref name="useMods"/>: its remembered spot, else the bottom.</summary>
    public static int SpotFor(IReadOnlyList<string> remembered, IReadOnlyList<string> useMods, string mod)
    {
        var at = remembered.ToList().FindIndex(m => m.Equals(mod, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return useMods.Count;
        for (var i = at - 1; i >= 0; i--)
        {
            var above = useMods.ToList().FindIndex(m => m.Equals(remembered[i], StringComparison.OrdinalIgnoreCase));
            if (above >= 0) return above + 1;
        }
        return 0;
    }
}
