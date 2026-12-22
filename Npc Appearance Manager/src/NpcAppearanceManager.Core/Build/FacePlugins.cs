using System.Collections.Concurrent;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Scanning;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// For a look that ships only face files: the installed plugin, of a mod that's on or off, whose record the face was made
/// for (for example PAN_AIO_small.esp for Pandorable's Serana, whose own plugin is hidden). The same check Save uses
/// (<see cref="FaceMeshParts"/>), so the look list and Save agree.
/// </summary>
public sealed class FacePlugins
{
    private readonly ILinkCache<ISkyrimMod, ISkyrimModGetter> _cache;
    private readonly ConcurrentDictionary<(FormKey, string), ModKey?> _results = new();
    private readonly PluginCache _plugins;

    public FacePlugins(GameSetup setup, PluginCache plugins)
    {
        _plugins = plugins;
        var mods = setup.LoadOrder.Select(k => plugins.Get(k.FileName.String))
            .OfType<ISkyrimModGetter>()
            .Where(m => !PicksWriter.IsBuiltByThisTool(m)) // the last build's own copy would always "fit"
            .ToList();
        _cache = mods.ToImmutableLinkCache<ISkyrimMod, ISkyrimModGetter>();
    }

    /// <summary>
    /// The plugin the face was made for, or null when it fits the NPC's own record (Skyrim's, or the mod's that
    /// adds the NPC) or nothing fits.
    /// </summary>
    /// <param name="faces">Every mod's faces of the same NPC: the ones with a plugin that isn't in the game count too.</param>
    public ModKey? PluginFor(NpcLook look, IReadOnlyList<NpcLook> faces) =>
        _results.GetOrAdd((look.FaceNpc, look.Source.Mod.Path), _ => Find(look, faces));

    private ModKey? Find(NpcLook look, IReadOnlyList<NpcLook> faces)
    {
        var shapes = ReadShapes(look);
        if (shapes == null) return (ModKey?)null;
        var versions = _cache.ResolveAllContexts<INpc, INpcGetter>(look.FaceNpc).Select(c => (c.ModKey, c.Record)).ToList();
        // The record from the plugin that adds the NPC, on or off.
        var own = versions.Count > 0 ? versions[^1].Record : PluginRecords.Npc(_plugins.Get(look.FaceNpc.ModKey.FileName), look.FaceNpc);
        if (own == null) return null;
        if (versions.Count == 0) versions.Add((look.FaceNpc.ModKey, own));
        foreach (var other in faces.Where(f => f.SourcePlugin != null && f.FaceNpc == look.FaceNpc && !f.Source.Mod.IsGameDataFolder)
                     .OrderByDescending(f => f.Source.Mod.Priority))
            if (versions.All(v => v.ModKey != other.SourcePlugin!.Value)
                && PluginRecords.Npc(_plugins.GetByPath(other.Source.Mod.PluginPath(other.SourcePlugin!.Value.FileName)), look.FaceNpc) is { } record)
                versions.Add((other.SourcePlugin!.Value, record));
        var best = FaceMeshParts.Best(versions, v => v.Record, shapes, HeadPart);
        if (best.Record == null) return null;
        bool sameParts = best.Record.HeadParts.Select(h => h.FormKey).ToHashSet().SetEquals(own.HeadParts.Select(h => h.FormKey));
        return sameParts ? (ModKey?)null : best.ModKey;
    }

    // A head part of a mod that's off too, from the installed plugin that adds it.
    private IHeadPartGetter? HeadPart(FormKey key) => _cache.TryResolve<IHeadPartGetter>(key, out var part) ? part
        : _plugins.Get(key.ModKey.FileName)?.HeadParts.RecordCache.TryGetValue(key);

    private static HashSet<string>? ReadShapes(NpcLook look)
    {
        if (look.Faces.NifLoosePath is { } loose) return FaceMeshParts.ShapeNames(loose);
        if (look.Faces.NifArchive is not { } archive) return null;
        var entry = ArchiveHelper.Find(archive, FaceGenPaths.NifPath(look.FaceNpc));
        if (entry == null) return null;
        var temp = Path.Combine(Path.GetTempPath(), "NAM faces", Guid.NewGuid().ToString("N") + ".nif");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
            using (var src = entry.AsStream())
            using (var dst = File.Create(temp))
                src.CopyTo(dst);
            return FaceMeshParts.ShapeNames(temp);
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return null; }
        finally
        {
            try { File.Delete(temp); } catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
        }
    }
}
