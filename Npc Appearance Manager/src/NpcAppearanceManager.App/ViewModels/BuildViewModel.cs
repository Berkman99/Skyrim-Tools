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

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>A mod to install before saving: picked faces come from it.</summary>
public sealed partial class MissingMod(string name, string? url, IReadOnlyList<string> npcs, Action<string> report, Action? markInstalled = null)
{
    public string Name { get; } = name;
    public string? Url { get; } = url;

    /// <summary>No manager: "I've installed it", since NAM can't always tell a mod copied into Data.</summary>
    public bool CanMarkInstalled => markInstalled != null;

    [RelayCommand]
    private void MarkInstalled() => markInstalled?.Invoke();

    /// <summary>The NPCs you picked a face from this mod for.</summary>
    public IReadOnlyList<string> Npcs { get; } = npcs;
    public string Details => Npcs.Count == 1 ? "1 NPC" : $"{Npcs.Count:N0} NPCs";
    public string NpcList => string.Join(System.Environment.NewLine, Npcs);
    public bool HasUrl => Url != null;

    /// <summary>A mod NAM has no link for (not on Nexus): you reinstall it, or pick another face.</summary>
    public bool ShowsNoLink => Url == null && !CanMarkInstalled;

    [RelayCommand]
    private void Open() => UrlOpener.Open(Url, report);
}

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
}

/// <summary>
/// Summary's folded line for one Pick mods toggle: a mod and the NPCs it changes. Their mugshots load when it's opened.
/// </summary>
public sealed partial class SummaryGroup(string name, IReadOnlyList<NpcRowViewModel> rows, Func<IReadOnlyList<NpcRowViewModel>, IReadOnlyList<SummaryEntry>> cards) : ObservableObject
{
    public string Name { get; } = name;
    public int Count => rows.Count;
    public string Header => $"{Name} · {(Count == 1 ? "1 NPC" : $"{Count:N0} NPCs")}";

    /// <summary>The NPCs' cards, made the first time the line is opened.</summary>
    [ObservableProperty] private IReadOnlyList<SummaryEntry> _entries = [];

    [ObservableProperty] private bool _isOpen;

    partial void OnIsOpenChanged(bool value)
    {
        if (value && Entries.Count == 0) Entries = cards(rows);
    }
}

/// <summary>A requirement that isn't installed, with its page.</summary>
public sealed partial class Requirement(string name, string url, Action<string> report)
{
    public string Name { get; } = name;

    [RelayCommand]
    private void Open() => UrlOpener.Open(url, report);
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
    public ObservableCollection<Requirement> Missing { get; } = [];

    /// <summary>After your picks, folded: NPCs given a face by a "Use for its NPCs" mod, one line per mod (in Pick mods' order).</summary>
    public ObservableCollection<SummaryGroup> UseGroups { get; } = [];

    /// <summary>After those, folded: NPCs whose face a "Don't use" mod would give, one line per mod (in the order they were set).</summary>
    public ObservableCollection<SummaryGroup> DontUseGroups { get; } = [];

    [ObservableProperty] private bool _isUseOpen;
    [ObservableProperty] private bool _isDontUseOpen;
    public bool HasUseGroups => UseGroups.Count > 0;
    public bool HasDontUseGroups => DontUseGroups.Count > 0;

    /// <summary>Mods you picked faces from but don't have installed; Save waits until they are.</summary>
    public ObservableCollection<MissingMod> ToInstall { get; } = [];

    public string PickedTitle => $"Picked faces ({Picked.Count + UseGroups.Concat(DontUseGroups).Sum(g => g.Count):N0})";
    public string CopiedTitle => $"Copied faces ({Copied.Count:N0})";

    /// <summary>
    /// Save waits only for what's required: SKSE, Address Library and the mods you picked faces from. With nothing changed
    /// since the last Save (picks, copies, names and add-ons), there's nothing to save.
    /// </summary>
    public bool CanSave => Missing.Count == 0 && ToInstall.Count == 0 && !NamSkseMissing && !IsSaving;

