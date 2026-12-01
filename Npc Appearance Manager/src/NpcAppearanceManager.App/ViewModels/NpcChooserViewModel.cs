using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.App.ViewModels;

public partial class NpcRowViewModel : ObservableObject
{
    public NpcEntry Entry { get; }

    /// <summary>Chosen mod name, or "" for the original look.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChoiceText))]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    [NotifyPropertyChangedFor(nameof(LookCount))]
    [NotifyPropertyChangedFor(nameof(LookCountText))]
    [NotifyPropertyChangedFor(nameof(IsMissingPick))]
    private string _chosenMod;

    /// <summary>
    /// You picked its face (amber). Stays picked, even once the load order makes it the face the game shows, until
    /// Reset pick, Reset all picks or another pick. Pick mods' toggles never change it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTeal))]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    [NotifyPropertyChangedFor(nameof(CopyBarText))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    private bool _isPicked;

    /// <summary>Pick mods' "Use for its NPCs" mod its face comes from when you didn't pick one (null: none).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTeal))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(CopyBarText))]
    private string? _useMod;

    /// <summary>Pick mods' "Don't use" mod whose face the game would show, skipped (null: none).</summary>
    public string? SkippedMod { get; set; }

    /// <summary>Teal: not picked by you, its face comes from a "Use for its NPCs" mod.</summary>
    public bool IsTeal => !IsPicked && UseMod != null;

    /// <summary>The picked face's mod isn't installed (uninstalled, or renamed without a Nexus ID): shown as "Not installed".</summary>
    public bool IsMissingPick => PickKeys.IsMissing(ChosenMod, Entry.Looks);

    /// <summary>The name you gave it (null: its own). Shown as "Own name (New name)"; the game shows the new one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _customName;

    /// <summary>"Copy faces": the NPC whose face it gets, and which of its faces (a pick key, like <see cref="ChosenMod"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopy))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(CopyText))]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    private (NpcRowViewModel From, string Face)? _copy;

    public bool HasCopy => Copy != null;

    /// <summary>
    /// Pick faces' "copied face" bar: your pick there differs from what the game shows, or its face comes from a Pick
    /// mods switch (teal); either waits on the copy.
    /// </summary>
    public bool ShowCopyBar => HasCopy && (IsPicked && IsChanged || IsTeal);

    public string CopyBarText => IsTeal
        ? "This NPC has a face copied in step 3 (Copy faces). The face from your Pick mods switch is only applied once the copy is removed."
        : "This NPC has a face copied in step 3 (Copy faces). Your pick here is only applied once the copy is removed.";

    /// <summary>Copy faces' NPC 1 list: where the copied face comes from (null: nothing copied).</summary>
    public string? CopyText => Copy is not { } c ? null
        : c.Face.Length == 0 ? c.From.Entry.OriginalName
        : c.From.Online.FirstOrDefault(o => o.ChoiceKey == c.Face) is { } online ? $"{online.Mod.Name} (not installed)"
        : PickKeys.IsMissing(c.Face, c.From.Entry.Looks) ? $"{PickKeys.NameOf(c.Face)} (not installed)"
        : c.Face;

    /// <summary>Amber in Copy faces' NPC 2 list: the selected NPC 1 has its face.</summary>
    [ObservableProperty] private bool _isCopySource;

    /// <summary>A face copied onto some NPC comes from this one: an NPC 2 pick (amber, and listed with "Show picks only" in NPC 2's list).</summary>
    [ObservableProperty] private bool _isCopiedFrom;

    /// <summary>Its face was changed in Pick faces (away from what the game shows now).</summary>
    public bool IsChanged => ChosenMod != DefaultChoice(Entry);

    /// <summary>Locked in Copy faces' NPC 1 list: you changed its face in Pick faces, with no face copied onto it.</summary>
    public bool IsLocked => IsPicked && IsChanged && Copy == null;

    /// <summary>Greyed out in Copy faces' NPC 2 list: it's the NPC 1 selected there.</summary>
    [ObservableProperty] private bool _isCopyTarget;

    /// <summary>One of its faces by pick key ("" the original), as a face to copy; null when there's none to copy.</summary>
    public NpcLook? CopyableLook(string key) =>
        key.Length == 0 ? Entry.Original ?? Entry.OriginalPicture : Entry.Looks.FirstOrDefault(l => l.ModName == key);

    public NpcRowViewModel(NpcEntry entry, string chosenMod)
    {
        Entry = entry;
        _chosenMod = chosenMod;
    }

    /// <summary>Faces from FaceFinder of mods you don't have installed.</summary>
    public IReadOnlyList<OnlineLook> Online { get; private set; } = [];

    /// <summary>A saved pick of a FaceFinder face ("ff:id") waiting for FaceFinder's list to be loaded.</summary>
    public string? PendingOnlinePick { get; set; }

    public void SetOnline(IReadOnlyList<OnlineLook> online)
    {
        Online = online;
        OnPropertyChanged(nameof(LookCount));
        OnPropertyChanged(nameof(LookCountText));
        OnPropertyChanged(nameof(ChoiceText));
    }

    public void RefreshLookCount()
    {
        OnPropertyChanged(nameof(LookCount));
        OnPropertyChanged(nameof(LookCountText));
    }

    public string DisplayName => CustomName == null ? Entry.DisplayName : $"{Entry.DisplayName} ({CustomName})";
    public string Details => Entry.EditorId == null ? Entry.FormKey.ToString() : $"{Entry.EditorId}  ·  {Entry.FormKey}";
    public string ChoiceText => ChosenMod.Length == 0 ? Entry.OriginalName
        : ChosenOnline is { } online ? $"{online.Mod.Name} (not installed)"
        : IsMissingPick ? $"{PickKeys.NameOf(ChosenMod)} (not installed)"
        : ChosenMod;
    /// <summary>"Hide mods not installed" (Settings): FaceFinder faces of mods you don't have aren't shown, except the picked one.</summary>
    public static bool HideNotInstalled { get; set; }

    /// <summary>The FaceFinder faces shown for it (all, or only the picked one with "Hide mods not installed").</summary>
    public IEnumerable<OnlineLook> ShownOnline => HideNotInstalled ? Online.Where(o => o.ChoiceKey == ChosenMod) : Online;

    /// <summary>Its faces: mods' and FaceFinder's, or just the original for an NPC no mod changes.</summary>
    public int LookCount => Math.Max(1, Entry.Looks.Count + ShownOnline.Count() + (Entry.Looks.Count == 0 ? 1 : 0));
    public string LookCountText => LookCount == 1 ? "1 face" : $"{LookCount} faces";

    public NpcLook? ChosenLook => Entry.Looks.FirstOrDefault(l => l.ModName == ChosenMod);
    public OnlineLook? ChosenOnline => Online.FirstOrDefault(o => o.ChoiceKey == ChosenMod);

    /// <summary>Where a pick starts: the look the game shows right now ("" when that's the original).</summary>
    public static string DefaultChoice(NpcEntry entry) => entry.DefaultLook?.ModName ?? "";
}

/// <summary>A face tile's border in Pick faces.</summary>
public enum TileBorder
{
    None,
    /// <summary>White: the face the game shows now.</summary>
    GameShown,
    /// <summary>Amber: your pick.</summary>
    Picked,
    /// <summary>Teal: the face it gets from a "Use for its NPCs" mod.</summary>
    UseMod,
}

/// <summary>A face mod's toggle in Pick mods.</summary>
public enum ModToggle
{
    /// <summary>As the game shows.</summary>
    Off,
    /// <summary>Teal: use for its NPCs.</summary>
    Use,
    /// <summary>Red: don't use for its NPCs.</summary>
    DontUse,
}

public enum TileKind
{
    /// <summary>A look from a loaded mod.</summary>
    Look,
    /// <summary>The NPC's own look from where it comes from, named after its source.</summary>
    Original,
    /// <summary>A mugshot of a mod that isn't loaded; it can't be picked.</summary>
    Unavailable,
    /// <summary>A FaceFinder face of a mod that isn't installed: it can be picked, and built once the mod is installed.</summary>
    Online,
    /// <summary>The picked face of a mod you uninstalled (or renamed, without a Nexus ID): stays picked until you pick another.</summary>
    Missing,
}

public partial class LookTileViewModel : ObservableObject
{
    private readonly NpcChooserViewModel _owner;
    public string ModName { get; }
    public NpcLook? Look { get; }
    public FormKey Npc { get; }
    public TileKind Kind { get; }

