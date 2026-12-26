using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;
using static NpcAppearanceManager.Core.Logging.MatchChecks;

namespace NpcAppearanceManager.App.ViewModels;

// Pick mods, the faces shown on every page with their mugshots and badges, Summary's cards, Favorites and Settings.
internal sealed partial class ScreenChecks
{
    internal sealed record ModLine(string Name, ModToggle Toggle, bool IsOff, int Faces, bool NotInstalled, bool FilesOnly);

    /// <summary>Pick mods: its list, what of it shows, Loadorder, and the selected mod's faces (null: none shown).</summary>
    internal sealed record ModPage(IReadOnlyList<ModLine> All, HashSet<string> Shown, IReadOnlyList<string>? Order, string? Selected, IReadOnlyList<FormKey>? Faces,
        string Search = "", bool HideEnabled = false, bool HideDisabled = false, bool HideFilesOnly = false);

    /// <summary>A face on the page: its mugshot's file, and how many NPCs its "In use" badge says (null: not looked at here).</summary>
    internal sealed record Tile(string Where, LookTileViewModel Face, string? From, DateTime? LoadedAt, int? InUse);

    public MugshotService? Service { get; init; }
    public ModPage? Mods { get; init; }
    public IReadOnlyList<Tile> Tiles { get; init; } = [];

    /// <summary>The NPC you're giving a face (badges leave it out): Pick faces' NPC, Copy faces' NPC 1.</summary>
    internal FormKey? Getting { get; init; }

    /// <summary>Summary's cards (the NPC and the face it gets) and the mods it asks you to install.</summary>
    internal (IReadOnlyList<(NpcRowViewModel? Npc, LookTileViewModel? Face, bool Copied, string Name)> Faces, IReadOnlyList<string> ToInstall)? Cards { get; init; }

    internal (IReadOnlyList<(FormKey Npc, string Face)> Shown, IReadOnlyList<FaceCopy> Saved)? Favorites { get; init; }

    private static ModPage? LookAtMods(MainViewModel main)
    {
        if (main.CurrentStep != Page.Mods || main.ModPicker is not { } p) return null;
        return new(p.Mods.Select(m => new ModLine(m.Name, m.Toggle, m.IsDisabled, m.FaceCount, m.IsNotInstalled, m.IsPluginless)).ToList(),
            p.ModsView.Cast<ModItem>().Select(m => m.Name).ToHashSet(), p.LoadOrder.Any(m => m.IsDragging) ? null : p.LoadOrder.Select(m => m.Name).ToList(),
            p.SelectedMod?.Name, p.Faces?.Select(t => t.Npc).ToList(), p.SearchText, p.HideEnabled, p.HideDisabled, p.HidePluginless);
    }

    private static List<Tile> LookAtTiles(MainViewModel main)
    {
        var c = main.Chooser!;
        var tiles = new List<Tile>();
        void Add(string where, IEnumerable<LookTileViewModel> faces, bool badges = true) =>
            tiles.AddRange(faces.Select(t => new Tile(where, t, t.ShownFrom, t.LoadedAt, badges ? c.UseOf(t).Count : null)));
        switch (main.CurrentStep)
        {
            case Page.Mods when main.ModPicker is { } p: Add("Pick mods", p.TileLines.Where(l => l.Loaded).SelectMany(l => l.Tiles)); break;
            case Page.Npcs: Add("Pick faces", c.Tiles); break;
            case Page.Copy when main.CopyFaces is { } f: Add("Copy faces", f.Tiles); break;
            case Page.Build when main.Build is { } b:
                Add("Summary", b.Picked.Concat(b.Copied).Concat(b.UseGroups.Concat(b.DontUseGroups).SelectMany(g => g.Entries.Made))
                    .SelectMany(e => new[] { e.Before, e.After }).OfType<LookTileViewModel>().Distinct(), badges: false);
                break;
        }
        if (main.IsFavoritesOpen && main.Favorites is { } saved) Add("Favorites", saved.Items.Select(i => i.Tile));
        return tiles;
    }

    private static (IReadOnlyList<(NpcRowViewModel?, LookTileViewModel?, bool, string)>, IReadOnlyList<string>)? LookAtSummary(MainViewModel main)
    {
        if (main.CurrentStep != Page.Build || main.Build is not { } b) return null;
        return (b.Picked.Select(e => (e.Before?.Row, e.After, false, e.BeforeName)).Concat(b.Copied.Select(e => (e.Before?.Row, e.After, true, e.BeforeName))).ToList(),
            b.ToInstall.Select(m => m.Name).ToList());
    }

