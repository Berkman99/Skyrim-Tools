using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;
using NpcAppearanceManager.App.Views;

namespace NpcAppearanceManager.App.ViewModels;

public sealed record GeneratorOption(MugshotGeneratorKind Kind, Func<string> Text)
{
    public string Label => Text();
    public override string ToString() => Label; // what the closed dropdown shows
}

public partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    [ObservableProperty] private string? _mo2IniPath;
    /// <summary>"MO2 profile" / "Vortex profile": Automatic, or the one NAM stays on.</summary>
    [ObservableProperty] private ProfileOption? _profile;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditPicksProfile))]
    private ProfileOption? _picksProfile;
    [ObservableProperty] private string? _gameFolder;
    /// <summary>Your mugshots folder in use: the default one in NAM's saved files, or the one you picked.</summary>
    public string MugshotsFolder => _main.Settings.EffectiveMugshotsFolder;

    /// <summary>You picked a folder of your own (so "Use default folder" shows).</summary>
    public bool UsesOwnMugshotsFolder => !string.IsNullOrWhiteSpace(_main.Settings.MugshotsFolder);

    /// <summary>Under the box, when the folder you picked is gone.</summary>
    public string? MugshotsFolderNote => _main.Settings.MugshotsFolderMissing ? NamText.Get("Settings · Mugshots / Mugshots folder gone") : null;

    private void RefreshMugshotsFolder()
    {
        OnPropertyChanged(nameof(MugshotsFolder));
        OnPropertyChanged(nameof(UsesOwnMugshotsFolder));
        OnPropertyChanged(nameof(MugshotsFolderNote));
    }

    /// <summary>"Hide page descriptions": the text on top of Pick mods, Pick faces and Copy faces.</summary>
    [ObservableProperty] private bool _hidePageDescriptions;
    [ObservableProperty] private bool _useFaceFinder;
    [ObservableProperty] private bool _downloadAllFaceFinder;
    [ObservableProperty] private bool _hideNotInstalled;
    [ObservableProperty] private bool _renderAllNpcs;
    [ObservableProperty] private bool _excludeHeight;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RendererOn))]
    private GeneratorOption _generator;
    [ObservableProperty] private string _status = "";

    /// <summary>Why the renderer in the list can't run (empty: it runs, or it's off).</summary>
    [ObservableProperty] private string _rendererProblem = "";

    private void ShowRendererProblem()
    {
        var problem = _main.Setup == null ? NotRendered.No : _main.Mugshots.RendererProblem; // without your mods, no renderer was started yet
        LiveText.Set(this, "RendererProblem", () => RendererProblem = problem switch
        {
            NotRendered.InternalRendererCantStart => NamText.Get("Settings · Mugshots / Renderer couldn't start"),
            NotRendered.PortraitCreatorMissing => NamText.Get("Settings · Mugshots / Portrait Creator not found"),
            _ => "",
        });
    }

    public ObservableCollection<ProfileOption> Profiles { get; } = [];

    /// <summary>"Picks profile": Default, then the ones you made.</summary>
    public ObservableCollection<ProfileOption> PicksProfileOptions { get; } = [];

    /// <summary>A picks profile is each modlist's, so there has to be one.</summary>
    public bool HasSetup => _main.Setup != null;

    /// <summary>Default stays as it is.</summary>
    public bool CanEditPicksProfile => PicksProfile?.Id != null;

    public IReadOnlyList<GeneratorOption> GeneratorOptions { get; } =
    [
        new(MugshotGeneratorKind.Off, () => NamText.Get("Settings · Mugshots / Renderer: off")),
        new(MugshotGeneratorKind.InternalRenderer, () => NamText.Get("Settings · Mugshots / Renderer: internal")),
        new(MugshotGeneratorKind.PortraitCreator, () => NamText.Get("Settings · Mugshots / Renderer: Portrait Creator")),
    ];

    public MainViewModel Main => _main;

    public bool RendererOn => Generator.Kind != MugshotGeneratorKind.Off;

    public bool LaunchedFromMo2 => _main.Setup?.HowFound == "Launched from Mod Organizer 2";

    public IReadOnlyList<ManagerOption> ManagerOptions { get; } =
    [
        new(ModManager.Mo2, () => NamText.Get("Settings · Setup / Manager: MO2")),
        new(ModManager.Vortex, () => NamText.Get("Settings · Setup / Manager: Vortex")),
        new(ModManager.None, () => NamText.Get("Settings · Setup / Manager: none")),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMo2Selected))]
    [NotifyPropertyChangedFor(nameof(IsVortexSelected))]
    [NotifyPropertyChangedFor(nameof(HasProfiles))]
    private ManagerOption _manager;

    /// <summary>MO2 shows its instance and profile; Vortex and no manager show the Skyrim game folder.</summary>
    public bool IsMo2Selected => Manager.Kind == ModManager.Mo2;
    public bool IsVortexSelected => Manager.Kind == ModManager.Vortex;
    public bool HasProfiles => IsMo2Selected || IsVortexSelected;

    /// <summary>Where NAM keeps its settings, mugshot cache and picks list.</summary>
    public string SavedFilesLocation => StorageLocation.Current;

    /// <summary>NAM's saved files are in a folder you chose (so "Reset" shows).</summary>
    public bool UsesOwnSavedFilesLocation => !string.Equals(Path.GetFullPath(StorageLocation.Current).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(StorageLocation.DefaultFolder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        _generator = GeneratorOptions[0];
        _manager = ManagerOptions[0];
        _reloadTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _reloadTimer.Tick += async (_, _) => { _reloadTimer.Stop(); await ReloadIfChangedAsync(); };
    }

    private bool _refreshing;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_main?.CurrentStep is Page.Settings && System.Windows.Application.Current?.Dispatcher.CheckAccess() == true) _main.CheckScreenSoon();
    }

    public void Refresh()
    {
        _refreshing = true;
        try { RefreshCore(); }
        finally { _refreshing = false; }
    }

    // Every change is saved straight away.
    partial void OnUseFaceFinderChanged(bool value)
    {
        Persist(picturesChanged: true);
        if (!_refreshing) _main.Chooser?.RefreshNotInstalled(); // its faces come or go
    }

    partial void OnDownloadAllFaceFinderChanged(bool value)
    {
        if (_refreshing) return;
        _main.Settings.DownloadAllFaceFinder = value;
        _main.SaveSettings();
        if (value) _main.StartDownloadAll();
        else _main.StopDownloadAll(); // what's saved stays; "Remove downloaded mugshots" deletes it
    }
    partial void OnGeneratorChanged(GeneratorOption value) => Persist(generatorChanged: true, picturesChanged: true);

    partial void OnHidePageDescriptionsChanged(bool value)
    {
        if (_refreshing) return;
        _main.Settings.HidePageDescriptions = value;
        _main.SaveSettings();
    }

    partial void OnHideNotInstalledChanged(bool value)
    {
        if (_refreshing) return;
        _main.Settings.HideNotInstalled = value;
        _main.SaveSettings();
        _main.Chooser?.RefreshNotInstalled();
    }

    partial void OnRenderAllNpcsChanged(bool value)
    {
        if (_refreshing) return;
        _main.Settings.RenderAllNpcs = value;
        _main.SaveSettings();
        _main.Chooser?.RestartPictureJob();
    }

    /// <summary>"Use own skin": the face mods it can be for, each with your tick (applied by the next Save).</summary>
    public ObservableCollection<OwnSkinModRow> OwnSkinMods { get; } = [];

    public bool HasOwnSkinMods => OwnSkinMods.Count > 0;

    public void RefreshOwnSkinMods()
    {
        OwnSkinMods.Clear();
        var ticked = _main.Selections.OwnSkinMods;
        foreach (var (mod, npcs) in _main.OwnSkinList())
            OwnSkinMods.Add(new OwnSkinModRow(mod, npcs, ticked.Contains(mod, StringComparer.OrdinalIgnoreCase), OwnSkinTicked));
        OnPropertyChanged(nameof(HasOwnSkinMods));
    }

    // Kept whether or not the mod stays in the list (you stop using it, or uninstall it), for when it's back.
    private void OwnSkinTicked(string mod, bool ticked)
    {
        var mods = _main.Selections.OwnSkinMods;
        mods.RemoveAll(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase));
        if (ticked) mods.Add(mod);
        _main.SaveSettings();
    }

    /// <summary>"Hidden mods": the mods hidden with "Hide this mod's faces", each with an Unhide button (none: the list isn't there).</summary>
    public ObservableCollection<HiddenModRow> HiddenMods { get; } = [];

    public bool HasHiddenMods => HiddenMods.Count > 0;

    internal static IEnumerable<string> InOrder(IEnumerable<string> mods) => mods.OrderBy(m => m, StringComparer.CurrentCultureIgnoreCase);

    private void RefreshHiddenMods()
    {
        HiddenMods.Clear();
        foreach (var mod in InOrder(_main.Selections.HiddenMods)) HiddenMods.Add(new HiddenModRow(mod, Unhide));
        OnPropertyChanged(nameof(HasHiddenMods));
    }

    private void Unhide(string mod)
    {
        _main.Chooser?.UnhideMod(mod);
        RefreshHiddenMods();
    }

    partial void OnExcludeHeightChanged(bool value)
    {
        if (_refreshing) return;
        _main.Settings.ExcludeHeight = value;
        _main.SaveSettings();
    }

    partial void OnProfileChanged(ProfileOption? value)
    {
        if (_refreshing || value == null || _main.FixedProfileKey is not { } key) return;
        _main.Settings.SetFixedProfile(key, value.Id);
        _main.SaveSettings();
        // The profile NAM shows already: nothing to read again.
        if (_main.ShowsChosenProfile())
        {
            _main.TriedSetup();
            _main.WatchAgain();
        }
        else ReloadSoon();
    }

    partial void OnPicksProfileChanged(ProfileOption? value)
    {
        if (!_refreshing && value != null) _ = _main.UsePicksProfileAsync(value.Id);
    }

    [RelayCommand]
    private async Task NewPicksProfileAsync()
    {
        var current = PicksProfile?.Label ?? "";
        var window = new PicksProfileWindow(TakenNames(null), copyOf: current) { Owner = System.Windows.Application.Current.MainWindow };
        if (window.ShowDialog() != true) return;
        var picks = _main.Selections;
        _main.Chooser?.SaveChoices(); // what a copy is made of
        var profile = new PicksProfile
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = window.PickedName,
            Picks = window.CopiesCurrent ? PicksProfiles.Copy(picks) : new ProfileSelections { OldModPicksCleared = true, SavedView = picks.View.Sizes() },
        };
        _main.Settings.PicksProfiles.Add(profile);
        await _main.UsePicksProfileAsync(profile.Id);
        Refresh();
    }

    [RelayCommand]
    private void RenamePicksProfile()
    {
        if (_main.Settings.PicksProfileInUse is not { } profile) return;
        var window = new PicksProfileWindow(TakenNames(profile), rename: profile.Name) { Owner = System.Windows.Application.Current.MainWindow };
        if (window.ShowDialog() != true) return;
        profile.Name = window.PickedName;
        _main.SaveSettings();
        PicksProfiles.WriteMap(_main.Settings);
        Refresh();
    }

    [RelayCommand]
    private async Task DeletePicksProfileAsync()
    {
        if (_main.Settings.PicksProfileInUse is not { } profile) return;
        var answer = Views.Message.Show(System.Windows.Application.Current.MainWindow!,
            NamText.Get("Settings · pop-ups / Delete picks profile", ("name", profile.Name)),
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        await _main.DeletePicksProfileAsync(profile);
        Refresh();
    }

    private List<string> TakenNames(PicksProfile? but) =>
        [NamText.Get("Settings · Setup / Picks profile: default"), .. _main.Settings.PicksProfiles.Where(p => p != but).Select(p => p.Name)];
    partial void OnGameFolderChanged(string? value) { Persist(); ReloadSoon(); }

    partial void OnManagerChanged(ManagerOption value)
    {
        if (_refreshing) return;
        _main.Settings.Manager = value.Kind;
        _main.SaveSettings();
        ReloadSoon();
    }

    // Changing the mod manager, MO2 instance or profile, or game folder reloads everything by itself: shortly after
    // the last change (typing a path changes it on every key), once what's set can actually be read.
    private readonly System.Windows.Threading.DispatcherTimer _reloadTimer;

    private void ReloadSoon()
    {
        if (_refreshing) return;
        _reloadTimer.Stop();
        _reloadTimer.Start();
    }

    private async Task ReloadIfChangedAsync()
    {
        ShowMo2Problem();
        if (_main.BusyMessage != null && !_main.SetupIsTried) { ReloadSoon(); return; } // read once what's under way is done
        var s = _main.Settings;
        // Opened from MO2, that MO2 is the one that's read, whatever the instance box last saved.
        bool readable = _main.Manager == ModManager.Mo2
            ? LaunchedFromMo2 || Mo2Instance.FindIni(s.Mo2IniPath) != null
            : s.GameFolder == null || File.Exists(Path.Combine(s.GameFolder, "Data", "Skyrim.esm"));
        // Mod Organizer chosen and its box empty: nothing of the old choice stays loaded, and the top says what's missing.
        var nothingSet = _main.Manager == ModManager.Mo2 && string.IsNullOrWhiteSpace(s.Mo2IniPath) && _main.Setup is not { IsMo2: true };
        var why = _main.SetupIsTried ? "it's what's loaded already"
            : readable || nothingSet ? null
            : _main.Manager == ModManager.Mo2 ? $"no ModOrganizer.ini at the MO2 instance \"{s.Mo2IniPath}\"" : $"no Data\\Skyrim.esm in the game folder \"{s.GameFolder}\"";
        if (why != null)
        {
            Core.Logging.NamLog.Write($"Setup changed in Settings ({_main.Manager}), nothing read again: {why}.");
            return;
        }
        await _main.ReloadAsync();
        Refresh();
    }

    private void Persist(bool generatorChanged = false, bool picturesChanged = false)
    {
        if (_refreshing) return;
        var s = _main.Settings;
        if (!LaunchedFromMo2)
        {
            s.Mo2IniPath = string.IsNullOrWhiteSpace(Mo2IniPath) ? null : Mo2Instance.FindIni(Mo2IniPath) ?? Mo2IniPath;
            s.GameFolder = string.IsNullOrWhiteSpace(GameFolder) ? null : GameFolder;
        }
        s.UseFaceFinder = UseFaceFinder;
        s.Generator = Generator.Kind;
        _main.SaveSettings();
        if (generatorChanged && _main.Setup != null) _main.Mugshots.Generator = CreateGenerator(_main.Setup);
        ShowRendererProblem();
        if (picturesChanged) _main.Chooser?.RestartPictures();
        _main.FollowFaceFinder();
    }

    /// <summary>Where the picks profile in use keeps this page's lists. The page's own scrollbar is every profile's, so picking one doesn't move the page.</summary>
    public Views.ViewMemory Memory { get; private set; } = new(new ViewState(), () => { });
    public Views.ViewMemory SharedMemory => Views.ViewMemory.Shared!;
    private ProfileSelections? _memoryOf;

    private void RefreshCore()
    {
        var s = _main.Settings;
        if (_memoryOf != _main.Selections)
        {
            _memoryOf = _main.Selections;
            Memory = _main.MemoryOf(_memoryOf);
            OnPropertyChanged(nameof(Memory));
        }
        Mo2IniPath = _main.Setup?.Mo2?.IniPath ?? s.Mo2IniPath;
        GameFolder = s.GameFolder;
        HidePageDescriptions = s.HidePageDescriptions;
        UseFaceFinder = s.UseFaceFinder;
        DownloadAllFaceFinder = s.DownloadAllFaceFinder;
        HideNotInstalled = s.HideNotInstalled;
        RenderAllNpcs = s.RenderAllNpcs;
        RefreshOwnSkinMods();
        RefreshHiddenMods();
        ExcludeHeight = s.ExcludeHeight;
        Generator = GeneratorOptions.First(g => g.Kind == s.Generator);
        ShowRendererProblem();
        LoadProfiles();
        Status = _main.SetupDescription;
        Manager = ManagerOptions.First(o => o.Kind == _main.Manager);
        ShowMo2Problem();
        OnPropertyChanged(nameof(LaunchedFromMo2));
        OnPropertyChanged(nameof(HasSetup));
        OnPropertyChanged(nameof(SavedFilesLocation));
        OnPropertyChanged(nameof(UsesOwnSavedFilesLocation));
    }

    partial void OnMo2IniPathChanged(string? value)
    {
        Persist();
        ReloadSoon();
    }

    /// <summary>"No ModOrganizer.ini found here..." under the MO2 instance box, when what's in it isn't an MO2 instance.</summary>
    [ObservableProperty] private string? _mo2Problem;

    private void ShowMo2Problem()
    {
        var wrong = _main.Manager == ModManager.Mo2 && !LaunchedFromMo2 && !string.IsNullOrWhiteSpace(Mo2IniPath) && Mo2Instance.FindIni(Mo2IniPath) == null;
        LiveText.Set(this, "Mo2Problem", () => Mo2Problem = wrong ? NamText.Get("Settings / Not an MO2 instance") : null);
    }

    private void LoadProfiles()
    {
        Profiles.Clear();
        Profiles.Add(new(null, () => _main.ActiveProfile is { } active
            ? NamText.Get("Settings · Setup / Profile: automatic", ("profile", active)) : NamText.Get("Settings · Setup / Profile: automatic, not known")));
        foreach (var name in _main.Setup?.Mo2?.ListProfiles() ?? []) Profiles.Add(new(name, () => name));
        foreach (var profile in _main.VortexProfiles) Profiles.Add(new(profile.Id, () => profile.Name));
        var chosen = _main.FixedProfileKey is { } key ? _main.Settings.FixedProfile(key) : null;
        Profile = Profiles.FirstOrDefault(p => string.Equals(p.Id, chosen, StringComparison.OrdinalIgnoreCase)) ?? Profiles[0];

        PicksProfileOptions.Clear();
        PicksProfileOptions.Add(new(null, () => NamText.Get("Settings · Setup / Picks profile: default")));
        foreach (var profile in _main.Settings.PicksProfiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)) PicksProfileOptions.Add(new(profile.Id, () => profile.Name));
        PicksProfile = PicksProfileOptions.First(p => p.Id == _main.Settings.PicksProfileInUse?.Id);
    }

    public IMugshotGenerator? CreateGenerator(GameSetup setup) => _main.Settings.Generator switch
    {
        MugshotGeneratorKind.PortraitCreator when File.Exists(AppSettings.PortraitCreatorExe) =>
            new PortraitCreatorGenerator(AppSettings.PortraitCreatorExe, setup),
        MugshotGeneratorKind.InternalRenderer => InternalRendererFactory.TryCreate(setup, _main.Plugins),
        _ => null,
    };

    /// <summary>Downloads FaceFinder's list of faces again (new mods and updated faces).</summary>
    [RelayCommand]
    private void UpdateFaceFinder() => _main.UpdateFaceFinder();

    /// <summary>Deletes the saved FaceFinder pictures after a warning (FaceFinder's list of faces stays).</summary>
    [RelayCommand]
    private void RemoveFaceFinderPictures()
    {
        var (files, bytes) = MugshotService.SavedFaceFinderPictures();
        var owner = System.Windows.Application.Current.MainWindow!;
        if (files == 0)
        {
            Views.Message.Show(owner, NamText.Get("Settings · pop-ups / No FaceFinder mugshots saved"), AppSettings.AppName);
            return;
        }
        var answer = Views.Message.Show(owner,
            DownloadAllFaceFinder
                ? NamText.Get("Settings · pop-ups / Delete FaceFinder mugshots, with Download all on", ("count", files.ToString("N0")), ("size", (bytes / 1024.0 / 1024).ToString("N0")))
                : NamText.Get("Settings · pop-ups / Delete FaceFinder mugshots", ("count", files.ToString("N0")), ("size", (bytes / 1024.0 / 1024).ToString("N0"))),
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        DownloadAllFaceFinder = false; // otherwise it would start downloading them all again
        _main.StopDownloadAll();
        _main.Chooser?.StopPictures();
        _main.Mugshots.DeleteSavedFaceFinderPictures();
        LiveText.Set(_main, "FaceFinderPicturesStatus", () => _main.FaceFinderPicturesStatus = "");
        _main.Chooser?.RestartPictures();
    }

    /// <summary>Deletes the current renderer's pictures and makes them again (mugshots and FaceFinder pictures stay).</summary>
    [RelayCommand]
    private void RegeneratePictures()
    {
        if (Generator.Kind == MugshotGeneratorKind.Off) return;
        var count = _main.Mugshots.GeneratedCount;
        if (count == 0)
        {
            Views.Message.Show(System.Windows.Application.Current.MainWindow!,
                NamText.Get("Settings · pop-ups / Renderer made none", ("renderer", Generator.Label)), AppSettings.AppName);
            return;
        }
        var answer = Views.Message.Show(System.Windows.Application.Current.MainWindow!,
            NamText.Get("Settings · pop-ups / Regenerate renders", ("count", count.ToString("N0")), ("renderer", Generator.Label)),
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        _main.Chooser?.StopPictures(); // don't make pictures while they're being deleted
        try { _main.Mugshots.ClearGenerated(); }
        catch (Exception ex) { Core.Logging.NamLog.Failed(ex);
            Views.Message.Show(System.Windows.Application.Current.MainWindow!,
                NamText.Get("Settings · pop-ups / Renders not deleted", ("error", ex.Message)), AppSettings.AppName);
        }
        _main.Chooser?.RestartPictures(); // makes whatever is missing again

    }

    [RelayCommand]
    private void BrowseMo2()
    {
        var d = new OpenFileDialog { Title = ColorText.Plain(NamText.Get("Settings · pop-ups / Pick ModOrganizer.ini (window title)")), Filter = "ModOrganizer.ini|ModOrganizer.ini" };
        if (d.ShowDialog() == true) Mo2IniPath = d.FileName;
    }

    [RelayCommand]
    private void BrowseGame()
    {
        var d = new OpenFolderDialog { Title = ColorText.Plain(NamText.Get("Settings · pop-ups / Pick Skyrim folder (window title)")) };
        if (d.ShowDialog() == true) GameFolder = d.FolderName;
    }

    [RelayCommand]
    private void OpenMugshots()
    {
        Directory.CreateDirectory(MugshotsFolder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{MugshotsFolder}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task ChangeMugshotsAsync()
    {
        var d = new OpenFolderDialog { Title = ColorText.Plain(NamText.Get("Settings · pop-ups / Pick mugshots folder (window title)")) };
        if (d.ShowDialog() != true) return;
        var from = _main.Settings.EffectiveMugshotsFolder;
        var to = StorageLocation.TargetIn(d.FolderName, StorageLocation.MugshotsFolderName, from, StorageLocation.Current);
        if (!StorageLocation.IsSame(from, to)) await MoveMugshotsAsync(to); // else they're there already
    }

    [RelayCommand]
    private async Task UseDefaultMugshotsAsync() => await MoveMugshotsAsync(null);

    /// <summary>Asks, then moves your mugshots (null: back to the default folder).</summary>
    private async Task MoveMugshotsAsync(string? to)
    {
        var size = StorageLocation.Size(await Task.Run(() => StorageLocation.SizeOf(_main.Settings.EffectiveMugshotsFolder)));
        var answer = Views.Message.Show(System.Windows.Application.Current.MainWindow!,
            NamText.Get("Settings · pop-ups / Move mugshots", ("size", size), ("folder", to ?? AppSettings.DefaultMugshotsFolder)),
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        await _main.MoveMugshotsAsync(to);
        RefreshMugshotsFolder();
    }

    [RelayCommand]
    private void OpenSavedFiles()
    {
        Directory.CreateDirectory(StorageLocation.Current);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{StorageLocation.Current}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task ResetSavedFilesAsync()
    {
        var size = StorageLocation.Size(await Task.Run(() => StorageLocation.SizeOf(StorageLocation.Current)));
        var answer = Views.Message.Show(System.Windows.Application.Current.MainWindow!,
            NamText.Get("Settings · pop-ups / Move saved files back", ("size", size), ("folder", StorageLocation.DefaultFolder)),
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Yes) await _main.MoveSavedFilesAsync(StorageLocation.DefaultFolder);
    }

    [RelayCommand]
    private async Task ChangeSavedFilesAsync()
    {
        var d = new OpenFolderDialog { Title = ColorText.Plain(NamText.Get("Settings · pop-ups / Pick saved files folder (window title)")) };
        if (d.ShowDialog() != true) return;
        var to = StorageLocation.TargetIn(d.FolderName, StorageLocation.FolderName, StorageLocation.Current, _main.Settings.EffectiveMugshotsFolder);
        if (StorageLocation.IsSame(StorageLocation.Current, to)) return; // they're there already
        var size = StorageLocation.Size(await Task.Run(() => StorageLocation.SizeOf(StorageLocation.Current)));
        var answer = Views.Message.Show(System.Windows.Application.Current.MainWindow!,
            NamText.Get("Settings · pop-ups / Move saved files", ("size", size), ("folder", to)),
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Yes) await _main.MoveSavedFilesAsync(to);
    }
}

/// <summary>One line of a profile list in Settings (no id: Automatic, or the Default picks profile).</summary>
public sealed record ProfileOption(string? Id, Func<string> Text)
{
    public string Label => Text();
    public override string ToString() => Label;
}

public sealed record ManagerOption(ModManager Kind, Func<string> Text)
{
    public string Label => Text();
    public override string ToString() => Label;
}

/// <summary>A mod in Settings' "Hidden mods" list.</summary>
public partial class HiddenModRow(string mod, Action<string> unhide)
{
    public string Mod { get; } = mod;

    [RelayCommand] private void Unhide() => unhide(Mod);
}

/// <summary>A face mod in Settings' "Use own skin" list: its name, how many of your NPCs it's for, and your tick.</summary>
public partial class OwnSkinModRow(string mod, int npcs, bool ticked, Action<string, bool> changed) : ObservableObject
{
    public string Mod { get; } = mod;
    public string NpcsText => npcs == 1 ? NamText.Get("Settings · Faces / Own skin: 1 NPC") : NamText.Get("Settings · Faces / Own skin: NPCs", ("count", npcs));

    [ObservableProperty] private bool _isTicked = ticked;

    partial void OnIsTickedChanged(bool value) => changed(Mod, value);
}
