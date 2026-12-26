using System.Globalization;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;
using static NpcAppearanceManager.Core.Logging.MatchChecks;

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>
/// The page you're on, compared with your picks as they're saved and the ticks above its lists: every NPC shown that a tick
/// hides, every NPC missing that none hides, an NPC marked otherwise than you set it, and counts. Worked out here from the
/// saved picks alone, never from what the lists were filled with, so a mistake there shows. It only reads.
/// </summary>
internal sealed partial class ScreenChecks
{
    internal sealed record Ticks(string Search, string Mod, string Gender, string Race, bool HideSingle, bool HideDisabled, bool ShowGeneric,
        bool ShowPicked, bool ShowUseMod, bool ShowOthers, bool HideUsed = false, bool Copies = false, bool Sources = false);

    internal sealed record NpcList(string Name, HashSet<NpcRowViewModel> Shown, NpcRowViewModel? Selected, Ticks Ticks);

    /// <summary>What you set for an NPC, from the saved picks: its pick, the "Use for its NPCs" mod it gets, its copied face, and the face it ends up with.</summary>
    internal sealed record Set(string? Pick, string? UseMod, (FormKey From, string Face)? Copy, string? Wears)
    {
        public string Says => Copy is { } c ? $"a face copied from {c.From}" : Pick != null ? $"picked {(Pick.Length == 0 ? "its original" : Pick)}" : UseMod != null ? $"used from {UseMod}" : "nothing set";
    }

    public required IReadOnlyList<NpcRowViewModel> Rows { get; init; }
    public required IReadOnlyDictionary<string, string> Choices { get; init; }
    public required IReadOnlyDictionary<string, FaceCopy> Copies { get; init; }
    public required IReadOnlyCollection<string> Names { get; init; }
    public required IReadOnlyList<string> Use { get; init; }
    public required IReadOnlyList<string> DontUse { get; init; }
    public GameSetup? Setup { get; init; }
    public IReadOnlyList<NpcList> Lists { get; init; } = [];

    /// <summary>Summary's NPCs (null: not on that page).</summary>
    public IReadOnlyList<string>? Summary { get; init; }

    /// <summary>The count under the lists, and what it should say for a number of NPCs.</summary>
    public (string Text, bool OfCopies, Func<int, string> For)? Count { get; init; }

    /// <summary>The faces shown for the NPC open in Pick faces, each with its border.</summary>
    public (NpcRowViewModel Npc, IReadOnlyList<(string Key, TileBorder Border)> Faces)? Open { get; init; }

    /// <summary>What the page shows now (on the window's thread; null: no lists on it).</summary>
    public static ScreenChecks? Look(MainViewModel main)
    {
        if (main.Chooser is not { } c || main.Setup is not { } setup || main.CurrentStep is Page.Settings) return null;
        var s = main.Selections;
        var lists = new List<NpcList>();
        HashSet<NpcRowViewModel> Seen(System.Collections.IEnumerable view) => view.Cast<NpcRowViewModel>().ToHashSet();
        (string, bool, Func<int, string>)? count = null;
        (NpcRowViewModel, IReadOnlyList<(string, TileBorder)>)? open = null;
        List<string>? summary = null;
        var own = new Ticks(c.SearchText, c.ModFilter, c.GenderFilter, c.RaceFilter, c.HideSingleLook, c.HideDisabled, c.ShowGenericNpcs, c.ShowPicked, c.ShowUseMod, c.ShowOthers);
        if (main.CurrentStep == Page.Npcs)
        {
            lists.Add(new("Pick faces", Seen(c.View), c.SelectedNpc, own));
            count = (c.Summary, false, NpcChooserViewModel.SummaryText);
            if (c.SelectedNpc is { } npc && c.Tiles.Count > 0) open = (npc, c.Tiles.Select(t => (t.Key, t.Border)).ToList());
        }
        else if (main.CurrentStep == Page.Copy && main.CopyFaces is { } f)
        {
            lists.Add(new("Copy faces, NPC 1", Seen(f.TargetView), f.Target, own with { Copies = true }));
            lists.Add(new("Copy faces, NPC 2", Seen(f.SourceView), f.Source, new(f.SourceSearch, f.SourceModFilter, f.SourceGenderFilter, f.SourceRaceFilter,
                f.SourceHideSingleLook, f.SourceHideDisabled, f.SourceShowGenericNpcs, f.SourceShowPicked, f.SourceShowUseMod, f.SourceShowOthers, f.SourceHideUsed, Copies: true, Sources: true)));
            count = (f.Summary, true, FaceCopyViewModel.SummaryText);
        }
        else if (main.CurrentStep == Page.Build && main.Build is { } b)
            summary = b.Picked.Concat(b.Copied).Select(e => e.BeforeName).Concat(b.UseGroups.Concat(b.DontUseGroups).SelectMany(g => g.Rows).Select(r => r.Entry.DisplayName)).ToList();
        return new()
        {
            Service = main.Mugshots, Mods = LookAtMods(main), Cards = LookAtSummary(main), Tiles = LookAtTiles(main), Favorites = LookAtFavorites(main),
            Getting = main.CurrentStep switch { Page.Npcs => c.SelectedNpc?.Entry.FormKey, Page.Copy => main.CopyFaces?.Target?.Entry.FormKey, _ => null },
            Rows = c.Rows.ToList(), Setup = setup, Lists = lists, Count = count, Open = open, Summary = summary,
            Choices = new Dictionary<string, string>(s.Choices, StringComparer.OrdinalIgnoreCase),
            Copies = new Dictionary<string, FaceCopy>(s.Copies, StringComparer.OrdinalIgnoreCase),
            Names = s.Names.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
            Use = s.UseMods.ToList(), DontUse = s.DontUseMods.ToList(),
        };
    }

