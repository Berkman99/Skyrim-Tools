using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>A face mod in Pick mods' list, with its three-way toggle.</summary>
public sealed partial class ModItem : ObservableObject, Views.IRemembered
{
    string Views.IRemembered.RememberAs => Name;

    private readonly ModPickerViewModel _owner;

    public string Name { get; }
    public int FaceCount { get; }
    public bool IsDisabled { get; }

    /// <summary>Only face files, no plugin (every one of its faces).</summary>
    public bool IsPluginless { get; init; }
    public string CountText => IsNotInstalled ? "" : FaceCount == 1 ? NamText.Get("Pick mods / 1 face") : NamText.Get("Pick mods / Faces", ("count", FaceCount.ToString("N0")));

    /// <summary>A mod you set to "Use" or "Don't use" whose folder is gone: kept in the list with your setting.</summary>
    public bool IsNotInstalled { get; init; }

    /// <summary>The mod's web page, looked up when it's asked for (the right-click menu opens); null when none is known.</summary>
    public required Func<string?> FindPage { get; init; }
    public bool HasModPage => FindPage() != null;

    [RelayCommand] private void OpenModPage() => UrlOpener.Open(FindPage());
    [RelayCommand] private void LinkMugshotFolder() => _owner.Chooser.LinkMugshotFolder(Name);

    [ObservableProperty] private ModToggle _toggle;

    /// <summary>Being dragged in Loadorder.</summary>
    [ObservableProperty] private bool _isDragging;

    public ModItem(ModPickerViewModel owner, string name, int faceCount, bool isDisabled, ModToggle toggle)
    {
        _owner = owner;
        Name = name;
        FaceCount = faceCount;
        IsDisabled = isDisabled;
        _toggle = toggle;
    }

    /// <summary>Off → teal (use) → red (don't use) → off.</summary>
    [RelayCommand]
    private void Cycle() => _owner.SetToggle(this, Toggle switch
    {
        ModToggle.Off => ModToggle.Use,
        ModToggle.Use => ModToggle.DontUse,
        _ => ModToggle.Off,
    });
}

/// <summary>One line of the selected mod's faces (only the lines on screen are made, so a mod with thousands of faces opens at once).</summary>
public sealed class TileLine
{
    public required IReadOnlyList<LookTileViewModel> Tiles { get; init; }
    public bool Loaded { get; set; }
}

