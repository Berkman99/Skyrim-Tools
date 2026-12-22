using Mutagen.Bethesda;
using Mutagen.Bethesda.Installs;
using Mutagen.Bethesda.Plugins;
using Noggog;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.Core.Environment;

/// <summary>How the mods are installed: each mod in its own folder (MO2, Vortex), or all copied into Data.</summary>
public enum ModManager { Mo2, Vortex, None }

/// <summary>An installed mod folder (or the game's Data folder when not using MO2).</summary>
public sealed class ModFolder
{
    public required string Name { get; init; }
    public required string Path { get; init; }

    /// <summary>MO2 priority: higher number wins file conflicts (matches MO2's left pane numbering).</summary>
    public required int Priority { get; init; }

    public bool IsGameDataFolder { get; init; }

    /// <summary>"Loose faces in Data" (no manager): loose face files in Data that no plugin's NPC edit claims.</summary>
    public bool IsLooseFaces { get; init; }

    /// <summary>Loose face files in this folder aren't its own: Skyrim's Data folder, where they always come from mods.</summary>
    public bool IgnoreLooseFaces { get; init; }

    /// <summary>The Nexus mod number when the manager keeps it elsewhere (Vortex: in the folder name).</summary>
    public int? KnownNexusId { get; init; }

    /// <summary>Ticked in the MO2 profile (or deployed by Vortex) right now.</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>File names directly inside the folder (plugins, archives, ...).</summary>
    public required IReadOnlyList<string> TopLevelFiles { get; init; }

    /// <summary>The Nexus mod id MO2 saved in the folder's meta.ini ("modid="), or null when there is none.</summary>
    public int? NexusId => KnownNexusId ?? (_nexusId ??= new Lazy<int?>(() => ReadNexusId(Path))).Value;
    private Lazy<int?>? _nexusId;