    /// <summary>For an unavailable tile: its mugshot, and why it can't be picked.</summary>
    public string? MugshotPath { get; init; }
    public string? UnavailableReason { get; init; }
    public string? UnavailableMessage { get; init; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private TileBorder _border;
    [ObservableProperty] private ImageSource? _image;
    [ObservableProperty] private string _pictureStatus = "Loading...";

    public LookTileViewModel(NpcChooserViewModel owner, string modName, NpcLook? look, FormKey npc, TileKind kind)
    {
        _owner = owner;
        ModName = modName;
        Look = look;
        Npc = npc;
        Kind = kind;
    }

    /// <summary>For an online tile: the FaceFinder face.</summary>
    public OnlineLook? OnlineLook { get; init; }

    /// <summary>The NPC whose face this is (its row in the lists).</summary>
    public NpcRowViewModel? Row { get; init; }

    /// <summary>The face's pick key: "" the original, the mod's name, or "ff:id" for a FaceFinder face.</summary>
    public string Key => IsOriginal ? "" : OnlineLook?.ChoiceKey ?? MissingKey ?? ModName;

    /// <summary>A mugshot-only tile has no face behind it to keep as a favorite.</summary>
    public bool CanBeFavorite => !IsUnavailable && Row != null;

    public string FavoriteMenuText => _owner.IsFavorite(this) ? "Remove from favorites" : "Add to favorites";

    [RelayCommand] private void ToggleFavorite() => _owner.ToggleFavorite(this);
    public void RefreshFavorite() => OnPropertyChanged(nameof(FavoriteMenuText));

    /// <summary>What a click does instead of picking the face for the NPC (Copy faces copies it).</summary>
    public Action<LookTileViewModel>? OnClick { get; init; }

    /// <summary>"Use this mod for all its NPCs" only makes sense in Pick faces, for a face of an installed mod.</summary>
    public bool CanUseForAll => OnClick == null && Kind == TileKind.Look;

    public bool IsOriginal => Kind == TileKind.Original;
    public bool IsUnavailable => Kind == TileKind.Unavailable;
    public bool IsOnline => Kind == TileKind.Online;

    /// <summary>Amber "Not installed": a FaceFinder face, or the picked face of a mod that isn't installed anymore.</summary>
    public bool IsNotInstalled => Kind is TileKind.Online or TileKind.Missing;

    /// <summary>For a missing tile: the pick key as saved (the mod's name, with its Nexus ID when it has one).</summary>
    public string? MissingKey { get; init; }

    public string ToolTip => OnlineLook is { } o
        ? $"{o.Mod.Name} isn't installed. You can still pick it, but install the mod before building."
        : Kind == TileKind.Missing ? $"{ModName} isn't installed anymore. Install it again, or pick another face."
        : FacePlugin is { } p ? $"{ModName}: only face files, made for {p}'s record (Save uses that record)"
        : OriginalNoteToolTip ?? ModName;

    /// <summary>A ticked mod's look that is also the NPC's original (the mod adds the NPC).</summary>
    public bool IsOwnModLook { get; init; }

    /// <summary>For a pluginless look: the plugin in your load order whose record its face was made for (found in the background).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private string? _facePlugin;

    /// <summary>Replaces the caption (and the tooltip) of an original tile, e.g. for a random face.</summary>
    public string? OriginalNote { get; init; }
    public string? OriginalNoteToolTip { get; init; }

    /// <summary>Shown instead of "No mugshot" when there is none (e.g. a random face).</summary>
    public string? NoPictureText { get; init; }

    public string Caption => Kind switch
    {
        TileKind.Original => OriginalNote ?? "original",
        TileKind.Unavailable => UnavailableReason ?? "",
        TileKind.Online => "Not installed",
        TileKind.Missing => "Not installed",
        _ when IsOwnModLook => "original",
        _ => Look!.IsFacesOnly ? FacePlugin ?? "Pluginless" : Look.SourcePlugin?.FileName.String ?? "",
    };

    public async Task LoadImageAsync(CancellationToken ct)
    {
        try
        {
            // Pictures already on disk (your mugshots, saved FaceFinder pictures, earlier renders) show at once:
            // no "Loading...", just the time to read the file.
            var saved = MugshotPath ?? (OnlineLook != null ? _owner.FindSavedOnline(OnlineLook, Npc) : _owner.FindSaved(ModName, Look, Npc));
            if (saved != null)
            {
                PictureStatus = "";
                await ShowAsync(saved, ct);
                return;
            }

            var task = OnlineLook != null ? _owner.GetOnlinePicture(OnlineLook, Npc) : _owner.GetPicture(ModName, Look, Npc);
            var path = task.IsCompletedSuccessfully ? task.Result : await task;
            if (ct.IsCancellationRequested) return;

            // A FaceFinder picture not saved yet is downloaded when its tile is shown, then saved.
            if (path != null && MugshotService.IsWebPicture(path))
            {
                var image = await _owner.LoadWebBitmapAsync(path, ct);
                if (ct.IsCancellationRequested) return;
                Image = image;
                PictureStatus = image == null ? "No mugshot" : "";
                return;
            }
            await ShowAsync(path, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Core.Logging.NamLog.Repeated("Showing a mugshot failed", $"Mugshot for {Npc} ({ModName}) failed: {ex}");
            PictureStatus = "No mugshot";
        }
    }

    private async Task ShowAsync(string? path, CancellationToken ct)
    {
        if (path == null) { PictureStatus = NoPictureText ?? (_owner.RenderingWaits ? "Waiting for FaceFinder" : "No mugshot"); return; }
        var image = await _owner.LoadBitmapAsync(path);
        if (ct.IsCancellationRequested) return;
        Image = image;
        PictureStatus = image == null ? "Mugshot couldn't be read" : "";
    }

    [RelayCommand] private void Select() => (OnClick ?? _owner.Choose)(this);
    [RelayCommand] private void UseForAll() => _owner.UseModForAll(this);
    [RelayCommand] private void DontUseForAll() => _owner.DontUseModForAll(this);
    [RelayCommand] private void LinkMugshotFolder() => _owner.LinkMugshotFolder(ModName);

    [RelayCommand]
    private void OpenModPage() => UrlOpener.Open(OnlineLook?.Mod.Url);
}

public partial class NpcChooserViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _tileLoading;
    private CancellationTokenSource? _pictureJob;
    private readonly ConcurrentDictionary<(FormKey, string), Task<string?>> _pictures = new();
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _picturesDone, _picturesTotal;
    public const string AllModsFilter = "All NPCs";
    public const string AllGendersFilter = "All genders";
    public const string AllRacesFilter = "All races";
    public const string MaleFilter = "Male";
    public const string FemaleFilter = "Female";

    /// <summary>The gender filter's choices (every list has the same).</summary>
    public static IReadOnlyList<string> GenderFilters { get; } = [AllGendersFilter, MaleFilter, FemaleFilter];
    public IReadOnlyList<string> Genders => GenderFilters;

    /// <summary>The race filter's choices: every race the listed NPCs have, A–Z (every list has the same).</summary>
    public ObservableCollection<string> RaceFilters { get; } = [AllRacesFilter];

    // Decoded pictures of recently shown NPCs, so going back to an NPC shows them instantly.
    private const int BitmapCacheSize = 300;
    private readonly Dictionary<string, LinkedListNode<(string Path, BitmapImage Image)>> _bitmaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Path, BitmapImage Image)> _bitmapOrder = new();

    public ObservableCollection<NpcRowViewModel> Rows { get; } = [];
    public ICollectionView View { get; }
    public ObservableCollection<LookTileViewModel> Tiles { get; } = [];
    public ObservableCollection<string> ModFilters { get; } = [];
    private readonly NpcIndex _index;

    [ObservableProperty] private string _searchText;
    [ObservableProperty] private string _modFilter;
    [ObservableProperty] private bool _showSingleLook;
    [ObservableProperty] private bool _showGenericNpcs;
    [ObservableProperty] private bool _showPicksOnly;
    [ObservableProperty] private string _genderFilter;
    [ObservableProperty] private string _raceFilter;
    [ObservableProperty] private NpcRowViewModel? _selectedNpc;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private double _pictureSize;
    [ObservableProperty] private string _pictureProgress = "";

    public NpcChooserViewModel(MainViewModel main, NpcIndex index)
    {
        _main = main;
        var settings = main.Settings;
        NpcRowViewModel.HideNotInstalled = settings.UseFaceFinder && settings.HideNotInstalled;
        var saved = main.Selections.Choices;
        foreach (var entry in index.Npcs)
        {
            saved.TryGetValue(entry.FormKey.ToString(), out var c);
            // No pick: the look the game shows right now. A FaceFinder pick waits for FaceFinder's list. A pick whose
            // mod isn't installed stays picked (as "Not installed").
            var online = c != null && OnlineLook.ModIdOf(c) != null;
            var choice = c == null || online ? NpcRowViewModel.DefaultChoice(entry) : PickKeys.Load(c, entry.Looks);
            AddRow(new NpcRowViewModel(entry, choice) { IsPicked = c != null, PendingOnlinePick = online ? c : null });
        }
        _index = index;
        _hideDisabled = settings.HideDisabledNpcs;
        _hidePicked = settings.HidePickedNpcs;
        FillModFilters();
        AddRaces();
        if (main.Catalog != null) AddOnlineLooks(main.Catalog);
        RestoreCopiesAndNames();
        ApplyToggles(); // NPCs you didn't pick get their face from Pick mods' toggles
        ClearOldModPicks();

        _searchText = settings.NpcSearch;
        _modFilter = settings.NpcModFilter is { } f && ModFilters.Contains(f) ? f : AllModsFilter;
        _showSingleLook = settings.ShowSingleLookNpcs;
        _showGenericNpcs = settings.ShowGenericNpcs;
        _showPicksOnly = settings.ShowPicksOnly;
        _genderFilter = GenderFilterOrAll(settings.NpcGenderFilter);
        _raceFilter = RaceFilterOrAll(settings.NpcRaceFilter);
        _pictureSize = Math.Clamp(settings.PictureSize, 120, 400);

        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = Filter;
        // NPCs only FaceFinder has looks for are added at the end; the list stays in name order.
        if (View is ListCollectionView list)
            list.CustomSort = Comparer<object>.Create((a, b) =>
                StringComparer.CurrentCultureIgnoreCase.Compare(((NpcRowViewModel)a).DisplayName, ((NpcRowViewModel)b).DisplayName));
        var last = main.Selections.LastSelectedNpc;
        SelectedNpc = View.Cast<NpcRowViewModel>().FirstOrDefault(r => string.Equals(r.Entry.FormKey.ToString(), last, StringComparison.OrdinalIgnoreCase))
                      ?? View.Cast<NpcRowViewModel>().FirstOrDefault();
        UpdateSummary();
        FillRaces();

        _progressTimer.Tick += (_, _) => UpdatePictureProgress();
        StartPictureJob();
    }