    private static (IReadOnlyList<(FormKey, string)>, IReadOnlyList<FaceCopy>)? LookAtFavorites(MainViewModel main) =>
        main.IsFavoritesOpen && main.Favorites is { } f ? (f.Items.Select(i => (i.Row.Entry.FormKey, i.Face)).ToList(), main.Selections.Favorites.ToList()) : null;

    /// <summary>Settings, compared with what's saved: a tick or choice shown otherwise than NAM uses it.</summary>
    public static IEnumerable<string> Settings(MainViewModel main)
    {
        var (page, s) = (main.SettingsPage, main.Settings);
        var wrong = new List<string>();
        void Same<T>(string what, T shown, T saved) { if (!EqualityComparer<T>.Default.Equals(shown, saved)) wrong.Add($"{what} shows {shown}, saved is {saved}"); }
        Same("Hide page descriptions", page.HidePageDescriptions, s.HidePageDescriptions);
        Same("Use FaceFinder", page.UseFaceFinder, s.UseFaceFinder);
        Same("Download all FaceFinder mugshots", page.DownloadAllFaceFinder, s.DownloadAllFaceFinder);
        Same("Hide mods not installed", page.HideNotInstalled, s.HideNotInstalled);
        Same("Render all NPCs", page.RenderAllNpcs, s.RenderAllNpcs);
        Same("Exclude height", page.ExcludeHeight, s.ExcludeHeight);
        Same("Renderer", page.Generator.Kind, s.Generator);
        Same("Mod manager", page.Manager.Kind, main.Manager);
        Same("NAM profile", page.PicksProfile?.Id, s.PicksProfileInUse?.Id);
        foreach (var row in page.OwnSkinMods)
            Same($"Use own skin for {row.Mod}", row.IsTicked, main.Selections.OwnSkinMods.Contains(row.Mod, StringComparer.OrdinalIgnoreCase));
        Same("Hidden mods", string.Join(", ", page.HiddenMods.Select(m => m.Mod)), string.Join(", ", SettingsViewModel.InOrder(main.Selections.HiddenMods)));
        if (wrong.Count > 0) yield return $"Settings shows {wrong.Count:N0} things otherwise than they're saved: {Some(wrong)}.";
    }

