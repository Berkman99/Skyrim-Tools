using System.Collections.Concurrent;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.Core.Mugshots;

public interface IMugshotGenerator
{
    string Name { get; }

    /// <summary>Renders the look to a PNG. Returns false if it couldn't.</summary>
    Task<bool> GenerateAsync(NpcLook look, string outputPng, CancellationToken ct);
}

/// <summary>Why a face without a picture wasn't rendered.</summary>
public enum NotRendered
{
    /// <summary>Nothing went wrong: the renderer is off, or there's no face to render.</summary>
    No,
    InternalRendererCantStart,
    PortraitCreatorMissing,
    ThisFaceFailed,
}

/// <summary>The "FF" tag on a face's mugshot, over the tag FaceFinder draws into some of its own.</summary>
public enum FaceFinderTag
{
    /// <summary>No tag: FaceFinder is off or doesn't have the face, or your own mugshot shows.</summary>
    None,
    /// <summary>FaceFinder's mugshot shows, and there's nothing to render instead (the mod isn't installed): only a label, not a switch.</summary>
    Label,
    /// <summary>FaceFinder's mugshot shows.</summary>
    On,
    /// <summary>FaceFinder has one, but you turned its mugshots off for this mod: the renderer's shows.</summary>
    Off,
}

/// <summary>
/// Finds a picture for a look, in this order: your own mugshot folder, FaceFinder (unless its "FF" tag is off for the mod),
/// then generated.
/// Folder layout (same as NPC Plugin Chooser 2 / EasyNPC): &lt;Root&gt;\&lt;Mod name&gt;\&lt;Plugin.esp&gt;\&lt;FormID&gt;.png
/// </summary>
public sealed class MugshotService
{
    /// <summary>Shown for an NPC whose original look has no known source (nothing has a face for it).</summary>
    public const string OriginalLookName = "Original look";
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];
    private (string Root, string[] Folders)? _folders;

    private readonly AppSettings _settings;

    /// <summary>Set each time the mods are read: a render that failed can work with them as they are now, so it's tried again.</summary>
    public IMugshotGenerator? Generator { get => _generator; set { _generator = value; _failedRenders.Clear(); } }
    private IMugshotGenerator? _generator;

    public MugshotService(AppSettings settings)
    {
        _settings = settings;
        // Pictures from before each renderer had its own folder (and the old framing) are dropped once.
        try
        {
            var old = Path.Combine(AppSettings.CacheFolder, "Generated");
            if (Directory.Exists(old)) Directory.Delete(old, true);
            // The list older versions kept of renders that failed, which were then never tried again.
            foreach (var kind in Enum.GetNames<MugshotGeneratorKind>())
                if (Path.Combine(AppSettings.CacheFolder, "Generated pictures", kind, "failed.txt") is var failed && File.Exists(failed)) File.Delete(failed);
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); }
    }

    /// <summary>Each renderer keeps its own pictures, so switching renderer never shows the other one's.</summary>
    private string GeneratedFolder => Path.Combine(AppSettings.CacheFolder, "Generated pictures", _settings.Generator.ToString());

    /// <summary>FaceFinder's whole list, once it's loaded or downloaded (pictures then need no per-NPC lookups).</summary>
    public FaceFinderCatalog? Catalog { get; set; }

    /// <summary>
    /// The mods you turned FaceFinder's mugshots off for ("FF" tag), of the NAM profile in use. Replaced as a whole when one
    /// changes, never added to: mugshots are looked up in the background meanwhile.
    /// </summary>
    public IReadOnlySet<string> WithoutFaceFinder { get; set; } = new HashSet<string>();

    /// <summary>How many pictures the current renderer has made so far.</summary>
    public int GeneratedCount =>
        Directory.Exists(GeneratedFolder) ? Directory.EnumerateFiles(GeneratedFolder, "*.png", SearchOption.AllDirectories).Count() : 0;

    /// <summary>
    /// Deletes the pictures the current renderer made, so they're made again. Your mugshots folder and FaceFinder
    /// pictures are never touched.
    /// </summary>
    public void ClearGenerated()
    {
        _failedRenders.Clear(); // they're tried again too
        if (!Directory.Exists(GeneratedFolder)) return;
        // A picture still being made can add or hold a file while this runs, so files are deleted one by one and
        // anything in use or already gone is skipped instead of stopping everything.
        foreach (var file in Directory.EnumerateFiles(GeneratedFolder, "*", SearchOption.AllDirectories).ToList())
        {
            try { File.Delete(file); }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
        }
        try { Directory.Delete(GeneratedFolder, true); }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
    }

    // Renders that produced no picture, so they aren't tried each time their tile shows. Never kept for the next launch: a
    // new version of NAM or a change to the mods can make them work.
    private readonly ConcurrentDictionary<string, bool> _failedRenders = new(StringComparer.OrdinalIgnoreCase);

    private static string FailKey(string modName, FormKey npc) => $"{modName}|{npc}";

    private string FolderNameFor(string modName) => _settings.MugshotFolderLinks.GetValueOrDefault(modName) ?? modName;

    private static string RelativeImageBase(string folder, FormKey npc) =>
        Path.Combine(folder, npc.ModKey.FileName.String, npc.ID.ToString("X8"));

    /// <summary>The folder a mod's mugshots are in (its own name unless linked to another folder).</summary>
    public string MugshotFolderOf(string modName) => FolderNameFor(modName);

    /// <summary>Every folder in your mugshot folder that has a picture of this NPC, with that picture.</summary>
    public List<(string Folder, string Picture)> FindAllMugshots(FormKey npc)
    {
        var result = new List<(string, string)>();
        var root = _settings.EffectiveMugshotsFolder;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return result;
        if (_folders?.Root != root)
        {
            try { _folders = (root, Directory.GetDirectories(root).Select(Path.GetFileName).OfType<string>().Order().ToArray()); }
            catch (Exception failure) { Core.Logging.NamLog.Failed(failure); return result; }
        }
        foreach (var folder in _folders.Value.Folders)
            if (FindImage(Path.Combine(root, RelativeImageBase(folder, npc))) is { } picture)
                result.Add((folder, picture));
        return result;
    }

    /// <summary>Your mugshots folder only.</summary>
    private string? FindMugshot(string modName, FormKey npc)
    {
        var root = _settings.EffectiveMugshotsFolder;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        if (FindImage(Path.Combine(root, RelativeImageBase(FolderNameFor(modName), npc))) is { } picture) return picture;
        // Skyrim Special Edition's looks: NPC Plugin Chooser 2 keeps them in "Skyrim" and "Creation Club".
        if (modName != OriginalSources.BaseGameName) return null;
        foreach (var folder in OriginalSources.OlderBaseGameFolders)
            if (FindImage(Path.Combine(root, RelativeImageBase(folder, npc))) is { } older) return older;
        return null;
    }

    private string? FindGenerated(string modName, FormKey npc) =>
        _settings.Generator == MugshotGeneratorKind.Off ? null : FindImage(Path.Combine(GeneratedFolder, RelativeImageBase(Safe(modName), npc)));

    /// <summary>Only looks at files already on disk: your mugshots folder, then pictures rendered before.</summary>
    public string? FindExisting(string modName, FormKey npc) =>
        modName == OriginalLookName ? null : FindMugshot(modName, npc) ?? FindGenerated(modName, npc);

    /// <summary>
    /// The look has a picture already, or never gets rendered: a mugshot, a FaceFinder face, one rendered before,
    /// or a render that failed since the mods were read. Quick.
    /// </summary>
    public bool HasPicture(string modName, NpcLook? look, FormKey npc) =>
        modName == OriginalLookName || FindMugshot(modName, npc) != null ||
        (_settings.UseFaceFinder && FindFaceFinderFace(modName, look, npc) != null) ||
        FindGenerated(modName, npc) != null || _failedRenders.ContainsKey(FailKey(modName, npc));

    /// <summary>
    /// A FaceFinder picture not saved yet is its web address: the tile that shows it downloads and saves it
    /// (<see cref="SaveWebPictureAsync"/>), like NPC Plugin Chooser 2 does.
    /// </summary>
    public static bool IsWebPicture(string picture) =>
        picture.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || picture.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where FaceFinder pictures are saved: Mugshot Cache\FaceFinder\&lt;mod&gt;\&lt;plugin&gt;\&lt;FormID&gt;.webp.</summary>
    public static string FaceFinderPictureFolder => Path.GetDirectoryName(FaceFinderCatalog.FilePath)!;

    private static string PictureFolderOf(FaceFinderFace face) => SafeFolder(face.ModName) + (face.SharesName ? $" ({face.ModId})" : "");

    /// <summary>The saved picture's path for a FaceFinder face (whether it's saved yet or not).</summary>
    public static string? FaceFinderPicturePath(FaceFinderFace face)
    {
        if (face.NpcKey is not { } key) return null;
        var colon = key.IndexOf(':');
        var ext = Path.GetExtension(Uri.TryCreate(face.ImageUrl, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "");
        if (!ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) ext = ".webp";
        return Path.Combine(FaceFinderPictureFolder, PictureFolderOf(face), SafeFolder(key[(colon + 1)..]), "00" + key[..colon]) + ext;
    }

    /// <summary>A file or folder name Windows accepts: no invalid characters, and no trailing spaces or dots.</summary>
    public static string SafeFolder(string name)
    {
        var safe = Safe(name).Trim().TrimEnd('.');
        return safe.Length == 0 ? "_" : safe;
    }

    // Web addresses handed out by GetAsync/GetOnline, so the tile's download knows where to save the picture.
    private readonly ConcurrentDictionary<string, FaceFinderFace> _webFaces = new();

    private string? FaceFinderPicture(FaceFinderFace face)
    {
        if (FaceFinderPicturePath(face) is { } saved && File.Exists(saved)) return saved;
        _webFaces[face.ImageUrl] = face;
        return face.ImageUrl;
    }

    /// <summary>
    /// A picture already on disk, found without waiting: your mugshot, a saved FaceFinder picture, or one rendered
    /// before (in that order). Null when it still has to be downloaded or rendered.
    /// </summary>
    public string? FindSaved(string modName, NpcLook? look, FormKey npc)
    {
        if (modName == OriginalLookName) return null;
        if (FindMugshot(modName, npc) is { } mugshot) return mugshot;
        if (_settings.UseFaceFinder && FindFaceFinderFace(modName, look, npc) is { } face)
            return FaceFinderPicturePath(face) is { } saved && File.Exists(saved) ? saved : null;
        return FindGenerated(modName, npc);
    }

    /// <summary>A face from a mod you don't have: its mugshot or saved FaceFinder picture, if either is on disk.</summary>
    public string? FindSavedOnline(FaceFinderFace face, FormKey npc) =>
        FindMugshot(face.ModName, npc) ??
        (_settings.UseFaceFinder && FaceFinderPicturePath(face) is { } saved && File.Exists(saved) ? saved : null);

    /// <summary>
    /// The picture for a look, in this order: your mugshots folder, FaceFinder (a saved picture, or the web address
    /// of one not saved yet), a picture rendered before, or a new render. A look FaceFinder has a face for is never
    /// rendered, and a render that failed isn't tried again until the mods are read again. With <paramref name="render"/>
    /// off (e.g. while FaceFinder's list is still loading), nothing new is rendered.
    /// </summary>
    public async Task<string?> GetAsync(string modName, NpcLook? look, FormKey npc, CancellationToken ct, bool render = true)
    {
        if (modName == OriginalLookName) return null;
        if (FindMugshot(modName, npc) is { } mugshot) return mugshot;
        if (_settings.UseFaceFinder && FindFaceFinderFace(modName, look, npc) is { } face) return FaceFinderPicture(face);
        if (FindGenerated(modName, npc) is { } generated) return generated;

        if (render && look != null && Generator != null && _settings.Generator != MugshotGeneratorKind.Off && !_failedRenders.ContainsKey(FailKey(modName, npc)))
        {
            var output = Path.Combine(GeneratedFolder, RelativeImageBase(Safe(modName), npc)) + ".png";
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            try
            {
                if (await Generator.GenerateAsync(look, output, ct) && File.Exists(output)) return output;
                Logging.NamLog.Repeated("Mugshot maker made no picture", $"{Generator.Name} made no picture for {npc} ({modName}).");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logging.NamLog.Repeated("Mugshot maker failed", $"{Generator.Name} failed for {npc} ({modName}): {ex}"); }
            _failedRenders[FailKey(modName, npc)] = true;
        }
        return null;
    }

    /// <summary>What's wrong with the renderer you chose (<see cref="NotRendered.No"/>: it runs, or it's off).</summary>
    public NotRendered RendererProblem => Generator != null ? NotRendered.No : _settings.Generator switch
    {
        MugshotGeneratorKind.InternalRenderer => NotRendered.InternalRendererCantStart,
        MugshotGeneratorKind.PortraitCreator => NotRendered.PortraitCreatorMissing,
        _ => NotRendered.No,
    };

    /// <summary>Why a look <see cref="GetAsync"/> found no picture for wasn't rendered.</summary>
    public NotRendered WhyNotRendered(string modName, NpcLook? look, FormKey npc)
    {
        if (look == null || modName == OriginalLookName || _settings.Generator == MugshotGeneratorKind.Off) return NotRendered.No;
        if (RendererProblem is var problem and not NotRendered.No) return problem;
        return _failedRenders.ContainsKey(FailKey(modName, npc)) ? NotRendered.ThisFaceFailed : NotRendered.No;
    }

    /// <summary>The picture of a face from a mod you don't have: your mugshots folder first, else FaceFinder's address.</summary>
    public string? GetOnline(FaceFinderFace face, FormKey npc) =>
        FindMugshot(face.ModName, npc) ?? (_settings.UseFaceFinder ? FaceFinderPicture(face) : null);

    /// <summary>
    /// The "FF" tag for a face. <paramref name="saved"/>: what <see cref="FindSaved"/> found for it, which is
    /// your own mugshot when it's in neither FaceFinder's nor the renderer's folder (so nothing is looked up twice).
    /// <paramref name="online"/>: it's FaceFinder's face of a mod you don't have.
    /// </summary>
    public FaceFinderTag TagOf(string modName, NpcLook? look, FormKey npc, string? saved, bool online = false)
    {
        if (!_settings.UseFaceFinder || modName == OriginalLookName || !online && FaceInFaceFinder(modName, look, npc) == null) return FaceFinderTag.None;
        static bool IsIn(string file, string folder) => file.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (saved != null && !IsIn(saved, FaceFinderPictureFolder) && !IsIn(saved, GeneratedFolder)) return FaceFinderTag.None;
        return online || look == null ? FaceFinderTag.Label : IsTurnedOff(modName, look) ? FaceFinderTag.Off : FaceFinderTag.On;
    }

    /// <summary>You turned FaceFinder's mugshots off for the mod. Not for a face with nothing to render: it would have no mugshot at all.</summary>
    private bool IsTurnedOff(string modName, NpcLook? look) => look != null && WithoutFaceFinder.Contains(modName);

    /// <summary>The FaceFinder face a mod's look shows: none for a mod you turned its mugshots off for.</summary>
    private FaceFinderFace? FindFaceFinderFace(string modName, NpcLook? look, FormKey npc) =>
        IsTurnedOff(modName, look) ? null : FaceInFaceFinder(modName, look, npc);

    /// <summary>The face FaceFinder's list has for this look: the mod found by its Nexus id first, then by name.</summary>
    private FaceFinderFace? FaceInFaceFinder(string modName, NpcLook? look, FormKey npc)
    {
        var catalog = Catalog;
        if (catalog == null) return null;
        var faces = catalog.FacesFor(npc);
        if (faces.Count == 0) return null;
        // The game's own look: FaceFinder's "Skyrim Special Edition" (or its Children / Creation Club lists).
        if (modName == OriginalSources.BaseGameName)
            return faces.Where(f => catalog.Mod(f.ModId) is { } m && FaceFinderCatalog.IsBaseGame(m))
                .OrderBy(f => f.ModName.Equals(OriginalSources.BaseGameName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault();
        if (look?.Source.Mod.NexusId is { } nexus && faces.FirstOrDefault(f => catalog.Mod(f.ModId)?.NexusId == nexus) is { } byId)
            return byId;
        // Otherwise only the exact same name, and only when the Nexus ids don't say they're different mods. A name
        // that merely contains another (Tragedian's "...Interesting NPCs - 3DNPC Followers Reimagined" contains
        // "Interesting NPCs (3DNPC)") is a different mod, so its picture would be the wrong face.
        var wanted = new[] { modName, FolderNameFor(modName) }.Select(Normalize).ToHashSet();
        var ownNexus = look?.Source.Mod.NexusId;
        return faces.FirstOrDefault(f => wanted.Contains(Normalize(f.ModName)) &&
            (ownNexus == null || catalog.Mod(f.ModId)?.NexusId is not { } theirs || theirs == ownNexus));
    }

    /// <summary>Downloads a FaceFinder picture and saves it, so it's there straight away next time. Returns the file.</summary>
    public async Task<string?> SaveWebPictureAsync(string url, CancellationToken ct)
    {
        if (!_webFaces.TryGetValue(url, out var face) || FaceFinderPicturePath(face) is not { } path) return null;
        return await SaveFaceFinderPictureAsync(face, path, ct) ? path : null;
    }

    /// <summary>Downloads one FaceFinder picture to its saved place (also used by "Download all FaceFinder pictures").</summary>
    public static async Task<bool> SaveFaceFinderPictureAsync(FaceFinderFace face, string path, CancellationToken ct)
    {
        if (File.Exists(path)) return true;
        var bytes = await FaceFinderClient.GetImageAsync(face.ImageUrl, ct);
        if (bytes == null) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".part";
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return File.Exists(path); }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); return false; }
    }

    /// <summary>How many FaceFinder pictures are saved, and their size.</summary>
    public static (int Files, long Bytes) SavedFaceFinderPictures()
    {
        int files = 0; long bytes = 0;
        foreach (var dir in SavedFaceFinderFolders())
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                files++;
                try { bytes += new FileInfo(file).Length; } catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
            }
        return (files, bytes);
    }

    /// <summary>Deletes the saved pictures of these faces (FaceFinder changed them), so they're downloaded again.</summary>
    public static int DeleteSavedPictures(IEnumerable<FaceFinderFace> faces)
    {
        int deleted = 0;
        foreach (var face in faces)
        {
            if (FaceFinderPicturePath(face) is not { } path || !File.Exists(path)) continue;
            try { File.Delete(path); deleted++; }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
        }
        return deleted;
    }

    /// <summary>Deletes every saved FaceFinder picture (FaceFinder's list of faces stays).</summary>
    public void DeleteSavedFaceFinderPictures()
    {
        foreach (var dir in SavedFaceFinderFolders())
        {
            try { Directory.Delete(dir, true); }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
        }
    }

    // The \\?\ form also reaches folders an older version named with a trailing space.
    private static IEnumerable<string> SavedFaceFinderFolders()
    {
        var root = FaceFinderPictureFolder;
        if (!Directory.Exists(root)) return [];
        try { return Directory.GetDirectories(@"\\?\" + Path.GetFullPath(root)); }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return []; }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); return []; }
    }

    /// <summary>
    /// Why the picture shown for a face isn't that face's (null: it is). Read back from where the picture is saved, not from
    /// how it was looked up: the NPC and the mod it was saved for, and whether the face changed since NAM rendered it.
    /// </summary>
    public string? WhyNotIts(string picture, string modName, NpcLook? look, FaceFinderFace? online, FormKey npc, string? alsoNamed = null)
    {
        string? Under(string? root)
        {
            if (string.IsNullOrWhiteSpace(root)) return null;
            var relative = Path.GetRelativePath(root, picture);
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative;
        }
        bool Same(string a, string b) => string.Equals(SafeFolder(a), SafeFolder(b), StringComparison.OrdinalIgnoreCase);
        var (own, web, made) = (Under(_settings.EffectiveMugshotsFolder), Under(FaceFinderPictureFolder), Under(GeneratedFolder));
        if ((own ?? web ?? made) is not { } inside) return $"it's in none of the folders this setup's mugshots come from: {picture}";
        var parts = inside.Split(Path.DirectorySeparatorChar);
        if (parts.Length != 3) return $"it isn't in a mod's and plugin's folder: {picture}";
        var (folder, plugin, id) = (parts[0], parts[1], Path.GetFileNameWithoutExtension(parts[2]));
        if (!Same(plugin, npc.ModKey.FileName.String) || !string.Equals(id, npc.ID.ToString("X8"), StringComparison.OrdinalIgnoreCase))
            return $"it was saved for another NPC, {id} of {plugin}: {picture}";
        if (own != null)
        {
            string[] names = [modName, FolderNameFor(modName), .. online == null ? Array.Empty<string>() : [online.ModName, FolderNameFor(online.ModName)],
                .. modName == OriginalSources.BaseGameName ? OriginalSources.OlderBaseGameFolders : []];
            return names.Any(n => Same(n, folder)) || alsoNamed != null && Normalize(alsoNamed) == Normalize(folder) ? null : $"it was saved for another mod, {folder}: {picture}";
        }
        if (web != null)
        {
            if (online == null && IsTurnedOff(modName, look)) return $"it's FaceFinder's, which is turned off for this mod: {picture}";
            var saved = Catalog?.FacesFor(npc).Where(f => Same(PictureFolderOf(f), folder)).ToList();
            if (saved == null) return null; // no list to compare with
            var nexus = look?.Source.Mod.NexusId;
            bool Its(FaceFinderFace f) => online != null ? f.ModId == online.ModId
                : modName == OriginalSources.BaseGameName ? Catalog!.Mod(f.ModId) is { } game && FaceFinderCatalog.IsBaseGame(game)
                : nexus != null && Catalog!.Mod(f.ModId)?.NexusId == nexus || new[] { modName, FolderNameFor(modName) }.Any(n => Normalize(n) == Normalize(f.ModName));
            return saved.Any(Its) ? null : $"it was saved for another mod, {folder}: {picture}";
        }
        if (!Same(folder, Safe(modName))) return $"it was rendered for another mod, {folder}: {picture}";
        if (look?.Faces.NifLoosePath is { } face && File.Exists(face) && File.Exists(picture) && File.GetLastWriteTimeUtc(face) is var changed && File.GetLastWriteTimeUtc(picture) is var rendered && changed > rendered)
            return $"it was rendered on {rendered.ToLocalTime():yyyy-MM-dd HH:mm}, and the face changed after that, on {changed.ToLocalTime():yyyy-MM-dd HH:mm}: {face}";
        return null;
    }

    private static string? FindImage(string pathWithoutExtension)
    {
        foreach (var ext in ImageExtensions)
        {
            var p = pathWithoutExtension + ext;
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>Writes to NAM.log so failed pictures can be diagnosed.</summary>
    public static void Log(string line) => Logging.NamLog.Write(line);

    private static string Normalize(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
