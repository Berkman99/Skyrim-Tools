using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;
using NpcAppearanceManager.App.Views;

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>
/// "Copy faces" (optional): gives an NPC (NPC 1) one of another NPC's (NPC 2) faces. NPC 1's list uses the same search
/// and filters as Pick faces; NPC 2's has its own. NPCs changed in Pick faces are locked as NPC 1.
/// </summary>
public partial class FaceCopyViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _tileLoading;
    private NpcRowViewModel? _amberSource;

    public NpcChooserViewModel Chooser { get; }
    public ListCollectionView TargetView { get; }
    public ListCollectionView SourceView { get; }
    public ObservableCollection<LookTileViewModel> Tiles { get; } = [];
    public ObservableCollection<string> SourceModFilters { get; } = [];

    /// <summary>The race dropdowns: only races that have NPCs in that list.</summary>
    public ObservableCollection<string> TargetRaceFilters { get; } = [NpcChooserViewModel.AllRacesFilter];
    public ObservableCollection<string> SourceRaceFilters { get; } = [NpcChooserViewModel.AllRacesFilter];

    /// <summary>NPC 1: gets the face.</summary>
    [ObservableProperty] private NpcRowViewModel? _target;

    /// <summary>NPC 2: the face comes from it.</summary>
    [ObservableProperty] private NpcRowViewModel? _source;

    [ObservableProperty] private string _sourceSearch;
    [ObservableProperty] private string _sourceModFilter;
    [ObservableProperty] private bool _sourceHideSingleLook;
    [ObservableProperty] private bool _sourceShowGenericNpcs;
    [ObservableProperty] private bool _sourceHideDisabled;
    [ObservableProperty] private bool _sourceHideUsed;
    [ObservableProperty] private bool _sourceShowPicked;
    [ObservableProperty] private bool _sourceShowUseMod;
    [ObservableProperty] private bool _sourceShowOthers;
    [ObservableProperty] private string _sourceGenderFilter;
    [ObservableProperty] private string _sourceRaceFilter;
    [ObservableProperty] private string _summary = "";

    /// <summary>The picks this page was made for: they stay its own while NAM changes to another picks profile.</summary>
    private readonly ProfileSelections _selections;

    /// <summary>Where this page's scrollbars, dividers, sizes and folds are kept (see Views.Remember).</summary>
    public Views.ViewMemory Memory { get; }

    public FaceCopyViewModel(MainViewModel main, NpcChooserViewModel chooser)
    {
        _selections = main.Selections;
        Memory = main.MemoryOf(_selections);
        _main = main;
        Chooser = chooser;
        var s = _selections.Pages;
        _sourceSearch = s.CopySearch;
        _sourceHideSingleLook = s.CopyHideSingleLookNpcs;
        _sourceShowGenericNpcs = s.CopyShowGenericNpcs;
        _sourceHideDisabled = s.CopyHideDisabledNpcs;
        _sourceHideUsed = s.CopyHideUsedNpcs;
        _sourceShowPicked = s.CopyShowPicked == true;
        _sourceShowUseMod = s.CopyShowUseMod == true;
        _sourceShowOthers = s.CopyShowOthers == true;
        _sourceGenderFilter = NpcChooserViewModel.GenderFilterOrAll(s.CopyGenderFilter);
        _sourceRaceFilter = chooser.RaceFilterOrAll(s.CopyRaceFilter);
        chooser.FillModFilters(SourceModFilters, _sourceHideDisabled);
        _sourceModFilter = s.CopyModFilter is { } f && SourceModFilters.Contains(f) ? f : NpcChooserViewModel.AllModsFilter;

        // Nothing hides the NPC you have selected; here picks are also the NPCs a face was copied onto.
        TargetView = chooser.NewView(o => o is NpcRowViewModel r && (r == Target || TargetMatches(r)));
        SourceView = chooser.NewView(o => o is NpcRowViewModel r && (r == Source || SourceMatches(r)));
        chooser.FilterChanged += () => { RedrawTarget(); FillTargetRaces(); };
        chooser.PicksChanged += () => { if (!(SourceShowPicked && SourceShowUseMod && SourceShowOthers) || SourceHideUsed) RefreshSource(); FillTargetRaces(); };
        FillTargetRaces();
        FillSourceRaces();

        // The NPC 1 and NPC 2 you had last time.
        var selections = _selections;
        var lastSource = selections.LastCopySource; // before NPC 1 brings the NPC its face came from
        Target = chooser.Rows.FirstOrDefault(r => string.Equals(r.Entry.FormKey.ToString(), selections.LastCopyTarget, StringComparison.OrdinalIgnoreCase) && !r.IsLocked);
        if (chooser.Rows.FirstOrDefault(r => string.Equals(r.Entry.FormKey.ToString(), lastSource, StringComparison.OrdinalIgnoreCase)) is { } source && source != Target)
            Source = source;
        UpdateSummary();
        _started = true;
    }

    // Clicking NPC 1 here also selects it in Pick faces (not at start-up, which would replace the NPC you had there).
    private bool _started;

    /// <summary>Opening the step: as you left it, unless NPC 1 got locked by a pick in Pick faces meanwhile.</summary>
    public void Start()
    {
        if (Target is { IsLocked: true }) Target = null;
        ShowCopySource(); // a copy may have been removed in Pick faces
        RedrawTarget();
        RefreshSource();
        ShowTiles();
        UpdateSummary();
    }

    partial void OnTargetChanged(NpcRowViewModel? oldValue, NpcRowViewModel? newValue)
    {
        if (_redrawingTarget) return;
        // A locked NPC can't be NPC 1 (also when reached with the keyboard).
        if (newValue is { IsLocked: true })
        {
            Application.Current.Dispatcher.BeginInvoke(() => Target = oldValue is { IsLocked: false } ? oldValue : null);
            return;
        }
        if (oldValue != null) oldValue.IsCopyTarget = false;
        if (newValue != null) newValue.IsCopyTarget = true;
        Chooser.InUseChanged(); // "In use" leaves out NPC 1's own use
        if (_started && newValue != null) Chooser.SelectedNpc = newValue;
        // NPC 1 with a copied face: the NPC it came from is picked as NPC 2, showing that face. Otherwise no faces
        // show until NPC 2 is picked.
        Source = newValue?.Copy?.From;
        if (_started && Source != null) ScrollToSourceRequested?.Invoke();
        ShowCopySource();
        if (oldValue != null && !TargetMatches(oldValue) || newValue != null && !TargetView.Contains(newValue)) { RedrawTarget(); FillTargetRaces(); } // NPC 1 kept for being selected goes
        ShowTiles();
        ResetPickCommand.NotifyCanExecuteChanged();
        _selections.LastCopyTarget = newValue?.Entry.FormKey.ToString();
        _main.SaveSettingsSoon();
    }

    partial void OnSourceChanged(NpcRowViewModel? oldValue, NpcRowViewModel? newValue)
    {
        if (_redrawingSource) return;
        // NPC 1 itself can't be NPC 2: giving an NPC its own face is what Pick faces is for.
        if (newValue != null && newValue == Target)
        {
            Application.Current.Dispatcher.BeginInvoke(() => Source = oldValue != Target ? oldValue : null);
            return;
        }
        // NPC 2 stays in the list while it's selected, whatever the search and filters say; the one before it goes if it doesn't fit.
        if (oldValue != null && !SourceMatches(oldValue) || newValue != null && !SourceView.Contains(newValue)) RefreshSource();
        ShowTiles();
        _selections.LastCopySource = newValue?.Entry.FormKey.ToString();
        _main.SaveSettingsSoon();
    }

    /// <summary>The NPC whose face the selected NPC 1 has is amber in NPC 2's list.</summary>
    private void ShowCopySource()
    {
        var source = Target?.Copy?.From;
        if (source == _amberSource) return;
        if (_amberSource != null) _amberSource.IsCopySource = false;
        if (source != null) source.IsCopySource = true;
        _amberSource = source;
    }

    /// <summary>The NPCs selected in each list (several with Ctrl or Shift).</summary>
    private List<NpcRowViewModel> _targets = [];
    private int _sourceCount;

    /// <summary>The lists' selections changed: with several NPCs selected in either list, no faces show.</summary>
    public void SetSelected(IEnumerable<NpcRowViewModel> targets, int sourceCount)
    {
        var several = _targets.Count > 1 || _sourceCount > 1;
        _targets = targets.ToList();
        _sourceCount = sourceCount;
        if (several != (_targets.Count > 1 || _sourceCount > 1)) ShowTiles();
        ResetPickCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A mod was hidden or unhidden.</summary>
    public void RefreshFaces()
    {
        RefreshSource();
        ShowTiles();
    }

    private void ShowTiles()
    {
        _tileLoading?.Cancel();
        Tiles.Clear();
        if (Source == null || _targets.Count > 1 || _sourceCount > 1) return;
        _tileLoading = new CancellationTokenSource();
        var chosen = Target?.Copy is { } copy && copy.From == Source ? copy.Face : null;
        foreach (var tile in Chooser.MakeTiles(Source, chosen, CopyFace))
        {
            // White, as in Pick faces: the face NPC 2 has in game. NPC 1's copied face is amber instead.
            if (Chooser.IsOwnFaceInGame(Source, tile)) tile.Border = TileBorder.GameShown;
            Tiles.Add(tile);
        }
        Chooser.LoadTiles(Tiles.ToList(), _tileLoading.Token);
    }

    /// <summary>Shows a face copied onto <paramref name="target"/> (from a favorite): NPC 1 is it, NPC 2 the NPC the face came from.</summary>
    public void ShowCopy(NpcRowViewModel target)
    {
        // Both NPCs are selected and their lists go to them; the searches and filters stay as they are (a selected NPC
        // stays in its list whatever they say).
        Target = target;
        GoToCopySource();
        RedrawTarget();
        RefreshSource();
        if (ScrollToPickedRequested != null) ScrollToPickedRequested();
        else _scrollOnShow = true; // the step isn't open yet: it scrolls when it opens
    }

    private bool _scrollOnShow;

    /// <summary>Copy faces just opened for a face copied from a favorite: the lists should go to both NPCs (once).</summary>
    public bool TakeScrollOnShow()
    {
        var scroll = _scrollOnShow;
        _scrollOnShow = false;
        return scroll;
    }

    /// <summary>A click on the face that's already NPC 1's: each list scrolls to its NPC (if it isn't on screen).</summary>
    public event Action? ScrollToPickedRequested;

    /// <summary>NPC 1 was just selected and has a copied face: NPC 2's list scrolls to the NPC it came from (if it isn't on screen).</summary>
    public event Action? ScrollToSourceRequested;

    /// <summary>A click on an NPC 1 with a copied face: NPC 2 is the NPC it came from again (also when NPC 1 was selected already).</summary>
    public void GoToCopySource()
    {
        if (Target?.Copy is { } copy && Source != copy.From) Source = copy.From;
    }

    /// <summary>A click on one of NPC 2's faces: NPC 1 gets it.</summary>
    private void CopyFace(LookTileViewModel tile)
    {
        if (Target == null || Source == null) return;
        var owner = Application.Current.MainWindow!;
        if (tile.IsUnavailable)
        {
            Views.Message.Show(owner, tile.UnavailableMessage, AppSettings.AppName);
            return;
        }
        if (tile.IsSelected) // NPC 1's copied face already: both lists go to their NPCs
        {
            ScrollToPickedRequested?.Invoke();
            return;
        }
        // NPC 1's copied face already, its mod not installed anymore; except the own face of an NPC whose mod isn't installed.
        if (tile.Kind == TileKind.Missing && !Source.Entry.NotInstalled) return;
        var key = tile.Key;
        if (!tile.IsNotInstalled && Source.CopyableLook(key) == null)
        {
            Views.Message.Show(owner, NamText.Get("Pop-ups / Random face, nothing to copy"), AppSettings.AppName);
            return;
        }
        Chooser.SetCopy(Target, (Source, key));
        foreach (var t in Tiles) t.IsSelected = t == tile;
        var hidden = Source.HiddenFaces();
        if (Tiles.Any(t => t != tile && hidden.Contains(Source.Same(t.Key)))) ShowTiles(); // the face it had, of a hidden mod, hides now
        ShowCopySource();
        ResetPickCommand.NotifyCanExecuteChanged();
        UpdateSummary();
    }

    partial void OnSourceSearchChanged(string value)
    {
        RefreshSource();
        _selections.Pages.CopySearch = value;
        _main.SaveSettingsSoon();
    }

    partial void OnSourceModFilterChanged(string value)
    {
        RefreshSource();
        _selections.Pages.CopyModFilter = value;
        _main.SaveSettings();
    }

    partial void OnSourceShowGenericNpcsChanged(bool value)
    {
        RefreshSource();
        _selections.Pages.CopyShowGenericNpcs = value;
        _main.SaveSettings();
    }

    partial void OnSourceHideSingleLookChanged(bool value)
    {
        RefreshSource();
        _selections.Pages.CopyHideSingleLookNpcs = value;
        _main.SaveSettings();
    }

    partial void OnSourceShowPickedChanged(bool value) => ShowSourceKinds();
    partial void OnSourceShowUseModChanged(bool value) => ShowSourceKinds();
    partial void OnSourceShowOthersChanged(bool value) => ShowSourceKinds();

    // As in Pick faces: the last one can't be unticked.
    private void ShowSourceKinds()
    {
        var pages = _selections.Pages;
        if (!SourceShowPicked && !SourceShowUseMod && !SourceShowOthers)
        {
            if (pages.CopyShowPicked == true) SourceShowPicked = true;
            else if (pages.CopyShowUseMod == true) SourceShowUseMod = true;
            else SourceShowOthers = true;
            return;
        }
        if ((pages.CopyShowPicked, pages.CopyShowUseMod, pages.CopyShowOthers) == (SourceShowPicked, SourceShowUseMod, SourceShowOthers)) return;
        (pages.CopyShowPicked, pages.CopyShowUseMod, pages.CopyShowOthers) = (SourceShowPicked, SourceShowUseMod, SourceShowOthers);
        RefreshSource();
        _main.SaveSettings();
    }

    /// <summary>After NAM text.nam was saved: the filters' own choices in their new words.</summary>
    internal void RewordPicks(NpcChooserViewModel.FilterWords old, NpcChooserViewModel.FilterWords now)
    {
        _sourceGenderFilter = NpcChooserViewModel.Swap(_sourceGenderFilter, old, now);
        _sourceRaceFilter = NpcChooserViewModel.Swap(_sourceRaceFilter, old, now);
        _sourceModFilter = NpcChooserViewModel.Swap(_sourceModFilter, old, now);
        OnPropertyChanged(nameof(SourceGenderFilter));
        OnPropertyChanged(nameof(SourceRaceFilter));
        OnPropertyChanged(nameof(SourceModFilter));
    }

    partial void OnSourceGenderFilterChanged(string value)
    {
        RefreshSource();
        _selections.Pages.CopyGenderFilter = NpcChooserViewModel.SavedGender(value);
        _main.SaveSettings();
    }

    partial void OnSourceRaceFilterChanged(string value)
    {
        RefreshSource();
        _selections.Pages.CopyRaceFilter = value;
        _main.SaveSettings();
    }

    partial void OnSourceHideDisabledChanged(bool value)
    {
        var current = SourceModFilter;
        Chooser.FillModFilters(SourceModFilters, value);
        SourceModFilter = SourceModFilters.Contains(current) ? current : NpcChooserViewModel.AllModsFilter; // a disabled mod picked there goes
        RefreshSource();
        _selections.Pages.CopyHideDisabledNpcs = value;
        _main.SaveSettings();
    }

    partial void OnSourceHideUsedChanged(bool value)
    {
        RefreshSource();
        _selections.Pages.CopyHideUsedNpcs = value;
        _main.SaveSettings();
    }

    // A list that's redrawn reports a selection of nothing for a moment: that isn't a choice of yours, so the NPC is put back.
    private bool _redrawingTarget;
    private bool _redrawingSource;

    private void RedrawTarget()
    {
        var keep = Target;
        _redrawingTarget = true;
        try { TargetView.Refresh(); }
        finally { _redrawingTarget = false; }
        if (Target != keep) Target = keep;
    }

    private void RefreshSource()
    {
        var keep = Source;
        _redrawingSource = true;
        try { SourceView.Refresh(); }
        finally { _redrawingSource = false; }
        if (Source != keep) Source = keep;
        FillSourceRaces();
        _main.CheckScreenSoon();
    }

    private void FillSourceRaces() => Chooser.FillRaces(SourceRaceFilters,
        r => r == Source || NpcChooserViewModel.Matches(r, SourceSearch, SourceModFilter, SourceHideSingleLook, SourceHideDisabled,
            SourceShowPicked, SourceShowUseMod, SourceShowOthers, withCopies: true, gender: SourceGenderFilter, showGeneric: SourceShowGenericNpcs, withSources: true, hideUsed: SourceHideUsed), SourceRaceFilter);

    private bool SourceMatches(NpcRowViewModel r) => NpcChooserViewModel.Matches(r, SourceSearch, SourceModFilter, SourceHideSingleLook, SourceHideDisabled,
        SourceShowPicked, SourceShowUseMod, SourceShowOthers, withCopies: true, gender: SourceGenderFilter, race: SourceRaceFilter, showGeneric: SourceShowGenericNpcs, withSources: true, hideUsed: SourceHideUsed);

    private bool TargetMatches(NpcRowViewModel r) => NpcChooserViewModel.Matches(r, Chooser.SearchText, Chooser.ModFilter, Chooser.HideSingleLook, Chooser.HideDisabled,
        Chooser.ShowPicked, Chooser.ShowUseMod, Chooser.ShowOthers, withCopies: true, gender: Chooser.GenderFilter, race: Chooser.RaceFilter, showGeneric: Chooser.ShowGenericNpcs);

    private void FillTargetRaces() => Chooser.FillRaces(TargetRaceFilters,
        r => r == Target || NpcChooserViewModel.Matches(r, Chooser.SearchText, Chooser.ModFilter, Chooser.HideSingleLook, Chooser.HideDisabled,
            Chooser.ShowPicked, Chooser.ShowUseMod, Chooser.ShowOthers, withCopies: true, gender: Chooser.GenderFilter, showGeneric: Chooser.ShowGenericNpcs), Chooser.RaceFilter);

    internal static string SummaryText(int copied) => copied == 1 ? NamText.Get("Copy faces / 1 face copied") : NamText.Get("Copy faces / Faces copied", ("count", copied.ToString("N0")));

    private void UpdateSummary()
    {
        var copied = Chooser.CopiedCount;
        LiveText.Set(this, "Summary", () => Summary = SummaryText(copied));
    }

    /// <summary>Takes the copied face off NPC 1 (its pick in Pick faces applies again).</summary>
    [RelayCommand(CanExecute = nameof(CanResetPick))]
    private void ResetPick()
    {
        if (Target == null) return;
        // Several NPC 1s selected: each one's copied face is taken off.
        foreach (var row in _targets.Append(Target).Distinct().Where(r => r.HasCopy).ToList()) Chooser.SetCopy(row, null);
        ShowTiles(); // a copied face of a hidden mod hides now
        ShowCopySource();
        ResetPickCommand.NotifyCanExecuteChanged();
        UpdateSummary();
    }

    private bool CanResetPick() => Target?.HasCopy == true || _targets.Any(r => r.HasCopy);

    /// <summary>Takes every copied face off (after asking) and starts the step afresh. Picks in Pick faces and names stay.</summary>
    [RelayCommand]
    private void ResetPicks()
    {
        var copied = Chooser.Rows.Where(r => r.HasCopy).ToList();
        var answer = Views.Message.Show(Application.Current.MainWindow!,
            NamText.Get("Copy faces · pop-ups / Remove all copies", ("count", copied.Count.ToString("N0"))),
            AppSettings.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        foreach (var row in copied) Chooser.SetCopy(row, null);
        Target = null;
        Source = null;
        ShowCopySource();
        ResetPickCommand.NotifyCanExecuteChanged();
        UpdateSummary();
    }

    [RelayCommand] private void Next() => _main.ShowPage(Page.Build);
}
