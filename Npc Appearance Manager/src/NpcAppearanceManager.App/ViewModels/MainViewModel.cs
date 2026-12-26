using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;
using NpcAppearanceManager.App.Views;

namespace NpcAppearanceManager.App.ViewModels;

public enum Page { Mods, Npcs, Copy, Build, Settings }

/// <summary>The app shell: holds the detected setup, reads every mod with faces, and moves between the steps.</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly string[] _args;
    private PluginCache? _plugins;

    public AppSettings Settings { get; } = AppSettings.Load();
    public MugshotService Mugshots { get; }
    public GameSetup? Setup { get; private set; }
    public NpcIndex? Index { get; private set; }
    public IReadOnlyList<ModSummary> PreScan { get; private set; } = [];

    /// <summary>FaceFinder's whole list (null until it's been downloaded once).</summary>
    public FaceFinderCatalog? Catalog { get; private set; }

    /// <summary>Which plugin a pluginless face was made for; set up in the background after the NPCs are read.</summary>
    public Task<FacePlugins> FacePlugins { get; private set; } = NotLoaded();

    // Before NPCs are read: a failed task whose error is marked as seen (else .NET reports it as an error when it's cleaned up).
    private static Task<FacePlugins> NotLoaded()
    {
        var task = Task.FromException<FacePlugins>(new InvalidOperationException("Not loaded yet."));
        _ = task.Exception;
        return task;
    }

    [ObservableProperty] private string _faceFinderStatus = "";

    /// <summary>The FaceFinder line in Pick faces: only while the list is being got, or when getting it failed (Settings always shows it).</summary>
    public string? FaceFinderNotice => _downloadingCatalog || _catalogFailed ? FaceFinderStatus : null;

    partial void OnFaceFinderStatusChanged(string value) => OnPropertyChanged(nameof(FaceFinderNotice));

    /// <summary>"Updating..." on every step while NAM reads your changed mods again.</summary>
    [ObservableProperty] private string? _updatingText;
    private Task? _catalogDownload;
    private bool _downloadingCatalog; // progress reports arriving after the end are dropped
    /// <summary>FaceFinder is on but its list isn't there yet (being downloaded, or about to be).</summary>
    public bool WaitingForCatalog => Settings.UseFaceFinder && (_downloadingCatalog || (Catalog == null && !_catalogFailed));
    private bool _catalogFailed;
    [ObservableProperty] private string _faceFinderPicturesStatus = "";
    private CancellationTokenSource? _downloadAll;

    public SettingsViewModel SettingsPage { get; }
    [ObservableProperty] private NpcChooserViewModel? _chooser;
    [ObservableProperty] private ModPickerViewModel? _modPicker;
    [ObservableProperty] private FaceCopyViewModel? _copyFaces;
    [ObservableProperty] private BuildViewModel? _build;
    [ObservableProperty] private FavoritesViewModel? _favorites;

    /// <summary>The favorites panel is out (the same in Pick faces and Copy faces; each picks profile keeps its own).</summary>
    [ObservableProperty] private bool _isFavoritesOpen;

    /// <summary>Favorites are on Pick faces and Copy faces.</summary>
    public bool ShowsFavorites => Favorites != null && CurrentStep is Page.Npcs or Page.Copy;

    partial void OnIsFavoritesOpenChanged(bool value)
    {
        Selections.Pages.FavoritesOpen = value;
        SaveSettingsSoon();
    }

    partial void OnFavoritesChanged(FavoritesViewModel? value) => OnPropertyChanged(nameof(ShowsFavorites));
    partial void OnCurrentStepChanged(Page value)
    {
        Core.Logging.NamLog.Write($"You: opened {value}");
        OnPropertyChanged(nameof(ShowsFavorites));
        Chooser?.InUseChanged(); // "In use" leaves out the use by the NPC you give a face on this step
    }

    /// <summary>Where the pages of these picks keep their scrollbars, dividers, sizes and folds.</summary>
    public Views.ViewMemory MemoryOf(ProfileSelections picks) => new(picks.View, SaveSettingsSoon);

    /// <summary>The favorites panel as the picks profile in use left it.</summary>
    private void ShowFavoritesAsLeft()
    {
        IsFavoritesOpen = Selections.Pages.FavoritesOpen;
        OnPropertyChanged(nameof(FavoritesWidth));
    }

    [RelayCommand] private void ToggleFavorites() => IsFavoritesOpen = !IsFavoritesOpen;

    /// <summary>Narrowest the favorites list gets: two faces side by side, with the scrollbar.</summary>
    public const double MinFavoritesWidth = 360;

    /// <summary>The favorites list's width (drag its left edge), kept.</summary>
    public double FavoritesWidth
    {
        get => Math.Max(MinFavoritesWidth, MemoryOf(Selections).Number(ViewState.FavoritesPanel) ?? MinFavoritesWidth);
        set
        {
            MemoryOf(Selections).Set(ViewState.FavoritesPanel, value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private Page _currentStep = Page.Npcs;
    [ObservableProperty] private string? _busyMessage;
    [ObservableProperty] private string _setupDescription = NamText.Get("Settings / Looking for your game");

    public MainViewModel(string[] args)
    {
        _args = args;
        Views.ViewMemory.Shared = new(Settings.View, SaveSettingsSoon);
        Mugshots = new MugshotService(Settings);
        SettingsPage = new SettingsViewModel(this);
        _isFavoritesOpen = Selections.Pages.FavoritesOpen;
    }

    /// <summary>Your picks: those of the picks profile the open modlist uses.</summary>
    public ProfileSelections Selections => Settings.Selected;

    /// <summary>
    /// The face mods Settings' "Use own skin" lists, with how many of your NPCs each is for: the mods of the faces you set
    /// (amber picks, teal faces and copies) your skin fits. A mod with even one head of its own laid out differently from
    /// the game's (COTR-style) is left out whole. Faces are looked at when NAM opens (<see cref="CheckOwnSkin"/>); one not
    /// looked at yet doesn't count. The old "Use own skin" checkbox, if it was on, ticks every listed mod once.
    /// </summary>
    public List<(string Mod, int Npcs)> OwnSkinList()
    {
        if (Chooser is not { } chooser) return [];
        var known = Selections.OwnSkinChecked;
        var list = OwnSkinFaces(chooser)
            .Select(x => (x.Mod, Fit: known.TryGetValue(PicksRequest.OwnSkinKey(x.Mod, x.Npc), out var fit) ? fit : (OwnSkinFit?)null))
            .Where(x => x.Fit != null)
            .GroupBy(x => x.Mod, StringComparer.OrdinalIgnoreCase)
            .Where(g => !g.Any(x => x.Fit == OwnSkinFit.OwnHead))
            .Select(g => (Mod: g.Key, Npcs: g.Count(x => x.Fit == OwnSkinFit.Fits)))
            .Where(m => m.Npcs > 0)
            .OrderBy(m => m.Mod, StringComparer.OrdinalIgnoreCase).ToList();
        if (known.Count == 0) return list; // nothing looked at yet: the old checkbox waits
        if (Settings.UseOwnSkin)
        {
            foreach (var (mod, _) in list)
                if (!Selections.OwnSkinMods.Contains(mod, StringComparer.OrdinalIgnoreCase)) Selections.OwnSkinMods.Add(mod);
            Settings.UseOwnSkin = false;
            SaveSettings();
        }
        return list;
    }

    /// <summary>The faces of the NPCs you set (amber picks, teal faces and copies), each with its installed face mod.</summary>
    public static IEnumerable<(string Mod, Mutagen.Bethesda.Plugins.FormKey Npc)> OwnSkinFaces(NpcChooserViewModel chooser) =>
        FacesSet(chooser).Select(f => (f.Look.ModName, f.Npc));

    private static IEnumerable<OwnSkinCheck.Face> FacesSet(NpcChooserViewModel chooser) =>
        chooser.Rows.Where(r => chooser.CanSaveFace(r) && r.IsSet).Select(FaceOf).OfType<OwnSkinCheck.Face>();

    /// <summary>The installed face an NPC you set gets (a copy over a pick over a teal mod); null for its original face.</summary>
    private static OwnSkinCheck.Face? FaceOf(NpcRowViewModel row)
    {
        if (row.Copy is { } copy)
            return copy.From.Entry.Looks.FirstOrDefault(l => l.ModName == copy.Face) is { } copied ? new(copied, row.Entry.FormKey, true) : null;
        var look = row.IsPicked ? row.ChosenLook : row.Entry.Looks.FirstOrDefault(l => l.ModName == row.UseMod);
        return look != null ? new(look, row.Entry.FormKey, false) : null;
    }

    private Task? _ownSkinCheck;

    /// <summary>
    /// Looks at the faces of the NPCs you set that haven't been looked at yet, in the background, for Settings' "Use own
    /// skin" list: when NAM opens (each face once, remembered after), and when Settings opens (the faces you set since).
    /// </summary>
    public void CheckOwnSkin()
    {
        if (Chooser is not { } chooser || Setup is not { } setup || _ownSkinCheck is { IsCompleted: false }) return;
        if (Selections.OwnSkinRule != OwnSkinCheck.Rule)
        {
            Selections.OwnSkinChecked.Clear(); // found another way: every face is looked at again
            Selections.OwnSkinRule = OwnSkinCheck.Rule;
        }
        var known = Selections.OwnSkinChecked;
        var faces = FacesSet(chooser).Where(f => !known.ContainsKey(PicksRequest.OwnSkinKey(f.Look.ModName, f.Npc))).ToList();
        if (faces.Count == 0) return;
        var plugins = Plugins;
        var folder = StorageLocation.Current;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _ownSkinCheck = Task.Run(() => OwnSkinCheck.Check(setup, plugins, faces, folder)).ContinueWith(done =>
        {
            if (done.IsFaulted) { Core.Logging.NamLog.Write("Use own skin: looking at faces failed: " + done.Exception?.GetBaseException()); return; }
            if (Setup != setup) return; // the setup changed meanwhile: looked at again for the new one
            foreach (var (face, fit) in done.Result) known[face] = fit; // of the picks profile it was started for
            Core.Logging.NamLog.Write($"Use own skin: looked at {faces.Count} faces in {clock.Elapsed.TotalSeconds:0.00} s (in the background)");
            SaveSettings();
            SettingsPage.RefreshOwnSkinMods();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    partial void OnChooserChanged(NpcChooserViewModel? value)
    {
        if (value != null) Application.Current.Dispatcher.BeginInvoke(CheckOwnSkin, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>The mod manager in use: MO2 when opened from it, else the one picked on first start.</summary>
    public ModManager Manager => Mo2Detector.Detect(_args) != null ? ModManager.Mo2 : Settings.Manager ?? GuessManager();

    /// <summary>The manager NAM can tell by itself, for the first-start window: the one it was opened from, else what's set up.</summary>
    public ModManager GuessManager()
    {
        if (Mo2Detector.Detect(_args) != null) return ModManager.Mo2;
        if (Mo2Detector.LaunchedFromVortex()) return ModManager.Vortex;
        if (Mo2Instance.FindIni(Settings.Mo2IniPath) != null) return ModManager.Mo2;
        return Vortex.IsInstalledForSkyrim ? ModManager.Vortex : ModManager.None;
    }

    /// <summary>"Deploy your mods in Vortex once..." when Vortex is picked but hasn't deployed to the game folder yet.</summary>
    [ObservableProperty] private string? _vortexWarning;

    public async Task InitializeAsync()
    {
        // First start: "Select Mod Manager" before anything loads.
        if (Settings.Manager == null && Mo2Detector.Detect(_args) == null)
        {
            var pick = new Views.ManagerPromptWindow(GuessManager()) { Owner = Application.Current.MainWindow };
            pick.ShowDialog();
            Settings.Manager = pick.Selected;
            SaveSettings();
        }
        await ReloadAsync(Views.ViewMemory.Shared!.Number(ViewState.LastPage) is { } page && Enum.IsDefined((Page)(int)page) ? (Page)(int)page : Page.Mods);
    }

    /// <summary>Reads the setup again and every mod with it (after the mod manager, instance, profile or game folder changed).</summary>
    /// <param name="open">The page that opens then.</param>
    public async Task ReloadAsync(Page open = Page.Mods)
    {
        if (!TryDetectSetup(out var problem))
        {
            TriedSetup();
            LiveText.Set(this, "SetupDescription", () => SetupDescription = _setupProblem?.Invoke() ?? problem);
            ShowPage(Page.Settings);
            return;
        }
        await LoadNpcsAsync(open);
        if (Chooser == null) ShowPage(Page.Settings);
    }

    /// <summary>Skyrim's game folder: the one you set, else the one Vortex knows (with Vortex), else the one Steam knows.</summary>
    private string? FindGame(ModManager manager) =>
        !string.IsNullOrWhiteSpace(Settings.GameFolder) ? Settings.GameFolder
        : (manager == ModManager.Vortex ? Vortex.FindGameFolder() : null) ?? GameSetup.FindGameFolder() ?? Vortex.FindGameFolder();

    /// <summary>A setup as read, the profile that's active in the mod manager (what "Automatic" is), and Vortex's profiles.</summary>
    private sealed record SetupRead(GameSetup Setup, string? Active, IReadOnlyList<VortexProfile> Vortex);

    /// <summary>The profile active in the mod manager (its name; null: NAM can't tell).</summary>
    public string? ActiveProfile { get; private set; }

    /// <summary>Vortex's Skyrim profiles (none with another mod manager).</summary>
    public IReadOnlyList<VortexProfile> VortexProfiles { get; private set; } = [];

    /// <summary>The profile the command line asked for.</summary>
    private string? _askedProfile;

    /// <summary>What Settings remembers a chosen profile under: the MO2 it's in, or Vortex.</summary>
    public string? FixedProfileKey => Setup is not { } setup || setup.IsNoManager ? null : FixedKey(setup.Mo2);

    private static string FixedKey(Mo2Instance? mo2) => mo2 != null ? PicksProfiles.KeyOf(mo2) : AppSettings.VortexKey;

    /// <param name="stayOn">The profile you chose in Settings (null: Automatic).</param>
    private static SetupRead ReadMo2(Mo2Instance instance, string? asked, string howFound, string? stayOn, string? gameFolder)
    {
        var active = asked ?? instance.SelectedProfile ?? instance.ListProfiles().FirstOrDefault();
        if (stayOn != null && !Directory.Exists(instance.ProfileDirectory(stayOn))) stayOn = null; // deleted or renamed in MO2
        return new(GameSetup.FromMo2(instance, stayOn ?? active, howFound, gameFolder), active, []);
    }

    private static SetupRead ReadVortex(string gameFolder, string howFound, string? stayOn)
    {
        var profiles = Task.Run(Core.Environment.VortexProfiles.Read); // while the deployed files are read
        var deployment = Vortex.ReadDeployment(gameFolder);
        var (all, activeId) = profiles.GetAwaiter().GetResult();
        var active = all.FirstOrDefault(p => p.Id == activeId);
        return new(GameSetup.FromVortex(gameFolder, howFound, active, all.FirstOrDefault(p => p.Id == stayOn), deployment), active?.Name, all);
    }

    /// <summary>The setup as it's read from now on: its profile in Settings, and its picks profile.</summary>
    private void Use(SetupRead read)
    {
        try { UseCore(read); }
        finally { TriedSetup(); }
    }

    // What Settings had chosen (mod manager, MO2 instance, profile, game folder) when the setup was last read. Only reading it
    // changes this, never opening Settings: a choice not read yet always still gets read.
    private string? _triedSetup;

    private string SetupChoice => $"{Manager}|{Settings.Mo2IniPath}|{(FixedProfileKey is { } key ? Settings.FixedProfile(key) : null)}|{Settings.GameFolder}";

    /// <summary>What Settings has chosen now was read already (or tried: it couldn't be).</summary>
    public bool SetupIsTried => SetupChoice == _triedSetup;

    public void TriedSetup() => _triedSetup = SetupChoice;

    /// <summary>NAM shows the mods of the profile Settings has chosen now (Automatic: the one active in the mod manager).</summary>
    public bool ShowsChosenProfile()
    {
        if (Setup is not { } setup || FixedProfileKey is not { } key || _askedProfile != null) return true;
        var chosen = Settings.FixedProfile(key);
        var name = setup.Mo2 is { } mo2 ? chosen ?? Mo2Instance.Load(mo2.IniPath).SelectedProfile ?? ActiveProfile
            : chosen == null ? ActiveProfile : VortexProfiles.FirstOrDefault(p => p.Id == chosen)?.Name;
        return string.Equals(name, setup.ProfileName, StringComparison.OrdinalIgnoreCase);
    }

    private void UseCore(SetupRead read)
    {
        Setup = read.Setup;
        ActiveProfile = read.Active;
        VortexProfiles = read.Vortex;
        Settings.Modlist = PicksProfiles.KeyOf(read.Setup);
        ShowFavoritesAsLeft();
        // The profile you chose is gone: back to Automatic.
        if (FixedProfileKey is { } key && Settings.FixedProfile(key) is { } chosen
            && (read.Setup.Mo2 is { } mo2 ? !Directory.Exists(mo2.ProfileDirectory(chosen)) : read.Vortex.Count > 0 && read.Vortex.All(p => p.Id != chosen)))
        {
            Core.Logging.NamLog.Write($"The profile \"{chosen}\" NAM stayed on is gone: back to Automatic.");
            Settings.SetFixedProfile(key, null);
            SaveSettings();
        }
    }

    /// <summary>
    /// Settings, "Picks profile": this modlist uses that one from now on (null: "Default"). Nothing is read again: every page
    /// is filled from its picks.
    /// </summary>
    public async Task UsePicksProfileAsync(string? id)
    {
        // A Save, or mods being read again, first finish with the picks they started with.
        while (Build?.IsSaving == true || _updating || BusyMessage != null) await Task.Delay(50);
        if (Settings.Modlist is not { } modlist || Settings.PicksProfileInUse?.Id == id) return;
        Chooser?.StopPictures();
        Chooser?.SaveChoices();
        var renderer = Settings.Generator;
        if (id == null) Settings.PicksProfileOf.Remove(modlist);
        else Settings.PicksProfileOf[modlist] = id;
        await PicksProfileChangedAsync(renderer);
    }

    /// <summary>Settings, "Delete": the picks profile in use and all it has goes. Every modlist that used it is on "Default" again.</summary>
    public async Task DeletePicksProfileAsync(PicksProfile profile)
    {
        while (Build?.IsSaving == true || _updating || BusyMessage != null) await Task.Delay(50);
        Chooser?.StopPictures();
        var renderer = Settings.Generator;
        Settings.PicksProfiles.Remove(profile);
        foreach (var modlist in Settings.PicksProfileOf.Where(p => p.Value == profile.Id).Select(p => p.Key).ToList()) Settings.PicksProfileOf.Remove(modlist);
        await PicksProfileChangedAsync(renderer);
        var folder = PicksProfiles.FolderOf(profile.Id);
        try { if (Directory.Exists(folder)) await Task.Run(() => Directory.Delete(folder, recursive: true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex, "deleting a picks profile's saved list"); }
    }

    /// <summary>
    /// Another picks profile: every page is filled from it, and Settings is as it has it. Mods are only read again when it's
    /// on another MO2 profile.
    /// </summary>
    /// <param name="renderer">The one the picks profile before had.</param>
    private async Task PicksProfileChangedAsync(MugshotGeneratorKind renderer)
    {
        ShowFavoritesAsLeft();
        SaveSettings();
        PicksProfiles.WriteMap(Settings);
        Core.Logging.NamLog.Write($"NAM profile: {Settings.PicksProfileInUse?.Name ?? "Default"}.");
        if (!ShowsChosenProfile())
        {
            SettingsPage.Refresh();
            await ReloadAsync(CurrentStep);
            if (_pagesOf == Selections) return; // else its mods couldn't be read: its picks still show, with the mods NAM has
        }
        else if (Setup is { } setup)
        {
            TriedSetup();
            WatchAgain();
            Core.Logging.SetupLog.Settings(Settings);
            if (Settings.Generator != renderer) Mugshots.Generator = SettingsPage.CreateGenerator(setup);
        }
        if (Index != null)
        {
            var updating = Build?.IsUpdating == true;
            MakePages(Index, null);
            Build!.IsUpdating = updating;
            FollowFaceFinder();
        }
        ShowPage(CurrentStep);
    }

    /// <summary>The picks the pages were made for.</summary>
    private ProfileSelections? _pagesOf;

    /// <summary>The installed mods as <see cref="FollowRenamedMods"/> looked at them, for the picks in <see cref="_pagesOf"/>.</summary>
    private (GameSetup Setup, InstalledMods Mods)? _installed;

    /// <summary>What's set for a mod you renamed goes to its new name, before any page reads it (see <see cref="ModRenames"/>).</summary>
    private void FollowRenamedMods()
    {
        if (Setup is not { } setup) return;
        if (_installed?.Setup != setup) _installed = (setup, new InstalledMods(setup.AllMods.Select(m => (m.Name, m.NexusId))));
        foreach (var (from, to) in ModRenames.Follow(Selections, _installed.Value.Mods))
            Core.Logging.NamLog.Write($"Renamed mod: \"{from}\" is \"{to}\" now, and keeps what you set for it.");
    }

    /// <summary>Every page, from the NPCs that were read and the picks profile in use.</summary>
    private void MakePages(NpcIndex index, Action<string>? lap)
    {
        _pagesOf = Selections;
        FollowRenamedMods();
        Chooser = new NpcChooserViewModel(this, index);
        lap?.Invoke("Pick faces");
        ModPicker = new ModPickerViewModel(this, Chooser);
        lap?.Invoke("Pick mods");
        CopyFaces = new FaceCopyViewModel(this, Chooser);
        lap?.Invoke("Copy faces");
        Favorites = new FavoritesViewModel(this, Chooser);
        lap?.Invoke("Favorites");
        Build = new BuildViewModel(this);
        lap?.Invoke("Summary");
    }

    /// <summary>Finds the setup of the mod manager in use without asking (MO2: the one that opened NAM, else the saved one).</summary>
    public bool TryDetectSetup(out string problem)
    {
        problem = "";
        Views.ShownLog.StartOver();
        LiveText.Set(this, "VortexWarning", () => VortexWarning = null);
        try
        {
            var manager = Manager;
            if (manager == ModManager.Mo2)
            {
                var detected = Mo2Detector.Detect(_args);
                if (detected != null)
                {
                    _askedProfile = detected.HowFound == "Command-line argument" ? detected.Profile : null;
                    Use(ReadMo2(detected.Instance, _askedProfile, detected.HowFound, Settings.FixedProfile(FixedKey(detected.Instance)), Settings.GameFolder));
                }
                else if (Mo2Instance.FindIni(Settings.Mo2IniPath) is { } ini)
                {
                    var instance = Mo2Instance.Load(ini);
                    _askedProfile = null;
                    Use(ReadMo2(instance, null, "Saved Mod Organizer 2 instance", Settings.FixedProfile(FixedKey(instance)), Settings.GameFolder));
                }
                else return Fail(out problem, () => NamText.Get("Settings / No MO2 instance"), $"Mod Organizer didn't open NAM or wasn't recognised (see \"Opened by\"), and Settings' MO2 instance is {(string.IsNullOrWhiteSpace(Settings.Mo2IniPath) ? "empty" : $"not one: {Settings.Mo2IniPath}")}");
            }
            else
            {
                var game = FindGame(manager);
                if (game == null || !File.Exists(Path.Combine(game, "Data", "Skyrim.esm")))
                    return Fail(out problem, () => NamText.Get("Settings / No Skyrim folder"), game == null ? "Settings' game folder is empty, and neither Steam nor Vortex knows one" : $"no Data\\Skyrim.esm in {game}");
                if (Settings.GameFolder == null)
                {
                    // Remembered, so the Settings page shows it and it's still known next time.
                    Settings.GameFolder = game;
                    SaveSettings();
                }
                if (manager == ModManager.Vortex && !Vortex.HasDeployed(game))
                {
                    LiveText.Set(this, "VortexWarning", () => VortexWarning = NamText.Get("Settings / Vortex not deployed, what to do"));
                    return Fail(out problem, () => NamText.Get("Settings / Vortex not deployed"), $"no {Vortex.DeploymentFile} in {game}\\Data");
                }
                Use(manager == ModManager.Vortex
                    ? ReadVortex(game, Mo2Detector.LaunchedFromVortex() ? "Launched from Vortex" : "Vortex", Settings.FixedProfile(FixedKey(null)))
                    : new(GameSetup.FromGameFolder(game, "No mod manager"), null, []));
            }
        }
        catch (Exception ex) { Core.Logging.NamLog.Failed(ex);
            return Fail(out problem, () => NamText.Get("Settings / Setup unreadable", ("error", ex.Message)), ex.ToString());
        }

        LiveText.Set(this, "SetupDescription", () => SetupDescription = Describe(Setup!));
        PicksProfiles.WriteMap(Settings);
        Core.Logging.NamLog.UseFolder(StorageLocation.Current);
        Core.Logging.NamLog.Write($"Setup: {SetupDescription} ({Setup!.HowFound})");
        var skyrimEsm = Setup!.ResolvePluginPath("Skyrim.esm");
        Core.Logging.NamLog.Write($"Skyrim folder: {Setup.GameFolder} · Skyrim.esm: {skyrimEsm ?? "NOT FOUND"} · {Setup.LoadOrder.Count:N0} plugins in the load order");
        Core.Logging.SetupLog.Settings(Settings);
        Core.Logging.SetupLog.ModList(Setup);
        Core.Logging.MatchChecks.Setup(Setup.Manager, Setup);
        ResetPlugins();
        UseOwnMugshotsFolder();
        Mugshots.Generator = SettingsPage.CreateGenerator(Setup);
        return true;
    }

    private static string Describe(GameSetup setup) => setup.Manager switch
    {
        ModManager.Mo2 => NamText.Get("Settings / Setup with MO2", ("profile", setup.ProfileName), ("mods", setup.AllMods.Count), ("enabled", setup.AllMods.Count(m => m.IsEnabled)), ("how found", HowFoundText(setup.HowFound))),
        ModManager.Vortex => NamText.Get("Settings / Setup with Vortex", ("mods", setup.AllMods.Count), ("enabled", setup.AllMods.Count(m => m.IsEnabled))),
        _ => NamText.Get("Settings / Setup without a mod manager", ("folder", setup.GameFolder)),
    };

    /// <summary>How NAM found your MO2 instance, as the setup line says it.</summary>
    private static string HowFoundText(string howFound) => howFound switch
    {
        "Launched from Mod Organizer 2" => NamText.Get("Settings / Found: launched from MO2"),
        "Saved Mod Organizer 2 instance" => NamText.Get("Settings / Found: saved MO2 instance"),
        "Command-line argument" => NamText.Get("Settings / Found: command-line argument"),
        _ => howFound,
    };

    /// <summary>No usable setup: the steps close until it's fixed in Settings.</summary>
    private Func<string>? _setupProblem;

    /// <param name="why">For NAM.log: what was looked for, where, and what's wrong with it.</param>
    private bool Fail(out string problem, Func<string> message, string why)
    {
        _setupProblem = message;
        problem = message();
        Core.Logging.NamLog.UseFolder(StorageLocation.Current); // it's in the file while NAM is still open
        Core.Logging.NamLog.Write($"Nothing loaded: {problem} Mod manager: {Settings.Manager?.ToString() ?? "not chosen"}. Why: {why}.");
        Core.Logging.MatchChecks.Setup(Manager, null);
        Setup = null;
        Settings.Modlist = null;
        ActiveProfile = null;
        VortexProfiles = [];
        ResetPlugins();
        return false;
    }

    /// <summary>
    /// Your mugshots are in Mugshot Cache\Mugshots in NAM's saved files unless you picked a folder of your own (the
    /// setting is empty for the default, so it follows when the saved files move).
    /// </summary>
    private void UseOwnMugshotsFolder()
    {
        if (!string.IsNullOrWhiteSpace(Settings.MugshotsFolder) &&
            string.Equals(Path.GetFullPath(Settings.MugshotsFolder), Path.GetFullPath(AppSettings.DefaultMugshotsFolder), StringComparison.OrdinalIgnoreCase))
        {
            Settings.MugshotsFolder = null;
            SaveSettings();
        }
        if (Settings.MugshotsFolder is null or "") Directory.CreateDirectory(AppSettings.DefaultMugshotsFolder);
    }

    /// <summary>
    /// Settings, "1 Your mugshots", Change...: your mugshots move to <paramref name="to"/> (null: back
    /// to the default). All or nothing like the saved files: with too little space or any failure nothing changes.
    /// </summary>
    public async Task MoveMugshotsAsync(string? to)
    {
        var from = Settings.EffectiveMugshotsFolder;
        var target = to ?? AppSettings.DefaultMugshotsFolder;
        Chooser?.StopPictures();
        var moved = false;
        await RunBusyAsync(NamText.Get("Settings · Mugshots / Moving mugshots"), async progress =>
        {
            try
            {
                await Task.Run(() => StorageLocation.MoveFolder(from, target, progress));
                moved = true;
            }
            catch (StorageMoveException ex)
            {
                Core.Logging.NamLog.Write("Moving mugshots failed: " + ex.Message);
                Views.Message.Show(Application.Current.MainWindow!, ex.Message, AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
        if (moved)
        {
            Settings.MugshotsFolder = to;
            SaveSettings();
            Core.Logging.NamLog.Write($"Moved mugshots from {from} to {target}.");
        }
        Chooser?.RestartPictures();
    }

    public PluginCache Plugins => _plugins ??= new PluginCache(Setup!);

    public void ResetPlugins()
    {
        _plugins?.Dispose();
        _plugins = null;
        ArchiveHelper.ClearCache();
        Index = null;
        Chooser?.StopPictures();
        Chooser = null;
        ModPicker = null;
        CopyFaces = null;
        Favorites = null;
        Build = null;
    }

    private System.Windows.Threading.DispatcherTimer? _saveTimer;

    /// <summary>Saves shortly after the last change (for sliders and search boxes that change on every keystroke).</summary>
    public void SaveSettingsSoon()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveSettings(); };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Reads every installed mod with faces (enabled and disabled) and opens Pick looks.</summary>
    public async Task LoadNpcsAsync(Page open = Page.Mods)
    {
        if (Setup == null) return;
        var setup = Setup;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var state = ReadModsState(setup);
        // What happens after the NPCs are read, before the first step shows, for NAM.log.
        var lap = new System.Diagnostics.Stopwatch();
        var laps = new List<string>();
        void Lap(string what) { laps.Add($"{what} {lap.Elapsed.TotalSeconds:0.00} s"); lap.Restart(); }
        await RunBusyAsync(NamText.Get("Loading / Checking your mods"), async progress =>
        {
            var plugins = Plugins;
            var timings = _loading = new LoadTimings();
            timings.Start("Checking your mods");
            PreScan = await Task.Run(() => ModPreScanner.Scan(setup, progress));
            var withFaces = PreScan.Where(m => m.IsAppearanceMod).ToList();
            var all = PreScan;
            Index = await Task.Run(() => NpcScanner.Scan(setup, withFaces, all, plugins, progress, timings: timings));
            timings.End();
            Core.Logging.NamLog.Write("Loading took: " + timings.Steps());
            _loading = null;
            lap.Restart();
            if (Catalog == null && Settings.UseFaceFinder) { Catalog = await Task.Run(FaceFinderCatalog.Load); Mugshots.Catalog = Catalog; }
            Lap("FaceFinder's list");
        });
        if (Index == null) return;
        LogScan(Index, PreScan, clock.Elapsed);
        _modsAsRead = await state;
        Core.Logging.MatchChecks.Listed(setup, Index);
        if (ArchiveHelper.UnreadableArchives is { Count: > 0 } broken)
        {
            foreach (var archive in broken) Core.Logging.NamLog.Write($"Couldn't read archive (damaged): {archive}");
            Views.Message.Show(Application.Current.MainWindow!,
                string.Join("\n", broken.Select(a => NamText.Get("Pop-ups / Damaged archive", ("archive", Path.GetFileName(a))))),
                AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Lap("the log");
        Chooser?.StopPictures();
        var plugins = Plugins;
        FacePlugins = Task.Run(() => new FacePlugins(setup, plugins));
        MakePages(Index, Lap);
        WatchMods(setup);
        CheckModsSoon(); // what changed while they were read
        ShowPage(open);
        Lap("showing the page");
        Core.Logging.NamLog.Write("After loading: " + string.Join(", ", laps) + ".");
        if (Catalog != null) LiveText.Set(this, "FaceFinderStatus", () => FaceFinderStatus = CatalogText(Catalog));
        else if (Settings.UseFaceFinder) UpdateFaceFinder();
        FollowFaceFinder();
    }

    private static string CatalogText(FaceFinderCatalog c) =>
        NamText.Get("Settings · Mugshots / FaceFinder list", ("faces", c.Faces.Count.ToString("N0")), ("mods", c.Mods.Count.ToString("N0")), ("date", c.DownloadedAt.ToString("d")));

    /// <summary>"Use FaceFinder" and "Download all FaceFinder mugshots" as they're set now: starts or stops what they do.</summary>
    public void FollowFaceFinder()
    {
        if (!Settings.UseFaceFinder || !Settings.DownloadAllFaceFinder) StopDownloadAll();
        if (Settings.UseFaceFinder && Chooser is { HasFaceFinder: false }) StartFaceFinder();
        else StartDownloadAll();
    }

    /// <summary>After switching FaceFinder on: uses the list already downloaded, or downloads it.</summary>
    public void StartFaceFinder()
    {
        var saved = Catalog ?? FaceFinderCatalog.Load();
        if (saved == null) { UpdateFaceFinder(); return; }
        Catalog = saved;
        Mugshots.Catalog = saved;
        LiveText.Set(this, "FaceFinderStatus", () => FaceFinderStatus = CatalogText(saved));
        Chooser?.ApplyCatalog(saved);
        StartDownloadAll();
    }

    /// <summary>
    /// Downloads FaceFinder's whole list in the background (first launch, or "Update FaceFinder" in Settings), then
    /// adds its faces to Pick looks. Only one download runs at a time.
    /// </summary>
    public void UpdateFaceFinder()
    {
        if (_catalogDownload is { IsCompleted: false }) return;
        LiveText.Set(this, "FaceFinderStatus", () => FaceFinderStatus = NamText.Get("Settings · Mugshots / FaceFinder getting list"));
        _catalogFailed = false;
        _downloadingCatalog = true;
        OnPropertyChanged(nameof(FaceFinderNotice));
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (_downloadingCatalog) LiveText.Set(this, "FaceFinderStatus", () => FaceFinderStatus = NamText.Get("Settings · Mugshots / FaceFinder getting list, count", ("number", p.Done.ToString("N0")), ("count", p.Total.ToString("N0"))));
        });
        _catalogDownload = DownloadCatalogAsync(progress);
    }

    private async Task DownloadCatalogAsync(IProgress<(int, int)> progress)
    {
        try
        {
            var catalog = await Task.Run(() => FaceFinderCatalog.DownloadAsync(progress, CancellationToken.None));
            // Saved mugshots of faces FaceFinder changed since the last list are deleted, so they're downloaded again.
            if (Catalog is { } older)
            {
                var changed = FaceFinderCatalog.ChangedSince(older, catalog);
                await Task.Run(() => MugshotService.DeleteSavedPictures(changed));
            }
            _downloadingCatalog = false;
            Catalog = catalog;
            Mugshots.Catalog = catalog;
            LiveText.Set(this, "FaceFinderStatus", () => FaceFinderStatus = CatalogText(catalog));
            if (Settings.UseFaceFinder) Chooser?.ApplyCatalog(catalog); // off: turned off meanwhile, or another picks profile
            StartDownloadAll();
        }
        catch (Exception ex) { Core.Logging.NamLog.Failed(ex);
            _downloadingCatalog = false;
            _catalogFailed = true;
            LiveText.Set(this, "FaceFinderStatus", () => FaceFinderStatus = NamText.Get("Settings · Mugshots / FaceFinder list failed", ("error", ex.Message)));
            Chooser?.ResumePictures();
        }
    }

    /// <summary>
    /// "Download all FaceFinder mugshots": saves every picture in FaceFinder's list in the background, skipping the
    /// ones already saved, so even the first click on an NPC is instant. Runs while the option is on.
    /// </summary>
    public void StartDownloadAll()
    {
        var catalog = Catalog;
        if (!Settings.UseFaceFinder || !Settings.DownloadAllFaceFinder || catalog == null || _downloadAll != null) return;
        var cts = _downloadAll = new CancellationTokenSource();
        var faces = catalog.Faces.Where(f => f.NpcKey != null).ToList();
        int done = 0, failed = 0;
        LiveText.Set(this, "FaceFinderPicturesStatus", () => FaceFinderPicturesStatus = NamText.Get("Settings · Mugshots / FaceFinder mugshots checking", ("count", faces.Count.ToString("N0"))));
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => LiveText.Set(this, "FaceFinderPicturesStatus", () => FaceFinderPicturesStatus = NamText.Get("Settings · Mugshots / FaceFinder mugshots progress", ("number", done.ToString("N0")), ("count", faces.Count.ToString("N0"))) + (failed > 0 ? " " + NamText.Get("Settings · Mugshots / FaceFinder mugshots failed count", ("count", failed.ToString("N0"))) : ""));
        timer.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(faces, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cts.Token }, async (face, token) =>
                {
                    var path = MugshotService.FaceFinderPicturePath(face);
                    if (path != null && !await MugshotService.SaveFaceFinderPictureAsync(face, path, token)) Interlocked.Increment(ref failed);
                    Interlocked.Increment(ref done);
                });
            }
            catch (OperationCanceledException) { }
            Application.Current.Dispatcher.Invoke(() =>
            {
                timer.Stop();
                if (_downloadAll == cts) _downloadAll = null;
                LiveText.Set(this, "FaceFinderPicturesStatus", () => FaceFinderPicturesStatus = cts.IsCancellationRequested
                    ? NamText.Get("Settings · Mugshots / FaceFinder mugshots stopped", ("number", done.ToString("N0")), ("count", faces.Count.ToString("N0")))
                    : NamText.Get("Settings · Mugshots / FaceFinder mugshots done", ("count", (faces.Count - failed).ToString("N0"))) + (failed > 0 ? " " + NamText.Get("Settings · Mugshots / FaceFinder mugshots failed count", ("count", failed.ToString("N0"))) : ""));
            });
        });
    }

    /// <summary>Stops "Download all FaceFinder mugshots"; the pictures saved so far stay.</summary>
    public void StopDownloadAll()
    {
        _downloadAll?.Cancel();
        _downloadAll = null;
    }

    /// <summary>NAM.log: how many NPCs were read, and what was left out and why (a plugin that couldn't be read, a race NAM doesn't know).</summary>
    private static void LogScan(NpcIndex index, IReadOnlyList<ModSummary> mods, TimeSpan took)
    {
        var report = index.Report;
        var listed = index.Npcs.Count(n => !n.OnlyToCopy);
        Core.Logging.NamLog.Write($"NPCs: {listed:N0} listed, {index.Npcs.Count - listed:N0} only as faces to copy, from {mods.Count(m => m.IsAppearanceMod):N0} mods with faces ({took.TotalSeconds:0} s). " +
                                  $"Left out: {report.Creatures:N0} creatures, {report.Unreadable:N0} faces of NPCs that aren't in the load order.");
        foreach (var plugin in report.UnreadablePlugins) Core.Logging.NamLog.Write("Couldn't read plugin: " + plugin);
        if (report.UnknownRaces.Count > 0)
            Core.Logging.NamLog.Write($"Races not recognised (their NPCs aren't listed): " +
                                      string.Join(", ", report.UnknownRaces.OrderByDescending(r => r.Value).Select(r => $"{r.Key} ({r.Value:N0} NPCs)")));
        // Each mod's faces that aren't listed, and why: written again only when they changed (NAM.log keeps the last copy).
        var leftOut = report.LeftOut.GroupBy(x => (x.Mod, x.Why)).OrderBy(g => g.Key.Mod, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"  {g.Key.Mod}: {g.Count():N0} face{(g.Count() == 1 ? "" : "s")} not listed, {g.Key.Why}: " +
                         string.Join(", ", g.Select(x => x.Npc.IsNull ? "?" : x.Npc.ToString()).Distinct())).ToList();
        if (leftOut.Count == 0) return;
        var id = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", leftOut))))[..10];
        if (Core.Logging.NamLog.Contains($"(#{id})")) Core.Logging.NamLog.Write($"Faces not listed: same as before (#{id}).");
        else
        {
            Core.Logging.NamLog.Write($"Faces not listed (#{id}):");
            foreach (var line in leftOut) Core.Logging.NamLog.Write(line);
        }
    }

    /// <summary>The steps of loading the NPC list while it loads (null otherwise): NAM.log gets the one under way if NAM is closed.</summary>
    private LoadTimings? _loading;

    private long _busySince;

    /// <summary>NAM is closing: work still running fails as its files close, which is no error to report.</summary>
    private bool _closing;

    public async Task RunBusyAsync(string message, Func<IProgress<string>, Task> work)
    {
        BusyMessage = message;
        _busySince = System.Diagnostics.Stopwatch.GetTimestamp();
        var progress = new Progress<string>(m => BusyMessage = m);
        try { await work(progress); }
        catch (Exception) when (_closing) { /* expected: NAM is closing */ }
        catch (Exception ex)
        {
            Core.Logging.NamLog.Write($"Failed while \"{BusyMessage}\": {ex}");
            Views.Message.Show(Application.Current.MainWindow!, ex.Message, AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BusyMessage = null;
            _loading = null;
        }
    }

    public void SaveSettings()
    {
        // Not between reading your mods and following the renamed ones: that would forget what they were called.
        if (_installed is { } installed && installed.Setup == Setup && _pagesOf is { } picks && picks == Selections) ModRenames.Note(picks, installed.Mods);
        try { Settings.Save(); }
        catch (Exception ex) { Core.Logging.NamLog.Write("Saving settings failed: " + ex.Message); }
    }

    public void ShowPage(Page page)
    {
        CurrentStep = page;
        if (Chooser != null) Views.ViewMemory.Shared?.Set(ViewState.LastPage, (double)page); // NAM opens on it next time
        CheckScreenSoon();
        CurrentPage = page switch
        {
            Page.Mods => (object?)ModPicker ?? SettingsPage,
            Page.Npcs => (object?)Chooser ?? SettingsPage,
            Page.Copy => (object?)CopyFaces ?? SettingsPage,
            Page.Build => (object?)Build ?? SettingsPage,
            _ => SettingsPage,
        };
        if (page == Page.Settings)
        {
            SettingsPage.Refresh();
            CheckOwnSkin(); // faces you set since NAM opened
        }
        if (page == Page.Mods) ModPicker?.Start();
        if (page == Page.Copy) CopyFaces?.Start();
        if (page == Page.Build) Build?.RefreshSummary();
    }

    // Your mods changing while NAM is open (installed, updated, removed, turned on or off, moved in the list): whatever
    // page you're on, NAM reads them all again in the background, as when it opens, and every page uses what it read (a
    // mod you installed leaves "Install these first" by itself). Each page keeps your selected NPCs, searches and filters.
    private ModWatcher? _watcher;
    private System.Windows.Threading.DispatcherTimer? _quiet;
    private bool _updating;

    /// <summary>NAM follows the active profile from now on, or no longer (the profile it shows is the same).</summary>
    public void WatchAgain()
    {
        if (Setup == null || _watcher == null) return;
        var (paths, everything) = _watcher.Take(); // changes not read yet still count
        WatchMods(Setup);
        if (paths.Count > 0 || everything) _watcher.Keep(paths, everything);
    }

    private void WatchMods(GameSetup setup)
    {
        _watcher?.Dispose();
        _watcher = new ModWatcher(setup, OwnFolders,
            followsMo2: FollowsMo2(setup));
        _watcher.Changed += () => Application.Current?.Dispatcher.BeginInvoke(ModsChanged);
    }

    private string?[] OwnFolders => [AppSettings.CacheFolder, Settings.EffectiveMugshotsFolder, StorageLocation.Current];

    private bool FollowsMo2(GameSetup setup) => _askedProfile == null && Settings.FixedProfile(FixedKey(setup.Mo2)) == null;

    /// <summary>The mods or files that changed, by name (a file in a mod: its mod).</summary>
    private static List<string> ChangedNames(GameSetup setup, IReadOnlyCollection<string> paths)
    {
        var root = setup.Mo2?.ModsDirectory is { } mods ? mods.TrimEnd('\\') + "\\" : null;
        return paths.Select(p => root != null && p.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? p[root.Length..].Split('\\')[0] : Path.GetFileName(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Your mods when NAM read them, to compare with what's there now each time you come back to NAM: a change it wasn't told
    // about would leave every page on the old mods without a word.
    private ModsState? _modsAsRead;
    private System.Windows.Threading.DispatcherTimer? _checkMods;
    private int _waitingChecks;

    private Task<ModsState?> ReadModsState(GameSetup setup)
    {
        var own = OwnFolders;
        return Task.Run(() =>
        {
            try { return ModsState.Read(setup, own); }
            catch (Exception failure) { Core.Logging.NamLog.Failed(failure); return null; }
        });
    }

    /// <summary>You came back to NAM (from Mod Organizer, say): once it had the time to read what changed, NAM.log says when it didn't.</summary>
    public void CheckModsSoon()
    {
        if (_checkMods == null)
        {
            _checkMods = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _checkMods.Tick += (_, _) => { _checkMods.Stop(); _ = CheckModsAsync(); };
        }
        _checkMods.Stop();
        _checkMods.Start();
    }

    internal async Task CheckModsAsync()
    {
        if (_modsAsRead is not { } read || Setup is not { } setup || _watcher is not { } watcher || _closing) return;
        if (_updating || watcher.HasChanges || BusyMessage != null || Build?.IsSaving == true)
        {
            // Noticed: it's read once what's under way is done. Still not after a minute: that's said.
            if (++_waitingChecks == 12 && watcher.HasChanges)
                Core.Logging.NamLog.Write($"Doesn't match: your mods changed, NAM noticed, but hasn't read them again for a minute. Why: {(BusyMessage is { } busy ? $"NAM is busy (\"{busy}\")" : Build?.IsSaving == true ? "Save is running" : _updating ? "it's still reading them" : "reading them fails")}.");
            CheckModsSoon();
            return;
        }
        _waitingChecks = 0;
        var now = await ReadModsState(setup);
        if (now == null || read.ChangedTo(now).Count == 0 && now.SelectedProfile == setup.ProfileName) return;
        await Task.Delay(3000); // Windows may just be telling
        if (_modsAsRead != read || Setup != setup || _updating || watcher != _watcher || watcher.HasChanges || _closing) return;
        if (Core.Logging.MatchChecks.Mods(read, now, watcher.Explain()) is { } line) Core.Logging.NamLog.Repeated("Mods not read again", line);
        if (setup.Mo2 == null || now.SelectedProfile is not { } selected || selected.Equals(setup.ProfileName, StringComparison.OrdinalIgnoreCase)) return;
        Core.Logging.NamLog.Repeated("Profile", FollowsMo2(setup)
            ? $"Doesn't match: Mod Organizer is on the profile \"{selected}\", but NAM still shows \"{setup.ProfileName}\". Why: {watcher.Explain()}."
            : $"Mod Organizer is on the profile \"{selected}\"; NAM stays on \"{setup.ProfileName}\", as {(_askedProfile != null ? "the command line asks" : "chosen in Settings")}.");
    }

    private System.Windows.Threading.DispatcherTimer? _checkScreen;
    private int _screenChanges;

    /// <summary>A list, tick or pick changed: once it's quiet, NAM.log says when what the page shows doesn't match them (see <see cref="ScreenChecks"/>).</summary>
    public void CheckScreenSoon()
    {
        _screenChanges++;
        if (_checkScreen == null)
        {
            _checkScreen = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(1.5) };
            _checkScreen.Tick += (_, _) => { _checkScreen.Stop(); _ = CheckScreenAsync(); };
        }
        _checkScreen.Stop();
        _checkScreen.Start();
    }

    internal async Task<IReadOnlyList<string>> CheckScreenAsync()
    {
        try
        {
            if (_closing || BusyMessage != null || _updating) return [];
            if (CurrentStep is Page.Settings)
            {
                var settings = ScreenChecks.Settings(this).ToList();
                foreach (var line in settings) Core.Logging.NamLog.Repeated("Screen", Core.Logging.MatchChecks.Mark + line);
                return settings;
            }
            if (ScreenChecks.Look(this) is not { } screen) return [];
            var changes = _screenChanges;
            var wrong = await Task.Run(() => screen.Wrong().ToList());
            if (changes != _screenChanges || _closing) return []; // changed meanwhile: it's looked at again
            foreach (var line in wrong) Core.Logging.NamLog.Repeated("Screen", Core.Logging.MatchChecks.Mark + line);
            return wrong;
        }
        catch (Exception failure)
        {
            Core.Logging.NamLog.Failed(failure);
            return [];
        }
    }

    private void ModsChanged()
    {
        if (Build == null || _watcher == null) return;
        Build.IsUpdating = true; // Save waits from the first change on
        // An install writes many files: read once it's been quiet for a moment.
        if (_quiet == null)
        {
            _quiet = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _quiet.Tick += (_, _) => { _quiet.Stop(); _ = UpdateModsAsync(); };
        }
        _quiet.Stop();
        _quiet.Start();
    }

    private async Task UpdateModsAsync()
    {
        if (_updating || _watcher == null || Setup == null || Build == null) return;
        if (Build.IsSaving || BusyMessage != null) { ModsChanged(); return; } // after Save (or what's under way) is done
        _updating = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (paths, everything) = _watcher.Take();
        try
        {
            if (everything) ArchiveHelper.ClearCache();
            else foreach (var path in paths.Where(p => p.EndsWith(".bsa", StringComparison.OrdinalIgnoreCase))) ArchiveHelper.Forget(path);
            PicksWriter.ForgetModFiles();
            var old = Setup;
            var gameFolder = Settings.GameFolder;
            var stayOn = FixedProfileKey is { } key ? Settings.FixedProfile(key) : null;
            var asked = _askedProfile;
            Task<ModsState?>? state = null;
            var (read, plugins, preScan, index) = await Task.Run(() =>
            {
                var r = old.Mo2 is { } mo2 ? ReadMo2(Mo2Instance.Load(mo2.IniPath), asked, old.HowFound, stayOn, gameFolder)
                    : old.Manager == ModManager.Vortex ? ReadVortex(old.GameFolder, old.HowFound, stayOn)
                    : new(GameSetup.FromGameFolder(old.GameFolder, old.HowFound), null, []);
                var s = r.Setup;
                state = ReadModsState(s);
                var p = new PluginCache(s);
                var pre = ModPreScanner.Scan(s);
                return (r, p, pre, NpcScanner.Scan(s, pre.Where(m => m.IsAppearanceMod).ToList(), pre, p));
            });
            // Closing, or Save started meanwhile: what was read isn't used, and it's read again once Save is done.
            if (Build.IsSaving || BusyMessage != null || _closing)
            {
                plugins.Dispose();
                Note(paths, everything);
                return;
            }
            Chooser?.StopPictures();
            Chooser?.SaveChoices();
            var oldPlugins = _plugins;
            var oldFacePlugins = FacePlugins;
            var oldPicks = Settings.PicksProfileInUse;
            Use(read);
            var setup = read.Setup;
            _modsAsRead = await state!;
            _plugins = plugins;
            PreScan = preScan;
            Index = index;
            LiveText.Set(this, "SetupDescription", () => SetupDescription = Describe(setup));
            Mugshots.Generator = SettingsPage.CreateGenerator(setup);
            FacePlugins = Task.Run(() => new FacePlugins(setup, plugins));
            _pagesOf = Selections;
            FollowRenamedMods();
            Chooser = new NpcChooserViewModel(this, index);
            ModPicker = new ModPickerViewModel(this, Chooser);
            CopyFaces = new FaceCopyViewModel(this, Chooser);
            Favorites = new FavoritesViewModel(this, Chooser);
            if (Settings.PicksProfileInUse != oldPicks) // another Vortex profile, with picks of its own
            {
                Build = new BuildViewModel(this) { IsUpdating = true };
                FollowFaceFinder();
                Core.Logging.NamLog.Write($"NAM profile: {Settings.PicksProfileInUse?.Name ?? "Default"}.");
            }
            if (setup.ProfileName != old.ProfileName) WatchMods(setup);
            // The old plugins are closed once nothing reads them any more.
            _ = oldFacePlugins.ContinueWith(_ => oldPlugins?.Dispose(), TaskScheduler.Default);
            Core.Logging.NamLog.Write($"Your mods changed: read again in {clock.Elapsed.TotalSeconds:0.0} s. What changed: {(everything ? "too much at once to list" : Core.Logging.MatchChecks.Some(ChangedNames(setup, paths)))}.");
            Core.Logging.SetupLog.ModList(setup);
            LogScan(index, preScan, clock.Elapsed);
            Core.Logging.MatchChecks.Setup(setup.Manager, setup);
            Core.Logging.MatchChecks.Listed(setup, index);
            ShowPage(CurrentStep); // the page you're on, from what was read (its NPCs and filters as you had them)
            if (CurrentStep != Page.Build) Build.RefreshSummary();
        }
        catch (Exception ex)
        {
            Core.Logging.NamLog.Repeated("Reading changed mods", "Reading your changed mods failed, so NAM still shows them as they were (it tries again): " + ex);
            Note(paths, everything);
        }
        finally
        {
            _updating = false;
            if (_watcher.HasChanges && !_closing) ModsChanged(); // more changed meanwhile
            else Build.IsUpdating = false;
        }

        // What was taken but not used counts as still changed.
        void Note(IReadOnlyCollection<string> notUsed, bool all) => _watcher?.Keep(notUsed, all);
    }

    [RelayCommand] private void GoToMods() { if (ModPicker != null) ShowPage(Page.Mods); }
    [RelayCommand] private void GoToNpcs() { if (Chooser != null) ShowPage(Page.Npcs); }
    [RelayCommand] private void GoToCopy() { if (CopyFaces != null) ShowPage(Page.Copy); }
    [RelayCommand] private void GoToBuild() { if (Build != null) ShowPage(Page.Build); }
    private readonly List<DateTime> _settingsPresses = [];
    private bool _wiped;

    /// <summary>Settings. Pressed 5 times within 3 seconds: a fresh start (see <see cref="FreshStartAsync"/>).</summary>
    [RelayCommand]
    private async Task GoToSettings()
    {
        var now = DateTime.Now;
        _settingsPresses.RemoveAll(t => now - t > TimeSpan.FromSeconds(3));
        _settingsPresses.Add(now);
        if (_settingsPresses.Count >= 5) { await FreshStartAsync(); return; }
        ShowPage(Page.Settings);
    }

    /// <summary>
    /// Wipes NAM as if newly installed and starts it again: every setting, pick, copy and name, FaceFinder's list, and
    /// rendered mugshots with the renderer's cache. Downloaded FaceFinder mugshots and your own mugshots stay.
    /// Nothing is saved on the way out.
    /// </summary>
    private async Task FreshStartAsync()
    {
        _wiped = true;
        _saveTimer?.Stop();
        StopDownloadAll();
        Chooser?.StopPictures();
        _plugins?.Dispose();
        _plugins = null;
        await RunBusyAsync(NamText.Get("Settings · Location of saved files / Starting fresh"), _ => Task.Run(() =>
        {
            foreach (var file in new[] { AppSettings.FilePath, AppSettings.FilePath + ".tmp", AppSettings.FilePath + ".broken", FaceFinderCatalog.FilePath,
                         Path.Combine(StorageLocation.Current, PicksProfiles.MapName) })
                try { if (File.Exists(file)) File.Delete(file); } catch (IOException failure) { Core.Logging.NamLog.Failed(failure); } catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
            foreach (var folder in new[]
                     {
                         Path.Combine(StorageLocation.Current, PicksProfiles.FolderName),
                         Path.Combine(AppSettings.CacheFolder, "Generated pictures"), Path.Combine(AppSettings.CacheFolder, "Extracted"),
                         Path.Combine(AppSettings.AppFolder, "CharacterViewerCache"), // the renderer makes it next to the exe
                     })
                try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException failure) { Core.Logging.NamLog.Failed(failure); } catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
        }));
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Environment.ProcessPath!, Mo2Detector.RestartArguments(_args)) { UseShellExecute = false });
        Application.Current.Shutdown();
    }

    /// <summary>
    /// Settings, "Location of saved files": everything NAM keeps moves to <paramref name="to"/>, then NAM starts again
    /// from there. If it can't (too little space, a file in use), nothing changes and you're told why.
    /// </summary>
    public async Task MoveSavedFilesAsync(string to)
    {
        var from = StorageLocation.Current;
        _saveTimer?.Stop();
        StopDownloadAll();
        Chooser?.StopPictures();
        Chooser?.SaveChoices();
        SaveSettings(); // the settings file is up to date before it moves
        var moved = false;
        await RunBusyAsync(NamText.Get("Settings · Location of saved files / Moving your files"), async progress =>
        {
            try
            {
                await Task.Run(() => StorageLocation.Move(from, to, progress));
                moved = true;
            }
            catch (StorageMoveException ex)
            {
                Core.Logging.NamLog.Write("Moving saved files failed: " + ex.Message);
                Views.Message.Show(Application.Current.MainWindow!, ex.Message, AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
        if (!moved)
        {
            Chooser?.ResumePictures();
            return;
        }
        // A mugshots folder you picked that sat inside the old folder moved with it; the default follows by itself.
        var old = from.TrimEnd('\\') + '\\';
        if (Settings.MugshotsFolder is { } mugshots && mugshots.StartsWith(old, StringComparison.OrdinalIgnoreCase))
            Settings.MugshotsFolder = Path.Combine(to, mugshots[old.Length..]);
        SaveSettings();
        Core.Logging.NamLog.Write($"Moved saved files from {from} to {to}.");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Environment.ProcessPath!, Mo2Detector.RestartArguments(_args)) { UseShellExecute = false });
        Application.Current.Shutdown();
    }

    public void Shutdown()
    {
        if (_wiped) return; // a fresh start: nothing is saved
        if (BusyMessage != null)
        {
            _closing = true;
            Core.Logging.NamLog.Write($"NAM closed while still busy (\"{BusyMessage}\", {LoadTimings.Format(System.Diagnostics.Stopwatch.GetElapsedTime(_busySince))} in).");
            if (_loading?.Current() is { } step) Core.Logging.NamLog.Write(step);
        }
        StopDownloadAll();
        _watcher?.Dispose();
        Chooser?.StopPictures();
        Chooser?.SaveChoices();
        SaveSettings();
        _plugins?.Dispose();
    }
}
