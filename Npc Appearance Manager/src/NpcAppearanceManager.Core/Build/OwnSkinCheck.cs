using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// "Use own skin": whether your skin fits each face, worked out when NAM opens (not at Save), so Settings' list is right
/// straight away. The same as Save works it out: a head laid out differently from the game's (COTR-style) doesn't fit,
/// nor do kids, Khajiit and Argonians, nor a face that already uses your skin. What each face mesh has is remembered with what
/// Save remembers, so a face is only opened the first time.
/// </summary>
public static class OwnSkinCheck
{
    /// <summary>One face to check: its look, and the NPC it's for (the one a face is copied onto, for a copy).</summary>
    public sealed record Face(NpcLook Look, FormKey Npc, bool Copied);

    /// <summary>Which way of telling a fit the answers kept in settings come from; a new one looks at every face again.</summary>
    public const int Rule = 6; // 2: wrinkle maps aren't skin; 3: only the face's skin counts, not the body; 4: a face mod's skin for everyone counts; 5: heads are compared with the game's own, whatever a mod made of the race; 6: kids are left out

    public static Dictionary<string, OwnSkinFit> Check(GameSetup setup, PluginCache plugins, IReadOnlyCollection<Face> faces, string savedFolder,
        CancellationToken ct = default)
    {
        var found = new Dictionary<string, OwnSkinFit>(StringComparer.OrdinalIgnoreCase);
        if (faces.Count == 0) return found;
        NifCache.Begin(savedFolder);
        var modArchives = setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.Archives).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gameArchives = PicksWriter.GameArchiveFiles(setup, modArchives);
        var deployed = setup.IsVortex ? Vortex.ReadDeployment(setup.GameFolder)?.Files : null;
        bool GameHas(string path) => gameArchives.Contains(path)
            || (!setup.IsMo2 && File.Exists(Path.Combine(setup.DataFolder, path)) && deployed?.ContainsKey(path) != true);
        var gameFiles = new Dictionary<string, PicksWriter.Source?>(StringComparer.OrdinalIgnoreCase);
        PicksWriter.Source? GameFile(string path) => gameFiles.TryGetValue(path, out var known) ? known : gameFiles[path] = !gameArchives.Contains(path) ? null
            : Directory.EnumerateFiles(setup.DataFolder, "*.bsa").Where(a => !modArchives.Contains(Path.GetFileName(a)))
                .Where(a => ArchiveHelper.Find(a, path) != null).Select(a => new PicksWriter.Source(null, a, path)).LastOrDefault();
        var winners = new Dictionary<FormKey, object?>();
        T? Winning<T>(FormKey key, Func<ISkyrimModGetter, FormKey, T?> get) where T : class
        {
            if (winners.TryGetValue(key, out var known)) return known as T;
            T? record = null;
            for (var i = setup.LoadOrder.Count - 1; i >= 0 && record == null; i--)
                if (plugins.Get(setup.LoadOrder[i].FileName.String) is { } mod) record = get(mod, key);
            winners[key] = record;
            return record;
        }
        // As the game itself has it, whatever a mod made of it; one only mods have, as they have it.
        var gamePlugins = setup.LoadOrder.Where(p => PluginNames.IsBaseMaster(p.FileName.String)).Select(p => plugins.Get(p.FileName.String)).OfType<ISkyrimModGetter>().Reverse().ToList();
        T? OfGame<T>(FormKey key, Func<ISkyrimModGetter, FormKey, T?> get) where T : class =>
            gamePlugins.Select(m => get(m, key)).FirstOrDefault(r => r != null) ?? Winning(key, get);
        var heads = new Dictionary<(FormKey, bool), PicksWriter.Source?>();
        PicksWriter.Source? GameHead(IRaceGetter race, bool female)
        {
            if (heads.TryGetValue((race.FormKey, female), out var known)) return known;
            var its = OfGame(race.FormKey, PluginRecords.Race) ?? race;
            var mesh = (female ? its.HeadData?.Female : its.HeadData?.Male)?.HeadParts
                .Select(p => OfGame(p.Head.FormKey, (m, k) => m.HeadParts.RecordCache.TryGetValue(k)))
                .FirstOrDefault(p => p?.Type == HeadPart.TypeEnum.Face)?.Model?.File.GivenPath;
            return heads[(race.FormKey, female)] = mesh is { Length: > 0 }
                ? GameFile(mesh.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase) ? mesh : @"meshes\" + mesh) : null;
        }

        // A face mod with a skin file of its own in place of the game's: its NPCs get that one at Save, not yours.
        var replaced = new Dictionary<(string, string), bool>();
        bool Replaces(NpcLook look, string path)
        {
            if (look.Source.Mod.IsGameDataFolder) return false;
            if (!replaced.TryGetValue((look.Source.Mod.Path, path), out var known))
                replaced[(look.Source.Mod.Path, path)] = known = PicksWriter.FindIn(look.Source.Mod, path) is { } own && GameFile(path) is { } game && !OwnFiles.Same(own, game);
            return known;
        }

        foreach (var (look, npc, copied) in faces)
        {
            ct.ThrowIfCancellationRequested();
            var key = PicksRequest.OwnSkinKey(look.ModName, npc);
            var entry = FaceGenPaths.NifPath(look.FaceNpc);
            var nif = look.Faces.NifLoosePath != null && File.Exists(look.Faces.NifLoosePath) ? new PicksWriter.Source(look.Faces.NifLoosePath, null, entry)
                : look.Faces.NifArchive != null && ArchiveHelper.Find(look.Faces.NifArchive, entry) != null ? new PicksWriter.Source(null, look.Faces.NifArchive, entry)
                : null;
            if (nif == null) continue;
            // The face's own record (its plugin's, else the game's), and for a copy the NPC it goes on: a copy keeps its race.
            var record = (look.SourcePlugin is { } plugin ? PluginRecords.Npc(plugins.Get(plugin.FileName), look.Npc) : null)
                ?? NpcScanner.FindRecord(plugins, look.Npc);
            var onto = copied ? NpcScanner.FindRecord(plugins, npc) : record;
            if (record == null || onto == null) continue;
            var raceOf = copied ? onto : record;
            var race = raceOf.Race.IsNull ? null : Winning(raceOf.Race.FormKey, PluginRecords.Race);
            var female = raceOf.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female);
            var gameHead = race == null || OwnSkin.KeepsItsSkin(race) ? null : GameHead(race, female);
            var gameLayout = gameHead != null ? OwnSkin.SameSkinLayout(nif, gameHead) : (bool?)null;
            found[key] = gameLayout == false ? OwnSkinFit.OwnHead
                : gameLayout == true && !OwnSkin.HasGameSkin(nif, path => GameHas(path) && !Replaces(look, path)) ? OwnSkinFit.Fits
                : OwnSkinFit.Other;
        }
        NifCache.End();
        return found;
    }
}
