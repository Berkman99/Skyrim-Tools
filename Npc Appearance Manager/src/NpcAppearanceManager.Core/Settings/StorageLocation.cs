using Microsoft.Win32;
using NpcAppearanceManager.Core.Text;
namespace NpcAppearanceManager.Core.Settings;

/// <summary>Why NAM couldn't move its saved files. The message says what happened and that nothing was lost.</summary>
public sealed class StorageMoveException(string message) : Exception(message);

/// <summary>
/// Where NAM keeps what it saves (settings, mugshot cache, picks list, NAM.log): AppData\Local\Npc Appearance Manager,
/// or a folder you chose in Settings. The Windows registry says where the chosen one is, so NAM and its game part both
/// find it: a file for that would be left in the old folder, where deleting it made NAM lose your settings and picks. Nothing is kept next to the program: mod managers replace that folder when NAM is updated.
/// </summary>
public static class StorageLocation
{
    public const string FolderName = "Npc Appearance Manager";

    /// <summary>The value in <see cref="RegistryKey"/> that holds the chosen folder (not there while the default is used).</summary>
    internal const string RegistryValue = "SavedFiles";

    /// <summary>Where it is in HKEY_CURRENT_USER (the game part reads the same one). Tests use one of their own.</summary>
    internal static string RegistryKey { get; set; } = @"Software\Npc Appearance Manager";

    /// <summary>NAM 1.6.15 and older kept the chosen folder in this file in <see cref="DefaultFolder"/>: read once, then gone.</summary>
    internal const string OldPointerFileName = "location.txt";

    /// <summary>Tests use a folder of their own, so the real one is never touched.</summary>
    internal static string? DefaultFolderOverride { get; set; }

