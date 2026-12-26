namespace NpcAppearanceManager.Core.Environment;

/// <summary>
/// Notices any change to your mods while NAM is open: a file written (even one with the same name, size and date), added,
/// deleted or renamed in a mod's folder, and a change to the mod list or load order. Windows reports each write; when it
/// reports too many at once to list, that counts as everything having changed.
/// </summary>
public sealed class ModWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly object _lock = new();
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private bool _changed, _everything;
    private readonly List<string> _notWatched = [];
    private DateTime? _last;
    private readonly DateTime _since = DateTime.Now;

    /// <summary>Raised (on a background thread) when something changed.</summary>
    public event Action? Changed;

    private readonly List<string> _ignored;

    /// <param name="ignored">NAM's own folders (mugshots, saved files): what NAM writes there isn't a change to your mods.</param>
    /// <param name="followsMo2">Another profile selected in MO2 is a change too.</param>
    public ModWatcher(GameSetup setup, IEnumerable<string?> ignored, bool followsMo2 = false)
    {
        _ignored = ignored.OfType<string>().Where(f => f.Length > 0)
            .Select(f => Path.GetFullPath(f).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToList();
        if (setup.Mo2 is { } mo2)
        {
            Watch(mo2.ModsDirectory, subfolders: true);
            if (setup.ProfileName != null) Watch(mo2.ProfileDirectory(setup.ProfileName), subfolders: false);
            if (followsMo2) WatchSelectedProfile(mo2, setup.ProfileName);
        }
        else
        {
            Watch(setup.DataFolder, subfolders: true);
            Watch(Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Skyrim Special Edition"), subfolders: false);
        }
    }

    // MO2 writes its ini for many reasons: only another profile in it counts.
    private void WatchSelectedProfile(Mo2Instance mo2, string? profile)
    {
        try
        {
            var watcher = new FileSystemWatcher(Path.GetDirectoryName(mo2.IniPath)!, Path.GetFileName(mo2.IniPath));
            void Look()
            {
                try { if (Mo2Instance.Load(mo2.IniPath).SelectedProfile is { } now && now != profile) Note(Path.Combine(mo2.ProfileDirectory(now), "modlist.txt")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex); } // MO2 is writing it: the next change tells
            }
            watcher.Changed += (_, _) => Look();
            watcher.Created += (_, _) => Look();
            watcher.Renamed += (_, _) => Look(); // MO2 writes a new ini, then gives it this name
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex); _notWatched.Add($"{mo2.IniPath} ({ex.Message})"); }
    }

    private void Watch(string folder, bool subfolders)
    {
        if (!Directory.Exists(folder))
        {
            _notWatched.Add($"{folder} (not there)");
            Core.Logging.NamLog.Once($"NAM can't notice changes in {folder}: it isn't there.");
            return;
        }
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = subfolders,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += (_, e) => Note(e.FullPath);
            watcher.Created += (_, e) => Note(e.FullPath);
            watcher.Deleted += (_, e) => Note(e.FullPath);
            watcher.Renamed += (_, e) => { Note(e.OldFullPath); Note(e.FullPath); };
            watcher.Error += (_, _) => Note(null);
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex); _notWatched.Add($"{folder} ({ex.Message})"); }
    }

    private void Note(string? path)
    {
        // The folder itself too: Windows reports it as changed each time a file in it comes, goes or gets another name, so
        // NAM's own saving would count as a change to the mod it's in, and reading the mods again saves again.
        if (path != null && _ignored.Any(f => (path + Path.DirectorySeparatorChar).StartsWith(f, StringComparison.OrdinalIgnoreCase))) return;
        lock (_lock)
        {
            _changed = true;
            _last = DateTime.Now;
            if (path == null) _everything = true;
            else _paths.Add(path);
        }
        Changed?.Invoke();
    }

    /// <summary>For NAM.log, when a change wasn't noticed: what Windows told NAM, and what isn't watched.</summary>
    public string Explain()
    {
        lock (_lock)
            return (_last is { } last ? $"the last change Windows told NAM about was at {last:HH:mm:ss}" : $"Windows told NAM about no change since {_since:HH:mm:ss}, when it began to watch") +
                (_notWatched.Count > 0 ? $"; not watched: {string.Join(", ", _notWatched)}" : "");
    }

    /// <summary>Whether anything changed since the last <see cref="Take"/>.</summary>
    public bool HasChanges { get { lock (_lock) return _changed; } }

    /// <summary>What changed since the last call (Everything: too much to list), and starts over.</summary>
    public (IReadOnlyCollection<string> Paths, bool Everything) Take()
    {
        lock (_lock)
        {
            var taken = (Paths: (IReadOnlyCollection<string>)_paths.ToList(), Everything: _everything);
            _paths.Clear();
            _changed = _everything = false;
            return taken;
        }
    }

    /// <summary>Puts back what <see cref="Take"/> gave but wasn't used: it still counts as changed.</summary>
    public void Keep(IReadOnlyCollection<string> paths, bool everything)
    {
        lock (_lock)
        {
            _changed = true;
            _everything |= everything;
            _paths.UnionWith(paths);
        }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}
