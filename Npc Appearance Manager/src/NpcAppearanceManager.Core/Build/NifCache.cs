using System.Text.Json;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// What Save read from each face mesh (its shapes, the files it names, its hair colour), remembered between Saves (in
/// memory and in a file next to the settings). A mesh is read again only when it changed: it's known by its path, size
/// and date (for one inside an archive, the archive's). Reading meshes is most of what a Save does, so a Save after a
/// few changed picks only reads those.
/// </summary>
internal static class NifCache
{
    public const string FileName = "Save cache.json";

    private sealed class Entry
    {
        public bool HasShapes { get; set; }
        public string[]? Shapes { get; set; }
        public string[]? Files { get; set; }
        public string[]? Morphs { get; set; }
        public bool HasTint { get; set; }
        public int? Tint { get; set; }
        public bool HasHeadSkin { get; set; }
        public string[]? HeadSkin { get; set; } // with wrinkle maps (before they stopped counting as skin): no longer read
        public bool HasSkinFiles { get; set; }
        public string[]? SkinFiles { get; set; }
        public Dictionary<string, bool>? Layouts { get; set; }
        public Dictionary<string, int>? ShapeTints { get; set; }
    }

    private static readonly object Lock = new();
    private static Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private static string? _loadedFrom;
    private static bool _changed;
    private static readonly Dictionary<string, string?> ArchiveStamps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many meshes were read this Save, and how many came from what's remembered.</summary>
    public static int Read, Reused;

    /// <summary>Loads what earlier Saves remembered (once), and starts counting for this Save.</summary>
    public static void Begin(string folder)
    {
        lock (Lock)
        {
            Read = Reused = 0;
            ArchiveStamps.Clear(); // an archive replaced since the last Save is noticed
            var path = Path.Combine(folder, FileName);
            if (_loadedFrom == path) return;
            _loadedFrom = path;
            try
            {
                if (File.Exists(path))
                    _entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) is { } loaded
                        ? new Dictionary<string, Entry>(loaded, StringComparer.OrdinalIgnoreCase)
                        : new(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception failure) { Core.Logging.NamLog.Failed(failure); _entries = new(StringComparer.OrdinalIgnoreCase); } // a broken file: everything is read again
        }
    }