/// <summary>
/// Step 1, Pick mods: every face mod (enabled or disabled), the most faces first. Its toggle sets whether its faces go to
/// its NPCs. Loadorder lists the teal mods in the order you dragged them (the lower one wins), then the red ones.
/// </summary>
public partial class ModPickerViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly NpcChooserViewModel _chooser;
    private CancellationTokenSource? _tileLoading;
    private List<LookTileViewModel> _tiles = [];
    private int _columns = 1;

    public ObservableCollection<ModItem> Mods { get; } = [];

    /// <summary>The face mod list, with the search and the hide boxes applied.</summary>
    public ICollectionView ModsView { get; }

    /// <summary>Loadorder: the teal mods, top to bottom (the lower one wins), then the red ones (in the order you set them).</summary>
    public ObservableCollection<ModItem> LoadOrder { get; } = [];

    /// <summary>The selected mod's faces, one per NPC, in lines that fit the width.</summary>
    public ObservableCollection<TileLine> TileLines { get; } = [];

    [ObservableProperty] private ModItem? _selectedMod;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _hideEnabled;
    [ObservableProperty] private bool _hideDisabled;
    [ObservableProperty] private bool _hidePluginless;

    /// <summary>The mugshot size here (its own, not shared with Pick faces and Copy faces).</summary>
    [ObservableProperty] private double _pictureSize;

    public NpcChooserViewModel Chooser => _chooser;

    /// <summary>The picks this page was made for: they stay its own while NAM changes to another picks profile.</summary>
    private readonly ProfileSelections _selections;

    /// <summary>Where this page's scrollbars, dividers, sizes and folds are kept (see Views.Remember).</summary>
    public Views.ViewMemory Memory { get; }

    public ModPickerViewModel(MainViewModel main, NpcChooserViewModel chooser)
    {
        _selections = main.Selections;
        Memory = main.MemoryOf(_selections);
        _main = main;
        _chooser = chooser;
        // Every face mod, on or off in the profile: the NPCs Pick faces lists (an NPC a mod that's off adds included).
        var looks = chooser.Rows.Where(Listed).SelectMany(r => r.Entry.Looks);
        foreach (var group in looks.GroupBy(l => l.ModName)
                     .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            Mods.Add(new ModItem(this, group.Key, group.Count(), !group.First().Source.Mod.IsEnabled, chooser.ToggleOf(group.Key))
            {
                IsPluginless = group.All(l => l.IsFacesOnly),
                FindPage = group.First().Source.Mod.FindPage,
            });
        // A "Use" or "Don't use" mod never drops out of the list: one that isn't installed shows as "Not installed".
        var listed = Mods.Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in _selections.UseMods.Concat(_selections.DontUseMods).Where(listed.Add))
            Mods.Add(new ModItem(this, name, 0, false, chooser.ToggleOf(name))
            {
                // Not installed: its number on Nexus, noted while it was.
                FindPage = () => main.Setup?.AllMods.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))?.FindPage()
                                 ?? Core.Environment.ModFolder.NexusPage(_selections.KnownModIds.TryGetValue(name, out var id) ? id : null),
                IsNotInstalled = main.Setup?.AllMods.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) != true,
            });
        _pictureSize = Math.Clamp(Memory.Number(ViewState.ModMugshots) ?? 230, 120, 400);
        var pages = _selections.Pages;
        _searchText = pages.ModSearch;
        _hideEnabled = pages.HideEnabledMods = pages.HideEnabledMods && !pages.HideDisabledMods; // never both: that hides every mod
        _hideDisabled = pages.HideDisabledMods;
        _hidePluginless = pages.HidePluginlessMods;
        ModsView = new ListCollectionView(Mods) { Filter = Shows };
        FillLoadOrder();
        chooser.TogglesChanged += OnTogglesChanged;
        _selectedMod = Mods.FirstOrDefault(m => m.Name == _selections.LastPickedMod) ?? Mods.FirstOrDefault();
    }

    private static bool Listed(NpcRowViewModel r) => !r.Entry.OnlyToCopy || r.Entry.FromDisabledMod;

    // Nothing hides the selected mod (as in Pick faces' NPC list).
    private bool Shows(object o) => o is ModItem m && (m == SelectedMod ||
        (!(HideEnabled && !m.IsDisabled) && !(HideDisabled && m.IsDisabled) && !(HidePluginless && m.IsPluginless) &&
         (SearchText.Length == 0 || m.Name.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase))));

    partial void OnSearchTextChanged(string value)
    {
        _selections.Pages.ModSearch = value;
        RefreshList();
    }

    partial void OnHideEnabledChanged(bool value)
    {
        _selections.Pages.HideEnabledMods = value;
        if (value && HideDisabled) HideDisabled = false; // opposites: ticking one unticks the other (and redraws)
        else RefreshList();
    }

    partial void OnHideDisabledChanged(bool value)
    {
        _selections.Pages.HideDisabledMods = value;
        if (value && HideEnabled) HideEnabled = false;
        else RefreshList();
    }

    partial void OnHidePluginlessChanged(bool value)
    {
        _selections.Pages.HidePluginlessMods = value;
        RefreshList();
    }

    private void RefreshList()
    {
        ModsView.Refresh();
        _main.SaveSettingsSoon();
        _main.CheckScreenSoon();
    }

    partial void OnPictureSizeChanged(double value)
    {
        Memory.Set(ViewState.ModMugshots, value);
        SizeChanged?.Invoke();
    }

    /// <summary>The mugshot size changed: the view fits the faces a line again.</summary>
    public event Action? SizeChanged;

    /// <summary>Shows the selected mod's faces (when the step opens).</summary>
    public void Start() => ShowTiles();

    /// <summary>A mod's switch: with several mods selected (and this one among them), all of them get the same state.</summary>
    public void SetToggle(ModItem mod, ModToggle state) =>
        _chooser.SetToggles(_selectedMods.Count > 1 && _selectedMods.Contains(mod) ? _selectedMods.Select(m => m.Name) : [mod.Name], state);

    /// <summary>The mods selected in the list (several with Ctrl or Shift: then no faces show).</summary>
    private List<ModItem> _selectedMods = [];

    public void SetSelectedMods(IEnumerable<ModItem> mods)
    {
        var several = _selectedMods.Count > 1;
        _selectedMods = mods.ToList();
        if (several != _selectedMods.Count > 1) ShowTiles();
    }

    /// <summary>How many teal mods lead Loadorder (only those can be dragged).</summary>
    public int UseCount => LoadOrder.Count(m => m.Toggle == ModToggle.Use);

    /// <summary>Loadorder while dragging: the dragged mod shows at <paramref name="index"/> (among the teal mods).</summary>
    public void PreviewMove(ModItem mod, int index)
    {
        var from = LoadOrder.IndexOf(mod);
        var to = Math.Clamp(index, 0, UseCount - 1);
        if (from < 0 || from == to || mod.Toggle != ModToggle.Use) return;
        LoadOrder.Move(from, to);
    }

    /// <summary>Dropped: Loadorder's teal mods are the new order (the lower one wins).</summary>
    public void CommitOrder() =>
        _chooser.SetUseOrder(LoadOrder.Where(m => m.Toggle == ModToggle.Use).Select(m => m.Name).ToList());

    /// <summary>Dragging was cancelled: Loadorder goes back to the saved order.</summary>
    public void CancelMove() => FillLoadOrder();

    private void OnTogglesChanged()
    {
        _main.CheckScreenSoon();
        foreach (var mod in Mods) mod.Toggle = _chooser.ToggleOf(mod.Name);
        FillLoadOrder();
    }

    private void FillLoadOrder()
    {
        var byName = Mods.ToDictionary(m => m.Name);
        LoadOrder.Clear();
        foreach (var name in _selections.UseMods.Concat(_selections.DontUseMods))
            if (byName.TryGetValue(name, out var mod)) LoadOrder.Add(mod);
    }

    partial void OnSelectedModChanged(ModItem? value)
    {
        ModsView.Refresh(); // the mod selected before may be hidden now
        ShowTiles();
        if (value == null) return;
        _selections.LastPickedMod = value.Name;
        _main.SaveSettingsSoon();
    }

    private void ShowTiles()
    {
        _tileLoading?.Cancel();
        _tileLoading = new CancellationTokenSource();
        _tiles = [];
        if (SelectedMod is { } mod && _selectedMods.Count <= 1)
        {
            var rows = _chooser.Rows.Where(r => Listed(r) && r.Entry.Looks.Any(l => l.ModName == mod.Name))
                .OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase);
            foreach (var row in rows)
            {
                var look = row.Entry.Looks.First(l => l.ModName == mod.Name);
                _tiles.Add(new LookTileViewModel(_chooser, look.ModName, look, row.Entry.FormKey, TileKind.Look) { Row = row, OnClick = _ => { } });
            }
        }
        FillLines();
        _main.CheckScreenSoon();
    }

    /// <summary>The selected mod's faces (null: several mods are selected, so none show).</summary>
    internal IReadOnlyList<LookTileViewModel>? Faces => _selectedMods.Count > 1 || _tileLoading == null ? null : _tiles;

    /// <summary>The face area's width fits <paramref name="columns"/> faces a line.</summary>
    public void SetColumns(int columns)
    {
        columns = Math.Max(1, columns);
        if (columns == _columns) return;
        _columns = columns;
        FillLines();
    }

    private void FillLines()
    {
        TileLines.Clear();
        for (var i = 0; i < _tiles.Count; i += _columns)
            TileLines.Add(new TileLine { Tiles = _tiles.GetRange(i, Math.Min(_columns, _tiles.Count - i)) });
    }

    /// <summary>A line of faces came on screen: its mugshots load.</summary>
    public void LoadLine(TileLine line)
    {
        if (line.Loaded || _tileLoading == null) return;
        line.Loaded = true;
        _chooser.LoadTiles(line.Tiles.Where(t => t.Image == null).ToList(), _tileLoading.Token);
    }

    [RelayCommand]
    private void Next() => _main.ShowPage(Page.Npcs);
}