    // Nothing hides the NPC you have selected; it goes once you select another and it doesn't fit the search and filters.
    private bool Filter(object o) => o is NpcRowViewModel r && (r == SelectedNpc || MatchesFilters(r));

    private bool MatchesFilters(NpcRowViewModel r) => Matches(r, SearchText, ModFilter, ShowSingleLook, HideDisabled,
        ShowPicksOnly, HidePicked, gender: GenderFilter, race: RaceFilter, showGeneric: ShowGenericNpcs);

    /// <summary>
    /// Whether an NPC list with this search and these filters shows the NPC. <paramref name="picksOnly"/>: only NPCs whose
    /// face was picked in Pick faces, and with <paramref name="withCopies"/> also those a face was copied onto.
    /// <paramref name="gender"/> and <paramref name="race"/>: the NPC's own, before any face copy.
    /// </summary>
    public static bool Matches(NpcRowViewModel r, string search, string modFilter, bool showSingleLook, bool hideDisabled,
        bool picksOnly = false, bool hidePicked = false, bool withCopies = false, string? gender = null, string? race = null, bool showGeneric = true, bool withSources = false)
    {
        // An NPC that isn't in the game only shows as a face to copy, except one a disabled mod adds: it's listed like the rest.
        if (r.Entry.OnlyToCopy && !withSources && !r.Entry.FromDisabledMod) return false;
        // "Hide disabled": NPCs a disabled mod adds are hidden.
        if (hideDisabled && r.Entry.FromDisabledMod) return false;
        // Generic NPCs (not named characters) only show when asked for; an NPC you picked, copied onto or renamed always shows.
        if (!showGeneric && !r.Entry.IsNamed && !(r.IsChanged || r.HasCopy || r.CustomName != null || (withSources && r.IsCopiedFrom))) return false;
        if (picksOnly && !(r.IsPicked || (withCopies && r.HasCopy) || (withSources && r.IsCopiedFrom))) return false;
        // "Hide picked": NPCs with an amber or teal face (or, in Copy faces, a face copied onto them) are hidden.
        if (hidePicked && (r.IsPicked || r.IsTeal || (withCopies && r.HasCopy))) return false;
        if (gender == MaleFilter && r.Entry.IsFemale || gender == FemaleFilter && !r.Entry.IsFemale) return false;
        if (race != null && race != AllRacesFilter && !string.Equals(r.Entry.Race, race, StringComparison.CurrentCultureIgnoreCase)) return false;
        if (!showSingleLook && r.LookCount < 2) return false;
        // A source: a face mod's face, or the NPC's own face (the game's, or its NPC mod's).
        if (modFilter != AllModsFilter && !r.Entry.Looks.Any(l => l.ModName == modFilter) &&
            !string.Equals(r.Entry.OriginalName, modFilter, StringComparison.OrdinalIgnoreCase)) return false;
        if (search.Length == 0) return true;
        return r.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               (r.Entry.EditorId?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               r.Entry.FormKey.ToString().Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A list over the same NPCs (Copy faces has two), in name order, filtered by <paramref name="filter"/>.</summary>
    public ListCollectionView NewView(Predicate<object> filter) => new(Rows)
    {
        Filter = filter,
        CustomSort = Comparer<object>.Create((a, b) =>
            StringComparer.CurrentCultureIgnoreCase.Compare(((NpcRowViewModel)a).DisplayName, ((NpcRowViewModel)b).DisplayName)),
    };

    /// <summary>The search or a filter changed (Copy faces' NPC 1 list uses the same ones).</summary>
    public event Action? FilterChanged;

    private bool _redrawing;

    /// <summary>Redraws the list. The selection the list reports while it does isn't a choice of yours, so it's put back.</summary>
    private void RedrawView()
    {
        var keep = SelectedNpc;
        _redrawing = true;
        try { View.Refresh(); }
        finally { _redrawing = false; }
        if (SelectedNpc != keep) SelectedNpc = keep;
    }

    /// <summary>Shows the NPCs that match the search and filters now (in every list using them).</summary>
    public void RefreshLists()
    {
        RedrawView();
        FillRaces();
        FilterChanged?.Invoke();
    }

    /// <summary>
    /// Fills a race dropdown with the races of the NPCs <paramref name="listed"/> says its list shows (not counting the
    /// race choice itself, so you can switch straight to another race). The selected race always stays.
    /// </summary>
    public void FillRaces(ObservableCollection<string> filters, Func<NpcRowViewModel, bool> listed, string selected)
    {
        var races = Rows.Where(listed).Select(r => r.Entry.Race).OfType<string>().Append(selected)
            .Where(r => r != AllRacesFilter).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(NpcRaces.OrderOf).ThenBy(r => r, StringComparer.CurrentCultureIgnoreCase).Prepend(AllRacesFilter).ToList();
        for (var i = filters.Count - 1; i >= 0; i--)
            if (!races.Contains(filters[i], StringComparer.CurrentCultureIgnoreCase)) filters.RemoveAt(i);
        for (var i = 0; i < races.Count; i++)
            if (i >= filters.Count || !string.Equals(filters[i], races[i], StringComparison.CurrentCultureIgnoreCase)) filters.Insert(i, races[i]);
    }

    private void FillRaces() => FillRaces(RaceFilters,
        r => r == SelectedNpc || Matches(r, SearchText, ModFilter, ShowSingleLook, HideDisabled, ShowPicksOnly, HidePicked, gender: GenderFilter, showGeneric: ShowGenericNpcs), RaceFilter);

    partial void OnSearchTextChanged(string value)
    {
        RefreshLists();
        _main.Settings.NpcSearch = value;
        _main.SaveSettingsSoon();
    }

    partial void OnModFilterChanged(string value)
    {
        RefreshLists();
        _main.Settings.NpcModFilter = value;
        _main.SaveSettings();
    }

    /// <summary>
    /// The filter lists the mods that change NPCs' looks: overhauls (also ones with other content) and mods that add
    /// NPCs and change others, enabled or disabled (their faces work either way).
    /// </summary>
    private void FillModFilters() => FillModFilters(ModFilters, HideDisabled);

    /// <summary>
    /// Every source of NPCs' faces, modded or not: face mods, and where NPCs' own faces come from (the game, with its DLCs
    /// and Creation Club, or the NPC mod that adds them). With <paramref name="hideDisabled"/>, disabled mods are left out.
    /// </summary>
    public void FillModFilters(ObservableCollection<string> target, bool hideDisabled)
    {
        var enabled = (_main.Setup?.AllMods ?? []).GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Any(m => m.IsEnabled), StringComparer.OrdinalIgnoreCase);
        var names = _index.Npcs.SelectMany(n => n.Looks.Select(l => l.ModName).Append(n.OriginalName))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !hideDisabled || enabled.GetValueOrDefault(n, true))
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        target.Clear();
        target.Add(AllModsFilter);
        foreach (var n in names) target.Add(n);
    }

    /// <summary>"Hide disabled" (shared with Copy faces' NPC 1 list): NPCs a disabled mod adds are hidden.</summary>
    [ObservableProperty] private bool _hideDisabled;

    partial void OnHideDisabledChanged(bool value)
    {
        var current = ModFilter;
        FillModFilters();
        ModFilter = ModFilters.Contains(current) ? current : AllModsFilter; // a disabled mod picked there goes
        RefreshLists();
        _main.Settings.HideDisabledNpcs = value;
        _main.SaveSettings();
    }

    /// <summary>"Hide picked" (shared with Copy faces' NPC 1 list): NPCs with an amber or teal face are hidden.</summary>
    [ObservableProperty] private bool _hidePicked;

    partial void OnHidePickedChanged(bool value)
    {
        RefreshLists();
        _main.Settings.HidePickedNpcs = value;
        _main.SaveSettings();
    }

    partial void OnShowGenericNpcsChanged(bool value)
    {
        RefreshLists();
        _main.Settings.ShowGenericNpcs = value;
        _main.SaveSettings();
    }

    partial void OnShowSingleLookChanged(bool value)
    {
        RefreshLists();
        _main.Settings.ShowSingleLookNpcs = value;
        _main.SaveSettings();
    }

    partial void OnShowPicksOnlyChanged(bool value)
    {
        RefreshLists();
        _main.Settings.ShowPicksOnly = value;
        _main.SaveSettings();
    }

    partial void OnGenderFilterChanged(string value)
    {
        RefreshLists();
        _main.Settings.NpcGenderFilter = value;
        _main.SaveSettings();
    }

    partial void OnRaceFilterChanged(string value)
    {
        RefreshLists();
        _main.Settings.NpcRaceFilter = value;
        _main.SaveSettings();
    }

    /// <summary>A saved gender filter, or "All genders" when there's none.</summary>
    public static string GenderFilterOrAll(string? saved) => saved != null && GenderFilters.Contains(saved) ? saved : AllGendersFilter;

    /// <summary>A saved race filter if a listed NPC still has that race, else "All races".</summary>
    public string RaceFilterOrAll(string? saved) => saved != null && Rows.Any(r => string.Equals(r.Entry.Race, saved, StringComparison.CurrentCultureIgnoreCase)) ? saved : AllRacesFilter;

