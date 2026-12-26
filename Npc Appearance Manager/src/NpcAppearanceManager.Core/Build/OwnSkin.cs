using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using nifly;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// "Use own skin": a face mesh with the game's normal head skin of the NPC's race and sex in it (the files your character's
/// face uses, so your skin mods show), as player-skin patches for NPC overhauls do. Only the head's skin changes: its
/// shape, the face tint (makeup, skin colour) and every other part of the face stay.
/// </summary>
public static class OwnSkin
{
    /// <summary>The folder in NAM's saved-files folder the changed face meshes go in (one folder per Save inside it).</summary>
    public const string FolderName = "Own skin faces";

    /// <summary>The game's keyword on Khajiit and Argonian races: their heads keep their own skin.</summary>
    private static readonly FormKey IsBeastRace = FormKey.Factory("0D61D1:Skyrim.esm");

    /// <summary>The shader of a face mesh's head (the one its face tint is laid on).</summary>
    private const uint FaceTintShader = 4;


    public static bool IsBeast(IRaceGetter race) => race.Keywords?.Any(k => k.FormKey == IsBeastRace) == true;

    /// <summary>
    /// Whether NPCs of the race keep their face mod's skin: Khajiit and Argonians, and kids. Your character's skin is never
    /// a kid's: they'd only get the game's kid skin in place of their face mod's.
    /// </summary>
    public static bool KeepsItsSkin(IRaceGetter race) => IsBeast(race) || race.Flags.HasFlag(Race.Flag.Child);

    /// <summary>
    /// What the game itself gives heads of the race and sex, never what a mod made of the race (it can give
    /// the race a head and skin of its own): your skin mods are made for the game's.
    /// </summary>
    private static IHeadDataGetter? GameHeadData(IRaceGetter race, bool female, RecordView records) =>
        records.OfGame<IRaceGetter>(race.FormKey) is not { } its ? null : female ? its.HeadData?.Female : its.HeadData?.Male;

    /// <summary>The race's normal head for the sex, or null when it has none.</summary>
    private static IHeadPartGetter? GameHeadPart(IRaceGetter race, bool female, RecordView records) =>
        GameHeadData(race, female, records)?.HeadParts.Select(p => records.OfGame<IHeadPartGetter>(p.Head.FormKey)).FirstOrDefault(p => p?.Type == HeadPart.TypeEnum.Face);

    /// <summary>The mesh of the race's normal head for the sex ("meshes\..."), or null when it has none.</summary>
    internal static string? GameHeadMesh(IRaceGetter race, bool female, RecordView records) =>
        GameHeadPart(race, female, records)?.Model?.File.GivenPath is { Length: > 0 } model
            ? (model.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase) ? model : @"meshes\" + model) : null;

    /// <summary>
    /// Whether the face mesh's head lays its skin out as <paramref name="gameHead"/> (the game's head) does: each point of
    /// the head takes its skin from about the same place in the picture as the game head's nearest point. Skin made for
    /// the game's head fits only such a head; one a face mod brings of its own (like Camilla Valerius DF Edit's) can lay
    /// it out quite differently. False when either can't be read.
    /// </summary>
    internal static bool SameSkinLayout(PicksWriter.Source nif, PicksWriter.Source gameHead) =>
        NifCache.Layout(nif, gameHead, LayoutRule, path => SameSkinLayout(HeadPoints(path), GameHead(gameHead)));

    /// <summary>Names the layout comparison, so answers remembered from an older one aren't used.</summary>
    private const string LayoutRule = "placed heads, 0.065";

    internal static bool SameSkinLayout(List<(float X, float Y, float Z, float U, float V)>? face, Grid? game)
    {
        if (game == null || face == null || face.Count == 0) return false;
        double off = 0;
        foreach (var (x, y, z, u, v) in face)
        {
            var nearest = game.Nearest(x, y, z);
            off += Math.Sqrt((nearest.U - u) * (nearest.U - u) + (nearest.V - v) * (nearest.V - v));
        }
        // Measured on 770 face meshes, placed where the game draws them: heads laid out as the game's (the game's own,
        // High Poly Head's) are off by 0.017 to 0.042 on average, COTR's heads by 0.087 and more. The limit is between.
        return off / face.Count < 0.065;
    }

