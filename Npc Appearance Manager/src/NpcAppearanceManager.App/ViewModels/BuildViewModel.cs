using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Logging;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>A mod to install before saving: picked faces come from it.</summary>
public sealed partial class MissingMod(string name, string? url, IReadOnlyList<string> npcs, Action<string> report, Action? markInstalled = null, Func<string>? note = null)
{
    public string Name { get; } = name;
    public string? Url { get; } = url;

    /// <summary>No manager: "I've installed it", since NAM can't always tell a mod copied into Data.</summary>
    public bool CanMarkInstalled => markInstalled != null;

    [RelayCommand]
    private void MarkInstalled() => markInstalled?.Invoke();

    /// <summary>The NPCs you picked a face from this mod for.</summary>
    public IReadOnlyList<string> Npcs { get; } = npcs;
    public string Details => string.Join(" · ", new[] { note?.Invoke(), Npcs.Count == 0 ? null : (Npcs.Count == 1 ? NamText.Get("Summary / 1 NPC") : NamText.Get("Summary / NPCs", ("count", Npcs.Count.ToString("N0")))) }.OfType<string>());
    public string NpcList => string.Join(System.Environment.NewLine, Npcs);
    public bool HasUrl => Url != null;

    /// <summary>A mod NAM has no link for (not on Nexus): you reinstall it, or pick another face.</summary>
    public bool ShowsNoLink => Url == null && !CanMarkInstalled;

    [RelayCommand]
    private void Open() => UrlOpener.Open(Url, report);
}

/// <summary>One reason in Summary's "faces not used" line, and the mods and NPCs it's about.</summary>
public sealed record NotUsedLine(string Text, string Npcs);

/// <summary>One NPC on Summary: its face now → its new face, with names under them.</summary>
public sealed class SummaryEntry
{
    public required LookTileViewModel? Before { get; init; }
    public required LookTileViewModel? After { get; init; }
    public required string BeforeName { get; init; }

    /// <summary>The new name, only when the NPC was renamed.</summary>
    public string? AfterName { get; init; }

    /// <summary>Under the new face: the new name (amber), or the NPC's own name when it wasn't renamed.</summary>
    public string ShownName => AfterName ?? BeforeName;

    public bool IsRenamed => AfterName != null;

    /// <summary>The mod the new face comes from.</summary>
    public required string AfterMod { get; init; }

    /// <summary>The new face's "In use" badge: the other NPCs that use it too (none: no badge), listed when hovered.</summary>
    public TileUse InUse { get; init; }
    public string? InUseText { get; init; }
    public string InUseLabel { get; init; } = "";
}

/// <summary>
/// Summary's folded line for one Pick mods toggle: a mod and the NPCs it changes. Their mugshots load when it's opened.
/// </summary>
public sealed partial class SummaryGroup(string name, IReadOnlyList<NpcRowViewModel> rows, Func<NpcRowViewModel, SummaryEntry> card, Action<string, bool> opened) : ObservableObject
{
    public string Name { get; } = name;
    public int Count => rows.Count;
    internal IReadOnlyList<NpcRowViewModel> Rows => rows;
    public string Header => $"{Name} · {(Count == 1 ? NamText.Get("Summary / 1 NPC") : NamText.Get("Summary / NPCs", ("count", Count.ToString("N0"))))}";

    /// <summary>The NPCs' cards, none until the line is opened. Each is made when it comes on screen (a mod can have thousands), but the list is as long as it will be from the start.</summary>
    [ObservableProperty] private MadeWhenShown<SummaryEntry> _entries = new(0, _ => throw new InvalidOperationException());

    private void MakeCards()
    {
        if (Entries.Count > 0) return;
        var sorted = rows.OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        Entries = new(sorted.Count, i => card(sorted[i]));
    }

    [ObservableProperty] private bool _isOpen;

    partial void OnIsOpenChanged(bool value)
    {
        if (value) MakeCards();
        opened(Name, value);
    }
}