    /// <summary>What doesn't match, with the NPCs and why.</summary>
    public IEnumerable<string> Wrong()
    {
        var byKey = Rows.ToDictionary(r => r.Entry.FormKey);
        var set = new Dictionary<NpcRowViewModel, Set>(Rows.Count);
        var dontUse = DontUse.ToHashSet();
        var ranking = Setup == null ? null : new LookRanking(Setup);
        foreach (var row in Rows) set[row] = SetOf(row, byKey, dontUse, ranking);

        // Marked as you set it: the amber, teal and copied NPCs of every list.
        var marked = new List<string>();
        foreach (var (row, x) in set)
        {
            var is_ = (row.IsPicked, row.IsTeal, row.HasCopy);
            if (is_ != (x.Pick != null, x.Pick == null && x.UseMod != null, x.Copy != null))
                marked.Add($"{Name(row)}: saved as {x.Says}, shown as {(row.HasCopy ? "copied" : row.IsPicked ? "picked" : row.IsTeal ? "used from " + row.UseMod : "nothing set")}");
        }
        if (marked.Count > 0) yield return $"{marked.Count:N0} NPCs are marked otherwise than you set them: {Some(marked)}.";

        var known = Rows.Select(r => r.Entry.FormKey.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = Choices.Keys.Concat(Copies.Keys).Where(k => !known.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (gone.Count > 0) yield return $"{gone.Count:N0} NPCs you set a face for aren't in NAM's lists (no mod has them now): {Some(gone)}.";

        var used = Lists.Any(l => l.Ticks.HideUsed) ? UsedFaces(set, byKey) : [];
        foreach (var list in Lists)
        {
            List<string> shown = [], missing = [];
            foreach (var row in Rows)
            {
                if (row == list.Selected) continue; // stays while it's selected
                var hidden = HiddenBy(row, set[row], list.Ticks, used);
                if (list.Shown.Contains(row)) { if (hidden != null) shown.Add($"{Name(row)}: {hidden}"); }
                else if (hidden == null) missing.Add($"{Name(row)}: {set[row].Says}");
            }
            var ticks = Describe(list.Ticks);
            if (shown.Count > 0) yield return $"{list.Name} shows {shown.Count:N0} NPCs it should hide ({ticks}): {Some(shown)}.";
            if (missing.Count > 0) yield return $"{list.Name} hides {missing.Count:N0} NPCs that nothing should hide ({ticks}): {Some(missing)}.";
        }

        if (Count is { } count)
        {
            var number = set.Values.Count(x => count.OfCopies ? x.Copy != null : x.Pick != null);
            if (count.Text != count.For(number)) yield return $"the count says \"{count.Text}\", but {number:N0} NPCs have {(count.OfCopies ? "a copied" : "a picked")} face.";
        }

        if (Open is { } open)
        {
            var x = set[open.Npc];
            foreach (var (key, border) in open.Faces)
            {
                var name = key.Length == 0 ? "its original" : key;
                if (border == TileBorder.Picked && (x.Pick == null || Same(open.Npc, x.Pick) != Same(open.Npc, key))) yield return $"{Name(open.Npc)}: {name} is marked as picked, but it's saved as {x.Says}.";
                if (border == TileBorder.UseMod && (x.Pick != null || x.UseMod != key)) yield return $"{Name(open.Npc)}: {name} is marked as used, but it's saved as {x.Says}.";
            }
            if (x.Pick is { } pick && open.Faces.Any(f => f.Key == pick) && open.Faces.All(f => f.Border != TileBorder.Picked)) yield return $"{Name(open.Npc)}: it's saved as {x.Says}, but no face is marked as picked.";
        }

        if (Summary != null)
        {
            var expected = set.Where(p => p.Value.Copy != null || p.Value.Pick != null || p.Value.UseMod != null || Names.Contains(p.Key.Entry.FormKey.ToString())
                || p.Key.Entry.Looks.Any(l => dontUse.Contains(l.ModName))).ToList();
            var left = Summary.GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
            var lost = new List<string>();
            foreach (var (row, x) in expected)
                if (left.GetValueOrDefault(row.Entry.DisplayName) > 0) left[row.Entry.DisplayName]--;
                else lost.Add($"{Name(row)}: {x.Says}");
            var extra = left.Where(p => p.Value > 0).Select(p => p.Key).ToList();
            if (lost.Count > 0) yield return $"Summary leaves out {lost.Count:N0} NPCs you set something for (it counts {Summary.Count:N0}, you set {expected.Count:N0}): {Some(lost)}.";
            if (extra.Count > 0) yield return $"Summary has {extra.Count:N0} NPCs you set nothing for: {Some(extra)}.";
        }

        foreach (var line in WrongMods().Concat(WrongTiles(set, dontUse)).Concat(WrongCards(set)).Concat(WrongFavorites(byKey)).Concat(WrongPictures())) yield return line;
    }

    private static string Its(string key) => key.Length == 0 ? "its original" : key;

    private Set SetOf(NpcRowViewModel row, Dictionary<FormKey, NpcRowViewModel> byKey, HashSet<string> dontUse, LookRanking? ranking)
    {
        var key = row.Entry.FormKey.ToString();
        var pick = Choices.TryGetValue(key, out var saved) ? OnlineLook.ModIdOf(saved) != null ? saved : PickKeys.Load(saved, row.Entry.Looks) : null;
        var use = Use.LastOrDefault(m => row.Entry.Looks.Any(l => l.ModName == m));
        (FormKey, string)? copy = null;
        if (Copies.TryGetValue(key, out var c) && FormKey.TryFactory(c.From, out var from) && byKey.TryGetValue(from, out var source))
            copy = (from, OnlineLook.ModIdOf(c.Face) != null ? c.Face : PickKeys.Load(c.Face, source.Entry.Looks));
        var wears = copy != null ? null : pick ?? use ?? (row.Entry.OnlyToCopy ? null
            : ranking == null ? NpcRowViewModel.DefaultChoice(row.Entry) : ModToggles.Decide(row.Entry, [], dontUse, ranking).Choice);
        return new(pick, use, copy, wears);
    }

    /// <summary>Every face an NPC has now, with who has it: its own one, unless a copied face replaces it, and the ones copied onto others.</summary>
    private static Dictionary<(FormKey, string), string> UsedFaces(Dictionary<NpcRowViewModel, Set> set, Dictionary<FormKey, NpcRowViewModel> byKey)
    {
        var used = new Dictionary<(FormKey, string), string>();
        foreach (var (row, x) in set)
            if (x.Copy is { } c) used[(c.From, Same(byKey[c.From], c.Face))] = row.DisplayName;
            else if (x.Wears is { } own) used.TryAdd((row.Entry.FormKey, Same(row, own)), "itself");
        return used;
    }

    // A mod that adds the NPC: its face there is the original too, one face with two keys.
    private static string Same(NpcRowViewModel row, string key) => row.Entry.OriginalIsLook && key == row.Entry.Original!.ModName ? "" : key;

    /// <summary>The tick, search or filter that hides the NPC in a list, and why (null: none).</summary>
    private static string? HiddenBy(NpcRowViewModel row, Set x, Ticks t, Dictionary<(FormKey, string), string> used)
    {
        var e = row.Entry;
        if (e.OnlyToCopy && !t.Sources && !e.FromDisabledMod && !e.NotInstalled) return "it isn't in the game";
        if (t.HideDisabled && e.FromDisabledMod) return "Hide disabled is on and its mod is off";
        if (!t.ShowGeneric && !e.IsNamed) return "it's a generic NPC";
        var amber = x.Pick != null || t.Copies && x.Copy != null;
        var teal = !amber && x.UseMod != null;
        if (!(amber ? t.ShowPicked : teal ? t.ShowUseMod : t.ShowOthers)) return $"{(amber ? "Picked" : teal ? "Use for its NPCs" : "Everyone else")} is off and it has {x.Says}";
        if (t.Gender == NpcChooserViewModel.MaleFilter && e.IsFemale || t.Gender == NpcChooserViewModel.FemaleFilter && !e.IsFemale) return $"the gender filter is on {t.Gender}";
        if (t.Race != NpcChooserViewModel.AllRacesFilter && !string.Equals(e.Race, t.Race, StringComparison.CurrentCultureIgnoreCase)) return $"the race filter is on {t.Race}, it's {e.Race ?? "no race"}";
        if (t.Mod != NpcChooserViewModel.AllModsFilter && e.Looks.All(l => l.ModName != t.Mod) && !string.Equals(e.OriginalName, t.Mod, StringComparison.OrdinalIgnoreCase)) return $"{t.Mod} has no face for it";
        if (t.HideSingle && row.LookCount < 2 && !e.NotInstalled) return "it has a single face";
        if (t.Search.Length > 0 && !new[] { row.DisplayName, e.EditorId ?? "", e.FormKey.ToString() }.Any(s => s.Contains(t.Search, StringComparison.OrdinalIgnoreCase))) return $"the search \"{t.Search}\" isn't in its name";
        if (!t.HideUsed) return null;
        var faces = e.Looks.Select(l => Same(row, l.ModName)).Concat(row.ShownOnline.Select(o => o.ChoiceKey)).ToList();
        if (e.NotInstalled) { if (row.OwnFaceOf?.Invoke(row) is { } own) faces.Add(own); }
        else if (e.Original != null || e.OriginalPicture != null) faces.Add("");
        faces = faces.Distinct().Except(row.HiddenFaces()).ToList();
        return faces.Any(f => !used.ContainsKey((e.FormKey, f))) ? null
            : $"Hide used is on and none of its faces is free ({string.Join(", ", faces.Take(5).Select(f => $"{(f.Length == 0 ? "original" : f)} on {used[(e.FormKey, f)]}"))})";
    }

    private static string Name(NpcRowViewModel row) => $"{row.Entry.DisplayName} ({row.Entry.FormKey})";

    private static string Describe(Ticks t)
    {
        var on = new List<string>();
        void Add(bool has, string what) { if (has) on.Add(what); }
        Add(t.HideSingle, "Hide NPCs with single face"); Add(t.HideDisabled, "Hide disabled"); Add(t.ShowGeneric, "generic NPCs shown");
        Add(!t.ShowPicked, "Picked off"); Add(!t.ShowUseMod, "Use for its NPCs off"); Add(!t.ShowOthers, "Everyone else off"); Add(t.HideUsed, "Hide used");
        Add(t.Gender != NpcChooserViewModel.AllGendersFilter, t.Gender); Add(t.Race != NpcChooserViewModel.AllRacesFilter, t.Race); Add(t.Mod != NpcChooserViewModel.AllModsFilter, t.Mod);
        Add(t.Search.Length > 0, $"search \"{t.Search}\"");
        return on.Count == 0 ? "no ticks" : "ticks: " + string.Join(", ", on);
    }
}