    public static string DefaultFolder => DefaultFolderOverride ??
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), FolderName);

    private static string OldPointerFile => Path.Combine(DefaultFolder, OldPointerFileName);

    /// <summary>The free space on a drive (null when it can't be asked, like a network folder). Tests replace it.</summary>
    internal static Func<string, long?> FreeSpaceOf { get; set; } = root =>
        root.Length >= 2 && root[1] == ':' && new DriveInfo(root) is { IsReady: true } drive ? drive.AvailableFreeSpace : null;

    private static string? _current;

    /// <summary>The folder NAM keeps its saved files in.</summary>
    public static string Current
    {
        get => _current ??= ReadPointer();
        set => _current = value;
    }

    private static string ReadPointer()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
            if (key?.GetValue(RegistryValue) is string folder && Path.IsPathRooted(folder)) return folder;
            if (File.Exists(OldPointerFile))
            {
                var text = File.ReadAllText(OldPointerFile).Trim();
                if (text.Length > 0 && Path.IsPathRooted(text))
                {
                    try
                    {
                        SetPointer(text); // the file goes once the registry has it
                        RemoveEmptyFolders(DefaultFolder);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Core.Logging.NamLog.Failed(ex); }
                    return text;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Core.Logging.NamLog.Failed(ex); }
        return DefaultFolder;
    }

    /// <summary>The folder NAM makes for your mugshots inside one that has other things in it.</summary>
    public const string MugshotsFolderName = "NAM mugshots";

    /// <summary>Mod Organizer puts one in every mod folder, for itself: never NAM's, so it doesn't count and never moves along.</summary>
    private const string Mo2FileName = "meta.ini";

    /// <summary>
    /// Where files go when you pick <paramref name="picked"/>: straight into it when it's empty, else into a folder of
    /// NAM's own inside it. Everything in NAM's folder counts as NAM's (it all moves along), so it never shares one with
    /// your files, nor with <paramref name="other"/>, the other folder NAM has (saved files or mugshots).
    /// </summary>
    public static string TargetIn(string picked, string ownName, string from, string other) =>
        Same(picked, from) || (IsFree(picked) && !Same(picked, other)) ? picked : Path.Combine(picked, ownName);

    /// <summary>NAM's DLL for the game, in the mod NAM comes in: the same name in every release, whatever the mod is called.</summary>
    private static readonly string OwnDll = Path.Combine("SKSE", "Plugins", "NpcAppearanceManager.dll");

    /// <summary>
    /// Whether a folder is NAM's own mod or anywhere inside it. Nothing of yours goes there: updating NAM with "Replace" in
    /// a mod manager deletes the whole mod folder, picks and mugshots included.
    /// </summary>
    private static bool InNamsMod(string folder)
    {
        for (var f = new DirectoryInfo(Full(folder)); f != null; f = f.Parent)
            if (File.Exists(Path.Combine(f.FullName, OwnDll))) return true;
        return false;
    }

    /// <summary>Whether two paths are the same folder.</summary>
    public static bool IsSame(string a, string b) => Same(a, b);

    private static bool IsFree(string folder) => !Directory.Exists(folder) ||
        Directory.EnumerateFileSystemEntries(folder).All(e => IsLeftover(Path.GetFileName(e)));

    /// <summary>
    /// What may already be in the folder you move to: Mod Organizer's file, an older NAM's note file, and NAM.log (the game keeps adding to it where Skyrim last
    /// found it, so it can be in the old place again after a move).
    /// </summary>
    private static bool IsLeftover(string name) =>
        name.Equals(OldPointerFileName, StringComparison.OrdinalIgnoreCase) || name.Equals(Mo2FileName, StringComparison.OrdinalIgnoreCase) || name.Equals("NAM.log", StringComparison.OrdinalIgnoreCase);

    private static string Full(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool Same(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);

    private static bool Inside(string folder, string parent) =>
        Full(folder).StartsWith(Full(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Everything NAM keeps in a folder, as paths relative to it. Not part of it: an older NAM's note file, Mod
    /// Organizer's file, and the saved files when their folder is inside this one (your mugshots').</summary>
    private static List<string> FilesIn(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        var savedInside = Inside(Current, folder);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => !savedInside || !Inside(f, Current)).Select(f => Path.GetRelativePath(folder, f))
            .Where(f => !f.Equals(OldPointerFileName, StringComparison.OrdinalIgnoreCase) && !f.Equals(Mo2FileName, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// Moves everything NAM keeps in <paramref name="from"/> to <paramref name="to"/> and makes it the place NAM looks.
    /// All or nothing: with too little space or any failure, what was copied is deleted again, the old files stay where
    /// they are and <see cref="Current"/> doesn't change. The old files are only deleted once the copy is checked.
    /// </summary>
    public static void Move(string from, string to, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        // NAM.log moves too: lines written meanwhile wait, and go in the log where it is once this is over. Written right away,
        // they'd be missing from the moved one, or make a new one in the folder you left.
        var logging = Core.Logging.NamLog.Hold();
        try { Run(from, to, progress, ct, storage: true); }
        finally { if (logging) Core.Logging.NamLog.UseFolder(Current); }
    }

    /// <summary>
    /// The same all-or-nothing move for any other folder NAM owns (your mugshots): nothing about where NAM keeps its
    /// saved files changes.
    /// </summary>
    public static void MoveFolder(string from, string to, IProgress<string>? progress = null, CancellationToken ct = default) =>
        Run(from, to, progress, ct, storage: false);

    private static void Run(string from, string to, IProgress<string>? progress, CancellationToken ct, bool storage)
    {
        if (Same(from, to)) return;
        if (Inside(to, from) || Inside(from, to))
            throw new StorageMoveException(NamText.Get("Settings · Location of saved files / Folder inside the current one"));
        if (InNamsMod(to))
            throw new StorageMoveException(NamText.Get("Settings · Location of saved files / Folder in NAM's own mod"));
        if (!IsFree(to))
            throw new StorageMoveException(NamText.Get("Settings · Location of saved files / Folder not empty", ("folder", Path.GetFileName(Full(to)))));

        var files = FilesIn(from);
        long needed = files.Sum(f => new FileInfo(Path.Combine(from, f)).Length);
        var root = Path.GetPathRoot(Full(to));
        if (!string.IsNullOrEmpty(root) && FreeSpaceOf(root) is { } free && free < needed + 32_000_000)
        {
            var name = root.TrimEnd('\\');
            throw new StorageMoveException(NamText.Get("Settings · Location of saved files / Not enough space", ("drive", name), ("needed", Size(needed)), ("free", Size(free))));
        }

        var createdRoot = !Directory.Exists(to);
        var copied = new List<string>();
        try
        {
            Directory.CreateDirectory(to);
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i % 25 == 0) progress?.Report(NamText.Get("Settings · Location of saved files / Moving files", ("percent", i * 100 / Math.Max(1, files.Count))));
                var target = Path.Combine(to, files[i]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(from, files[i]), target, overwrite: true);
                copied.Add(target);
            }
            foreach (var file in files)
                if (new FileInfo(Path.Combine(from, file)).Length != new FileInfo(Path.Combine(to, file)).Length)
                    throw new IOException($"{file} wasn't copied completely.");
            if (storage) SetPointer(to);
        }
        catch (Exception ex) when (ex is not StorageMoveException)
        {
            Rollback(to, createdRoot, copied);
            if (ex is OperationCanceledException) throw;
            throw new StorageMoveException(NamText.Get("Settings · Location of saved files / Move failed", ("error", ex.Message)));
        }

        if (storage) Current = to;
        // The copy is checked: the old files go. One a program still has open stays, which is no problem.
        foreach (var file in files)
            try { File.Delete(Path.Combine(from, file)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex); }
        RemoveEmptyFolders(from);
    }

    private static void SetPointer(string folder)
    {
        if (Same(folder, DefaultFolder)) Registry.CurrentUser.DeleteSubKeyTree(RegistryKey, throwOnMissingSubKey: false);
        else
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
            key.SetValue(RegistryValue, Full(folder));
        }
        if (File.Exists(OldPointerFile)) File.Delete(OldPointerFile);
    }

    private static void Rollback(string to, bool createdRoot, List<string> copied)
    {
        try
        {
            if (createdRoot && Directory.Exists(to)) { Directory.Delete(to, true); return; }
            foreach (var file in copied) File.Delete(file);
            RemoveEmptyFolders(to, keepRoot: true); // the folder you picked stays, as it was
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex); }
    }

    private static void RemoveEmptyFolders(string folder, bool keepRoot = false)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var dir in Directory.GetDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            if (!keepRoot && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Core.Logging.NamLog.Failed(ex); }
    }

    /// <summary>How much space the saved files take.</summary>
    public static long SizeOf(string folder) => FilesIn(folder).Sum(f => new FileInfo(Path.Combine(folder, f)).Length);

    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{Math.Max(1, bytes / (1L << 20))} MB";
}