    /// <summary>The game's heads, read once (a few, shared by every NPC of their race and sex).</summary>
    private static readonly Dictionary<PicksWriter.Source, Grid?> GameHeads = [];

    private static Grid? GameHead(PicksWriter.Source gameHead)
    {
        lock (GameHeads)
        {
            if (!GameHeads.TryGetValue(gameHead, out var grid))
                GameHeads[gameHead] = grid = gameHead.Read(HeadPoints) is { Count: > 0 } points ? new Grid(points) : null;
            return grid;
        }
    }

    /// <summary>A head's points sorted into small boxes, so the one nearest any place is found by looking in a few boxes.</summary>
    internal sealed class Grid
    {
        private readonly Dictionary<(int, int, int), List<(float X, float Y, float Z, float U, float V)>> _cells = [];
        private readonly float _size, _minX, _minY, _minZ;
        private readonly List<(float X, float Y, float Z, float U, float V)> _points;

        public Grid(List<(float X, float Y, float Z, float U, float V)> points)
        {
            _minX = points.Min(p => p.X); _minY = points.Min(p => p.Y); _minZ = points.Min(p => p.Z);
            var span = Math.Max(points.Max(p => p.X) - _minX, Math.Max(points.Max(p => p.Y) - _minY, points.Max(p => p.Z) - _minZ));
            _size = Math.Max(span / 32f, 1e-4f);
            _points = points;
            foreach (var p in points)
            {
                var cell = Cell(p.X, p.Y, p.Z);
                if (!_cells.TryGetValue(cell, out var list)) _cells[cell] = list = [];
                list.Add(p);
            }
        }

        private (int, int, int) Cell(float x, float y, float z) =>
            ((int)MathF.Floor((x - _minX) / _size), (int)MathF.Floor((y - _minY) / _size), (int)MathF.Floor((z - _minZ) / _size));

        /// <summary>The point nearest (x, y, z): the boxes around it, ring by ring, until no nearer one can be further out.</summary>
        public (float X, float Y, float Z, float U, float V) Nearest(float x, float y, float z)
        {
            var (cx, cy, cz) = Cell(x, y, z);
            var best = default((float X, float Y, float Z, float U, float V));
            var bestDistance = double.MaxValue;
            for (var ring = 0; ring <= 2; ring++)
            {
                for (var i = -ring; i <= ring; i++)
                for (var j = -ring; j <= ring; j++)
                for (var k = -ring; k <= ring; k++)
                {
                    if (Math.Max(Math.Abs(i), Math.Max(Math.Abs(j), Math.Abs(k))) != ring) continue;
                    if (!_cells.TryGetValue((cx + i, cy + j, cz + k), out var list)) continue;
                    foreach (var g in list)
                    {
                        double d = (g.X - x) * (g.X - x) + (g.Y - y) * (g.Y - y) + (g.Z - z) * (g.Z - z);
                        if (d < bestDistance) { bestDistance = d; best = g; }
                    }
                }
                // Anything in a further ring is at least `ring` boxes away.
                if (bestDistance < double.MaxValue && Math.Sqrt(bestDistance) <= ring * _size) return best;
            }
            // Far from the head (a face of another shape): every point is looked at.
            return _points.MinBy(g => (g.X - x) * (g.X - x) + (g.Y - y) * (g.Y - y) + (g.Z - z) * (g.Z - z));
        }
    }

    /// <summary>
    /// Each point of a mesh's head: where the game draws it, and where in its skin picture it takes its colour from. Where
    /// it's drawn takes the head's own placing in its file: the game's head is kept low and moved up to the neck, while a
    /// head with more points (High Poly Head's, COTR's) is kept in place, so without it no two such heads line up.
    /// </summary>
    private static List<(float X, float Y, float Z, float U, float V)>? HeadPoints(string path)
    {
        using var file = new NifFile();
        if (file.Load(path) != 0) return null;
        foreach (var shape in file.GetShapes())
        {
            if (file.GetShader(shape)?.GetShaderType() != FaceTintShader) continue;
            using var place = shape.GetTransformToParent();
            var verts = file.GetVertsForShape(shape);
            var uvs = file.GetUvsForShape(shape);
            return Enumerable.Range(0, Math.Min(verts.Count, uvs.Count))
                .Select(i =>
                {
                    using var at = place.ApplyTransform(verts[i]);
                    return (at.x, at.y, at.z, uvs[i].u, uvs[i].v);
                }).ToList();
        }
        return null;
    }