    /// <summary>Writes what's remembered, when this Save read something new.</summary>
    public static void End()
    {
        lock (Lock)
        {
            if (!_changed || _loadedFrom == null) return;
            try
            {
                var temp = _loadedFrom + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_entries));
                File.Move(temp, _loadedFrom, overwrite: true);
                _changed = false;
            }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
        }
    }

    /// <summary>The mesh's shape names (null: it couldn't be read).</summary>
    public static HashSet<string>? Shapes(PicksWriter.Source nif) =>
        Get(nif, e => e.HasShapes, e => e.Shapes is { } s ? new HashSet<string>(s, StringComparer.OrdinalIgnoreCase) : null,
            (e, path) => { var s = FaceMeshParts.ShapeNames(path); e.Shapes = s?.ToArray(); e.HasShapes = true; });

    /// <summary>The files the mesh names (textures, physics settings).</summary>
    public static HashSet<string> Files(PicksWriter.Source nif) =>
        Get(nif, e => e.Files != null, e => new HashSet<string>(e.Files!, StringComparer.OrdinalIgnoreCase),
            (e, path) => e.Files = [.. NifTextures.Read(path)]) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The body shape files (.tri) a body mesh names, as BodySlide writes them in it.</summary>
    public static string[] Morphs(PicksWriter.Source nif) =>
        Get(nif, e => e.Morphs != null, e => e.Morphs, (_, _) => { }, (e, bytes) => e.Morphs = NifTextures.Morphs(bytes)) ?? [];

    /// <summary>The hair colour the mesh's hair is tinted with (null: none).</summary>
    public static System.Drawing.Color? HairTint(PicksWriter.Source nif) =>
        Get(nif, e => e.HasTint, e => e.Tint is { } argb ? System.Drawing.Color.FromArgb(argb) : (System.Drawing.Color?)null,
            (e, path) => { e.Tint = FaceMeshParts.HairTint(path)?.ToArgb(); e.HasTint = true; });

    /// <summary>The hair colour each hair-tinted shape is drawn with (shape -> colour; empty: none, or it can't be read).</summary>
    public static Dictionary<string, System.Drawing.Color> ShapeHairTints(PicksWriter.Source nif) =>
        Get(nif, e => e.ShapeTints != null, e => e.ShapeTints!.ToDictionary(t => t.Key, t => System.Drawing.Color.FromArgb(t.Value), StringComparer.OrdinalIgnoreCase),
            (e, path) => e.ShapeTints = FaceMeshParts.ShapeHairTints(path)?.ToDictionary(t => t.Key, t => t.Value.ToArgb(), StringComparer.OrdinalIgnoreCase) ?? [])
        ?? new Dictionary<string, System.Drawing.Color>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The skin files on the mesh's head (null: it has no head with a face tint, or can't be read).</summary>
    public static string[]? HeadSkin(PicksWriter.Source nif, Func<string, string[]?> read) =>
        Get(nif, e => e.HasSkinFiles, e => e.SkinFiles, (e, path) => { e.SkinFiles = read(path); e.HasSkinFiles = true; });

    /// <summary>Whether the mesh's head lays its skin out as the game head <paramref name="gameHead"/> does.</summary>
    public static bool Layout(PicksWriter.Source nif, PicksWriter.Source gameHead, string rule, Func<string, bool> read)
    {
        // Answers are kept under the rule that gave them: a changed comparison works each one out again.
        var game = KeyOf(gameHead) is { } head ? head + "|" + rule : null;
        if (game == null) return false;
        return Get(nif, e => e.Layouts?.ContainsKey(game) == true, e => e.Layouts![game],
            (e, path) => (e.Layouts ??= new(StringComparer.OrdinalIgnoreCase))[game] = read(path));
    }

    /// <summary>A name for the mesh as it is now, the same every Save until it changes (null: no such file).</summary>
    public static string? Stamp(PicksWriter.Source nif) => KeyOf(nif);

    private static T? Get<T>(PicksWriter.Source nif, Func<Entry, bool> has, Func<Entry, T?> value, Action<Entry, string> read,
        Action<Entry, byte[]>? readBytes = null)
    {
        var key = KeyOf(nif);
        lock (Lock)
        {
            if (key != null && _entries.TryGetValue(key, out var known) && has(known))
            {
                Reused++;
                return value(known);
            }
        }
        var entry = new Entry();
        bool ok;
        if (readBytes == null) ok = nif.Read(path => { read(entry, path); return true; });
        else if (nif.Bytes() is { } bytes) { readBytes(entry, bytes); ok = true; }
        else ok = false;
        if (!ok) return default; // the file isn't there: nothing to remember
        lock (Lock)
        {
            Read++;
            if (key != null)
            {
                if (_entries.TryGetValue(key, out var known))
                {
                    // Another read of the same mesh: keep what's known and add this.
                    if (entry.HasShapes) { known.Shapes = entry.Shapes; known.HasShapes = true; }
                    if (entry.Files != null) known.Files = entry.Files;
                    if (entry.Morphs != null) known.Morphs = entry.Morphs;
                    if (entry.HasTint) { known.Tint = entry.Tint; known.HasTint = true; }
                    if (entry.HasSkinFiles) { known.SkinFiles = entry.SkinFiles; known.HasSkinFiles = true; }
                    if (entry.ShapeTints != null) known.ShapeTints = entry.ShapeTints;
                    if (entry.Layouts != null)
                        foreach (var (head, same) in entry.Layouts) (known.Layouts ??= new(StringComparer.OrdinalIgnoreCase))[head] = same;
                    entry = known;
                }
                else _entries[key] = entry;
                _changed = true;
            }
        }
        return value(entry);
    }

    /// <summary>"path|size|date" for a loose mesh, "archive|size|date|entry" for one inside an archive (null: no such file).</summary>
    private static string? KeyOf(PicksWriter.Source nif)
    {
        try
        {
            if (nif.Loose != null)
            {
                var info = new FileInfo(nif.Loose);
                return info.Exists ? $"{nif.Loose}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : null;
            }
            string? stamp;
            lock (Lock)
            {
                if (!ArchiveStamps.TryGetValue(nif.Archive!, out stamp))
                {
                    var info = new FileInfo(nif.Archive!);
                    ArchiveStamps[nif.Archive!] = stamp = info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks}" : null;
                }
            }
            return stamp == null ? null : $"{nif.Archive}|{stamp}|{nif.Entry}";
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return null; }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); return null; }
    }
}