    partial void OnHasUnsavedChanged(bool value) => NotifySave();

    /// <summary>"Add-ons": the add-ons you answered (ticked, or asked about), to change which ones are used.</summary>
    public bool HasAddOnAnswers => _main.Selections.AddOnsAsked.Count > 0 || _main.Selections.AddOns.Count > 0;

    [RelayCommand]
    private void EditAddOns()
    {
        var selections = _main.Selections;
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

    /// <summary>NAM's game part (it comes with the NAM download) isn't in any mod or Data.</summary>
    [ObservableProperty] private bool _namSkseMissing;

    partial void OnNamSkseMissingChanged(bool value) => NotifySave();

    partial void OnIsSavingChanged(bool value) => NotifySave();

    private void NotifySave()
    {
        OnPropertyChanged(nameof(CanSave));
        SaveCommand.NotifyCanExecuteChanged();
    }

    public BuildViewModel(MainViewModel main) => _main = main;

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
        // Only NPCs that change: building every NPC's faces (thousands) would freeze the window.
        foreach (var row in chooser.Rows.Where(r => r.HasCopy || r.IsChanged || r.CustomName != null))
        {
            // Changed by a Pick mods toggle, not by you: in its mod's folded line, its cards made when that's opened.
            var groups = row.HasCopy || row.IsPicked || !row.IsChanged ? null
                : row.UseMod != null ? byUse : row.SkippedMod != null ? byDontUse : null;
            if (groups != null)
            {
                var mod = row.UseMod ?? row.SkippedMod!;
                if (!groups.TryGetValue(mod, out var list)) groups[mod] = list = [];
                list.Add(row);
                continue;
            }
            var before = chooser.FaceTile(row, NpcRowViewModel.DefaultChoice(row.Entry));
            if (row.Copy is { } copy)
            {
                var after = chooser.FaceTile(copy.From, copy.Face);
                Copied.Add(new SummaryEntry
                {
                    Before = before,
                    After = after,
                    BeforeName = row.Entry.DisplayName,
                    AfterName = row.CustomName,
                    AfterMod = row.CopyText ?? "",
                });
                tiles.AddRange(new[] { before, after }.OfType<LookTileViewModel>());
            }
            else if (row.IsChanged || row.CustomName != null)
            {
                var after = row.IsChanged ? chooser.FaceTile(row, row.ChosenMod) : before;
                Picked.Add(new SummaryEntry
                {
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
        IReadOnlyList<SummaryEntry> Cards(IReadOnlyList<NpcRowViewModel> rows)
        {
            var cards = rows.OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase).Select(row => new SummaryEntry
            {
                Before = chooser.FaceTile(row, NpcRowViewModel.DefaultChoice(row.Entry)),
                After = chooser.FaceTile(row, row.ChosenMod),
                BeforeName = row.Entry.DisplayName,
                AfterName = row.CustomName,
                AfterMod = row.ChoiceText,
            }).ToList();
            chooser.LoadTiles(cards.SelectMany(e => new[] { e.Before, e.After }).OfType<LookTileViewModel>().ToList(), token);
            return cards;
        }
        foreach (var mod in _main.Selections.UseMods)
            if (byUse.TryGetValue(mod, out var list)) UseGroups.Add(new SummaryGroup(mod, list, Cards));
        foreach (var mod in _main.Selections.DontUseMods)
            if (byDontUse.TryGetValue(mod, out var list)) DontUseGroups.Add(new SummaryGroup(mod, list, Cards));
        OnPropertyChanged(nameof(HasUseGroups));
        OnPropertyChanged(nameof(HasDontUseGroups));
        OnPropertyChanged(nameof(PickedTitle));
        OnPropertyChanged(nameof(CopiedTitle));

        ToInstall.Clear();
        bool noManager = _main.Setup.IsNoManager;
        foreach (var (mod, npcs) in chooser.OnlinePicks())
            ToInstall.Add(new MissingMod(mod.Name, mod.Url, npcs, ShowMessage, noManager ? () => _ = MarkInstalledAsync(mod.Id) : null));
        // Mods you picked faces from and uninstalled since: Nexus ones link to their page.
        foreach (var (name, nexusId, npcs) in chooser.MissingPicks())
            ToInstall.Add(new MissingMod(name, nexusId is { } id ? $"https://www.nexusmods.com/skyrimspecialedition/mods/{id}" : null, npcs, ShowMessage));

        Missing.Clear();
        foreach (var requirement in MissingRequirements(_main.Setup)) Missing.Add(requirement);
        NamSkseMissing = !HasNamSkse(_main.Setup);

        HasUnsaved = !string.Equals(PicksText(chooser), _main.Selections.SavedPicks ?? "", StringComparison.OrdinalIgnoreCase);
        if (HasUnsaved) JustSaved = false;
        OnPropertyChanged(nameof(HasAddOnAnswers));
        NotifySave();
    }

    /// <summary>The picks, copies, names and ticked add-ons, as one text to compare with what was saved last.</summary>
    private string PicksText(NpcChooserViewModel chooser) => string.Join("\n", chooser.Rows
        .Where(r => r.IsChanged || r.HasCopy || r.CustomName != null)
        .Select(r => $"{r.Entry.FormKey}={(r.Copy is { } c ? $"copy {c.From.Entry.FormKey} {c.Face}" : r.ChosenMod)}|{r.CustomName}")
        .Concat(_main.Selections.AddOns.Select(a => "add-on " + a))
        .Order(StringComparer.Ordinal));

    /// <summary>NAM's game part, in a mod's SKSEPlugins folder or Data's.</summary>
    private static bool HasNamSkse(GameSetup setup) =>
        setup.Mods.Where(m => !m.IsGameDataFolder).Select(m => m.Path).Append(setup.DataFolder)
            .Any(f => File.Exists(Path.Combine(f, "SKSE", "Plugins", "NpcAppearanceManager.dll")));

    /// <summary>SKSE and Address Library, when NAM can't find them.</summary>
    private IEnumerable<Requirement> MissingRequirements(GameSetup setup)
    {
        var loaders = new[] { "skse64_loader.exe", "sksevr_loader.exe" };
        if (!loaders.Any(l => File.Exists(Path.Combine(setup.GameFolder, l))))
            yield return new Requirement("SKSE", "https://skse.silverlock.org/", ShowMessage);

        var folders = setup.Mods.Where(m => !m.IsGameDataFolder).Select(m => m.Path).Append(setup.DataFolder);
        bool hasAddressLibrary = folders.Any(f =>
        {
            var plugins = Path.Combine(f, "SKSE", "Plugins");
            try { return Directory.Exists(plugins) && Directory.EnumerateFiles(plugins, "version*.bin").Any(); }
            catch { return false; }
        });
        if (!hasAddressLibrary)
            yield return new Requirement("Address Library", "https://www.nexusmods.com/skyrimspecialedition/mods/32444", ShowMessage);
    }

    /// <summary>The line above Save.</summary>
    private void ShowMessage(string message) => SavedMessage = message;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var setup = _main.Setup;
        var chooser = _main.Chooser;
        if (setup == null || chooser == null || _main.Index == null || chooser.OnlinePicks().Count > 0 || chooser.MissingPicks().Count > 0) return;

        chooser.SaveChoices();
        IsSaving = true;
        SavedMessage = "";
        JustSaved = false;
        ProgressText = "Looking for add-ons...";
        try
        {
            var choices = chooser.GetChoices();
            var index = _main.Index!;
            var preScan = _main.PreScan;
            // Only the faces that get written have add-ons to ask about, not every NPC's face as it is now.
            var clock = Stopwatch.StartNew();
            var addOns = await Task.Run(() => AddOnScan.Find(setup, preScan, index, PicksWriter.PicksToWrite(index, choices)));
            NamLog.Write($"Save: add-on check took {clock.Elapsed.TotalSeconds:0.00} s.");

            var selections = _main.Selections;
            var progress = new Progress<string>(m => ProgressText = m);
            PicksRequest Request() => new()
            {
                Setup = setup,
                Index = index,
                Choices = choices,
                Names = chooser.GetNames(),
                SavedFolder = StorageLocation.Current,
                AddOns = addOns,
                AddOnTicks = selections.AddOns.ToHashSet(StringComparer.OrdinalIgnoreCase),
                AddOnsAsked = selections.AddOnsAsked.ToHashSet(StringComparer.OrdinalIgnoreCase),
                Mods = preScan,
            };

            ProgressText = "Saving...";
            var report = await Task.Run(() => PicksWriter.Write(Request(), progress));

            // Add-ons NAM can't link to their face mod, not asked about before: you say which to use, then it saves.
            if (report.Questions.Count > 0)
            {
                foreach (var why in Grouped(report.Warnings.Where(w => w.StartsWith("Asking whether", StringComparison.Ordinal)))) NamLog.Write("Save: " + why);
                ProgressText = "";
                var window = new AddOnsWindow(report.Questions, selections.AddOns) { Owner = Application.Current.MainWindow };
                if (window.ShowDialog() != true) return;
                var shown = report.Questions.SelectMany(g => g.AddOns.Select(a => AddOnScan.Key(g.FaceMod, a))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                selections.AddOns.RemoveAll(shown.Contains);
                selections.AddOns.AddRange(window.Ticked);
                selections.AddOnsAsked.RemoveAll(shown.Contains);
                selections.AddOnsAsked.AddRange(shown);
                _main.SaveSettings();
                ProgressText = "Saving...";
                report = await Task.Run(() => PicksWriter.Write(Request(), progress));
            }
            // Which answers get "Probably not an add-on" in Summary's "Add-ons".
            selections.AddOnsLikelyNot = report.LikelyNotAddOns.ToList();
            NamLog.Write($"Save: {report.NpcsChanged} faces picked, {report.FacesCopied} copied, {report.NpcsRenamed} renamed, " +
                         $"{report.FilesServed} files served, {report.FormsMade} forms made.");
            foreach (var warning in Grouped(report.Warnings.Where(w => !w.StartsWith("Asking whether", StringComparison.Ordinal)))) NamLog.Write("Save warning: " + warning);
            NamLog.Write("Save took " + string.Join(", ", report.Timings.Select(t => $"{t.Step} {t.Seconds:0.00} s")) + $" (meshes read {report.MeshesRead}, remembered {report.MeshesReused})");

            _main.Selections.SavedPicks = PicksText(chooser);
            OnPropertyChanged(nameof(HasAddOnAnswers));
            _main.SaveSettings();
            HasUnsaved = false;
            JustSaved = true;
        }
        catch (Exception ex)
        {
            NamLog.Write("Save failed: " + ex);
            MessageBox.Show(Application.Current.MainWindow!, "Saving failed:\n\n" + ex.Message, AppSettings.AppName,
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ProgressText = "";
            IsSaving = false;
        }
    }

    /// <summary>No manager, "I've installed it": FaceFinder's mod counts as copied into Data from now on, and the mods are read again.</summary>
    private async Task MarkInstalledAsync(int faceFinderModId)
    {
        var byHand = _main.Selections.InstalledByHand;
        if (!byHand.Contains(faceFinderModId)) byHand.Add(faceFinderModId);
        _main.SaveSettings();
        await _main.LoadNpcsAsync();
        _main.ShowPage(Page.Build);
    }

    [RelayCommand] private void Back() => _main.ShowPage(Page.Copy);
}