    /// <summary>Races of listed NPCs not in the race filter yet, put in the order of <see cref="NpcRaces.Labels"/>. Choices already there are never removed, so a selection stays.</summary>
    private void AddRaces()
    {
        var known = RaceFilters.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        foreach (var race in Rows.Select(r => r.Entry.Race).OfType<string>().Where(known.Add).ToList())
        {
            var at = 1;
            while (at < RaceFilters.Count && (NpcRaces.OrderOf(RaceFilters[at]), RaceFilters[at]).CompareTo((NpcRaces.OrderOf(race), race)) < 0) at++;
            RaceFilters.Insert(at, race);
        }
    }

    /// <summary>A pick or copy changed (Copy faces' NPC 2 list follows it too).</summary>
    public event Action? PicksChanged;

    /// <summary>Lists that show picks only show the NPCs picked now.</summary>
    private void OnPicksChanged()
    {
        UpdateCopySources();
        if ((ShowPicksOnly || HidePicked) && View != null) RefreshLists();
        PicksChanged?.Invoke();
    }

    /// <summary>The NPC list's width (the divider you drag), kept.</summary>
    public GridLength ListWidth
    {
        get => new(Math.Max(240, _main.Settings.NpcListWidth));
        set { _main.Settings.NpcListWidth = value.Value; _main.SaveSettingsSoon(); }
    }

    /// <summary>How far down the NPC list is scrolled, kept.</summary>
    public double ListScroll
    {
        get => _main.Settings.NpcListScroll;
        set { _main.Settings.NpcListScroll = value; _main.SaveSettingsSoon(); }
    }

    partial void OnPictureSizeChanged(double value)
    {
        _main.Settings.PictureSize = value;
        _main.SaveSettingsSoon();
    }

    partial void OnSelectedNpcChanged(NpcRowViewModel? oldValue, NpcRowViewModel? newValue)
    {
        if (_redrawing) return;
        // The NPC kept in the list for being selected goes when it doesn't fit the search and filters.
        if (View != null && (oldValue != null && !MatchesFilters(oldValue) || newValue != null && !View.Contains(newValue))) RefreshLists();
    }

    partial void OnSelectedNpcChanged(NpcRowViewModel? value)
    {
        if (_redrawing) return;
        ShowTiles(value);
        ResetPickCommand.NotifyCanExecuteChanged();
        RemoveCopyCommand.NotifyCanExecuteChanged();
        if (value == null) return;
        _main.Selections.LastSelectedNpc = value.Entry.FormKey.ToString();
        _main.SaveSettingsSoon();
    }

    /// <summary>
    /// The picture for one look. Each one is looked up (or downloaded/generated) once; the background job and the
    /// tiles share the result, so clicking an NPC that isn't done yet simply starts its pictures right away.
    /// </summary>
    public Task<string?> GetPicture(string modName, NpcLook? look, FormKey npc)
    {
        var key = (npc, modName);
        // Until FaceFinder's list is there, nothing is rendered: FaceFinder may have this face. The look is looked
        // up again once the list arrives (the tiles are shown again then).
        if (RenderingWaits) return Task.Run(() => _main.Mugshots.GetAsync(modName, look, npc, CancellationToken.None, render: false));
        var task = _pictures.GetOrAdd(key, _ => Task.Run(() => _main.Mugshots.GetAsync(modName, look, npc, CancellationToken.None)));
        if (task.IsFaulted || task.IsCanceled) _pictures.TryRemove(key, out _);
        return task;
    }

    /// <summary>A renderer is on, but FaceFinder's list isn't there yet.</summary>
    public bool RenderingWaits => _main.Mugshots.Generator != null && _main.Settings.Generator != MugshotGeneratorKind.Off && _main.WaitingForCatalog;

    /// <summary>The picture of a FaceFinder face (from your mugshots folder if you have one, else downloaded).</summary>
    public Task<string?> GetOnlinePicture(OnlineLook online, FormKey npc)
    {
        var key = (npc, online.ChoiceKey);
        return _pictures.GetOrAdd(key, _ => Task.FromResult(_main.Mugshots.GetOnline(online.Face, npc)));
    }

    // FaceFinder pictures being downloaded, so two tiles (or the NPC opened twice) share one download.
    private readonly ConcurrentDictionary<string, Task<string?>> _webSaves = new();

    /// <summary>
    /// A FaceFinder picture not saved yet: downloaded and saved (like NPC Plugin Chooser 2), so from then on it
    /// shows straight away, also after restarting.
    /// </summary>
    public async Task<BitmapImage?> LoadWebBitmapAsync(string url, CancellationToken ct)
    {
        var save = _webSaves.GetOrAdd(url, u => Task.Run(() => _main.Mugshots.SaveWebPictureAsync(u, CancellationToken.None)));
        var path = await save;
        if (path == null) _webSaves.TryRemove(url, out _); // try again next time
        if (path == null || ct.IsCancellationRequested) return null;
        return await LoadBitmapAsync(path);
    }

    /// <summary>A picture already on disk for this look, found without waiting (null if there's none yet).</summary>
    public string? FindSaved(string modName, NpcLook? look, FormKey npc) => _main.Mugshots.FindSaved(modName, look, npc);

    public string? FindSavedOnline(OnlineLook online, FormKey npc) => _main.Mugshots.FindSavedOnline(online.Face, npc);

    /// <summary>
    /// Reads a picture without holding up the window: one shown recently comes from memory straight away; others are
    /// read on a background thread (many at once), so opening an NPC with 100 looks doesn't stutter.
    /// </summary>
    public async Task<BitmapImage?> LoadBitmapAsync(string path)
    {
        if (_bitmaps.ContainsKey(path)) return LoadBitmap(path);
        var bmp = await Task.Run(() => ReadBitmap(path));
        if (bmp != null) Remember(path, bmp);
        return bmp;
    }