    /// <summary>
    /// The race's normal head skin for the sex: its default face texture, else its normal head's own (Breton men have
    /// no default one), or null when it has neither.
    /// </summary>
    internal static ITextureSetGetter? HeadSkin(IRaceGetter race, bool female, RecordView records) =>
        new[] { GameHeadData(race, female, records)?.DefaultFaceTexture.FormKey, GameHeadPart(race, female, records)?.TextureSet.FormKey }
            .Select(k => k is { IsNull: false } key && records.TryResolve<ITextureSetGetter>(key, out var set) ? set : null).FirstOrDefault(s => s != null);

    /// <summary>
    /// The slots of a face mesh's head that hold its skin: colour, normal, subsurface and specular. Not the face tint's,
    /// and not the wrinkle map's (an older NPC's wrinkles are the face's, not its skin: they stay).
    /// </summary>
    private static readonly uint[] SkinSlots = [0, 1, 2, 7];

    /// <summary>
    /// Whether every skin file on the face mesh's head is one the game itself has (<paramref name="gameHas"/>): such a face
    /// already uses the normal skin, so "Use own skin" leaves it as it is. A mesh that can't be read counts as not.
    /// </summary>
    internal static bool HasGameSkin(PicksWriter.Source nif, Func<string, bool> gameHas) =>
        NifCache.HeadSkin(nif, HeadSkinFiles) is { } skin && skin.All(gameHas);

    /// <summary>The skin files a face is drawn with: those on its mesh's head, and those of these face textures.</summary>
    internal static IEnumerable<string> SkinFiles(PicksWriter.Source nif, params ITextureSetGetter?[] sets) =>
        (NifCache.HeadSkin(nif, HeadSkinFiles) ?? []).Concat(sets.SelectMany(s => s == null ? [] : new[]
            {
                s.Diffuse, s.NormalOrGloss, s.EnvironmentMaskOrSubsurfaceTint, s.GlowOrDetailMap, s.Height, s.Environment, s.Multilayer, s.BacklightMaskOrSpecular,
            }).Select(t => Texture(t?.GivenPath)).Where(t => t.Length > 0));

    /// <summary>The skin files on a mesh's heads (null: none has a face tint, or it can't be read).</summary>
    private static string[]? HeadSkinFiles(string path)
    {
        using var file = new NifFile();
        if (file.Load(path) != 0) return null;
        var heads = 0;
        var textures = new List<string>();
        foreach (var shape in file.GetShapes())
        {
            if (file.GetShader(shape)?.GetShaderType() != FaceTintShader) continue;
            heads++;
            foreach (var slot in SkinSlots)
                if (Texture(file.GetTexturePathByIndex(shape, slot)) is { Length: > 0 } texture) textures.Add(texture);
        }
        return heads > 0 ? [.. textures] : null;
    }