/// <summary>Step 4, Summary: every NPC whose face or name changes, and Save, which puts the picks in the game.</summary>
public partial class BuildViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _pictures;

    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _savedMessage = "";
    [ObservableProperty] private bool _hasUnsaved;

    /// <summary>The picks were saved and nothing changed since: "Saved." shows above Save.</summary>
    [ObservableProperty] private bool _justSaved;

    public ObservableCollection<SummaryEntry> Picked { get; } = [];
    public ObservableCollection<SummaryEntry> Copied { get; } = [];

    /// <summary>After your picks, folded: NPCs given a face by a "Use for its NPCs" mod, one line per mod (in Pick mods' order).</summary>
    public ObservableCollection<SummaryGroup> UseGroups { get; } = [];

    /// <summary>After those, folded: NPCs whose face a "Don't use" mod would give, one line per mod (in the order they were set).</summary>
    public ObservableCollection<SummaryGroup> DontUseGroups { get; } = [];

    [ObservableProperty] private bool _isUseOpen;
    [ObservableProperty] private bool _isDontUseOpen;

    partial void OnIsUseOpenChanged(bool value)
    {
        _selections.Pages.UseListOpen = value;
        _main.SaveSettingsSoon();
    }

    partial void OnIsDontUseOpenChanged(bool value)
    {
        _selections.Pages.DontUseListOpen = value;
        _main.SaveSettingsSoon();
    }
    partial void OnIsNotUsedOpenChanged(bool value)
    {
        _selections.Pages.NotUsedOpen = value;
        _main.SaveSettingsSoon();
    }

    /// <summary>The picked faces the last Save left out: one folded line, a line per reason inside.</summary>
    public ObservableCollection<NotUsedLine> NotUsed { get; } = [];
    [ObservableProperty] private string _notUsedTitle = "";
    [ObservableProperty] private bool _isNotUsedOpen;

    /// <summary>What the last Save left out. With changes you haven't saved it may not be true anymore, so then it isn't shown.</summary>
    private void ShowNotUsed()
    {
        NotUsed.Clear();
        var left = HasUnsaved ? [] : _selections.NotUsed;
        if (left.Count > 0)
        {
            var names = (_main.Chooser?.Rows ?? []).ToDictionary(r => r.Entry.FormKey.ToString(), r => r.DisplayName, StringComparer.OrdinalIgnoreCase);
            string Names(NotUsedFaces f) => string.Join(", ", f.Npcs.Select(n => names.GetValueOrDefault(n, n)).Order(StringComparer.CurrentCultureIgnoreCase));
            foreach (var why in left.GroupBy(l => (l.Reason, l.Plugin)).OrderByDescending(g => g.Sum(l => l.Npcs.Count)).ThenBy(g => g.Key.Plugin, StringComparer.CurrentCultureIgnoreCase))
                NotUsed.Add(new NotUsedLine(
                    why.Key.Reason switch
                    {
                        NotUsedReason.FaceMesh => NamText.Get("Summary / Not used: face mesh"),
                        NotUsedReason.NoRecord => NamText.Get("Summary / Not used: no record"),
                        NotUsedReason.Plugin => NamText.Get("Summary / Not used: plugin", ("plugin", why.Key.Plugin)),
                        NotUsedReason.OriginalRecord => NamText.Get("Summary / Not used: original record"),
                        _ => NamText.Get("Summary / Not used: dependency", ("plugin", why.Key.Plugin)),
                    },
                    string.Join(System.Environment.NewLine, why.OrderBy(l => l.Mod, StringComparer.CurrentCultureIgnoreCase)
                        .Select(l => l.Reason == NotUsedReason.Dependency ? NamText.Get("Summary / Dependency needed by", ("mod", l.Mod), ("npcs", Names(l))) : $"{l.Mod} · {Names(l)}"))));
        }
        var count = left.SelectMany(l => l.Npcs).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        NotUsedTitle = count == 1 ? NamText.Get("Summary / 1 face not used") : NamText.Get("Summary / Faces not used", ("count", count.ToString("N0")));
    }

    public bool HasUseGroups => UseGroups.Count > 0;
    public bool HasDontUseGroups => DontUseGroups.Count > 0;

    /// <summary>Mods you picked faces from but don't have installed; Save waits until they are.</summary>
    public ObservableCollection<MissingMod> ToInstall { get; } = [];

    public string PickedTitle => NamText.Get("Summary / Picked faces", ("count", (Picked.Count + UseGroups.Concat(DontUseGroups).Sum(g => g.Count)).ToString("N0")));
    public string CopiedTitle => NamText.Get("Summary / Copied faces", ("count", Copied.Count.ToString("N0")));

    /// <summary>
    /// Save waits only for the mods you picked faces from. SKSE, Address Library and NAM's own plugin are required with
    /// the mod anyway, so NAM doesn't look for them.
    /// </summary>
    public bool CanSave => ToInstall.Count == 0 && !IsSaving && !IsUpdating;

    /// <summary>Your mods changed and NAM is reading them again: Save waits until it has.</summary>
    [ObservableProperty] private bool _isUpdating;

    partial void OnIsUpdatingChanged(bool value)
    {
        LiveText.Set(_main, "UpdatingText", () => _main.UpdatingText = value ? NamText.Get("Summary / Updating") : null);
        if (value) LiveText.Set(this, "ProgressText", () => ProgressText = NamText.Get("Summary / Updating"));
        else if (ProgressText == NamText.Get("Summary / Updating")) LiveText.Set(this, "ProgressText", () => ProgressText = "");
        NotifySave();
    }

    partial void OnHasUnsavedChanged(bool value) => NotifySave();

    /// <summary>"Add-ons": the add-ons you answered (ticked, or asked about), to change which ones are used.</summary>
    public bool HasAddOnAnswers => _selections.AddOnsAsked.Count > 0 || _selections.AddOns.Count > 0;

    [RelayCommand]
    private void EditAddOns()
    {
        var selections = _selections;
        // Ticks from before NAM noted what it asked are answers too.
        var groups = selections.AddOnsAsked.Concat(selections.AddOns)
            .Select(k => k.Split('|', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new AddOnGroup(g.Key, g.Select(p => p[1]).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList())
            {
                LikeAnotherFace = g.Select(p => p[1]).Where(a => selections.AddOnsLikelyNot.Contains(AddOnScan.Key(g.Key, a), StringComparer.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
            })
            .ToList();
        var window = new AddOnsWindow(groups, selections.AddOns, editing: true) { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() != true) return;
        var shown = groups.SelectMany(g => g.AddOns.Select(a => AddOnScan.Key(g.FaceMod, a))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        selections.AddOns.RemoveAll(shown.Contains);
        selections.AddOns.AddRange(window.Ticked);
        selections.AddOnsAsked.RemoveAll(shown.Contains);
        selections.AddOnsAsked.AddRange(shown);
        _main.SaveSettings();
        RefreshSummary();
    }

    partial void OnIsSavingChanged(bool value) => NotifySave();

    private void NotifySave()
    {
        OnPropertyChanged(nameof(CanSave));
        SaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The picks this page was made for: they stay its own while NAM changes to another picks profile.</summary>
    private readonly ProfileSelections _selections;

    /// <summary>Where this page's scrollbars, dividers, sizes and folds are kept (see Views.Remember).</summary>
    public Views.ViewMemory Memory { get; }

    public BuildViewModel(MainViewModel main)
    {
        _main = main;
        _selections = main.Selections;
        Memory = main.MemoryOf(_selections);
        _isUseOpen = _selections.Pages.UseListOpen;
        _isDontUseOpen = _selections.Pages.DontUseListOpen;
        _isNotUsedOpen = _selections.Pages.NotUsedOpen;
    }

    /// <summary>
    /// Save's lines for NAM.log, one per kind instead of one per NPC: the same add-on question or warning about many NPCs
    /// becomes one line with how many, and a few of them by name.
    /// </summary>
    public static IEnumerable<string> Grouped(IEnumerable<string> lines)
    {
        var groups = new List<(string Key, string Line, List<string> Npcs)>();
        foreach (var line in lines)
        {
            string key, npc;
            var at = line.IndexOf(": it changes ", StringComparison.Ordinal);
            if (line.StartsWith("Asking whether", StringComparison.Ordinal) && at > 0)
            {
                key = line[..at];
                npc = line[(at + ": it changes ".Length)..].Split("'s ")[0];
            }
            else if (System.Text.RegularExpressions.Regex.Match(line, @"^(?<who>.+?) \((?<key>[0-9A-Fa-f]{6}:[^)]+)\)(?<rest>.*)$") is { Success: true } m)
            {
                key = "\u0001" + m.Groups["rest"].Value;
                npc = m.Groups["who"].Value;
            }
            else { key = line; npc = ""; }
            var group = groups.FindIndex(g => g.Key == key);
            if (group < 0) groups.Add((key, line, [npc]));
            else groups[group].Npcs.Add(npc);
        }
        foreach (var (key, line, npcs) in groups)
        {
            if (npcs.Count == 1) { yield return line; continue; }
            var some = string.Join(", ", npcs.Take(3)) + (npcs.Count > 3 ? ", ..." : "");
            yield return key.StartsWith('\u0001')
                ? $"{npcs.Count} NPCs{key[1..]} ({some})"
                : $"{key}: it changes {npcs.Count} NPCs ({some}).";
        }
    }

    /// <summary>Fills Summary from the current picks.</summary>
    public void RefreshSummary()
    {
        var chooser = _main.Chooser;
        if (chooser == null || _main.Setup == null || _main.Index == null) return;

        _pictures?.Cancel();
        _pictures = new CancellationTokenSource();
        Picked.Clear();
        Copied.Clear();
        UseGroups.Clear();
        DontUseGroups.Clear();
        var tiles = new List<LookTileViewModel>();
        var byUse = new Dictionary<string, List<NpcRowViewModel>>();
        var byDontUse = new Dictionary<string, List<NpcRowViewModel>>();
        // Only what you set (picks, copies, names, and the NPCs your teal and red mods have faces for), never what the
        // game would show: that depends on the profile's mods, this is the same in every profile. Only those NPCs:
        // building every NPC's faces (thousands) would freeze the window.
        string? RedMod(NpcRowViewModel r) => r.HasCopy || r.IsPicked || r.IsTeal ? null
            : _selections.DontUseMods.FirstOrDefault(m => r.Entry.Looks.Any(l => l.ModName == m));
        foreach (var row in chooser.Rows.Where(r => r.HasCopy || r.IsPicked || r.IsTeal || r.CustomName != null || RedMod(r) != null))
        {
            // From a Pick mods toggle, not your pick: in its mod's folded line, its cards made when that's opened.
            var red = RedMod(row);
            var groups = row.HasCopy || row.IsPicked ? null : row.IsTeal ? byUse : red != null ? byDontUse : null;
            if (groups != null)
            {
                var mod = row.IsTeal ? row.UseMod! : red!;
                if (!groups.TryGetValue(mod, out var list)) groups[mod] = list = [];
                list.Add(row);
                continue;
            }
            var before = chooser.FaceTile(row, NpcRowViewModel.DefaultChoice(row.Entry));
            if (row.Copy is { } copy)
            {
                var after = chooser.FaceTile(copy.From, copy.Face);
                var (use, useText, uses) = after == null ? (TileUse.None, null, 0) : chooser.UseOf(after, row.Entry.FormKey);
                Copied.Add(new SummaryEntry
                {
                    InUse = use,
                    InUseText = useText,
                    InUseLabel = LookTileViewModel.Label(uses),
                    Before = before,
                    After = after,
                    BeforeName = row.Entry.DisplayName,
                    AfterName = row.CustomName,
                    AfterMod = row.CopyText ?? "",
                });
                tiles.AddRange(new[] { before, after }.OfType<LookTileViewModel>());
            }
            else
            {
                var after = row.IsPicked ? chooser.FaceTile(row, row.ChosenMod) : before;
                var (use, useText, uses) = after == null ? (TileUse.None, null, 0) : chooser.UseOf(after, row.Entry.FormKey);
                Picked.Add(new SummaryEntry
                {
                    InUse = use,
                    InUseText = useText,
                    InUseLabel = LookTileViewModel.Label(uses),
                    Before = before,
                    After = after,
                    BeforeName = row.Entry.DisplayName,
                    AfterName = row.CustomName,
                    AfterMod = row.ChoiceText,
                });
                tiles.AddRange(new[] { before, after }.OfType<LookTileViewModel>().Distinct());
            }
        }
        chooser.LoadTiles(tiles, _pictures.Token);
        var token = _pictures.Token;
        SummaryEntry Card(NpcRowViewModel row)
        {
            var after = chooser.FaceTile(row, row.ChosenMod);
            var (use, useText, uses) = after == null ? (TileUse.None, null, 0) : chooser.UseOf(after, row.Entry.FormKey);
            var card = new SummaryEntry
            {
                Before = chooser.FaceTile(row, NpcRowViewModel.DefaultChoice(row.Entry)),
                After = after,
                BeforeName = row.Entry.DisplayName,
                AfterName = row.CustomName,
                AfterMod = row.ChoiceText,
                InUse = use,
                InUseText = useText,
                InUseLabel = LookTileViewModel.Label(uses),
            };
            chooser.LoadTiles(new[] { card.Before, card.After }.OfType<LookTileViewModel>().ToList(), token);
            return card;
        }
        // The mods you left open are open again (their cards only made while Summary is the page you're on).
        SummaryGroup Group(string mod, List<NpcRowViewModel> list, string kept) => new(mod, list, Card, (name, open) => Memory.Set(kept, name, open))
        {
            IsOpen = _main.CurrentStep == Page.Build && Memory.List(kept).Contains(mod),
        };
        foreach (var mod in _selections.UseMods)
            if (byUse.TryGetValue(mod, out var list)) UseGroups.Add(Group(mod, list, ViewState.UseMods));
        foreach (var mod in _selections.DontUseMods)
            if (byDontUse.TryGetValue(mod, out var list)) DontUseGroups.Add(Group(mod, list, ViewState.DontUseMods));
        OnPropertyChanged(nameof(HasUseGroups));
        OnPropertyChanged(nameof(HasDontUseGroups));
        OnPropertyChanged(nameof(PickedTitle));
        OnPropertyChanged(nameof(CopiedTitle));

        ToInstall.Clear();
        bool noManager = _main.Setup.IsNoManager;
        var lines = new List<(string Name, string? Url, List<string> Npcs, Action? MarkInstalled, Func<string>? Note)>();
        foreach (var (mod, npcs) in chooser.OnlinePicks())
            lines.Add((mod.Name, mod.Url, npcs, noManager ? () => _ = MarkInstalledAsync(mod.Id) : null, null));
        // Mods you picked faces from, or whose NPCs you set something for, that aren't installed: Nexus ones link to their page.
        foreach (var (name, url, npcs) in chooser.MissingPicks()) lines.Add((name, url, npcs, null, null));
        // Pick mods' "Use" and "Don't use" mods that aren't installed: one line each, with what you set it to.
        var installed = _main.Setup.AllMods.Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? ModUrl(string mod) => _selections.KnownModIds.TryGetValue(mod, out var id) ? $"https://www.nexusmods.com/skyrimspecialedition/mods/{id}" : null;
        foreach (var mod in _selections.UseMods.Where(m => !installed.Contains(m)))
            lines.Add((mod, ModUrl(mod), [], null, () => NamText.Get("Summary / Missing mod: use")));
        foreach (var mod in _selections.DontUseMods.Where(m => !installed.Contains(m)))
            lines.Add((mod, ModUrl(mod), [], null, () => NamText.Get("Summary / Missing mod: don't use")));
        // One line per mod, whichever steps need it.
        foreach (var g in lines.GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
            ToInstall.Add(new MissingMod(g.Key, g.Select(l => l.Url).FirstOrDefault(u => u != null),
                g.SelectMany(l => l.Npcs).Distinct().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList(), ShowMessage,
                g.Select(l => l.MarkInstalled).FirstOrDefault(a => a != null), g.Select(l => l.Note).FirstOrDefault(n => n != null)));

        HasUnsaved = !string.Equals(PicksText(), _selections.SavedPicks ?? "", StringComparison.OrdinalIgnoreCase);
        if (HasUnsaved) JustSaved = false;
        ShowNotUsed();
        OnPropertyChanged(nameof(HasAddOnAnswers));
        NotifySave();
    }

    /// <summary>
    /// What you set (picks, copies, names, teal and red mods, ticked add-ons, options), as one text to compare with what was
    /// saved last. Never what the game would show (that depends on the profile's mods): switching profiles changes nothing.
    /// </summary>
    private string PicksText()
    {
        var s = _selections;
        return ModRenames.SavedText.Sort(s.Choices.Select(p => $"pick {p.Key}={p.Value}")
        .Concat(s.Copies.Select(c => $"copy {c.Key}={c.Value.From} {c.Value.Face}"))
        .Concat(s.Names.Select(n => $"name {n.Key}={n.Value}"))
        .Concat(s.UseMods.Select((m, i) => ModRenames.SavedText.Use(i, m)))
        .Concat(s.DontUseMods.Select(ModRenames.SavedText.DontUse))
        .Concat(s.AddOns.Select(ModRenames.SavedText.AddOn))
        .Concat(s.OwnSkinMods.Select(ModRenames.SavedText.OwnSkin))
        .Concat(_main.Settings.ExcludeHeight ? ["exclude height"] : []));
    }

    /// <summary>The NPCs you set (amber picks, teal faces and copies): Save writes them whatever the game shows now.</summary>
    private HashSet<Mutagen.Bethesda.Plugins.FormKey> YourNpcs(NpcChooserViewModel chooser) =>
        chooser.Rows.Where(r => chooser.CanSaveFace(r) && r.IsSet).Select(r => r.Entry.FormKey).ToHashSet();

    /// <summary>
    /// NPCs a "Don't use" mod has a face for that you didn't set: each of their other faces, highest priority first, with
    /// its mod's folder name, and their original last (""). In game the game part uses the highest one that's on in the
    /// profile being played, never what's on now.
    /// </summary>
    private Dictionary<Mutagen.Bethesda.Plugins.FormKey, IReadOnlyList<(Core.Scanning.NpcLook Look, string Mod)>> NextInLine(NpcChooserViewModel chooser)
    {
        var red = _selections.DontUseMods.ToHashSet();
        var result = new Dictionary<Mutagen.Bethesda.Plugins.FormKey, IReadOnlyList<(Core.Scanning.NpcLook, string)>>();
        if (red.Count == 0) return result;
        foreach (var row in chooser.Rows)
        {
            var entry = row.Entry;
            if (!chooser.CanSaveFace(row) || row.IsSet || !entry.Looks.Any(l => red.Contains(l.ModName))) continue;
            var faces = entry.Looks
                .Where(l => l.Faces.HasNif && !red.Contains(l.ModName) && !l.IsOriginal && !l.Source.Mod.IsGameDataFolder && l != entry.Original)
                .OrderByDescending(l => l.Source.Mod.Priority)
                .Select(l => (l, Path.GetFileName(l.Source.Mod.Path.TrimEnd(Path.DirectorySeparatorChar))))
                .ToList();
            if (entry.Original is { Faces.HasNif: true } original) faces.Add((original, ""));
            if (faces.Count > 0) result[entry.FormKey] = faces;
        }
        return result;
    }

    /// <summary>"Use own skin": the NPCs it can be for (amber picks, teal faces and copies); Save uses it for those whose face mod is ticked.</summary>
    private static HashSet<Mutagen.Bethesda.Plugins.FormKey> OwnSkinNpcs(NpcChooserViewModel chooser) =>
        chooser.Rows.Where(r => chooser.CanSaveFace(r) && r.IsSet).Select(r => r.Entry.FormKey).ToHashSet();

    /// <summary>The line above Save.</summary>
    private void ShowMessage(string message) => LiveText.Set(this, "SavedMessage", () => SavedMessage = message);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var setup = _main.Setup;
        var chooser = _main.Chooser;
        if (setup == null || chooser == null || _main.Index == null || chooser.OnlinePicks().Count > 0 || chooser.MissingPicks().Count > 0)
        {
            NamLog.Write($"Save did nothing: {(setup == null || chooser == null || _main.Index == null ? "nothing is loaded" : $"{chooser.OnlinePicks().Count} picks aren't installed, {chooser.MissingPicks().Count} are missing")}.");
            return;
        }

        chooser.SaveChoices();
        NamLog.Run("Save started");
        SetupLog.Settings(_main.Settings);
        SetupLog.ModList(setup);
        IsSaving = true;
        ShowMessage("");
        JustSaved = false;
        LiveText.Set(this, "ProgressText", () => ProgressText = NamText.Get("Summary · Save / Looking for add-ons"));
        try
        {
            var choices = chooser.GetChoices();
            var index = _main.Index!;
            var preScan = _main.PreScan;
            var ownSkin = OwnSkinNpcs(chooser);
            var ownSkinMods = _selections.OwnSkinMods.ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The old "Use own skin" checkbox, before any Save checked the faces: every face mod, as it was.
            if (_main.Settings.UseOwnSkin) ownSkinMods.UnionWith(MainViewModel.OwnSkinFaces(chooser).Select(f => f.Mod));
            var ownSkinKnown = new Dictionary<string, OwnSkinFit>(_selections.OwnSkinChecked, StringComparer.OrdinalIgnoreCase);
            var yours = YourNpcs(chooser);
            // Only the faces that get written have add-ons to ask about, not every NPC's face as it is now.
            var clock = Stopwatch.StartNew();
            var addOns = await Task.Run(() => AddOnScan.Find(setup, preScan, index, PicksWriter.PicksToWrite(index, choices, yours: yours)));
            NamLog.Write($"Save: add-on check took {clock.Elapsed.TotalSeconds:0.00} s.");

            var selections = _selections;
            var progress = new Progress<string>(m => LiveText.Set(this, "ProgressText", () => ProgressText = m));
            PicksRequest Request() => new()
            {
                Setup = setup,
                Index = index,
                Choices = choices,
                Names = chooser.GetNames(),
                SavedFolder = StorageLocation.Current,
                ListFolder = PicksProfiles.FolderOf(_main.Settings.PicksProfileInUse?.Id),
                AddOns = addOns,
                AddOnTicks = selections.AddOns.ToHashSet(StringComparer.OrdinalIgnoreCase),
                AddOnsAsked = selections.AddOnsAsked.ToHashSet(StringComparer.OrdinalIgnoreCase),
                Mods = preScan,
                OwnSkin = ownSkin,
                OwnSkinMods = ownSkinMods,
                OwnSkinKnown = ownSkinKnown,
                Yours = yours,
                NextInLine = NextInLine(chooser),
                ExcludeHeight = _main.Settings.ExcludeHeight,
            };

            LiveText.Set(this, "ProgressText", () => ProgressText = NamText.Get("Summary · Save / Saving"));
            var report = await Task.Run(() => PicksWriter.Write(Request(), progress));

            // Add-ons NAM can't link to their face mod, not asked about before: you say which to use, then it saves.
            if (report.Questions.Count > 0)
            {
                foreach (var why in Grouped(report.Warnings.Where(w => w.StartsWith("Asking whether", StringComparison.Ordinal)))) NamLog.Write("Save: " + why);
                LiveText.Set(this, "ProgressText", () => ProgressText = "");
                var window = new AddOnsWindow(report.Questions, selections.AddOns) { Owner = Application.Current.MainWindow };
                if (window.ShowDialog() != true)
                {
                    NamLog.Write("Save stopped: the add-ons window was closed without an answer.");
                    return;
                }
                var shown = report.Questions.SelectMany(g => g.AddOns.Select(a => AddOnScan.Key(g.FaceMod, a))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                selections.AddOns.RemoveAll(shown.Contains);
                selections.AddOns.AddRange(window.Ticked);
                selections.AddOnsAsked.RemoveAll(shown.Contains);
                selections.AddOnsAsked.AddRange(shown);
                _main.SaveSettings();
                LiveText.Set(this, "ProgressText", () => ProgressText = NamText.Get("Summary · Save / Saving"));
                // None ticked: what was worked out is already right. A ticked one changes what's served: worked out again.
                if (report.Finish is { } finish && !window.Ticked.Any(shown.Contains)) await Task.Run(finish);
                else report = await Task.Run(() => PicksWriter.Write(Request(), progress));
            }
            // Which answers get "Probably not an add-on" in Summary's "Add-ons".
            selections.AddOnsLikelyNot = report.LikelyNotAddOns.ToList();
            // Which faces your skin fits, for Settings' "Use own skin" list.
            foreach (var (face, fit) in report.OwnSkinChecked) selections.OwnSkinChecked[face] = fit;
            // The faces left out, by why and their mod, for Summary's line.
            selections.NotUsed = report.NotUsed.SelectMany(f => f.Value.Select(p => (Npc: f.Key.ToString(), Part: p)))
                .GroupBy(x => x.Part)
                .Select(g => new NotUsedFaces { Reason = g.Key.Reason, Plugin = g.Key.Plugin, Mod = g.Key.Mod, Npcs = g.Select(x => x.Npc).Distinct().ToList() })
                .ToList();
            _main.OwnSkinList(); // the old "Use own skin" checkbox ticks the listed mods now they're checked
            NamLog.Write($"Save: {report.NpcsChanged} faces picked, {report.FacesCopied} copied, {report.NpcsRenamed} renamed, " +
                         $"{report.FilesServed} files served, {report.FormsMade} forms made.");
            foreach (var warning in Grouped(report.Warnings.Where(w => !w.StartsWith("Asking whether", StringComparison.Ordinal)))) NamLog.Write("Save warning: " + warning);
            NamLog.Write("Save took " + string.Join(", ", report.Timings.Select(t => $"{t.Step} {t.Seconds:0.00} s")) + $" (meshes read {report.MeshesRead}, remembered {report.MeshesReused})");

            // An original you picked that the game shows anyway needs no line in the list.
            var shownAlready = index.Npcs.Where(n => !choices.ContainsKey(n.FormKey) && n.DefaultLook == null).Select(n => n.FormKey);
            MatchChecks.Saved(Path.Combine(PicksProfiles.FolderOf(_main.Settings.PicksProfileInUse?.Id), PicksWriter.ListFile),
                yours.Except(shownAlready).Except(report.NotUsed.Keys).ToList(), report.Warnings);

            _selections.SavedPicks = PicksText();
            OnPropertyChanged(nameof(HasAddOnAnswers));
            _main.SaveSettings();
            HasUnsaved = false;
            JustSaved = true;
            ShowNotUsed();
        }
        catch (Exception ex)
        {
            NamLog.Write("Save failed: " + ex);
            Views.Message.Show(Application.Current.MainWindow!, NamText.Get("Summary · Save / Saving failed", ("error", ex.Message)), AppSettings.AppName,
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            LiveText.Set(this, "ProgressText", () => ProgressText = "");
            IsSaving = false;
        }
    }

    /// <summary>No manager, "I've installed it": FaceFinder's mod counts as copied into Data from now on, and the mods are read again.</summary>
    private async Task MarkInstalledAsync(int faceFinderModId)
    {
        var byHand = _selections.InstalledByHand;
        if (!byHand.Contains(faceFinderModId)) byHand.Add(faceFinderModId);
        _main.SaveSettings();
        await _main.LoadNpcsAsync();
        _main.ShowPage(Page.Build);
    }

    [RelayCommand] private void Back() => _main.ShowPage(Page.Copy);
}