    internal static int? ReadNexusId(string folder)
    {
        try
        {
            var meta = System.IO.Path.Combine(folder, "meta.ini");
            if (!File.Exists(meta)) return null; // expected: not every mod has one
            foreach (var line in File.ReadLines(meta))
            {
                if (!line.StartsWith("modid=", StringComparison.OrdinalIgnoreCase)) continue;
                return int.TryParse(line[6..].Trim(), out var id) && id > 0 ? id : null;
            }
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
        return null; // expected: no number in it
    }

    /// <summary>A mod's page on Nexus, from its number there.</summary>
    public static string? NexusPage(int? id, string game = "skyrimspecialedition") => id is > 0 ? $"https://www.nexusmods.com/{game}/mods/{id}" : null;

    /// <summary>
    /// The mod's web page, as MO2 opens it: the address set for it in MO2 (for mods that aren't from Nexus), else its page
    /// on Nexus. Null when neither is known. Read from the mod's folder each time, so only ask when it's needed.
    /// </summary>
    public string? FindPage()
    {
        if (KnownNexusId is { } known) return NexusPage(known);
        string? url = null, game = null, id = null;
        var custom = false;
        try
        {
            var meta = System.IO.Path.Combine(Path, "meta.ini");
            if (!File.Exists(meta)) return null; // expected: not every mod has one
            foreach (var line in File.ReadLines(meta))
            {
                string? Value(string key) => line.StartsWith(key, StringComparison.OrdinalIgnoreCase) ? line[key.Length..].Trim().Trim('"') : null;
                url ??= Value("url=");
                game ??= Value("gameName=");
                id ??= Value("modid=");
                custom |= Value("hasCustomURL=") is { } on && on.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(failure); }
        if (custom && Uri.TryCreate(url, UriKind.Absolute, out var page) && page.Scheme is "https" or "http") return url;
        // A mod made for the old Skyrim has its number on that game's Nexus.
        return NexusPage(int.TryParse(id, out var number) ? number : null,
            string.Equals(game, "skyrim", StringComparison.OrdinalIgnoreCase) ? "skyrim" : "skyrimspecialedition");
    }

    /// <summary>
    /// Plugins in the mod's "optional" folder: MO2 moves a plugin there to keep it out of the game (often because a
    /// merge replaces it). The game never loads them; NAM reads them for the mod's looks, like a disabled mod's plugins.
    /// </summary>
    public IReadOnlyList<string> OptionalPlugins { get; init; } = [];

    /// <summary>Plugins directly inside the folder, the ones the game can load.</summary>
    public IEnumerable<string> TopPlugins => TopLevelFiles.Where(PluginNames.IsPlugin);

    /// <summary>The mod's plugins: the top ones, then the "optional" ones not also on top.</summary>
    public IEnumerable<string> Plugins => TopPlugins.Concat(OptionalPlugins.Where(p => !TopPlugins.Contains(p, StringComparer.OrdinalIgnoreCase)));

    /// <summary>Where one of the mod's plugins is: on top, or in "optional".</summary>
    public string PluginPath(string fileName) =>
        !TopPlugins.Contains(fileName, StringComparer.OrdinalIgnoreCase) && OptionalPlugins.Contains(fileName, StringComparer.OrdinalIgnoreCase)
            ? System.IO.Path.Combine(Path, OptionalFolder, fileName)
            : System.IO.Path.Combine(Path, fileName);

    public const string OptionalFolder = "optional";
    public IEnumerable<string> Archives => TopLevelFiles.Where(f => f.EndsWith(".bsa", StringComparison.OrdinalIgnoreCase));

    public override string ToString() => Name;
}

public static class PluginNames
{
    public static bool IsPlugin(string fileName) =>
        fileName.EndsWith(".esp", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".esm", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".esl", StringComparison.OrdinalIgnoreCase);

    public static readonly string[] BaseMasters = ["Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm"];

    public static bool IsBaseMaster(string fileName) =>
        BaseMasters.Contains(fileName, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Everything the tool needs to know about the user's setup: where the game is, which mods are installed
/// (in priority order) and which plugins are active (in load order).
/// </summary>
public sealed class GameSetup
{
    public const Mutagen.Bethesda.Skyrim.SkyrimRelease Release = Mutagen.Bethesda.Skyrim.SkyrimRelease.SkyrimSE;

    public required string GameFolder { get; init; }
    public required string DataFolder { get; init; }
    public Mo2Instance? Mo2 { get; init; }
    public string? ProfileName { get; init; }
    public string? ProfileDirectory { get; init; }

    /// <summary>The Vortex profile this is (its id; null: NAM can't tell, or it isn't Vortex).</summary>
    public string? VortexProfileId { get; init; }
    public required string HowFound { get; init; }

    /// <summary>Every installed mod (enabled and disabled), highest priority first. Empty when not using MO2.</summary>
    public required IReadOnlyList<ModFolder> AllMods { get; init; }

    /// <summary>Mods that are enabled, highest priority first.</summary>
    public IEnumerable<ModFolder> Mods => AllMods.Where(m => m.IsEnabled);

    /// <summary>Active plugins in load order.</summary>
    public required IReadOnlyList<ModKey> LoadOrder { get; init; }

    private readonly Dictionary<string, string> _pluginPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModFolder> _pluginOwners = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _active;

    public bool IsMo2 => Mo2 != null;

    public ModManager Manager { get; init; } = ModManager.Mo2;
    public bool IsVortex => Manager == ModManager.Vortex;

    /// <summary>No mod manager: every mod was copied into Data.</summary>
    public bool IsNoManager => Manager == ModManager.None;

    /// <summary>Mods that are on in the profile but whose folder isn't there, so NAM has nothing of them.</summary>
    public IReadOnlyList<string> MissingMods { get; private init; } = [];

    /// <summary>
    /// Mod Organizer is on another profile than this one: run from it, NAM sees that profile's mods in Data, not this one's
    /// (see <see cref="IsModsFile"/>).
    /// </summary>
    public bool DataShowsOtherProfile => Mo2?.SelectedProfile is { } selected && ProfileName != null &&
        !selected.Equals(ProfileName, StringComparison.OrdinalIgnoreCase);

    public string? ResolvePluginPath(string fileName) => _pluginPaths.GetValueOrDefault(fileName);

    /// <summary>The mod folder whose copy of a plugin wins (null for plugins in the game Data folder).</summary>
    public ModFolder? PluginOwner(string fileName) => _pluginOwners.GetValueOrDefault(fileName);

    public bool IsActive(string fileName) =>
        (_active ??= LoadOrder.Select(k => k.FileName.String).ToHashSet(StringComparer.OrdinalIgnoreCase)).Contains(fileName);

    public static GameSetup FromMo2(Mo2Instance instance, string? profile, string howFound, string? gameFolderSetting = null)
    {
        profile ??= instance.SelectedProfile ?? instance.ListProfiles().FirstOrDefault()
            ?? throw new InvalidOperationException(NamText.Get("Settings / MO2 has no profiles"));
        var profileDir = instance.ProfileDirectory(profile);
        if (!Directory.Exists(profileDir))
            throw new DirectoryNotFoundException(NamText.Get("Settings / MO2 profile folder missing", ("folder", profileDir)));

        // MO2's own game folder first (it's the one MO2 runs); the Settings box is for when MO2 doesn't have one.
        var gameFolder = instance.GamePath
            ?? (!string.IsNullOrWhiteSpace(gameFolderSetting) && Directory.Exists(gameFolderSetting) ? gameFolderSetting : null)
            ?? FindGameFolder()
            ?? throw new InvalidOperationException(NamText.Get("Settings / No Skyrim folder from MO2"));

        var entries = ProfileFiles.ReadModList(profileDir)
            .Where(m => m.State != ModListState.Unmanaged).ToList();

        var missing = new List<string>();
        var all = new List<ModFolder>();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.IsSeparator) continue;
            var path = System.IO.Path.Combine(instance.ModsDirectory, e.Name);
            // Outputs of this tool (enabled or not) aren't mods to pick from.
            if (!Directory.Exists(path))
            {
                if (e.State == ModListState.Enabled) missing.Add(e.Name);
                continue;
            }
            if (OutputMarker.IsOutputFolder(path)) continue;
            bool enabled = e.State == ModListState.Enabled;
            all.Add(new ModFolder
            {
                Name = e.Name,
                Path = path,
                Priority = entries.Count - i, // modlist.txt is highest priority first
                IsEnabled = enabled,
                TopLevelFiles = ListTopLevelFiles(path),
                OptionalPlugins = ListOptionalPlugins(path),
            });
        }

        // A mod folder MO2's list doesn't have yet (put back or added while MO2 is open: MO2 adds it, off, when it
        // refreshes): installed all the same, so it counts, off and below every other mod, as MO2 will show it.
        var listed = entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(instance.ModsDirectory))
            foreach (var path in Directory.GetDirectories(instance.ModsDirectory))
            {
                var name = System.IO.Path.GetFileName(path);
                if (listed.Contains(name) || name.EndsWith("_separator", StringComparison.OrdinalIgnoreCase) || OutputMarker.IsOutputFolder(path)) continue;
                all.Add(new ModFolder
                {
                    Name = name,
                    Path = path,
                    Priority = 0,
                    IsEnabled = false,
                    TopLevelFiles = ListTopLevelFiles(path),
                    OptionalPlugins = ListOptionalPlugins(path),
                });
            }

        var setup = new GameSetup
        {
            GameFolder = gameFolder,
            DataFolder = System.IO.Path.Combine(gameFolder, "Data"),
            Mo2 = instance,
            ProfileName = profile,
            ProfileDirectory = profileDir,
            MissingMods = missing,
            HowFound = howFound,
            AllMods = all,
            LoadOrder = BuildLoadOrder(gameFolder, ProfileFiles.ReadPlugins(profileDir)),
        };

        // Overwrite beats every mod, enabled mods beat the game Data folder. Disabled mods come last: their
        // plugins are only ever read (for looks), never treated as the active copy.
        if (Directory.Exists(instance.OverwriteDirectory))
            foreach (var f in ListTopLevelFiles(instance.OverwriteDirectory).Where(PluginNames.IsPlugin))
                setup._pluginPaths.TryAdd(f, System.IO.Path.Combine(instance.OverwriteDirectory, f));
        foreach (var mod in all.Where(m => m.IsEnabled))
            foreach (var plugin in mod.TopPlugins)
                if (setup._pluginPaths.TryAdd(plugin, System.IO.Path.Combine(mod.Path, plugin)))
                    setup._pluginOwners[plugin] = mod;
        var offMods = all.Where(m => !m.IsEnabled).SelectMany(m => m.TopPlugins.Select(p => (Plugin: p, Mod: m)))
            .ToLookup(x => x.Plugin, x => x.Mod, StringComparer.OrdinalIgnoreCase);
        setup.AddDataFolderPlugins(f => offMods[f].Any(m => IsModsFile(System.IO.Path.Combine(setup.DataFolder, f), System.IO.Path.Combine(m.Path, f))));
        foreach (var mod in all.Where(m => !m.IsEnabled))
            foreach (var plugin in mod.TopPlugins)
                if (setup._pluginPaths.TryAdd(plugin, System.IO.Path.Combine(mod.Path, plugin)))
                    setup._pluginOwners[plugin] = mod;
        // Plugins in "optional" folders last: any real copy wins.
        foreach (var mod in all)
            foreach (var plugin in mod.OptionalPlugins)
                if (setup._pluginPaths.TryAdd(plugin, mod.PluginPath(plugin)))
                    setup._pluginOwners[plugin] = mod;
        return setup;
    }

    /// <summary>The game's own plugin list, which Vortex writes (and which the game reads without a mod manager).</summary>
    private static string GamePluginsFolder => System.IO.Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Skyrim Special Edition");

    /// <summary>
    /// Vortex: each mod is its own folder in Vortex's mods folder, as with MO2. The ones Vortex deployed are on (that's
    /// the active Vortex profile); which mod wins a file is what Vortex deployed.
    /// </summary>
    /// <param name="active">The active profile, when NAM can tell.</param>
    /// <param name="read">What Vortex deployed, when it's read already.</param>
    /// <param name="chosen">Another profile to read instead of the active one: its own mods and plugin list.</param>
    public static GameSetup FromVortex(string gameFolder, string howFound, VortexProfile? active = null, VortexProfile? chosen = null,
        Vortex.Deployment? read = null)
    {
        if (chosen?.Id == active?.Id) chosen = null; // what's deployed is that profile
        var deployment = read ?? Vortex.ReadDeployment(gameFolder)
            ?? throw new InvalidOperationException(NamText.Get("Settings / Vortex not deployed, full"));
        var deployed = deployment.Files.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = Directory.GetDirectories(deployment.StagingPath)
            .Where(d => !System.IO.Path.GetFileName(d).StartsWith("__", StringComparison.Ordinal)).ToList();

        // Names without Vortex's version and date; a name two folders share keeps the folder name.
        var mods = folders.Where(f => !OutputMarker.IsOutputFolder(f))
            .Select(f => (Path: f, Folder: System.IO.Path.GetFileName(f), Clean: Vortex.CleanName(System.IO.Path.GetFileName(f)))).ToList();
        var taken = mods.GroupBy(m => m.Clean.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isOn = chosen?.ModsOn ?? deployed;
        var priorities = VortexPriorities(mods.Select(m => (m.Path, m.Folder)).ToList(), deployment, isOn);

        var all = mods.Select(m =>
        {
            bool enabled = isOn.Contains(m.Folder);
            var name = taken.Contains(m.Clean.Name) ? m.Folder : m.Clean.Name;
            return new ModFolder
            {
                Name = name,
                Path = m.Path,
                Priority = priorities[m.Folder],
                IsEnabled = enabled,
                TopLevelFiles = ListTopLevelFiles(m.Path),
                KnownNexusId = m.Clean.NexusId,
            };
        }).OrderByDescending(m => m.Priority).ToList();

        var setup = new GameSetup
        {
            GameFolder = gameFolder,
            DataFolder = System.IO.Path.Combine(gameFolder, "Data"),
            Manager = ModManager.Vortex,
            ProfileName = (chosen ?? active)?.Name,
            VortexProfileId = (chosen ?? active)?.Id,
            HowFound = howFound,
            AllMods = all,
            LoadOrder = BuildLoadOrder(gameFolder, ProfileFiles.ReadPlugins(
                chosen != null && File.Exists(System.IO.Path.Combine(chosen.Folder, "plugins.txt")) ? chosen.Folder : GamePluginsFolder)),
        };
        // Enabled mods' plugins, then what's in Data (the game's own), then disabled mods' (only read for looks).
        foreach (var mod in all.Where(m => m.IsEnabled))
            foreach (var plugin in mod.Plugins)
                if (setup._pluginPaths.TryAdd(plugin, System.IO.Path.Combine(mod.Path, plugin)))
                    setup._pluginOwners[plugin] = mod;
        setup.AddDataFolderPlugins();
        foreach (var mod in all.Where(m => !m.IsEnabled))
            foreach (var plugin in mod.Plugins)
                if (setup._pluginPaths.TryAdd(plugin, System.IO.Path.Combine(mod.Path, plugin)))
                    setup._pluginOwners[plugin] = mod;
        return setup;
    }

    /// <summary>
    /// A priority for each Vortex mod (higher wins): a mod whose file Vortex deployed over another mod's copy ranks
    /// above it. Only top-level files and face files are compared, which is all a priority is used for. The mods that
    /// are on rank above the rest.
    /// </summary>
    private static Dictionary<string, int> VortexPriorities(List<(string Path, string Folder)> mods, Vortex.Deployment deployment, IReadOnlySet<string> isOn)
    {
        var deployed = deployment.Files.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var beats = new List<(string Winner, string Loser)>();
        foreach (var (path, folder) in mods.Where(m => deployed.Contains(m.Folder)))
        {
            IEnumerable<string> files = ListTopLevelFiles(path);
            foreach (var faceFolder in new[] { Scanning.FaceGenPaths.GeomFolder, Scanning.FaceGenPaths.TintFolder })
            {
                var root = System.IO.Path.Combine(path, faceFolder);
                if (Directory.Exists(root))
                    files = files.Concat(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => System.IO.Path.GetRelativePath(path, f)));
            }
            foreach (var rel in files)
                if (deployment.Files.TryGetValue(rel, out var winner) && !winner.Equals(folder, StringComparison.OrdinalIgnoreCase))
                    beats.Add((winner, folder));
        }
        beats = beats.Distinct().ToList();

        var rank = mods.ToDictionary(m => m.Folder, _ => 0, StringComparer.OrdinalIgnoreCase);
        for (int round = 0; round < mods.Count; round++)
        {
            bool changed = false;
            foreach (var (winner, loser) in beats)
                if (rank.ContainsKey(winner) && rank[winner] <= rank[loser]) { rank[winner] = rank[loser] + 1; changed = true; }
            if (!changed) break;
        }
        var ordered = mods.OrderBy(m => isOn.Contains(m.Folder)).ThenBy(m => rank[m.Folder])
            .ThenByDescending(m => m.Folder, StringComparer.OrdinalIgnoreCase).ToList();
        return ordered.Select((m, i) => (m.Folder, i + 1)).ToDictionary(x => x.Folder, x => x.Item2, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// No mod manager: everything sits in Data, so each active plugin (with the archives loaded for it) is a "mod".
    /// Loose face files in Data come from mods too; NPC reading gives each to the plugin that changes that NPC, the
    /// rest go under "Loose faces in Data".
    /// </summary>
    /// <param name="pluginsFolder">Where plugins.txt is (null: where the game keeps it).</param>
    public static GameSetup FromGameFolder(string gameFolder, string howFound, string? pluginsFolder = null)
    {
        var dataFolder = System.IO.Path.Combine(gameFolder, "Data");
        var loadOrder = BuildLoadOrder(gameFolder, ProfileFiles.ReadPlugins(pluginsFolder ?? GamePluginsFolder));

        var dataFiles = ListTopLevelFiles(dataFolder);
        var pseudo = new List<ModFolder>();
        int priority = loadOrder.Count + 1;
        foreach (var plugin in loadOrder.Select(k => k.FileName.String))
        {
            priority--;
            // Skyrim, Update, the DLCs and Creation Club are the game itself: their faces are the originals.
            if (Scanning.OriginalSources.IsGamePlugin(plugin)) continue;
            pseudo.Add(new ModFolder
            {
                Name = plugin,
                Path = dataFolder,
                Priority = priority,
                IsGameDataFolder = true,
                TopLevelFiles = dataFiles.Where(f => f.Equals(plugin, StringComparison.OrdinalIgnoreCase) ||
                                                     (f.EndsWith(".bsa", StringComparison.OrdinalIgnoreCase) && Scanning.ArchiveHelper.IsOwnedBy(f, plugin))).ToList(),
            });
        }
        pseudo.Add(new ModFolder
        {
            Name = LooseFacesName,
            Path = dataFolder,
            Priority = 0,
            IsGameDataFolder = true,
            IsLooseFaces = true,
            TopLevelFiles = [],
        });

        var setup = new GameSetup
        {
            GameFolder = gameFolder,
            DataFolder = dataFolder,
            Manager = ModManager.None,
            HowFound = howFound,
            AllMods = pseudo,
            LoadOrder = loadOrder,
        };
        setup.AddDataFolderPlugins();
        return setup;
    }

    public const string LooseFacesName = "Loose faces in Data";

    /// <param name="isMods">A plugin in Data that's a mod's of this setup that's off, not Data's own: left out.</param>
    private void AddDataFolderPlugins(Func<string, bool>? isMods = null)
    {
        if (!Directory.Exists(DataFolder)) return;
        foreach (var f in ListTopLevelFiles(DataFolder).Where(PluginNames.IsPlugin))
            if (!_pluginPaths.ContainsKey(f) && (Scanning.OriginalSources.IsGamePlugin(f) || isMods?.Invoke(f) != true))
                _pluginPaths[f] = System.IO.Path.Combine(DataFolder, f);
    }

    /// <summary>
    /// The file in Data is the mod's own: run from Mod Organizer, NAM sees in Data the files of every mod that's on in the
    /// profile Mod Organizer is on, which can be off in this one. The same size and time: it's the same file.
    /// </summary>
    private static bool IsModsFile(string inData, string inMod)
    {
        try
        {
            var (data, mod) = (new FileInfo(inData), new FileInfo(inMod));
            return data.Exists && mod.Exists && data.Length == mod.Length && data.LastWriteTimeUtc == mod.LastWriteTimeUtc;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(failure); return false; }
    }

    private static List<ModKey> BuildLoadOrder(string gameFolder, List<(string Plugin, bool Active)> plugins)
    {
        var order = new List<string>(PluginNames.BaseMasters);
        var ccc = System.IO.Path.Combine(gameFolder, "Skyrim.ccc");
        if (File.Exists(ccc))
        {
            var dataFolder = System.IO.Path.Combine(gameFolder, "Data");
            order.AddRange(File.ReadAllLines(ccc).Select(l => l.Trim())
                .Where(l => l.Length > 0 && File.Exists(System.IO.Path.Combine(dataFolder, l))));
        }
        order.AddRange(plugins.Where(p => p.Active).Select(p => p.Plugin));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        order = order.Where(seen.Add).ToList();

        return order.Select(p => ModKey.FromFileName(p)).ToList();
    }

    public static string? FindGameFolder()
    {
        try
        {
            if (GameLocations.TryGetGameFolder(GameRelease.SkyrimSE, out DirectoryPath path)) return path.Path;
        }
        catch (Exception failure)
        {
            Core.Logging.NamLog.Failed(failure);
            // Mutagen's lookup can throw on unusual Steam setups; fall through.
        }
        Core.Logging.NamLog.Once("Steam doesn't know a Skyrim Special Edition folder.");
        return null;
    }

    /// <summary>Plugin names in a mod's "optional" folder (MO2's place for plugins kept out of the game).</summary>
    internal static IReadOnlyList<string> ListOptionalPlugins(string modPath)
    {
        var folder = System.IO.Path.Combine(modPath, ModFolder.OptionalFolder);
        return Directory.Exists(folder) ? ListTopLevelFiles(folder).Where(PluginNames.IsPlugin).ToList() : [];
    }

    internal static IReadOnlyList<string> ListTopLevelFiles(string dir)
    {
        try { return Directory.GetFiles(dir).Select(System.IO.Path.GetFileName).OfType<string>().ToList(); }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return []; }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); return []; }
    }
}