    /// <summary>
    /// <paramref name="nif"/> with <paramref name="skin"/> on its head, in <paramref name="folder"/>: written once, and kept
    /// for every later Save until the mesh or the skin changes. Only the head's skin files of the face mod's own change: one
    /// the game has (<paramref name="gameHas"/>) is already the one your skin mods give, and stays (a face mod may use
    /// another race's file of the game's, as one your skin mods match the body with). Returns the file, or null when the
    /// mesh can't be read or has no head with a face tint. <paramref name="used"/> gets its name.
    /// </summary>
    internal static PicksWriter.Source? Make(PicksWriter.Source nif, ITextureSetGetter skin, Func<string, bool> gameHas, string folder, ISet<string> used)
    {
        // A texture set and a mesh's head number their slots differently.
        var slots = new (uint Slot, string Path)[]
        {
            (0, Texture(skin.Diffuse?.GivenPath)),
            (1, Texture(skin.NormalOrGloss?.GivenPath)),
            (2, Texture(skin.GlowOrDetailMap?.GivenPath)), // subsurface
            (7, Texture(skin.BacklightMaskOrSpecular?.GivenPath)),
        };
        var stamp = NifCache.Stamp(nif);
        var name = (stamp == null ? Guid.NewGuid().ToString("N")
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                "own files only, wrinkles kept|" + stamp + "|" + string.Join("|", slots.Select(s => s.Path)))))[..32]) + ".nif";
        var outPath = Path.Combine(folder, name);
        lock (used) used.Add(name);
        if (stamp != null && File.Exists(outPath)) return new PicksWriter.Source(outPath, null, nif.Entry);
        var written = nif.Read(path =>
        {
            using var file = new NifFile();
            if (file.Load(path) != 0) return false;
            var heads = 0;
            foreach (var shape in file.GetShapes())
            {
                if (file.GetShader(shape)?.GetShaderType() != FaceTintShader) continue;
                foreach (var (slot, texture) in slots)
                    if (Texture(file.GetTexturePathByIndex(shape, slot)) is var current && (current.Length == 0 || !gameHas(current)))
                        file.SetTextureSlot(shape, texture, slot);
                heads++;
            }
            if (heads == 0) return false;
            Directory.CreateDirectory(folder);
            var temp = outPath + ".tmp"; // never half a file under its name
            if (file.Save(temp) != 0) return false;
            File.Move(temp, outPath, overwrite: true);
            return true;
        });
        return written ? new PicksWriter.Source(outPath, null, nif.Entry) : null;
    }

    /// <summary>The slot a face mesh's head names its face tint in.</summary>
    private const uint FaceTintSlot = 6;

    /// <summary>
    /// A face mesh made for another NPC (a face you picked from one NPC for another) names that NPC's face tint, and the
    /// game draws the tint the mesh names. That path is the other NPC's, so its tint in game is whatever that NPC gets
    /// (another face mod's, say), not the face mod's this NPC was picked from: a face colour that doesn't match the skin
    /// (a neck seam). Returns <paramref name="nif"/> with its head naming <paramref name="tint"/> (the NPC's own tint,
    /// which NAM serves from the face mod) in <paramref name="folder"/>, written once and kept until the mesh changes;
    /// <paramref name="nif"/> itself when it already names it or has no head with a face tint; null when it can't be read.
    /// </summary>
    internal static PicksWriter.Source? WithTint(PicksWriter.Source nif, string tint, string folder, ISet<string> used)
    {
        tint = Texture(tint);
        var names = nif.Read(path =>
        {
            using var file = new NifFile();
            if (file.Load(path) != 0) return null;
            return file.GetShapes().Where(s => file.GetShader(s)?.GetShaderType() == FaceTintShader)
                .Select(s => Texture(file.GetTexturePathByIndex(s, FaceTintSlot))).ToList();
        });
        if (names == null) return null;
        if (names.Count == 0 || names.All(n => n.Equals(tint, StringComparison.OrdinalIgnoreCase))) return nif;
        var stamp = NifCache.Stamp(nif);
        var name = (stamp == null ? Guid.NewGuid().ToString("N")
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("own tint|" + stamp + "|" + tint)))[..32]) + ".nif";
        var outPath = Path.Combine(folder, name);
        lock (used) used.Add(name);
        if (stamp != null && File.Exists(outPath)) return new PicksWriter.Source(outPath, null, nif.Entry);
        var written = nif.Read(path =>
        {
            using var file = new NifFile();
            if (file.Load(path) != 0) return false;
            foreach (var shape in file.GetShapes())
                if (file.GetShader(shape)?.GetShaderType() == FaceTintShader) file.SetTextureSlot(shape, tint, FaceTintSlot);
            Directory.CreateDirectory(folder);
            var temp = outPath + ".tmp"; // never half a file under its name
            if (file.Save(temp) != 0) return false;
            File.Move(temp, outPath, overwrite: true);
            return true;
        });
        return written ? new PicksWriter.Source(outPath, null, nif.Entry) : null;
    }

    /// <summary>A texture set's path as a mesh names it ("textures\..."); empty for none.</summary>
    private static string Texture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        path = path.Replace('/', '\\').TrimStart('\\');
        return path.StartsWith(@"textures\", StringComparison.OrdinalIgnoreCase) ? path : @"textures\" + path;
    }

    /// <summary>
    /// Deletes the faces this Save's list doesn't use (and the folders older versions of NAM made), once the list is
    /// written: until then the last Save's list may still use them.
    /// </summary>
    internal static void DeleteUnused(string folder, ISet<string> used)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            foreach (var old in Directory.EnumerateDirectories(folder)) Directory.Delete(old, recursive: true);
            foreach (var file in Directory.EnumerateFiles(folder))
                if (!used.Contains(Path.GetFileName(file))) File.Delete(file);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); }
    }
}