    private IEnumerable<string> WrongMods()
    {
        if (Mods is not { } page) yield break;
        var faces = Rows.Where(r => !r.Entry.OnlyToCopy || r.Entry.FromDisabledMod).SelectMany(r => r.Entry.Looks.Select(l => (Look: l, Npc: r)))
            .GroupBy(f => f.Look.ModName).ToDictionary(g => g.Key, g => g.ToList());
        var installed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in Setup?.AllMods ?? []) installed.TryAdd(mod.Name, mod.IsEnabled);
        var set = Use.Concat(DontUse).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = page.All.GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.ToList());

        var missing = faces.Where(f => !listed.ContainsKey(f.Key)).Select(f => $"{f.Key} ({f.Value.Count:N0} faces)")
            .Concat(set.Where(m => !page.All.Any(l => string.Equals(l.Name, m, StringComparison.OrdinalIgnoreCase))).Select(m => $"{m} (set to {Word(Saved(m))})")).ToList();
        if (missing.Count > 0) yield return $"Pick mods leaves out {missing.Count:N0} mods: {Some(missing)}.";
        var extra = listed.Where(m => !faces.ContainsKey(m.Key) && !set.Contains(m.Key)).Select(m => $"{m.Key}: it has no faces and isn't set to anything")
            .Concat(listed.Where(m => m.Value.Count > 1).Select(m => $"{m.Key}: listed {m.Value.Count} times")).ToList();
        if (extra.Count > 0) yield return $"Pick mods lists {extra.Count:N0} mods it shouldn't: {Some(extra)}.";

        List<string> wrong = [], shown = [], hidden = [];
        foreach (var mod in page.All)
        {
            var its = faces.GetValueOrDefault(mod.Name) ?? [];
            if (mod.Toggle != Saved(mod.Name)) wrong.Add($"{mod.Name}: shown as {Word(mod.Toggle)}, saved as {Word(Saved(mod.Name))}");
            if (mod.Faces != its.Count) wrong.Add($"{mod.Name}: says {mod.Faces:N0} faces, has {its.Count:N0}");
            // Its faces can be named after a plugin when there's no mod folder (Vortex, no manager): nothing to compare then.
            var here = installed.TryGetValue(mod.Name, out var on);
            if (Setup != null && its.Count == 0 && mod.NotInstalled == here) wrong.Add($"{mod.Name}: shown as {(here ? "not installed, but it is" : "installed, but it isn't")}");
            if (here && its.Count > 0 && mod.IsOff == on) wrong.Add($"{mod.Name}: shown as {(mod.IsOff ? "off, but it's on" : "on, but it's off")} in the profile");
            if (mod.Name == page.Selected) continue; // stays while it's selected
            var filesOnly = its.Count > 0 && its.All(f => f.Look.IsFacesOnly);
            var why = page.HideEnabled && !mod.IsOff ? "Hide enabled is on and it's on" : page.HideDisabled && mod.IsOff ? "Hide disabled is on and it's off"
                : page.HideFilesOnly && filesOnly ? "Hide pluginless is on and it has no plugin"
                : page.Search.Length > 0 && !mod.Name.Contains(page.Search, StringComparison.CurrentCultureIgnoreCase) ? $"the search \"{page.Search}\" isn't in its name" : null;
            if (why != null && page.Shown.Contains(mod.Name)) shown.Add($"{mod.Name}: {why}");
            if (why == null && !page.Shown.Contains(mod.Name)) hidden.Add(mod.Name);
        }
        if (wrong.Count > 0) yield return $"Pick mods shows {wrong.Count:N0} things wrong: {Some(wrong)}.";
        if (shown.Count > 0) yield return $"Pick mods shows {shown.Count:N0} mods it should hide: {Some(shown)}.";
        if (hidden.Count > 0) yield return $"Pick mods hides {hidden.Count:N0} mods that nothing should hide: {Some(hidden)}.";

        var order = Use.Concat(DontUse).ToList();
        if (page.Order != null && !page.Order.SequenceEqual(order)) yield return $"Loadorder shows {string.Join(", ", page.Order.Take(20))}, but it's saved as {string.Join(", ", order.Take(20))}.";

        if (page is { Selected: { } selected, Faces: { } tiles })
        {
            var its = (faces.GetValueOrDefault(selected) ?? []).Select(f => f.Npc).ToList();
            var there = tiles.ToHashSet();
            var lost = its.Where(r => !there.Contains(r.Entry.FormKey)).Select(Name).ToList();
            var of = its.Select(r => r.Entry.FormKey).ToHashSet();
            var others = tiles.Where(t => !of.Contains(t)).Select(t => t.ToString()).ToList();
            if (lost.Count > 0) yield return $"Pick mods leaves out {lost.Count:N0} of {selected}'s faces: {Some(lost)}.";
            if (others.Count > 0) yield return $"Pick mods shows {others.Count:N0} faces for {selected} it doesn't have: {Some(others)}.";
        }

        ModToggle Saved(string mod) => Use.Contains(mod) ? ModToggle.Use : DontUse.Contains(mod) ? ModToggle.DontUse : ModToggle.Off;
        static string Word(ModToggle t) => t switch { ModToggle.Use => "Use", ModToggle.DontUse => "Don't use", _ => "nothing" };
    }

    /// <summary>The faces shown for an NPC: every face it has, once, the one the game shows marked, and each badge's count.</summary>
    private IEnumerable<string> WrongTiles(Dictionary<NpcRowViewModel, Set> set, HashSet<string> dontUse)
    {
        string? GameShows(NpcRowViewModel row) => set.TryGetValue(row, out var x) && x is { Pick: null, UseMod: null } && !row.Entry.OnlyToCopy
            && NpcRowViewModel.DefaultChoice(row.Entry) is var shown && !dontUse.Contains(shown) ? Same(row, shown) : null;

        foreach (var page in Tiles.Where(t => t.Where is "Pick faces" or "Copy faces" && t.Face.Row != null).GroupBy(t => (t.Where, Row: t.Face.Row!)))
        {
            var row = page.Key.Row;
            var keys = page.Where(t => !t.Face.IsUnavailable).Select(t => Same(row, t.Face.Key)).ToList();
            var wants = row.Entry.Looks.Select(l => Same(row, l.ModName)).Concat(row.ShownOnline.Select(o => o.ChoiceKey)).Distinct().Except(row.HiddenFaces()).ToList();
            var lost = wants.Where(k => !keys.Contains(k)).Select(Its).ToList();
            var twice = keys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => Its(g.Key)).ToList();
            if (lost.Count > 0) yield return $"{page.Key.Where} leaves out {lost.Count:N0} faces of {Name(row)}: {Some(lost)}.";
            if (twice.Count > 0) yield return $"{page.Key.Where} shows the same face of {Name(row)} twice: {Some(twice)}.";
            var white = page.Key.Where == "Copy faces" && set.TryGetValue(row, out var x) && x.Copy != null ? null : GameShows(row);
            foreach (var t in page)
            {
                if (t.Face.IsUnavailable || t.Face.Kind == TileKind.Missing) continue;
                var its = Same(row, t.Face.Key) == white;
                if (its != (t.Face.Border == TileBorder.GameShown)) yield return $"{page.Key.Where}, {Name(row)}: {Its(t.Face.Key)} is {(its ? "the face the game shows, but isn't marked so" : $"marked as the face the game shows, but that's {(white == null ? "none here" : Its(white))}")}.";
            }
        }

        var uses = new Dictionary<(FormKey, string), HashSet<FormKey>>();
        foreach (var (row, x) in set)
        {
            var (of, face) = x.Copy is { } c ? (RowOf(c.From), c.Face) : (row, x.Pick ?? x.UseMod);
            if (of == null || face == null) continue;
            var key = (of.Entry.FormKey, Same(of, face));
            if (!uses.TryGetValue(key, out var users)) uses[key] = users = [];
            users.Add(row.Entry.FormKey);
        }
        var badges = new List<string>();
        foreach (var t in Tiles)
        {
            if (t.InUse is not { } says || t.Face.Row is not { } row || t.Face.IsUnavailable || t.Face.Kind == TileKind.Missing || row.PendingOnlinePick != null || row.Entry.NotInstalled) continue;
            var key = Same(row, t.Face.Key);
            var users = uses.TryGetValue((row.Entry.FormKey, key), out var u) ? u.ToHashSet() : [];
            if (users.Count > 0 && set.TryGetValue(row, out var own) && own.Copy == null && GameShows(row) == key) users.Add(row.Entry.FormKey);
            if (Getting is { } getting) users.Remove(getting);
            if (users.Count != says) badges.Add($"{Name(row)}, {Its(t.Face.Key)}: says {says:N0}, it's used by {(users.Count == 0 ? "none" : string.Join(", ", users.Take(5)))}");
        }
        if (badges.Count > 0) yield return $"{badges.Count:N0} \"In use\" badges are wrong: {Some(badges.Distinct().ToList())}.";
    }

    private Dictionary<FormKey, NpcRowViewModel>? _byKey;
    private NpcRowViewModel? RowOf(FormKey npc) => (_byKey ??= Rows.ToDictionary(r => r.Entry.FormKey)).GetValueOrDefault(npc);

    /// <summary>Summary's cards show the face you set, and it asks for every mod that isn't installed.</summary>
    private IEnumerable<string> WrongCards(Dictionary<NpcRowViewModel, Set> set)
    {
        if (Cards is not { } page) yield break;
        var wrong = new List<string>();
        foreach (var (npc, face, copied, name) in page.Faces)
        {
            if (face?.Row == null) { wrong.Add($"{name}: its new face isn't shown"); continue; }
            var row = copied ? npc : face.Row;
            if (row == null || !set.TryGetValue(row, out var x) || face.Row.Entry.NotInstalled) continue;
            var (of, key) = x.Copy is { } c ? (c.From, c.Face) : (row.Entry.FormKey, x.Pick);
            if (key != null && (face.Row.Entry.FormKey != of || Same(face.Row, face.Key) != Same(face.Row, key)))
                wrong.Add($"{Name(row)}: shows {Its(face.Key)} of {face.Row.Entry.FormKey}, saved is {x.Says}");
        }
        if (wrong.Count > 0) yield return $"Summary shows another face than you set for {wrong.Count:N0} NPCs: {Some(wrong)}.";

        var installed = (Setup?.AllMods ?? []).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var needs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in Use.Concat(DontUse).Where(m => !installed.Contains(m))) needs.TryAdd(mod, "set in Pick mods");
        var unsure = false;
        foreach (var (row, x) in set)
        {
            var of = x.Copy is { } c ? RowOf(c.From) : row;
            if (of == null || (x.Copy?.Face ?? x.Pick) is not { } key) continue;
            if (OnlineLook.ModIdOf(key) is { } id)
            {
                if (of.Online.FirstOrDefault(o => o.Mod.Id == id) is { } online) needs.TryAdd(online.Mod.Name, Name(row));
                else unsure = true; // FaceFinder's list isn't there (or it's off), so the mod's name isn't known
            }
            else if (PickKeys.IsMissing(key, of.Entry.Looks) && !(of.Entry.NotInstalled && installed.Contains(PickKeys.NameOf(key)))) needs.TryAdd(PickKeys.NameOf(key), Name(row));
        }
        var asked = page.ToInstall.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = needs.Where(n => !asked.Contains(n.Key)).Select(n => $"{n.Key} ({n.Value})").ToList();
        var more = asked.Where(a => !needs.ContainsKey(a)).ToList();
        if (left.Count > 0) yield return $"Summary doesn't ask for {left.Count:N0} mods that aren't installed: {Some(left)}.";
        if (more.Count > 0 && !unsure) yield return $"Summary asks to install {more.Count:N0} mods nothing you set needs: {Some(more)}.";
    }

    private IEnumerable<string> WrongFavorites(Dictionary<FormKey, NpcRowViewModel> byKey)
    {
        if (Favorites is not { } f) yield break;
        var shown = f.Shown.Where(s => byKey.ContainsKey(s.Npc)).Select(s => (s.Npc, Same(byKey[s.Npc], s.Face))).ToHashSet();
        var lost = new List<string>();
        foreach (var saved in f.Saved)
            if (FormKey.TryFactory(saved.From, out var npc) && byKey.TryGetValue(npc, out var row) && PickKeys.Load(saved.Face, row.Entry.Looks) is var face
                && row.Entry.Looks.Any(l => l.ModName == face) && !shown.Contains((npc, Same(row, face)))) lost.Add($"{Name(row)}, {face}");
        if (lost.Count > 0) yield return $"Favorites leaves out {lost.Count:N0} faces you saved: {Some(lost)}.";
        if (f.Shown.Count > f.Saved.Count) yield return $"Favorites shows {f.Shown.Count:N0} faces, {f.Saved.Count:N0} are saved.";
    }

    /// <summary>Each mugshot shown is the one of that NPC's face from that mod, and none is missing that's saved.</summary>
    private IEnumerable<string> WrongPictures()
    {
        if (Service is not { } service) yield break;
        List<string> wrong = [], none = [], tags = [];
        foreach (var t in Tiles)
        {
            if (t.LoadedAt is not { } at) continue; // still loading
            var face = t.Face;
            var who = $"{t.Where}, {(face.Row is { } r ? Name(r) : face.Npc)}, {(face.IsOriginal ? $"its original ({face.ModName})" : face.ModName)}";
            if (face.Row is { } row && face.Npc != row.Entry.FormKey && !(face.IsOriginal && (row.Entry.Looks.Count == 0 || face.Npc == row.Entry.OriginalPicture?.Npc || face.Npc == row.Entry.OriginalBorrowedFrom)))
                wrong.Add($"{who}: it's the face of {face.Npc}");
            else if (t.From is { } from)
            {
                var nexusName = face.MissingKey is { } key && PickKeys.NexusIdOf(key) is { } nexus ? service.Catalog?.Mods.FirstOrDefault(m => m.NexusId == nexus)?.Name : null;
                if (service.WhyNotIts(from, face.ModName, face.Look, face.OnlineLook?.Face, face.Npc, nexusName) is { } why) wrong.Add($"{who}: {why}");
            }
            else if (face.NoPictureText == null)
            {
                var saved = face.MugshotPath ?? (face.OnlineLook is { } o ? service.FindSavedOnline(o.Face, face.Npc) : service.FindSaved(face.ModName, face.Look, face.Npc));
                if (saved != null && File.Exists(saved) && File.GetLastWriteTimeUtc(saved) < at) none.Add($"{who}: {saved}");
            }
            if (!face.IsUnavailable && service.TagOf(face.ModName, face.Look, face.Npc, t.From, face.IsOnline) is var tag && tag != face.FaceFinder)
                tags.Add($"{who}: {face.FaceFinder}, it should be {tag}");
        }
        if (wrong.Count > 0) yield return $"{wrong.Count:N0} mugshots aren't the face they're shown for: {Some(wrong)}.";
        if (tags.Count > 0) yield return $"{tags.Count:N0} \"FF\" tags are wrong: {Some(tags)}.";
        if (none.Count > 0) yield return $"{none.Count:N0} faces show no mugshot, though one is saved: {Some(none)}.";
    }
}
