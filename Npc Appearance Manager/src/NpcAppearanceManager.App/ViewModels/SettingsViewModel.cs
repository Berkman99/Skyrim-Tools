using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.App.ViewModels;

public sealed record GeneratorOption(MugshotGeneratorKind Kind, string Label)
{
    public override string ToString() => Label; // what the closed dropdown shows
}

public partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    [ObservableProperty] private string? _mo2IniPath;
    [ObservableProperty] private string? _mo2Profile;
    [ObservableProperty] private string? _gameFolder;
    /// <summary>Your mugshots folder in use: the default one in NAM's saved files, or the one you picked.</summary>
    public string MugshotsFolder => _main.Settings.EffectiveMugshotsFolder;

    /// <summary>You picked a folder of your own (so "Use default folder" shows).</summary>
    public bool UsesOwnMugshotsFolder => !string.IsNullOrWhiteSpace(_main.Settings.MugshotsFolder);

    /// <summary>Under the box, when the folder you picked is gone.</summary>
    public string? MugshotsFolderNote => _main.Settings.MugshotsFolderMissing ? "Folder not found, using the default." : null;

    private void RefreshMugshotsFolder()
    {
        OnPropertyChanged(nameof(MugshotsFolder));
        OnPropertyChanged(nameof(UsesOwnMugshotsFolder));
        OnPropertyChanged(nameof(MugshotsFolderNote));
    }

    [ObservableProperty] private bool _useFaceFinder;
    [ObservableProperty] private bool _downloadAllFaceFinder;
    [ObservableProperty] private bool _hideNotInstalled;
    [ObservableProperty] private bool _renderAllNpcs;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RendererOn))]
    private GeneratorOption _generator;
    [ObservableProperty] private string _status = "";

    public ObservableCollection<string> Profiles { get; } = [];

    public IReadOnlyList<GeneratorOption> GeneratorOptions { get; } =
    [
        new(MugshotGeneratorKind.Off, "Off"),
        new(MugshotGeneratorKind.InternalRenderer, "Internal renderer (GPU)"),
        new(MugshotGeneratorKind.PortraitCreator, "Portrait Creator"),
    ];

    public MainViewModel Main => _main;

    public bool RendererOn => Generator.Kind != MugshotGeneratorKind.Off;

    public bool LaunchedFromMo2 => _main.Setup?.HowFound == "Launched from Mod Organizer 2";

    public IReadOnlyList<ManagerOption> ManagerOptions { get; } =
    [
        new(ModManager.Mo2, "Mod Organizer 2"),
        new(ModManager.Vortex, "Vortex"),
        new(ModManager.None, "No manager"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMo2Selected))]
    private ManagerOption _manager;

    /// <summary>MO2 shows its instance and profile; Vortex and no manager show the Skyrim game folder.</summary>
    public bool IsMo2Selected => Manager.Kind == ModManager.Mo2;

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
        if (!_refreshing) _main.Chooser?.RefreshNotInstalled(); // "Hide mods not installed" only counts with FaceFinder on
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

    partial void OnMo2ProfileChanged(string? value) { Persist(); ReloadSoon(); }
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
    private string? _loadedWith;

    private void ReloadSoon()
    {
        if (_refreshing) return;
        _reloadTimer.Stop();
        _reloadTimer.Start();
    }

    private string SetupChoice => $"{_main.Manager}|{_main.Settings.Mo2IniPath}|{_main.Settings.Mo2Profile}|{_main.Settings.GameFolder}";

    private async Task ReloadIfChangedAsync()
    {
        var s = _main.Settings;
        bool readable = _main.Manager == ModManager.Mo2
            ? s.Mo2IniPath != null && File.Exists(s.Mo2IniPath)
            : s.GameFolder == null || File.Exists(Path.Combine(s.GameFolder, "Data", "Skyrim.esm"));
        if (!readable || SetupChoice == _loadedWith || _main.BusyMessage != null) return;
        await _main.ReloadAsync();
        Refresh();
    }

    private void Persist(bool generatorChanged = false, bool picturesChanged = false)
    {
        if (_refreshing) return;
        var s = _main.Settings;
        if (!LaunchedFromMo2)
        {
            s.Mo2IniPath = string.IsNullOrWhiteSpace(Mo2IniPath) ? null : Mo2IniPath;
            s.Mo2Profile = string.IsNullOrWhiteSpace(Mo2Profile) ? null : Mo2Profile;
            s.GameFolder = string.IsNullOrWhiteSpace(GameFolder) ? null : GameFolder;
        }
        s.UseFaceFinder = UseFaceFinder;
        s.Generator = Generator.Kind;
        _main.SaveSettings();
        if (generatorChanged && _main.Setup != null) _main.Mugshots.Generator = CreateGenerator(_main.Setup);
        if (picturesChanged) _main.Chooser?.RestartPictures();
        if (UseFaceFinder && _main.Catalog == null && _main.Chooser != null) _main.StartFaceFinder();
        if (!UseFaceFinder) _main.StopDownloadAll();
    }

    private void RefreshCore()
    {
        var s = _main.Settings;
        Mo2IniPath = _main.Setup?.Mo2?.IniPath ?? s.Mo2IniPath;
        GameFolder = s.GameFolder;
        UseFaceFinder = s.UseFaceFinder;
        DownloadAllFaceFinder = s.DownloadAllFaceFinder;
        HideNotInstalled = s.HideNotInstalled;
        RenderAllNpcs = s.RenderAllNpcs;
        Generator = GeneratorOptions.First(g => g.Kind == s.Generator);
        LoadProfiles();
        Mo2Profile = _main.Setup?.ProfileName ?? s.Mo2Profile ?? Profiles.FirstOrDefault();
        Status = _main.SetupDescription;
        Manager = ManagerOptions.First(o => o.Kind == _main.Manager);
        _loadedWith = SetupChoice;
        OnPropertyChanged(nameof(LaunchedFromMo2));
        OnPropertyChanged(nameof(SavedFilesLocation));
        OnPropertyChanged(nameof(UsesOwnSavedFilesLocation));
    }

    partial void OnMo2IniPathChanged(string? value)
    {
        LoadProfiles();
        Persist();
        ReloadSoon();
    }

    private void LoadProfiles()
    {
        Profiles.Clear();
        try
        {
            if (!string.IsNullOrWhiteSpace(Mo2IniPath) && File.Exists(Mo2IniPath))
                foreach (var p in Mo2Instance.Load(Mo2IniPath).ListProfiles()) Profiles.Add(p);
        }
        catch { /* unreadable ini: leave empty */ }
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
            System.Windows.MessageBox.Show(owner, "No FaceFinder mugshots are saved on this PC.", AppSettings.AppName);
            return;
        }
        var answer = System.Windows.MessageBox.Show(owner,
            $"Delete the {files:N0} FaceFinder mugshots saved on this PC ({bytes / 1024.0 / 1024:N0} MB)?\n\n" +
            "They're downloaded again when you open an NPC" + (DownloadAllFaceFinder ? ", and \"Download all FaceFinder mugshots\" is switched off" : "") + ". " +
            "Your mugshots folder and rendered mugshots aren't touched.",
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        DownloadAllFaceFinder = false; // otherwise it would start downloading them all again
        _main.StopDownloadAll();
        _main.Chooser?.StopPictures();
        _main.Mugshots.DeleteSavedFaceFinderPictures();
        _main.FaceFinderPicturesStatus = "";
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
            System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!,
                $"{Generator.Label} hasn't made any mugshots yet.", AppSettings.AppName);
            return;
        }
        var answer = System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!,
            $"Delete the {count:N0} mugshots {Generator.Label} made and make them again?\n\n" +
            "Mugshots from your mugshots folder and FaceFinder aren't touched.",
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        _main.Chooser?.StopPictures(); // don't make pictures while they're being deleted
        try { _main.Mugshots.ClearGenerated(); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!,
                "Couldn't delete all the mugshots: " + ex.Message, AppSettings.AppName);
        }
        _main.Chooser?.RestartPictures(); // makes whatever is missing again

    }

    [RelayCommand]
    private void BrowseMo2()
    {
        var d = new OpenFileDialog { Title = "Pick ModOrganizer.ini", Filter = "ModOrganizer.ini|ModOrganizer.ini" };
        if (d.ShowDialog() == true) Mo2IniPath = d.FileName;
    }

    [RelayCommand]
    private void BrowseGame()
    {
        var d = new OpenFolderDialog { Title = "Pick your Skyrim Special Edition folder (the one with SkyrimSE.exe)" };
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
        var d = new OpenFolderDialog { Title = "Pick an empty folder for your mugshots" };
        if (d.ShowDialog() != true) return;
        await MoveMugshotsAsync(d.FolderName);
    }

    [RelayCommand]
    private async Task UseDefaultMugshotsAsync() => await MoveMugshotsAsync(null);

    /// <summary>Asks, then moves your mugshots (null: back to the default folder).</summary>
    private async Task MoveMugshotsAsync(string? to)
    {
        var size = StorageLocation.Size(await Task.Run(() => StorageLocation.SizeOf(_main.Settings.EffectiveMugshotsFolder)));
        var answer = System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!,
            $"Move your mugshots ({size}) to {to ?? AppSettings.DefaultMugshotsFolder}?",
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
        var answer = System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!,
            $"Move NAM's saved files ({size}) back to {StorageLocation.DefaultFolder}? NAM starts again when it's done.",
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Yes) await _main.MoveSavedFilesAsync(StorageLocation.DefaultFolder);
    }

    [RelayCommand]
    private async Task ChangeSavedFilesAsync()
    {
        var d = new OpenFolderDialog { Title = "Pick an empty folder for NAM's saved files" };
        if (d.ShowDialog() != true) return;
        var size = StorageLocation.Size(await Task.Run(() => StorageLocation.SizeOf(StorageLocation.Current)));
        var answer = System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!,
            $"Move NAM's saved files ({size}) to {d.FolderName}? NAM starts again when it's done.",
            AppSettings.AppName, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer == System.Windows.MessageBoxResult.Yes) await _main.MoveSavedFilesAsync(d.FolderName);
    }
}

public sealed record ManagerOption(ModManager Kind, string Label)
{
    public override string ToString() => Label;
}

