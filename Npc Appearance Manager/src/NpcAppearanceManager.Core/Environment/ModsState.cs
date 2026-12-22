namespace NpcAppearanceManager.Core.Environment;

/// <summary>
/// Your mods as they are at one moment, read without <see cref="ModWatcher"/>: the mod list, the load order, and each mod's
/// folder (or, without Mod Organizer, each file in Data) with when it last changed. Two that differ while the watcher saw
/// nothing: NAM shows mods as they were.
/// </summary>
public sealed record ModsState(IReadOnlyDictionary<string, string> Items, string? SelectedProfile)
{
    /// <param name="ignored">NAM's own folders: what it writes there isn't a change to your mods.</param>
    public static ModsState Read(GameSetup setup, IEnumerable<string?> ignored)
    {
        var own = ignored.OfType<string>().Where(f => f.Length > 0).Select(f => Path.GetFullPath(f).TrimEnd('\\') + "\\").ToList();
        var items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(FileSystemInfo item, string name)
        {
            // A mod folder NAM's own folder is in changes when NAM saves.
            var path = item.FullName + "\\";
            if (own.Any(o => o.StartsWith(path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(o, StringComparison.OrdinalIgnoreCase))) return;
            items[name] = item.LastWriteTimeUtc.Ticks + (item is FileInfo file ? " " + file.Length : "");
        }
        void AddFile(string path)
        {
            var file = new FileInfo(path);
            if (file.Exists) Add(file, file.Name);
        }
        if (setup.Mo2 is { } mo2)
        {
            if (Directory.Exists(mo2.ModsDirectory))
                foreach (var folder in new DirectoryInfo(mo2.ModsDirectory).EnumerateDirectories()) Add(folder, folder.Name);
            if (setup.ProfileName is { } profile)
                foreach (var name in new[] { "modlist.txt", "plugins.txt" }) AddFile(Path.Combine(mo2.ProfileDirectory(profile), name));
            return new(items, Mo2Instance.Load(mo2.IniPath).SelectedProfile);
        }
        if (Directory.Exists(setup.DataFolder))
            foreach (var file in new DirectoryInfo(setup.DataFolder).EnumerateFiles()) Add(file, file.Name);
        AddFile(Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Skyrim Special Edition", "plugins.txt"));
        return new(items, null);
    }

    /// <summary>What's different now, by name.</summary>
    public IReadOnlyList<string> ChangedTo(ModsState now) =>
        Items.Keys.Where(k => !now.Items.ContainsKey(k)).Select(k => k + " (gone)")
            .Concat(now.Items.Where(i => !Items.ContainsKey(i.Key)).Select(i => i.Key + " (new)"))
            .Concat(now.Items.Where(i => Items.TryGetValue(i.Key, out var then) && then != i.Value).Select(i => i.Key + " (changed)")).ToList();
}