    private static BitmapImage? ReadBitmap(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 400;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    /// <summary>After FaceFinder's list is downloaded: adds its faces and shows them.</summary>
    public void ApplyCatalog(FaceFinderCatalog catalog)
    {
        AddOnlineLooks(catalog);
        RestoreCopiesAndNames(); // NPCs only FaceFinder has faces for are there now
        ApplyToggles();
        _pictures.Clear(); // looks FaceFinder has faces for now use those
        _webSaves.Clear(); // pictures FaceFinder changed were deleted and are downloaded again
        _bitmaps.Clear();
        _bitmapOrder.Clear();
        RefreshLists();
        ShowTiles(SelectedNpc);
        UpdateSummary();
        SaveChoices();
        _main.Favorites?.Reload(); // FaceFinder faces of mods installed since move to their real face
        StartPictureJob(); // renders only what neither your mugshots nor FaceFinder have
    }

    /// <summary>Starts rendering after FaceFinder's list couldn't be downloaded.</summary>
    public void ResumePictures()
    {
        ShowTiles(SelectedNpc); // its missing mugshots can be rendered now
        StartPictureJob();
    }

    /// <summary>
    /// Adds FaceFinder's faces from mods you don't have installed as looks, also for NPCs no installed mod changes
    /// (as long as the NPC's plugin is in your game). Saved picks of such faces are restored; when the mod has been
    /// installed since, the pick moves to its real look.
    /// </summary>
    private void AddOnlineLooks(FaceFinderCatalog catalog)
    {
        var setup = _main.Setup!;
        var installed = setup.AllMods;
        var installedById = catalog.Mods.ToDictionary(m => m.Id, m => FaceFinderCatalog.InstalledMod(m, installed));
        // No manager: FaceFinder mods you said you copied into Data ("I've installed it" on Summary).
        var byHand = _main.Selections.InstalledByHand.ToHashSet();
        // A version of it that has a face for the NPC counts as installed too (see FaceFinderCatalog.IsVersionOf).
        List<OnlineLook> OnlineFor(IEnumerable<FaceFinderFace> faces, IReadOnlyList<NpcLook> looks) => faces
            .Where(f => installedById.TryGetValue(f.ModId, out var folder) && folder == null && !byHand.Contains(f.ModId) && !FaceFinderCatalog.IsBaseGame(catalog.Mod(f.ModId)!) &&
                        VersionLook(looks, catalog.Mod(f.ModId)!) == null)
            .GroupBy(f => f.ModId).Select(g => new OnlineLook(catalog.Mod(g.Key)!, g.First()))
            .OrderBy(o => o.Mod.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        var known = new HashSet<string>();
        foreach (var row in Rows)
        {
            known.Add(FaceFinderCatalog.NpcKey(row.Entry.FormKey));
            row.SetOnline(OnlineFor(catalog.FacesFor(row.Entry.FormKey), row.Entry.Looks));
            if (row.IsPicked && OnlineFaceOf(row, row.ChosenMod) is { } online) row.ChosenMod = online;
        }

        // NPCs only FaceFinder has looks for. Their plugin must be in the game, or the NPC doesn't exist there.
        var loadOrder = setup.LoadOrder.ToDictionary(k => k.FileName.String, StringComparer.OrdinalIgnoreCase);
        var saved = _main.Selections.Choices;
        foreach (var (key, faces) in catalog.FacesByNpc)
        {
            if (known.Contains(key)) continue;
            var colon = key.IndexOf(':');
            if (!loadOrder.TryGetValue(key[(colon + 1)..], out var plugin)) continue;
            var online = OnlineFor(faces, []);
            if (online.Count == 0) continue;
            var formKey = new FormKey(plugin, uint.Parse(key[..colon], System.Globalization.NumberStyles.HexNumber));
            // The game's own record gives the name (FaceFinder's copy can hold stray line breaks); no record means
            // the NPC doesn't exist in this game.
            if (NpcScanner.FindRecord(_main.Plugins, formKey) is not { } record) continue;
            if (_main.Plugins.RaceLabel(record.Race.FormKey) is not { } raceLabel) continue;
            string? recordName;
            try { recordName = NameText.Fix(record.Name?.String); } catch { recordName = null; }
            var entry = new NpcEntry
            {
                FormKey = formKey,
                EditorId = record.EditorID,
                Name = CleanName(recordName) ?? CleanName(faces.Select(f => f.NpcName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))),
                IsFemale = record.Configuration.Flags.HasFlag(Mutagen.Bethesda.Skyrim.NpcConfiguration.Flag.Female),
                IsNamed = NpcScanner.IsNamed(record),
                Race = raceLabel,
                Looks = [],
                OriginalName = OriginalNameOf(plugin.FileName.String),
            };
            saved.TryGetValue(formKey.ToString(), out var c);
            var row = new NpcRowViewModel(entry, "") { IsPicked = c != null, PendingOnlinePick = c != null && OnlineLook.ModIdOf(c) != null ? c : null };
            row.SetOnline(online);
            AddRow(row);
        }

        foreach (var row in Rows.Where(r => r.PendingOnlinePick != null))
        {
            var pick = row.PendingOnlinePick!;
            row.PendingOnlinePick = null;
            var modId = OnlineLook.ModIdOf(pick)!.Value;
            if (row.Online.Any(o => o.Mod.Id == modId)) { row.ChosenMod = pick; continue; }
            // Copied into Data by hand: the face in Data now (what the game shows) is that mod's.
            if (byHand.Contains(modId)) { row.ChosenMod = NpcRowViewModel.DefaultChoice(row.Entry); continue; }
            // Installed since it was picked: use its real look.
            var folder = installedById.GetValueOrDefault(modId);
            var look = (folder == null ? null : row.Entry.Looks.FirstOrDefault(l => l.Source.Mod == folder))
                       ?? (catalog.Mod(modId) is { } mod ? VersionLook(row.Entry.Looks, mod) : null);
            if (look != null) row.ChosenMod = look.ModName;
        }
        AddRaces();
    }

    /// <summary>The NPC's face from an installed version of a FaceFinder mod (see <see cref="FaceFinderCatalog.IsVersionOf"/>), or null.</summary>
    private static NpcLook? VersionLook(IReadOnlyList<NpcLook> looks, FaceFinderMod mod) =>
        looks.FirstOrDefault(l => l.Faces.IsFace && FaceFinderCatalog.IsVersionOf(l.Source.Mod.Name, mod));

    /// <summary>A name on one line: line breaks and repeated spaces become one space.</summary>
    private static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return string.Join(' ', name.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
    }

    private string OriginalNameOf(string plugin) =>
        _main.Setup!.PluginOwner(plugin)?.Name
        ?? (OriginalSources.IsGamePlugin(plugin) ? OriginalSources.BaseGameName : plugin);

    /// <summary>Reads a picture (or takes it from the recently shown ones).</summary>
    public BitmapImage? LoadBitmap(string path)
    {
        if (_bitmaps.TryGetValue(path, out var node))
        {
            _bitmapOrder.Remove(node);
            _bitmapOrder.AddFirst(node);
            return node.Value.Image;
        }
        if (ReadBitmap(path) is not { } bmp) return null;
        Remember(path, bmp);
        return bmp;
    }

    private void Remember(string key, BitmapImage bmp)
    {
        if (_bitmaps.ContainsKey(key)) return;
        _bitmaps[key] = _bitmapOrder.AddFirst((key, bmp));
        while (_bitmapOrder.Count > BitmapCacheSize)
        {
            _bitmaps.Remove(_bitmapOrder.Last!.Value.Path);
            _bitmapOrder.RemoveLast();
        }
    }

    /// <summary>
    /// With "Render all NPCs" on: renders, in the background, the pictures of looks that have none yet: no mugshot,
    /// no FaceFinder face and not rendered before. Otherwise only the NPC you open is rendered (by its tiles).
    /// </summary>
    private void StartPictureJob()
    {
        _pictureJob?.Cancel();
        var cts = _pictureJob = new CancellationTokenSource();
        var visibleFirst = View.Cast<NpcRowViewModel>().Concat(Rows).Distinct().ToList();
        var mugshots = _main.Mugshots;
        _picturesTotal = 0;
        _picturesDone = 0;
        PictureProgress = "";
        if (mugshots.Generator == null || _main.Settings.Generator == MugshotGeneratorKind.Off || !_main.Settings.RenderAllNpcs) return;
        // Until FaceFinder's list is there, it isn't known which looks it has faces for, and those are never rendered.
        if (_main.WaitingForCatalog) { PictureProgress = "Rendering waits for FaceFinder's list"; return; }

        _ = Task.Run(async () =>
        {
            try
            {
                // Checking what's missing only looks at files and FaceFinder's list, so it's quick.
                var items = visibleFirst.SelectMany(r =>
                {
                    var looks = r.Entry.Looks.Select(l => (ModName: l.ModName, Look: (NpcLook?)l, r.Entry.FormKey));
                    if (r.Entry.Original == null)
                        // A templated NPC's original is the face of the NPC it borrows its look from.
                        return r.Entry.OriginalPicture is { } p ? looks.Append((ModName: r.Entry.OriginalName, Look: (NpcLook?)p, FormKey: p.Npc)) : looks;
                    return r.Entry.OriginalIsLook ? looks : looks.Append((ModName: r.Entry.OriginalName, Look: r.Entry.Original, r.Entry.FormKey));
                }).Where(i => i.Look != null && !mugshots.HasPicture(i.ModName, i.Look, i.FormKey)).ToList();
                if (cts.IsCancellationRequested) return;
                _picturesTotal = items.Count;
                Application.Current.Dispatcher.Invoke(() => { if (!cts.IsCancellationRequested) { _progressTimer.Start(); UpdatePictureProgress(); } });

                await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cts.Token },
                    async (item, _) =>
                    {
                        try { await GetPicture(item.ModName, item.Look, item.FormKey); }
                        catch { /* logged by the picture service */ }
                        Interlocked.Increment(ref _picturesDone);
                    });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void UpdatePictureProgress()
    {
        if (_picturesDone >= _picturesTotal)
        {
            _progressTimer.Stop();
            PictureProgress = _picturesTotal == 0 ? "" : $"Rendered {_picturesTotal:N0} missing mugshots";
            return;
        }
        PictureProgress = $"Rendering missing mugshots: {_picturesDone:N0} / {_picturesTotal:N0}";
    }

    /// <summary>"Hide mods not installed" (or "Use FaceFinder") changed: shows or hides FaceFinder faces of mods you don't have.</summary>
    public void RefreshNotInstalled()
    {
        NpcRowViewModel.HideNotInstalled = _main.Settings.UseFaceFinder && _main.Settings.HideNotInstalled;
        foreach (var row in Rows) row.RefreshLookCount();
        RefreshLists();
        ShowTiles(SelectedNpc);
    }

    /// <summary>"Render all NPCs" changed: starts or stops rendering in the background.</summary>
    public void RestartPictureJob() => StartPictureJob();

    /// <summary>After switching renderer (or picture settings), look everything up again.</summary>
    public void RestartPictures()
    {
        _pictureJob?.Cancel();
        _pictures.Clear();
        _webSaves.Clear(); // saved FaceFinder pictures may have been removed
        _bitmaps.Clear(); // a picture made again keeps its file name, so don't show the old one from memory
        _bitmapOrder.Clear();
        ShowTiles(SelectedNpc);
        StartPictureJob();
        _main.Favorites?.Reload();
    }

    private void ShowTiles(NpcRowViewModel? row)
    {
        _tileLoading?.Cancel();
        Tiles.Clear();
        if (row == null || _selectedRows.Count > 1) return; // several NPCs selected: no faces
        _tileLoading = new CancellationTokenSource();
        foreach (var tile in MakeTiles(row, row.ChosenMod, null)) Tiles.Add(tile);
        UpdateBorders(row);
        LoadTiles(Tiles.ToList(), _tileLoading.Token);
    }

    /// <summary>
    /// Pick faces' borders: amber your pick, teal the face a "Use for its NPCs" mod gives it, white the face the game shows
    /// now (only for an NPC you didn't pick, with no "Use" mod face: otherwise it's not the face it gets). A face from a "Don't use" mod's skip gets none: nothing was picked. A "Don't use" mod's face gets no white
    /// border either: its faces are never used.
    /// </summary>
    private void UpdateBorders(NpcRowViewModel row)
    {
        var shown = NpcRowViewModel.DefaultChoice(row.Entry);
        var shownIsDontUse = _main.Selections.DontUseMods.Contains(shown);
        foreach (var tile in Tiles)
            tile.Border = tile.IsSelected && row.IsPicked ? TileBorder.Picked
                : tile.IsSelected && row.IsTeal ? TileBorder.UseMod
                : !row.IsPicked && !row.IsTeal && !shownIsDontUse && IsFace(tile, shown) ? TileBorder.GameShown
                : TileBorder.None;
    }

    /// <summary>The tile is the NPC's face with this pick key (a mod that adds the NPC shows its original as its own face).</summary>
    private static bool IsFace(LookTileViewModel tile, string key) => tile.Kind switch
    {
        TileKind.Look => tile.ModName == key || key.Length == 0 && tile.IsOwnModLook,
        TileKind.Original => key.Length == 0,
        TileKind.Online => tile.OnlineLook!.ChoiceKey == key,
        _ => false,
    };

    /// <summary>
    /// The tiles of an NPC's faces, with the one of <paramref name="chosen"/> (a pick key) selected (none when null).
    /// A click picks the face for the NPC, or runs <paramref name="onClick"/> when given.
    /// </summary>
    public List<LookTileViewModel> MakeTiles(NpcRowViewModel row, string? chosen, Action<LookTileViewModel>? onClick)
    {
        var tiles = new List<LookTileViewModel>();
        var entry = row.Entry;
        foreach (var look in entry.Looks)
        {
            bool own = entry.OriginalIsLook && look == entry.Original;
            tiles.Add(new LookTileViewModel(this, look.ModName, look, entry.FormKey, TileKind.Look)
            {
                IsOwnModLook = own,
                Row = row,
                IsSelected = chosen == look.ModName || (own && chosen?.Length == 0),
                OnClick = onClick,
            });
        }
        if (!entry.OriginalIsLook)
            tiles.Add(OriginalTile(row, chosen, onClick));
        foreach (var online in row.Online.Where(o => !NpcRowViewModel.HideNotInstalled || o.ChoiceKey == row.ChosenMod || o.ChoiceKey == chosen))
            tiles.Add(new LookTileViewModel(this, online.Mod.Name, null, entry.FormKey, TileKind.Online)
            {
                OnlineLook = online,
                Row = row,
                IsSelected = chosen == online.ChoiceKey,
                OnClick = onClick,
            });
        var unavailable = UnavailableTiles(row, onClick).ToList();
        // The picked face of a mod that isn't installed anymore stays, amber "Not installed", with its mugshot if you
        // have one (instead of a red tile for that mugshot).
        if (chosen != null && OnlineLook.ModIdOf(chosen) == null && PickKeys.IsMissing(chosen, entry.Looks))
        {
            var name = PickKeys.NameOf(chosen);
            // A renamed mod's mugshots are in a folder with the name the mod had on Nexus.
            var nexusName = PickKeys.NexusIdOf(chosen) is { } nexus ? _main.Catalog?.Mods.FirstOrDefault(m => m.NexusId == nexus)?.Name : null;
            var mugshot = unavailable.FirstOrDefault(t => string.Equals(t.ModName, _main.Mugshots.MugshotFolderOf(name), StringComparison.OrdinalIgnoreCase) ||
                nexusName != null && FaceFinderCatalog.Normalize(t.ModName) == FaceFinderCatalog.Normalize(nexusName));
            if (mugshot != null) unavailable.Remove(mugshot);
            tiles.Add(new LookTileViewModel(this, name, null, entry.FormKey, TileKind.Missing)
            {
                MissingKey = chosen,
                MugshotPath = mugshot?.MugshotPath,
                IsSelected = true,
                OnClick = onClick,
                Row = row,
            });
        }
        tiles.AddRange(unavailable);
        return tiles;
    }

    /// <summary>One of an NPC's faces by pick key ("" the original), as a tile with its picture; null when it has none.</summary>
    public LookTileViewModel? FaceTile(NpcRowViewModel row, string key) =>
        MakeTiles(row, key, _ => { }).FirstOrDefault(t => t.IsSelected);

    /// <summary>Starts loading the tiles' pictures (and finding pluginless faces' plugins).</summary>
    public void LoadTiles(IReadOnlyList<LookTileViewModel> tiles, CancellationToken ct)
    {
        foreach (var tile in tiles)
            _ = tile.LoadImageAsync(ct);
        _ = FindFacePluginsAsync(tiles.Where(t => t.Kind == TileKind.Look && t.Look is { IsFacesOnly: true }).ToList(), ct);
    }

    /// <summary>Finds, for each pluginless look shown, the plugin its face was made for (see <see cref="FacePlugins"/>).</summary>
    private async Task FindFacePluginsAsync(List<LookTileViewModel> tiles, CancellationToken ct)
    {
        if (tiles.Count == 0) return;
        try
        {
            var finder = await _main.FacePlugins;
            foreach (var tile in tiles)
            {
                var plugin = await Task.Run(() => finder.PluginFor(tile.Look!), ct);
                if (ct.IsCancellationRequested) return;
                tile.FacePlugin = plugin?.FileName.String;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Core.Logging.NamLog.Repeated("Finding face plugins failed", "Finding face plugins failed: " + ex); }
    }

    /// <summary>
    /// The tile for the NPC's own look. An NPC whose look comes from another NPC (a template) shows that NPC's face;
    /// one whose template is a leveled list gets a random face in game, so there's no single face to show.
    /// </summary>
    private LookTileViewModel OriginalTile(NpcRowViewModel row, string? chosen, Action<LookTileViewModel>? onClick)
    {
        var entry = row.Entry;
        var (borrowed, random) = (entry.OriginalBorrowedFrom, entry.OriginalIsRandom);
        if (entry.Original == null && borrowed == null && !random && entry.Looks.Count == 0 &&
            NpcScanner.FindRecord(_main.Plugins, entry.FormKey) is { } record && NpcScanner.IsTemplatedForLooks(record))
            (borrowed, random) = NpcScanner.LookSource(_main.Plugins, record); // an NPC only FaceFinder has looks for
        var pictureNpc = entry.Original == null ? entry.OriginalPicture?.Npc ?? borrowed ?? entry.FormKey : entry.FormKey;
        return new LookTileViewModel(this, entry.OriginalName, entry.Original ?? entry.OriginalPicture, pictureNpc, TileKind.Original)
        {
            IsSelected = chosen?.Length == 0,
            OnClick = onClick,
            Row = row,
            OriginalNote = random ? "original · random face" : null,
            NoPictureText = random ? "Random face in game" : null,
            OriginalNoteToolTip = random
                ? "In the game this NPC gets one of several faces at random each time it appears, so there's no single face to show."
                : borrowed != null ? "In the game this NPC uses another NPC's face, so that face is shown here." : null,
        };
    }

    /// <summary>Mugshots in your mugshot folder of mods that aren't loaded: shown like the others, but can't be picked.</summary>
    private IEnumerable<LookTileViewModel> UnavailableTiles(NpcRowViewModel row, Action<LookTileViewModel>? onClick)
    {
        var entry = row.Entry;
        var mugshots = _main.Mugshots;
        // Skyrim Special Edition (and NPC2's "Skyrim" and "Creation Club") isn't a mod: its folders are only ever the original look.
        var shown = entry.Looks.Select(l => mugshots.MugshotFolderOf(l.ModName))
            .Append(mugshots.MugshotFolderOf(entry.OriginalName))
            .Append(OriginalSources.BaseGameName).Concat(OriginalSources.OlderBaseGameFolders)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A FaceFinder tile already shows that mod (and uses this mugshot as its picture).
        var online = row.Online.Select(o => FaceFinderCatalog.Normalize(o.Mod.Name)).ToHashSet();
        shown.UnionWith(mugshots.FindAllMugshots(entry.FormKey).Select(m => m.Folder).Where(f => online.Contains(FaceFinderCatalog.Normalize(f))));
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in _main.Setup?.AllMods ?? []) installed.TryAdd(mugshots.MugshotFolderOf(mod.Name), mod.Name);
        foreach (var (folder, picture) in mugshots.FindAllMugshots(entry.FormKey))
        {
            if (shown.Contains(folder)) continue;
            // Every installed mod with faces is loaded, so an installed one here just has no face for this NPC.
            var (reason, message) = installed.TryGetValue(folder, out var mod)
                ? ("No face for this NPC", $"{mod} has no face for this NPC.")
                : ("Not installed", $"{folder} isn't installed. This mugshot comes from your mugshots folder, so there's no face to pick.");
            yield return new LookTileViewModel(this, folder, null, entry.FormKey, TileKind.Unavailable)
            {
                MugshotPath = picture,
                Row = row,
                UnavailableReason = reason,
                UnavailableMessage = message,
                OnClick = onClick,
            };
        }
    }

    public bool IsFavorite(LookTileViewModel tile) => tile.Row != null && _main.Favorites?.Contains(tile.Row, tile.Key) == true;

    public void ToggleFavorite(LookTileViewModel tile) => _main.Favorites?.Toggle(tile);

    /// <summary>Faces on show say "Add to favorites" or "Remove from favorites" as they are now.</summary>
    public void RefreshFavoriteMenus()
    {
        foreach (var tile in Tiles.Concat(_main.CopyFaces?.Tiles ?? [])) tile.RefreshFavorite();
    }

    /// <summary>A face by pick key, moved to the installed mod's face when it's a FaceFinder face of a mod installed since.</summary>
    public string InstalledFaceOrSame(NpcRowViewModel row, string face) => InstalledFace(row, face) ?? OnlineFaceOf(row, face) ?? face;

    /// <summary>The search or a filter hides the NPC a favorite takes you to: they're cleared, so it shows in the list.</summary>
    public void ShowInLists(NpcRowViewModel row)
    {
        if (View.Cast<NpcRowViewModel>().Contains(row)) return;
        SearchText = "";
        ModFilter = AllModsFilter;
        GenderFilter = AllGendersFilter;
        RaceFilter = AllRacesFilter;
        ShowPicksOnly = false;
        if (!View.Cast<NpcRowViewModel>().Contains(row)) { ShowSingleLook = true; HideDisabled = false; HidePicked = false; ShowGenericNpcs = true; }
    }

    /// <summary>
    /// A favorite of the NPC itself: shows the NPC in Pick faces and picks that face for it, taking off a face copied
    /// onto it, so it's the face the NPC uses.
    /// </summary>
    public void PickFace(NpcRowViewModel row, string key)
    {
        if (row.Copy != null) SetCopy(row, null);
        ShowInLists(row);
        SelectedNpc = row;
        if (Tiles.FirstOrDefault(t => t.Key == key && !t.IsUnavailable) is { } tile) Choose(tile);
        else
        {
            // A FaceFinder face hidden by "Hide not installed": picked all the same, and shown now that it's the pick.
            row.ChosenMod = key;
            row.IsPicked = true;
            ShowTiles(row);
            UpdateSummary();
            SaveChoices();
            OnPicksChanged();
        }
    }

    /// <summary>A click on the face that's already picked: the NPC list scrolls to the NPC (if it isn't on screen).</summary>
    public event Action? ScrollToSelectedRequested;

    public void Choose(LookTileViewModel tile)
    {
        if (SelectedNpc == null) return;
        if (tile.IsUnavailable)
        {
            MessageBox.Show(Application.Current.MainWindow!, tile.UnavailableMessage, AppSettings.AppName);
            return;
        }
        if (tile.IsSelected && SelectedNpc.IsPicked) // your pick already (also a picked face whose mod isn't installed): the list goes to its NPC
        {
            ScrollToSelectedRequested?.Invoke();
            return;
        }
        var wasOnline = SelectedNpc.ChosenOnline != null;
        SetPick(SelectedNpc, tile.Key);
        foreach (var t in Tiles) t.IsSelected = t == tile;
        UpdateBorders(SelectedNpc);
        if (wasOnline && NpcRowViewModel.HideNotInstalled) ShowTiles(SelectedNpc); // the face picked before hides now
        UpdateSummary();
        SaveChoices();
        OnPicksChanged();
    }

    /// <summary>
    /// Picks a face for an NPC (amber). The face a "Use for its NPCs" mod gives it already isn't a pick: it stays teal
    /// (and a pick it had is undone).
    /// </summary>
    private void SetPick(NpcRowViewModel row, string key)
    {
        row.ChosenMod = key;
        row.IsPicked = !(row.UseMod != null && key == ToggledChoice(row));
    }

    /// <summary>The NPCs selected in the list (several with Ctrl or Shift: then no faces show).</summary>
    private List<NpcRowViewModel> _selectedRows = [];

    public void SetSelectedRows(IEnumerable<NpcRowViewModel> rows)
    {
        var several = _selectedRows.Count > 1;
        _selectedRows = rows.ToList();
        if (several != _selectedRows.Count > 1) ShowTiles(SelectedNpc);
        ResetPickCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Right-click "Use this mod for all its NPCs": the mod's toggle in Pick mods turns teal. Your picks stay.</summary>
    public void UseModForAll(LookTileViewModel tile)
    {
        if (tile.CanUseForAll) SetToggle(tile.ModName, ModToggle.Use);
    }

    /// <summary>Right-click "Don't use this mod for all its NPCs": the mod's toggle in Pick mods turns red. Your picks stay.</summary>
    public void DontUseModForAll(LookTileViewModel tile)
    {
        if (tile.CanUseForAll) SetToggle(tile.ModName, ModToggle.DontUse);
    }

    /// <summary>A face mod's toggle in Pick mods.</summary>
    public ModToggle ToggleOf(string mod) =>
        _main.Selections.UseMods.Contains(mod) ? ModToggle.Use : _main.Selections.DontUseMods.Contains(mod) ? ModToggle.DontUse : ModToggle.Off;

    /// <summary>Sets a face mod's toggle. A mod turned teal goes to the bottom of Loadorder's teal mods (it wins).</summary>
    public void SetToggle(string mod, ModToggle state) => SetToggles([mod], state);

    /// <summary>Sets several face mods' toggles at once (several mods selected in Pick mods).</summary>
    public void SetToggles(IEnumerable<string> mods, ModToggle state)
    {
        var selections = _main.Selections;
        var changed = false;
        foreach (var mod in mods)
        {
            if (ToggleOf(mod) == state) continue;
            selections.UseMods.Remove(mod);
            selections.DontUseMods.Remove(mod);
            if (state == ModToggle.Use) selections.UseMods.Add(mod);
            else if (state == ModToggle.DontUse) selections.DontUseMods.Add(mod);
            changed = true;
        }
        if (changed) OnTogglesChanged();
    }

    /// <summary>Loadorder dragged into a new order (the later one wins).</summary>
    public void SetUseOrder(IReadOnlyList<string> order)
    {
        var selections = _main.Selections;
        if (order.SequenceEqual(selections.UseMods)) return;
        selections.UseMods = order.ToList();
        OnTogglesChanged();
    }

    /// <summary>Pick mods' toggles changed (in Pick mods, or from a right-click here).</summary>
    public event Action? TogglesChanged;

    private void OnTogglesChanged()
    {
        ApplyToggles();
        ShowTiles(SelectedNpc);
        UpdateSummary();
        _main.SaveSettings();
        OnPicksChanged();
        TogglesChanged?.Invoke();
    }

    /// <summary>
    /// Gives every NPC you didn't pick its face from Pick mods' toggles (see <see cref="ModToggles"/>): a "Use for its
    /// NPCs" mod's face, else what the game shows, skipping every "Don't use" mod. Your picks stay.
    /// </summary>
    private void ApplyToggles()
    {
        if (_main.Setup == null) return;
        var selections = _main.Selections;
        var dontUse = selections.DontUseMods.ToHashSet();
        var ranking = new LookRanking(_main.Setup);
        foreach (var row in Rows)
        {
            var face = ModToggles.Decide(row.Entry, selections.UseMods, dontUse, ranking);
            row.UseMod = face.UseMod;
            row.SkippedMod = face.SkippedMod;
            if (!row.IsPicked) row.ChosenMod = face.Choice;
        }
    }

    /// <summary>
    /// Once per profile (with toggles set): the old right-click "Use / Don't use this mod for all its NPCs" saved its
    /// result as a pick for every NPC of the mod. Those picks are the face the toggles give now, so they're taken off;
    /// the NPCs keep the same face, from the toggles.
    /// </summary>
    private void ClearOldModPicks()
    {
        var selections = _main.Selections;
        if (selections.OldModPicksCleared || _main.Setup == null || selections.UseMods.Count + selections.DontUseMods.Count == 0) return;
        var cleared = 0;
        var dontUse = selections.DontUseMods.ToHashSet();
        var ranking = new LookRanking(_main.Setup);
        foreach (var row in Rows.Where(r => r.IsPicked && r.PendingOnlinePick == null && (r.UseMod != null || r.SkippedMod != null)))
        {
            // The old "Don't use" saved what the game shows without that mod; the old "Use" saved the mod's face.
            var oldDontUse = dontUse.Contains(NpcRowViewModel.DefaultChoice(row.Entry)) && row.ChosenMod == ModToggles.Decide(row.Entry, [], dontUse, ranking).Choice;
            if (!oldDontUse && row.ChosenMod != ToggledChoice(row)) continue;
            row.ChosenMod = ToggledChoice(row);
            row.IsPicked = false;
            selections.Choices.Remove(row.Entry.FormKey.ToString());
            cleared++;
        }
        selections.OldModPicksCleared = true;
        MugshotService.Log($"Took off {cleared} old picks the toggles in Pick mods give now.");
        _main.SaveSettings();
    }

    /// <summary>The face an NPC gets when you don't pick one: from Pick mods' toggles, else what the game shows.</summary>
    private string ToggledChoice(NpcRowViewModel row) => _main.Setup == null ? NpcRowViewModel.DefaultChoice(row.Entry)
        : ModToggles.Decide(row.Entry, _main.Selections.UseMods, _main.Selections.DontUseMods.ToHashSet(), new LookRanking(_main.Setup)).Choice;

    public void LinkMugshotFolder(string modName)
    {
        var settings = _main.Settings;
        Directory.CreateDirectory(settings.EffectiveMugshotsFolder);
        var dialog = new OpenFolderDialog { Title = $"Mugshot folder for {modName}", InitialDirectory = settings.EffectiveMugshotsFolder };
        if (dialog.ShowDialog() != true) return;
        settings.MugshotFolderLinks[modName] = Path.GetFileName(dialog.FolderName);
        _main.SaveSettings();
        foreach (var key in _pictures.Keys.Where(k => k.Item2 == modName).ToList()) _pictures.TryRemove(key, out _);
        ShowTiles(SelectedNpc);
    }

    private void UpdateSummary()
    {
        var changed = Rows.Count(r => r.ChosenMod != NpcRowViewModel.DefaultChoice(r.Entry));
        Summary = $"{Rows.Count(r => !r.Entry.OnlyToCopy):N0} NPCs · {changed:N0} changed";
        ResetPickCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Picked looks from mods you don't have installed, by mod, with how many NPCs wait on each.</summary>
    public List<(FaceFinderMod Mod, List<string> Npcs)> OnlinePicks() => Rows
        .Select(r => (Row: r, Online: r.Copy is { } copy ? copy.From.Online.FirstOrDefault(o => o.ChoiceKey == copy.Face) : r.ChosenOnline))
        .Where(p => p.Online != null)
        .GroupBy(p => p.Online!.Mod.Id)
        .Select(g => (g.First().Online!.Mod, g.Select(p => p.Row.DisplayName).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList()))
        .OrderBy(p => p.Mod.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>
    /// Picked faces of mods that aren't installed anymore, by mod: the mod's name, its Nexus ID if it has one, and the
    /// NPCs waiting on it. A copy on an NPC counts instead of its own pick, as in Save.
    /// </summary>
    public List<(string Name, int? NexusId, List<string> Npcs)> MissingPicks() => Rows
        .Select(r => (Row: r, Key: r.Copy is { } copy
            ? (OnlineLook.ModIdOf(copy.Face) == null && PickKeys.IsMissing(copy.Face, copy.From.Entry.Looks) ? copy.Face : null)
            : r.IsMissingPick && r.PendingOnlinePick == null ? r.ChosenMod : null))
        .Where(p => p.Key != null)
        .GroupBy(p => PickKeys.NameOf(p.Key!), StringComparer.OrdinalIgnoreCase)
        .Select(g => (g.Key, g.Select(p => PickKeys.NexusIdOf(p.Key!)).FirstOrDefault(id => id != null),
            g.Select(p => p.Row.DisplayName).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList()))
        .OrderBy(p => p.Key, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>
    /// The picks as Save needs them. An NPC with a face copied onto it gets that face (a look of the other
    /// NPC); its pick here waits until the copy is removed.
    /// </summary>
    public Dictionary<FormKey, NpcLook> GetChoices()
    {
        var choices = new Dictionary<FormKey, NpcLook>();
        foreach (var row in Rows)
        {
            if (row.Entry.OnlyToCopy) continue; // not in the game: only a face to copy
            var look = row.Copy is { } copy ? copy.From.CopyableLook(copy.Face) : row.ChosenLook;
            if (look != null) choices[row.Entry.FormKey] = look;
        }
        return choices;
    }

    /// <summary>The names you gave NPCs, as Save needs them.</summary>
    public Dictionary<FormKey, string> GetNames() =>
        Rows.Where(r => r.CustomName != null).ToDictionary(r => r.Entry.FormKey, r => r.CustomName!);

    public int CopiedCount => Rows.Count(r => r.HasCopy);
    public int RenamedCount => Rows.Count(r => r.CustomName != null);
    private bool AnyRenamed() => Rows.Any(r => r.CustomName != null);

    private void AddRow(NpcRowViewModel row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NpcRowViewModel.CustomName)) SaveName(row);
        };
        Rows.Add(row);
    }

    /// <summary>Puts back saved copies and names, for NPCs (and copied-from NPCs) that are in the list now.</summary>
    private void RestoreCopiesAndNames()
    {
        var byKey = Rows.ToDictionary(r => r.Entry.FormKey.ToString(), StringComparer.OrdinalIgnoreCase);
        var selections = _main.Selections;
        foreach (var (key, copy) in selections.Copies.ToList())
        {
            if (!byKey.TryGetValue(key, out var row) || row.Copy != null || !byKey.TryGetValue(copy.From, out var from)) continue;
            // A face of a mod that isn't installed stays copied (as "Not installed"); a renamed one is found by its Nexus ID.
            row.Copy = (from, OnlineLook.ModIdOf(copy.Face) == null ? PickKeys.Load(copy.Face, from.Entry.Looks) : copy.Face);
        }
        // A FaceFinder face of a mod installed since it was copied: the copy moves to the mod's real face.
        foreach (var row in Rows.ToList())
            if (row.Copy is { } c && (InstalledFace(c.From, c.Face) ?? OnlineFaceOf(c.From, c.Face)) is { } moved) SetCopy(row, (c.From, moved));
        foreach (var (key, name) in selections.Names)
            if (byKey.TryGetValue(key, out var row) && row.CustomName == null) row.CustomName = name;
        ResetNamesCommand.NotifyCanExecuteChanged();
        UpdateCopySources();
    }

    /// <summary>Marks the NPCs a face was copied from (see <see cref="NpcRowViewModel.IsCopiedFrom"/>).</summary>
    private void UpdateCopySources()
    {
        var sources = Rows.Where(r => r.Copy != null).Select(r => r.Copy!.Value.From).ToHashSet();
        foreach (var row in Rows) row.IsCopiedFrom = sources.Contains(row);
    }

    /// <summary>
    /// A pick of a mod that isn't installed (saved with its Nexus ID) that FaceFinder has a face for: that FaceFinder face's
    /// key, so it's one "Not installed" tile with FaceFinder's picture instead of two. Null when it's not that.
    /// </summary>
    private static string? OnlineFaceOf(NpcRowViewModel row, string face) =>
        PickKeys.NexusIdOf(face) is { } nexus && PickKeys.IsMissing(face, row.Entry.Looks) && row.Online.FirstOrDefault(o => o.Mod.NexusId == nexus) is { } online
            ? online.ChoiceKey : null;

    /// <summary>For a FaceFinder face ("ff:id") of a mod that's installed now: that mod's face for the NPC (its pick key).</summary>
    private string? InstalledFace(NpcRowViewModel from, string face)
    {
        if (OnlineLook.ModIdOf(face) is not { } modId || _main.Catalog is not { } catalog) return null;
        if (from.Online.Any(o => o.Mod.Id == modId) || catalog.Mod(modId) is not { } mod) return null;
        // Copied into Data by hand (no manager): the face in Data now is that mod's.
        if (_main.Selections.InstalledByHand.Contains(modId)) return from.Entry.DefaultLook?.ModName;
        var folder = FaceFinderCatalog.InstalledMod(mod, _main.Setup!.AllMods);
        return (folder == null ? null : from.Entry.Looks.FirstOrDefault(l => l.Source.Mod == folder)?.ModName)
            ?? VersionLook(from.Entry.Looks, mod)?.ModName;
    }

    /// <summary>Gives an NPC another NPC's face (null: takes the copy off), saved at once.</summary>
    public void SetCopy(NpcRowViewModel row, (NpcRowViewModel From, string Face)? copy)
    {
        row.Copy = copy;
        var key = row.Entry.FormKey.ToString();
        if (copy is { } c) _main.Selections.Copies[key] = new FaceCopy { From = c.From.Entry.FormKey.ToString(), Face = PickKeys.Save(c.Face, c.From.Entry.Looks) };
        else _main.Selections.Copies.Remove(key);
        _main.SaveSettings();
        RemoveCopyCommand.NotifyCanExecuteChanged();
        OnPicksChanged();
    }

    private void SaveName(NpcRowViewModel row)
    {
        var key = row.Entry.FormKey.ToString();
        if (row.CustomName == null) _main.Selections.Names.Remove(key);
        else _main.Selections.Names[key] = row.CustomName;
        _main.SaveSettings();
        ResetNamesCommand.NotifyCanExecuteChanged();
        _main.Favorites?.RefreshNames();
    }

    /// <summary>Step 1's "Remove copied face": the NPC's own pick here applies again.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveCopy))]
    private void RemoveCopy()
    {
        if (SelectedNpc is { } row) SetCopy(row, null);
    }

    private bool CanRemoveCopy() => SelectedNpc?.HasCopy == true;

    /// <summary>"Reset names": a small window listing every renamed NPC, each with an x that gives its own name back.</summary>
    [RelayCommand(CanExecute = nameof(AnyRenamed))]
    private void ResetNames()
    {
        new Views.RenamedNpcsWindow(this) { Owner = Application.Current.MainWindow }.ShowDialog();
    }

    /// <summary>
    /// Only faces you picked are stored, so new or reordered mods still apply to the others. A pick names its mod by Nexus ID
    /// when it has one (<see cref="PickKeys"/>), so renaming the mod keeps it.
    /// </summary>
    public void SaveChoices()
    {
        var choices = _main.Selections.Choices;
        foreach (var row in Rows)
        {
            var key = row.Entry.FormKey.ToString();
            if (row.PendingOnlinePick != null) continue; // FaceFinder's list isn't loaded yet: keep the saved pick
            if (row.IsPicked) choices[key] = PickKeys.Save(row.ChosenMod, row.Entry.Looks);
            else choices.Remove(key);
        }
        _main.SaveSettings();
    }

    public void StopPictures()
    {
        _pictureJob?.Cancel();
        _progressTimer.Stop();
    }

    [RelayCommand]
    private void Next()
    {
        SaveChoices();
        _main.ShowPage(Page.Copy);
    }

    /// <summary>Undoes your pick for the selected NPCs: each gets its face from Pick mods' toggles, or what the game shows.</summary>
    [RelayCommand(CanExecute = nameof(CanResetPick))]
    private void ResetPick()
    {
        if (SelectedNpc is not { } selected) return;
        foreach (var row in _selectedRows.Append(selected).Distinct().Where(r => r.IsPicked))
        {
            row.IsPicked = false;
            row.ChosenMod = ToggledChoice(row);
            row.PendingOnlinePick = null;
        }
        ShowTiles(selected);
        UpdateSummary();
        SaveChoices();
        OnPicksChanged();
    }

    private bool CanResetPick() => SelectedNpc is { IsPicked: true } || _selectedRows.Any(r => r.IsPicked);

    /// <summary>Undoes all your picks (after asking). Pick mods' toggles stay.</summary>
    [RelayCommand]
    private void ResetPicks()
    {
        var picked = Rows.Count(r => r.IsPicked);
        var answer = MessageBox.Show(Application.Current.MainWindow!,
            $"Are you sure? This undoes all your picks ({picked:N0} NPCs). Your toggles in Pick mods stay.",
            AppSettings.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        foreach (var row in Rows)
        {
            row.IsPicked = false;
            row.PendingOnlinePick = null;
        }
        ApplyToggles();
        _main.Selections.Choices.Clear();
        SaveChoices();
        ShowTiles(SelectedNpc);
        UpdateSummary();
        OnPicksChanged();
    }
}
