using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;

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

    /// <summary>The favorites panel is out (the same in Pick faces and Copy faces, and after a restart).</summary>
    [ObservableProperty] private bool _isFavoritesOpen;

    /// <summary>Favorites are on Pick faces and Copy faces.</summary>
    public bool ShowsFavorites => Favorites != null && CurrentStep is Page.Npcs or Page.Copy;

    partial void OnIsFavoritesOpenChanged(bool value)
    {
        Settings.FavoritesOpen = value;
        SaveSettingsSoon();
    }

    partial void OnFavoritesChanged(FavoritesViewModel? value) => OnPropertyChanged(nameof(ShowsFavorites));
    partial void OnCurrentStepChanged(Page value) => OnPropertyChanged(nameof(ShowsFavorites));

    [RelayCommand] private void ToggleFavorites() => IsFavoritesOpen = !IsFavoritesOpen;

    /// <summary>Narrowest the favorites list gets: two faces side by side, with the scrollbar.</summary>
    public const double MinFavoritesWidth = 360;

    /// <summary>The favorites list's width (drag its left edge), kept.</summary>
    public double FavoritesWidth
    {
        get => Math.Max(MinFavoritesWidth, Settings.FavoritesWidth);
        set
        {
            Settings.FavoritesWidth = value;
            OnPropertyChanged();
            SaveSettingsSoon();
        }
    }

    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private Page _currentStep = Page.Npcs;
    [ObservableProperty] private string? _busyMessage;
    [ObservableProperty] private string _setupDescription = "Looking for your game...";

    public MainViewModel(string[] args)
    {
        _args = args;
        Mugshots = new MugshotService(Settings);
        SettingsPage = new SettingsViewModel(this);
        _isFavoritesOpen = Settings.FavoritesOpen;
    }

    /// <summary>Your picks: the same whichever profile or mod manager NAM was opened with.</summary>
    public ProfileSelections Selections => Settings.Shared;

    /// <summary>The mod manager in use: MO2 when opened from it, else the one picked on first start.</summary>
    public ModManager Manager => Mo2Detector.Detect(_args) != null ? ModManager.Mo2 : Settings.Manager ?? GuessManager();

    /// <summary>The manager NAM can tell by itself, for the first-start window: the one it was opened from, else what's set up.</summary>
    public ModManager GuessManager()
    {
        if (Mo2Detector.Detect(_args) != null) return ModManager.Mo2;
        if (Mo2Detector.LaunchedFromVortex()) return ModManager.Vortex;
        if (!string.IsNullOrWhiteSpace(Settings.Mo2IniPath) && File.Exists(Settings.Mo2IniPath)) return ModManager.Mo2;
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
        await ReloadAsync();
    }

    /// <summary>Reads the setup again and every mod with it (after the mod manager, instance, profile or game folder changed).</summary>
    public async Task ReloadAsync()
    {
        if (!TryDetectSetup(out var problem))
        {
            SetupDescription = problem;
            ShowPage(Page.Settings);
            return;
        }
        await LoadNpcsAsync();
        if (Chooser == null) ShowPage(Page.Settings);
    }

    /// <summary>Skyrim's game folder: the one you set, else the one Vortex knows (with Vortex), else the one Steam knows.</summary>
    private string? FindGame(ModManager manager) =>
        !string.IsNullOrWhiteSpace(Settings.GameFolder) ? Settings.GameFolder
        : (manager == ModManager.Vortex ? Vortex.FindGameFolder() : null) ?? GameSetup.FindGameFolder() ?? Vortex.FindGameFolder();

    /// <summary>Finds the setup of the mod manager in use without asking (MO2: the one that opened NAM, else the saved one).</summary>
    public bool TryDetectSetup(out string problem)
    {
        problem = "";
        VortexWarning = null;
        try
        {
            var manager = Manager;
            if (manager == ModManager.Mo2)
            {
                var detected = Mo2Detector.Detect(_args);
                if (detected != null)
                    Setup = GameSetup.FromMo2(detected.Instance, detected.Profile, detected.HowFound, Settings.GameFolder);
                else if (!string.IsNullOrWhiteSpace(Settings.Mo2IniPath) && File.Exists(Settings.Mo2IniPath))
                {
                    var instance = Mo2Instance.Load(Settings.Mo2IniPath);
                    Setup = GameSetup.FromMo2(instance, Settings.Mo2Profile ?? instance.SelectedProfile, "Saved Mod Organizer 2 instance", Settings.GameFolder);
                }
                else return Fail(out problem, "Open this program from Mod Organizer 2, or set your MO2 instance below.");
            }
            else
            {
                var game = FindGame(manager);
                if (game == null || !File.Exists(Path.Combine(game, "Data", "Skyrim.esm")))
                    return Fail(out problem, "Couldn't find Skyrim Special Edition. Set your Skyrim game folder below.");
                if (Settings.GameFolder == null)
                {
                    // Remembered, so the Settings page shows it and it's still known next time.
                    Settings.GameFolder = game;
                    SaveSettings();
                }
                if (manager == ModManager.Vortex && !Vortex.HasDeployed(game))
                {
                    VortexWarning = "Deploy your mods in Vortex once, then NAM finds them.";
                    return Fail(out problem, "Vortex hasn't deployed any mods to this Skyrim game folder yet.");
                }
                Setup = manager == ModManager.Vortex
                    ? GameSetup.FromVortex(game, Mo2Detector.LaunchedFromVortex() ? "Launched from Vortex" : "Vortex")
                    : GameSetup.FromGameFolder(game, "No mod manager");
            }
        }
        catch (Exception ex)
        {
            return Fail(out problem, "Couldn't read your setup: " + ex.Message);
        }

        SetupDescription = Setup.Manager switch
        {
            ModManager.Mo2 => $"Mod Organizer 2 · profile \"{Setup.ProfileName}\" · {Setup.AllMods.Count} mods ({Setup.AllMods.Count(m => m.IsEnabled)} enabled)  ({Setup.HowFound})",
            ModManager.Vortex => $"Vortex · active profile · {Setup.AllMods.Count} mods ({Setup.AllMods.Count(m => m.IsEnabled)} enabled)",
            _ => $"No mod manager · Skyrim at {Setup.GameFolder}",
        };
        Core.Logging.NamLog.UseFolder(StorageLocation.Current);
        Core.Logging.NamLog.Write("Setup: " + SetupDescription);
        var skyrimEsm = Setup.ResolvePluginPath("Skyrim.esm");
        Core.Logging.NamLog.Write($"Skyrim folder: {Setup.GameFolder} · Skyrim.esm: {skyrimEsm ?? "NOT FOUND"} · {Setup.LoadOrder.Count:N0} plugins in the load order");
        ResetPlugins();
        UseOwnMugshotsFolder();
        Mugshots.Generator = SettingsPage.CreateGenerator(Setup);
        return true;
    }

    /// <summary>No usable setup: the steps close until it's fixed in Settings.</summary>
    private bool Fail(out string problem, string message)
    {
        problem = message;
        Setup = null;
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
    /// Settings, "1 Your mugshots", Change...: your mugshots move to <paramref name="to"/> (an empty folder; null: back
    /// to the default). All or nothing like the saved files: with too little space or any failure nothing changes.
    /// </summary>
    public async Task MoveMugshotsAsync(string? to)
    {
        var from = Settings.EffectiveMugshotsFolder;
        var target = to ?? AppSettings.DefaultMugshotsFolder;
        Chooser?.StopPictures();
        var moved = false;
        await RunBusyAsync("Moving your mugshots...", async progress =>
        {
            try
            {
                await Task.Run(() => StorageLocation.MoveFolder(from, target, progress));
                moved = true;
            }
            catch (StorageMoveException ex)
            {
                Core.Logging.NamLog.Write("Moving mugshots failed: " + ex.Message);
                MessageBox.Show(Application.Current.MainWindow!, ex.Message, AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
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
    public async Task LoadNpcsAsync()
    {
        if (Setup == null) return;
        var setup = Setup;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await RunBusyAsync("Checking your mods...", async progress =>
        {
            var plugins = Plugins;
            var timings = _loading = new LoadTimings();
            timings.Start("Checking your mods");
            PreScan = await Task.Run(() => ModPreScanner.Scan(setup, progress));
            var withFaces = PreScan.Where(m => m.IsAppearanceMod).ToList();
            var all = PreScan;
            Index = await Task.Run(() => NpcScanner.Scan(setup, withFaces, all, plugins, progress, timings: timings));
            _loading = null;
            if (Catalog == null && Settings.UseFaceFinder) { Catalog = await Task.Run(FaceFinderCatalog.Load); Mugshots.Catalog = Catalog; }
        });
        if (Index == null) return;
        LogScan(Index, PreScan, clock.Elapsed);
        if (ArchiveHelper.UnreadableArchives is { Count: > 0 } broken)
        {
            foreach (var archive in broken) Core.Logging.NamLog.Write($"Couldn't read archive (damaged): {archive}");
            MessageBox.Show(Application.Current.MainWindow!,
                string.Join("\n", broken.Select(a => $"Couldn't read {Path.GetFileName(a)} (damaged archive). Faces inside it are skipped.")),
                AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Chooser?.StopPictures();
        var plugins = Plugins;
        FacePlugins = Task.Run(() => new FacePlugins(setup, plugins));
        Chooser = new NpcChooserViewModel(this, Index);
        ModPicker = new ModPickerViewModel(this, Chooser);
        CopyFaces = new FaceCopyViewModel(this, Chooser);
        Favorites = new FavoritesViewModel(this, Chooser);
        Build = new BuildViewModel(this);
        ShowPage(Page.Mods);
        if (Catalog != null) FaceFinderStatus = CatalogText(Catalog);
        else if (Settings.UseFaceFinder) UpdateFaceFinder();
        StartDownloadAll();
    }

    private static string CatalogText(FaceFinderCatalog c) =>
        $"FaceFinder: {c.Faces.Count:N0} faces from {c.Mods.Count:N0} mods (downloaded {c.DownloadedAt:d})";

    /// <summary>After switching FaceFinder on: uses the list already downloaded, or downloads it.</summary>
    public void StartFaceFinder()
    {
        var saved = FaceFinderCatalog.Load();
        if (saved == null) { UpdateFaceFinder(); return; }
        Catalog = saved;
        Mugshots.Catalog = saved;
        FaceFinderStatus = CatalogText(saved);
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
        FaceFinderStatus = "FaceFinder: getting the list of faces...";
        _catalogFailed = false;
        _downloadingCatalog = true;
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (_downloadingCatalog) FaceFinderStatus = $"FaceFinder: getting the list of faces ({p.Done:N0} / {p.Total:N0} mods)...";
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
            FaceFinderStatus = CatalogText(catalog);
            Chooser?.ApplyCatalog(catalog);
            StartDownloadAll();
        }
        catch (Exception ex)
        {
            _downloadingCatalog = false;
            _catalogFailed = true;
            FaceFinderStatus = "FaceFinder: couldn't get the list of faces. " + ex.Message;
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
        FaceFinderPicturesStatus = $"FaceFinder mugshots: checking {faces.Count:N0}...";
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => FaceFinderPicturesStatus = $"FaceFinder mugshots: {done:N0} / {faces.Count:N0}" + (failed > 0 ? $" ({failed:N0} couldn't be downloaded)" : "");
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
                FaceFinderPicturesStatus = cts.IsCancellationRequested
                    ? $"FaceFinder mugshots: stopped at {done:N0} / {faces.Count:N0}. What's saved stays."
                    : $"FaceFinder mugshots: all {faces.Count - failed:N0} saved" + (failed > 0 ? $" ({failed:N0} couldn't be downloaded)" : "");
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
        foreach (var plugin in report.UnreadablePlugins.Take(30)) Core.Logging.NamLog.Write("Couldn't read plugin: " + plugin);
        if (report.UnreadablePlugins.Count > 30) Core.Logging.NamLog.Write($"...and {report.UnreadablePlugins.Count - 30:N0} more plugins that couldn't be read.");
        if (report.UnknownRaces.Count > 0)
            Core.Logging.NamLog.Write($"Races not recognised (their NPCs aren't listed): " +
                                      string.Join(", ", report.UnknownRaces.OrderByDescending(r => r.Value).Take(20).Select(r => $"{r.Key} ({r.Value:N0} NPCs)")) +
                                      (report.UnknownRaces.Count > 20 ? $" and {report.UnknownRaces.Count - 20:N0} more" : ""));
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
        catch (Exception) when (_closing) { }
        catch (Exception ex)
        {
            Core.Logging.NamLog.Write($"Failed while \"{BusyMessage}\": {ex}");
            MessageBox.Show(Application.Current.MainWindow!, ex.Message, AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BusyMessage = null;
            _loading = null;
        }
    }

    public void SaveSettings()
    {
        try { Settings.Save(); }
        catch (Exception ex) { Core.Logging.NamLog.Write("Saving settings failed: " + ex.Message); }
    }

    public void ShowPage(Page page)
    {
        CurrentStep = page;
        CurrentPage = page switch
        {
            Page.Mods => (object?)ModPicker ?? SettingsPage,
            Page.Npcs => (object?)Chooser ?? SettingsPage,
            Page.Copy => (object?)CopyFaces ?? SettingsPage,
            Page.Build => (object?)Build ?? SettingsPage,
            _ => SettingsPage,
        };
        if (page == Page.Settings) SettingsPage.Refresh();
        if (page == Page.Mods) ModPicker?.Start();
        if (page == Page.Copy) CopyFaces?.Start();
        if (page == Page.Build) Build?.RefreshSummary();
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
        await RunBusyAsync("Starting fresh...", _ => Task.Run(() =>
        {
            foreach (var file in new[] { AppSettings.FilePath, AppSettings.FilePath + ".tmp", AppSettings.FilePath + ".broken", FaceFinderCatalog.FilePath })
                try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var folder in new[]
                     {
                         Path.Combine(AppSettings.CacheFolder, "Generated pictures"), Path.Combine(AppSettings.CacheFolder, "Extracted"),
                         Path.Combine(AppSettings.AppFolder, "CharacterViewerCache"), // the renderer makes it next to the exe
                     })
                try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }));
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Environment.ProcessPath!, _args) { UseShellExecute = false });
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
        await RunBusyAsync("Moving your files...", async progress =>
        {
            try
            {
                await Task.Run(() => StorageLocation.Move(from, to, progress));
                moved = true;
            }
            catch (StorageMoveException ex)
            {
                Core.Logging.NamLog.Write("Moving saved files failed: " + ex.Message);
                MessageBox.Show(Application.Current.MainWindow!, ex.Message, AppSettings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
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
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Environment.ProcessPath!, _args) { UseShellExecute = false });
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
        Chooser?.StopPictures();
        Chooser?.SaveChoices();
        SaveSettings();
        _plugins?.Dispose();
    }
}
