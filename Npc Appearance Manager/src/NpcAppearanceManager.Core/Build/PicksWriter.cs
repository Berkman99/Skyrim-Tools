using System.Globalization;
using System.Text;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Assets;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Logging;
using NpcAppearanceManager.Core.Scanning;

namespace NpcAppearanceManager.Core.Build;

public sealed class PicksRequest
{
    public required GameSetup Setup { get; init; }
    public required NpcIndex Index { get; init; }

    /// <summary>The look picked for each NPC. A look of another NPC (<see cref="NpcLook.Npc"/> differs) is a copied face.</summary>
    public required IReadOnlyDictionary<FormKey, NpcLook> Choices { get; init; }

    public IReadOnlyDictionary<FormKey, string> Names { get; init; } = new Dictionary<FormKey, string>();

    /// <summary>The folder NAM keeps its saved files in: the picks list and NAM.log go there.</summary>
    public required string SavedFolder { get; init; }

    /// <summary>The add-ons of the picked faces (null: none), and the ones you ticked for Save's question (<see cref="AddOnScan.Key"/>).</summary>
    public AddOnScan? AddOns { get; init; }
    public IReadOnlySet<string> AddOnTicks { get; init; } = new HashSet<string>();

    /// <summary>The add-ons Save's question has shown before, ticked or not (<see cref="AddOnScan.Key"/>).</summary>
    public IReadOnlySet<string> AddOnsAsked { get; init; } = new HashSet<string>();

    /// <summary>The mods as NAM read them (their plugins and masters), to tell which face mod an add-on belongs to.</summary>
    public IReadOnlyList<ModSummary> Mods { get; init; } = [];
}

public sealed class PicksReport
{
    public int NpcsChanged { get; set; }
    public int FacesCopied { get; set; }
    public int NpcsRenamed { get; set; }
    public int FilesServed { get; set; }
    public int FormsMade { get; set; }
    public List<string> Warnings { get; } = [];

    /// <summary>How long each part of Save took, for NAM.log.</summary>
    public List<(string Step, double Seconds)> Timings { get; } = [];

    /// <summary>Face meshes read this Save, and reads that came from what earlier Saves remembered.</summary>
    public int MeshesRead { get; set; }
    public int MeshesReused { get; set; }

    /// <summary>Add-ons Save hasn't asked about yet, by face mod: nothing was written; ask, then save again.</summary>
    public List<AddOnGroup> Questions { get; } = [];

    /// <summary>Every add-on looked at that looks like another face mod's face ("face mod|add-on"), asked about or not.</summary>
    public HashSet<string> LikelyNotAddOns { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Writes the list of picks NAM's game part applies when Skyrim starts. For each picked NPC the
/// list holds the face files to load (straight from the picked mod: its loose files, or files inside its archives, which
/// the game part reads from there) and the look values of the record that goes with that face. The head parts, skins and
/// the like a face takes from its own mod are described too, with the files they use served from that mod, so the face
/// still works when the mod is turned off after Save (the game part makes what isn't in the game). A face file from an
/// add-on carries the face mod's own file too, which the game part uses when the add-on is turned off.
/// Nothing is written for an NPC whose pick is what the game shows anyway.
/// </summary>
public static class PicksWriter
{
    public const string ListFile = "Picks.toml";

    public static PicksReport Write(PicksRequest request, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var report = new PicksReport();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Took(string step)
        {
            report.Timings.Add((step, clock.Elapsed.TotalSeconds));
            clock.Restart();
        }
        var setup = request.Setup;
        Directory.CreateDirectory(request.SavedFolder);
        NifCache.Begin(request.SavedFolder); // meshes read by earlier Saves aren't read again

        // NPCs to write: picks that differ from what the game shows, copies, and renames.
        var entries = request.Index.Npcs.ToDictionary(n => n.FormKey);
        var picks = PicksToWrite(request.Index, request.Choices, report.Warnings);
        Took("picks");

        // Plugins: the load order, plus those of disabled mods faces are picked from, and the unchecked plugins with NPCs
        // of every other mod, enabled or disabled (an add-on's plugin counts either way, as face mods' do). Only read, for
        // their records.
        progress?.Report("Opening the load order...");
        bool InGame(ModKey plugin) => setup.IsActive(plugin.FileName);
        // The mods faces are picked from whose plugins aren't in the game: a disabled mod, or an enabled one with its plugin
        // unchecked (only those plugins). Both are read the same way.
        var disabledMods = picks.Values.Select(l => l.Source).Distinct()
            .Select(s => !s.Mod.IsEnabled ? s : s.Mod.IsGameDataFolder ? null : new ModSummary
            {
                Mod = s.Mod, Kind = s.Kind, FaceFileCount = s.FaceFileCount, FacesInArchives = s.FacesInArchives, FacePlugins = s.FacePlugins,
                Plugins = s.Plugins.Where(p => !InGame(ModKey.FromFileName(p.FileName))).ToList(),
            })
            .OfType<ModSummary>().Where(s => !s.Mod.IsEnabled || s.Plugins.Count > 0).ToList();
        var pickedMods = picks.Values.Select(l => l.Source.Mod.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uncheckedAddOns = request.Mods.Where(m => !m.Mod.IsGameDataFolder && !pickedMods.Contains(m.Mod.Path))
            .Select(m => new ModSummary
            {
                Mod = m.Mod, Kind = m.Kind, FaceFileCount = m.FaceFileCount, FacesInArchives = m.FacesInArchives, FacePlugins = m.FacePlugins,
                Plugins = m.Plugins.Where(p => !p.Active && p.HasNpcRecords).ToList(),
            })
            .Where(m => m.Plugins.Count > 0).ToList();
        // The plugins the picked faces' plugins are built on (their masters, and theirs), other than the game's own: the
        // eyes, hair, skins and their files a face takes from them come from the installed mod that has the plugin, on
        // or off, the same as from the face mod (a resource mod needn't stay on). Found by plugin, never by mod name.
        var resources = Resources(picks.Values.Select(l => l.Source).Where(s => !s.Mod.IsGameDataFolder).Distinct(), request.Mods, setup);
        var resourcePlugins = resources.Keys.ToHashSet();
        var resourceMods = resources.Values.DistinctBy(m => m.Mod.Path).OrderByDescending(m => m.Mod.Priority).ToList();
        // Those of a mod that's off are read like a disabled face mod's (only the plugins a face needs).
        var offResources = resources.Where(r => !InGame(r.Key)).GroupBy(r => r.Value.Mod.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ModSummary
            {
                Mod = g.First().Value.Mod, Kind = g.First().Value.Kind, FaceFileCount = g.First().Value.FaceFileCount, FacesInArchives = g.First().Value.FacesInArchives,
                FacePlugins = g.First().Value.FacePlugins,
                Plugins = g.First().Value.Plugins.Where(p => g.Any(r => r.Key.FileName.String.Equals(p.FileName, StringComparison.OrdinalIgnoreCase))).ToList(),
            })
            .Where(m => !pickedMods.Contains(m.Mod.Path)).ToList();
        // A face copied from an NPC whose own mod is off: that NPC's plugin, from the installed mod that has it, is read
        // too (a face without a plugin of its own takes the NPC's record from there).
        var npcOwners = picks.Values.Select(l => l.FaceNpc.ModKey).Where(k => !InGame(k)).Distinct()
            .Select(k => (Plugin: k, Mod: request.Mods.Where(m => !m.Mod.IsGameDataFolder && m.Plugins.Any(p => p.FileName.Equals(k.FileName.String, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(m => m.Mod.Priority).FirstOrDefault()))
            .Where(x => x.Mod != null && !pickedMods.Contains(x.Mod.Mod.Path))
            .GroupBy(x => x.Mod!.Mod.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ModSummary
            {
                Mod = g.First().Mod!.Mod, Kind = g.First().Mod!.Kind, FaceFileCount = g.First().Mod!.FaceFileCount, FacesInArchives = g.First().Mod!.FacesInArchives,
                FacePlugins = g.First().Mod!.FacePlugins,
                Plugins = g.First().Mod!.Plugins.Where(p => g.Any(x => x.Plugin.FileName.String.Equals(p.FileName, StringComparison.OrdinalIgnoreCase))).ToList(),
            })
            .Where(m => !offResources.Any(r => r.Mod.Path.Equals(m.Mod.Path, StringComparison.OrdinalIgnoreCase))).ToList();
        var order = WithDisabledPlugins(setup.LoadOrder, [.. disabledMods, .. offResources, .. npcOwners, .. uncheckedAddOns]);
        var disabledPlugins = disabledMods.Concat(npcOwners).SelectMany(m => m.Plugins).Select(p => ModKey.FromFileName(p.FileName)).ToHashSet();
        var addOnPlugins = uncheckedAddOns.SelectMany(m => m.Plugins).Select(p => ModKey.FromFileName(p.FileName)).ToHashSet();
        using var cache = new PluginCache(setup);
        // Each mod's file of those plugins: two mods can have different files of the same name. The plugin list gets the
        // game's file of a plugin in the game, else the first here: a disabled mod's faces are picked from, else the
        // highest priority mod's. Each mod reads its own files (ViewFor).
        var copies = new Dictionary<ModKey, List<PluginCopy>>();
        foreach (var m in disabledMods.Concat(offResources).Concat(npcOwners).Concat(uncheckedAddOns.OrderByDescending(m => m.Mod.Priority)))
            foreach (var p in m.Plugins)
            {
                var key = ModKey.FromFileName(p.FileName);
                if (!copies.TryGetValue(key, out var list)) copies[key] = list = [];
                if (list.Any(c => c.Owner.Path.Equals(m.Mod.Path, StringComparison.OrdinalIgnoreCase))) continue;
                if (cache.GetByPath(m.Mod.PluginPath(p.FileName)) is { } file && !IsBuiltByThisTool(file)) list.Add(new PluginCopy(key, m.Mod, file));
            }
        var mods = new List<ISkyrimModGetter>();
        foreach (var key in order)
        {
            var mod = !InGame(key) && copies.TryGetValue(key, out var list) ? list.FirstOrDefault()?.File : cache.Get(key.FileName);
            if (mod == null || IsBuiltByThisTool(mod)) continue;
            mods.Add(mod);
        }
        var linkCache = mods.ToImmutableLinkCache<ISkyrimMod, ISkyrimModGetter>();
        var place = order.Select((key, at) => (key, at)).ToDictionary(x => x.key, x => x.at);
        ModFolder? OwnerInAll(ModKey plugin) =>
            !InGame(plugin) && copies.TryGetValue(plugin, out var list) && list.Count > 0 ? list[0].Owner : setup.PluginOwner(plugin.FileName);
        var shared = copies.Values.Where(l => l.Count > 1).ToList();
        var all = new RecordView(linkCache, place, OwnerInAll, shared, null, []);
        var views = new Dictionary<string, RecordView>(StringComparer.OrdinalIgnoreCase);
        // A mod's own files of plugins: the ones the plugin list has another file of (another mod's, or the game's).
        RecordView ViewFor(ModFolder mod)
        {
            if (views.TryGetValue(mod.Path, out var view)) return view;
            var own = copies.Values
                .Select(l => l.FirstOrDefault(c => c.Owner.Path.Equals(mod.Path, StringComparison.OrdinalIgnoreCase)) is { } c && (InGame(c.Plugin) || c != l[0]) ? c : null)
                .OfType<PluginCopy>().ToList();
            return views[mod.Path] = own.Count == 0 ? all : new RecordView(linkCache, place, OwnerInAll, shared, mod, own);
        }
        // A plugin of a possible add-on: in the game, or an unchecked plugin of any mod (enabled or disabled).
        bool OfModOn(ModKey plugin) => InGame(plugin) || addOnPlugins.Contains(plugin);
        Took("load order");

        // Each face file also names its mod by Nexus ID, so the game part finds it after the mod is renamed.
        var modFolders = setup.AllMods.Where(m => !m.IsGameDataFolder).OrderByDescending(m => m.Path.Length).ToList();
        var writer = new ListWriter
        {
            Log = Path.Combine(request.SavedFolder, NamLog.FileName),
            ModOf = path => modFolders.FirstOrDefault(m => path.StartsWith(m.Path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)),
            Mo2Ini = setup.Mo2?.IniPath,
            Mo2Profiles = setup.Mo2?.ProfilesDirectory,
            Vortex = setup.IsVortex,
        };
        // Files the game itself has: in its own archives, or loose in its Data folder (shared by every NPC, so left
        // alone). With Mod Organizer, Data shows the enabled mods' files and archives too, and with Vortex it holds
        // their deployed files: those are the mods', not the game's.
        var pickedFolders = picks.Values.Select(l => l.Source.Mod.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modArchives = setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.Archives).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gameArchives = GameArchiveFiles(setup, modArchives);
        var deployed = setup.IsVortex ? Vortex.ReadDeployment(setup.GameFolder)?.Files : null;
        bool GameHas(string path) => gameArchives.Contains(path)
            || (!setup.IsMo2 && File.Exists(Path.Combine(setup.DataFolder, path)) && deployed?.ContainsKey(path) != true);

        // The mods no face is picked from (enabled or disabled), highest priority first: one that has a file of a picked
        // face's (a skin mod for the face mod, say) is an add-on for it. A loose file wins over any archive's, as in the game.
        var otherMods = setup.AllMods.Where(m => !m.IsGameDataFolder && !m.TopLevelFiles.Any(OutputMarker.IsMarkerFile) && !pickedFolders.Contains(m.Path)).ToList();
        // Most mods have none of the folders a face's files are in: each folder is looked for once in every mod, and a
        // file only in the mods that have its folder (thousands of mods, hundreds of files).
        // What's found is remembered for the next Save (for every mod, so picking from another mod doesn't start over).
        var index = ModFileIndex.For(setup);
        var isOther = otherMods.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Source? OtherModWith(string path)
        {
            if (index.FoldersWith(Path.GetDirectoryName(path) ?? "").FirstOrDefault(f => isOther.Contains(f) && File.Exists(Path.Combine(f, path))) is { } folder)
                return new Source(Path.Combine(folder, path), null, path);
            return index.InArchives(path).FirstOrDefault(a => isOther.Contains(a.Mod)).Source;
        }
        // A file the game, or any installed mod (on or off, loose or in its archives), has.
        bool AnyoneHas(string path) => GameHas(path) || File.Exists(Path.Combine(setup.DataFolder, path))
            || index.FoldersWith(Path.GetDirectoryName(path) ?? "").Any(f => File.Exists(Path.Combine(f, path)))
            || index.InArchives(path).Count > 0;
        // Which add-ons count, whatever they change (face files, other files, or the look on the NPC's record): one
        // above its face mod that you ticked. Every other is asked about once; then nothing is written until you've
        // answered. None is linked by itself.
        var summaries = request.Mods.GroupBy(m => m.Mod.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var questions = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        var likeAnotherFace = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // "face mod|add-on"
        bool Asked(string key) => request.AddOnsAsked.Contains(key) || request.AddOnTicks.Contains(key);
        void Ask(string faceMod, string addOn)
        {
            if (!questions.TryGetValue(faceMod, out var list)) questions[faceMod] = list = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
            list.Add(addOn);
        }
        foreach (var group in request.AddOns?.Ask ?? [])
            foreach (var addOn in group.AddOns.Where(a => !Asked(AddOnScan.Key(group.FaceMod, a))))
                Ask(group.FaceMod, addOn);
        // A mod with both the face mesh and the face tint of the NPC is a face mod for that NPC, never its add-on (one with
        // only face meshes can be both: a face of its own, and an add-on that replaces the mesh of another).
        var faceModsOf = new Dictionary<FormKey, HashSet<string>>();
        HashSet<string> FaceModsOf(FormKey npc)
        {
            if (!faceModsOf.TryGetValue(npc, out var set))
                faceModsOf[npc] = set = (entries.TryGetValue(npc, out var e) ? e.Looks : []).Where(l => l.Faces.HasNif && l.Faces.HasDds)
                    .Select(l => l.Source.Mod.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return set;
        }
        // likeAnotherFace: it looks like another face mod's face for the NPC, so it's asked about as one that likely isn't.
        bool Uses(ModSummary face, FormKey npc, ModFolder addOn, bool above, string why, bool likeAnother = false)
        {
            if (!above || FaceModsOf(npc).Contains(addOn.Path)) return false;
            var key = AddOnScan.Key(face.Mod.Name, addOn.Name);
            if (likeAnother)
            {
                likeAnotherFace.Add(key);
                report.LikelyNotAddOns.Add(key);
            }
            if (request.AddOnTicks.Contains(key)) return true;
            if (!Asked(key))
            {
                Ask(face.Mod.Name, addOn.Name);
                report.Warnings.Add($"Asking whether {addOn.Name} is an add-on of {face.Mod.Name}: it changes {npc}'s {why}.");
            }
            return false;
        }
        // A plugin whose version of the NPC is made for another face of it (its head parts are that face mesh's shapes:
        // an esp merge of face mods, say, with the face files in another mod) is that face's own record, not an add-on.
        var shapesOf = new Dictionary<NpcLook, HashSet<string>?>();
        bool IsAnotherFacesRecord(INpcGetter version, NpcLook picked, RecordView view)
        {
            var modeled = version.HeadParts.Count(h => !h.IsNull && view.TryResolve<IHeadPartGetter>(h.FormKey, out var part)
                                                       && !string.IsNullOrEmpty(part.Model?.File.DataRelativePath.Path));
            if (modeled == 0) return false;
            foreach (var other in (entries.TryGetValue(picked.Npc, out var e) ? e.Looks : []).Where(l => l != picked && l.Faces.HasNif && l.Faces.HasDds))
            {
                if (!shapesOf.TryGetValue(other, out var shapes))
                {
                    var mesh = other.Faces.NifLoosePath != null ? new Source(other.Faces.NifLoosePath, null, FaceGenPaths.NifPath(other.Npc))
                        : new Source(null, other.Faces.NifArchive!, FaceGenPaths.NifPath(other.Npc));
                    shapesOf[other] = shapes = NifCache.Shapes(mesh);
                }
                if (shapes != null && FaceMeshParts.Score(version, shapes, HeadPartsOf(view)) == modeled) return true;
            }
            return false;
        }
        bool UsesFile(ModSummary face, FormKey npc, Source file) => writer.ModOf?.Invoke(file.Loose ?? file.Archive!) is { } folder && Uses(face, npc, folder, folder.Priority > face.Mod.Priority, Path.GetFileName(file.Loose ?? file.Entry));
        // A file of a resource mod's is served from it, unless a mod that's on and above it has the file too (a texture
        // replacer for it, say): then the game shows that one, as it does today.
        Source? ResourceFile(string path)
        {
            foreach (var mod in resourceMods)
            {
                if (FindIn(mod, path) is not { } source) continue;
                if (OtherModWith(path) is { } other && writer.ModOf?.Invoke(other.Loose ?? other.Archive!) is { IsEnabled: true } owner
                    && owner.Priority > mod.Mod.Priority && owner.Path != mod.Mod.Path) return null;
                return source;
            }
            return null;
        }
        var files = new Files(writer, GameHas, OtherModWith, UsesFile, ResourceFile);
        // A plugin no installed mod has: its faces are counted, and Save says so once for the plugin.
        var installedPlugins = request.Mods.SelectMany(m => m.Plugins).Select(p => p.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var forms = new FormList(all, InGame, writer, report)
        {
            Installed = plugin => InGame(plugin) || installedPlugins.Contains(plugin.FileName),
        };
        Took("game archives");

        int n = 0;
        foreach (var (npcKey, look) in picks)
        {
            ct.ThrowIfCancellationRequested();
            if (++n % 50 == 0) progress?.Report($"Saving NPC {n} of {picks.Count}...");
            var name = entries.TryGetValue(npcKey, out var entry) ? entry.DisplayName : npcKey.ToString();
            var copy = look.Npc != npcKey;

            var targets = linkCache.ResolveAllContexts<INpc, INpcGetter>(npcKey).Where(c => InGame(c.ModKey)).ToList();
            if (targets.Count == 0)
            {
                report.Warnings.Add($"Skipped {name} ({npcKey}): its record isn't in the game.");
                continue;
            }

            // Face files, at the paths the game uses for this NPC: the picked mod's, with its add-ons in.
            var faceFiles = request.AddOns?.Apply(look, request.AddOnTicks) ?? look.Faces;
            var ownFiles = look.Faces;
            var nif = files.Face(FaceGenPaths.NifPath(look.FaceNpc), faceFiles.NifLoosePath, faceFiles.NifArchive, FaceGenPaths.NifPath(npcKey), (ownFiles.NifLoosePath, ownFiles.NifArchive));
            if (nif == null)
            {
                report.Warnings.Add($"Skipped {name} ({npcKey}) from {look.ModName}: its face mesh couldn't be read.");
                continue;
            }
            var dds = files.Face(FaceGenPaths.DdsPath(look.FaceNpc), faceFiles.DdsLoosePath, faceFiles.DdsArchive, FaceGenPaths.DdsPath(npcKey), (ownFiles.DdsLoosePath, ownFiles.DdsArchive));
            // A face mod with only face meshes (Botox, say) is made for the NPC's own face tint: that one goes with it, so
            // another mod's tint never ends up on it.
            if (dds == null && !faceFiles.HasDds && entries.TryGetValue(look.FaceNpc, out var faceOf) && faceOf.Original is { Faces.HasDds: true } original)
                dds = files.Face(FaceGenPaths.DdsPath(look.FaceNpc), original.Faces.DdsLoosePath, original.Faces.DdsArchive, FaceGenPaths.DdsPath(npcKey),
                    (original.Faces.DdsLoosePath, original.Faces.DdsArchive));
            if (dds == null)
                report.Warnings.Add($"{name} ({npcKey}) from {look.ModName} has no face tint file, so the face may look darker in game.");

            // The face's records come from its own mod's files.
            var view = ViewFor(look.Source.Mod);
            forms.Records = view;
            forms.CurrentNpc = npcKey;

            // Textures the face mesh uses that nothing installed has: the face shows pink in game.
            var noTexture = MissingTextures(nif, AnyoneHas);
            if (noTexture.Count > 0)
                report.Warnings.Add($"{name} ({npcKey}) from {look.ModName}: its face uses {noTexture.Count} texture{(noTexture.Count == 1 ? "" : "s")} no installed mod has ({string.Join(", ", noTexture.Select(Path.GetFileName))}). Those parts may show pink or look wrong in game.");
            var own = Appearance(look, nif, view, InGame, disabledPlugins, report, name);
            if (own == null) continue;
            // A SkyPatcher look with its own body (the look-alike's record has none, or another).
            if (look.Skin is { } body)
            {
                var withBody = own.DeepCopy();
                withBody.WornArmor.SetTo(body);
                own = withBody;
            }

            // A plugin patch for the face: a later plugin's version of the NPC that changes its look, used while its
            // mod is on, its plugin checked or not (the face mod's own look otherwise).
            var source = own;
            string? patchMod = null;
            if (!look.Source.Mod.IsGameDataFolder)
            {
                // The plugins of the faces this NPC has (a face mod's plugin can sit in another mod than its face files).
                var facePlugins = look.Source.Plugins.Select(p => p.FileName)
                    .Concat((entries.TryGetValue(look.Npc, out var faceEntry) ? faceEntry.Looks : []).Where(l => l.Faces.HasNif && l.Faces.HasDds && l.SourcePlugin != null)
                        .Select(l => l.SourcePlugin!.Value.FileName.String))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                // The winning one first; other mods' files of a plugin each count as that mod's, at the plugin's place.
                var versions = view.Versions<INpcGetter>(look.Npc).Select(v => (Plugin: v.ModKey, v.Record, Owner: view.OwnerOf(v.ModKey), Place: view.PlaceOf(v.ModKey))).ToList();
                if (shared.Count > 0)
                    versions = versions.Concat(view.OtherCopies(look.Npc).Select(c => (c.Plugin, c.Record, Owner: (ModFolder?)c.Owner, c.Place)))
                        .OrderByDescending(v => v.Place).ToList();
                var at = versions.FindIndex(v => ReferenceEquals(v.Record, own));
                foreach (var version in versions.Take(Math.Max(at, 0)))
                {
                    if (!OfModOn(version.Plugin) || facePlugins.Contains(version.Plugin.FileName) || !LookDiffers(own, version.Record)) continue;
                    if (version.Owner is not { } folder || pickedFolders.Contains(folder.Path)) continue;
                    // One that looks like another face's own record is never left out unasked: it's asked about, unticked.
                    if (!Uses(look.Source, look.Npc, folder, above: true, $"look in {version.Plugin.FileName}",
                            likeAnother: IsAnotherFacesRecord(version.Record, look, view))) continue;
                    source = WithLookOf(own, version.Record);
                    patchMod = Path.GetFileName(folder.Path.TrimEnd(Path.DirectorySeparatorChar)); // as the game part reads the mods on
                    break;
                }
            }

            // A copied face never changes the NPC's race. A picked face keeps the NPC's race only when its own race
            // isn't in the game (its plugin can't load). A hair colour no plugin has comes from the face mesh.
            var ownRace = targets[0].Record.Race.FormKey;
            IReadOnlyList<FormKey>? bodyRaces = null;
            if (!source.Race.IsNull && source.Race.FormKey != ownRace && (copy || !forms.Has(source.Race.FormKey, typeof(IRaceGetter))))
            {
                // The races its body was made for (the face's and the one it takes armor pieces of): in game, the body's
                // pieces for those fit the NPC's race too.
                var faceRace = source.Race.FormKey;
                bodyRaces = view.TryResolve<IRaceGetter>(faceRace, out var race) && !race.ArmorRace.IsNull ? [faceRace, race.ArmorRace.FormKey] : [faceRace];
                source = ForRace(source, ownRace, view);
                // The face mod's own look, used while a patch's mod is off, gets what the face's race gives it too.
                if (patchMod != null) own = ForRace(own, ownRace, view);
                if (!copy) report.Warnings.Add($"{name} ({npcKey}) keeps its own race: the race {look.ModName}'s face was made for isn't in the game.");
            }
            forms.ColorFromFace(source.HairColor.FormKey, () => NifCache.HairTint(nif));

            // An opposite-sex copy keeps the NPC's own voice on its record, so the game picks the same lines; the game
            // part plays each line from the new sex's voice instead, or unvoiced when that voice has no recording of it.
            // A copied face brings its NPC's body; one without a body of its own gets its race's, as in the game. The
            // NPC's own body may be made for another race or sex, and then has no pieces the game can draw.
            writer.Look(npcKey, source, forms,
                raceBody: UsesRaceBody(copy, source),
                faces: dds == null ? [FaceGenPaths.NifPath(npcKey)] : [FaceGenPaths.NifPath(npcKey), FaceGenPaths.DdsPath(npcKey)],
                speaksAs: copy && IsFemale(source) != IsFemale(targets[0].Record) ? source.Voice.FormKey : null,
                name: request.Names.GetValueOrDefault(npcKey),
                bodyRaces: bodyRaces,
                faceShapes: NifCache.Shapes(nif));

            // What this face uses comes from its mod's folder, so it's there with the mod turned off (now or later).
            // With a patch's or the face race's parts in, those too (from the face mod's folder, where it has them).
            foreach (var asset in forms.AssetsOf(own).Concat(ReferenceEquals(source, own) ? [] : forms.AssetsOf(source)))
                files.FromMod(look.Source, look.Npc, asset);
            files.TexturesOf(look.Source, look.Npc, nif);

            if (copy) report.FacesCopied++;
            else report.NpcsChanged++;
        }

        Took($"{picks.Count} faces");

        // Renames of NPCs whose face stays.
        foreach (var (npcKey, newName) in request.Names.Where(x => !picks.ContainsKey(x.Key)))
        {
            if (!linkCache.ResolveAllContexts<INpc, INpcGetter>(npcKey).Any(c => InGame(c.ModKey)))
            {
                report.Warnings.Add($"Couldn't rename {npcKey} to {newName}: its record isn't in the game.");
                continue;
            }
            writer.Rename(npcKey, newName);
        }
        report.NpcsRenamed = request.Names.Count;

        if (questions.Count > 0)
        {
            report.Questions.AddRange(questions.OrderBy(q => q.Key, StringComparer.CurrentCultureIgnoreCase).Select(q => new AddOnGroup(q.Key, q.Value.ToList())
            {
                LikeAnotherFace = q.Value.Where(a => likeAnotherFace.Contains(AddOnScan.Key(q.Key, a))).ToHashSet(StringComparer.OrdinalIgnoreCase),
            }));
            return report;
        }

        foreach (var (plugin, npcs) in forms.MissingPlugins.OrderBy(p => p.Key.FileName.String, StringComparer.OrdinalIgnoreCase))
            report.Warnings.Add($"{npcs.Count} face{(npcs.Count == 1 ? "" : "s")} need {plugin.FileName}, which no installed mod has. Those NPCs keep their look from the game.");

        forms.WriteDefinitions();

        progress?.Report("Writing the picks list...");
        var listPath = Path.Combine(request.SavedFolder, ListFile);
        var temp = listPath + ".tmp"; // the game never sees half a list
        File.WriteAllText(temp, writer.ToString(), new UTF8Encoding(false));
        File.Move(temp, listPath, overwrite: true);
        report.FilesServed = files.Count;
        report.FormsMade = forms.Count;
        NifCache.End();
        report.MeshesRead = NifCache.Read;
        report.MeshesReused = NifCache.Reused;
        Took("writing");
        progress?.Report("Done.");
        return report;
    }

    /// <summary>The faces Save writes: picks that differ from what the game shows now, copies, and the original of an NPC left out of the choices.</summary>
    public static Dictionary<FormKey, NpcLook> PicksToWrite(NpcIndex index, IReadOnlyDictionary<FormKey, NpcLook> choices, List<string>? warnings = null)
    {
        var entries = index.Npcs.ToDictionary(n => n.FormKey);
        var picks = new Dictionary<FormKey, NpcLook>();
        foreach (var (key, look) in choices)
        {
            if (look.Npc == key && entries.TryGetValue(key, out var e) && e.DefaultLook == look) continue;
            if (look.Npc == key && entries.TryGetValue(key, out var e2) && e2.DefaultLook == null && look == e2.Original) continue;
            picks[key] = look;
        }
        // An NPC missing from the choices has its original picked: written when the game shows another face now.
        foreach (var entry in index.Npcs.Where(n => n.DefaultLook != null && !choices.ContainsKey(n.FormKey)))
        {
            if (entry.Original != null) picks[entry.FormKey] = entry.Original;
            else warnings?.Add($"{entry.DisplayName} ({entry.FormKey}): its original has no face file, so {entry.DefaultLook!.ModName} still shows.");
        }
        return picks;
    }

    private static bool IsFemale(INpcGetter npc) => npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female);

    /// <summary>
    /// Everything on an NPC's record the game shows of its look, with its face coming from face files: head parts, hair
    /// colour, body, face texture, skin tone, height, weight, race and sex. (Face shape sliders, face parts and tint layers
    /// are made into the face files, so the game doesn't use the record's.) One list, so what counts as a change of look
    /// (<see cref="LookDiffers"/>) and what a patch passes on (<see cref="WithLookOf"/>) are the same.
    /// </summary>
    internal sealed record Look(string HeadParts, FormKey HairColor, FormKey Body, FormKey FaceTexture, System.Drawing.Color? SkinTone,
        float Height, float Weight, FormKey Race, bool Female);

    internal static Look LookOf(INpcGetter npc) => new(
        string.Join(",", npc.HeadParts.Select(h => h.FormKey)), npc.HairColor.FormKey, npc.WornArmor.FormKey, npc.HeadTexture.FormKey,
        npc.TextureLighting, npc.Height, npc.Weight, npc.Race.FormKey, IsFemale(npc));

    /// <summary>Whether another version of an NPC looks different (see <see cref="Look"/>).</summary>
    internal static bool LookDiffers(INpcGetter a, INpcGetter b) => LookOf(a) != LookOf(b);

    /// <summary>The face's record with the look of a patch's version of the NPC (all of <see cref="Look"/>).</summary>
    internal static INpcGetter WithLookOf(INpcGetter face, INpcGetter patch)
    {
        var npc = face.DeepCopy();
        npc.HeadParts.Clear();
        npc.HeadParts.AddRange(patch.HeadParts.Select(h => (IFormLinkGetter<IHeadPartGetter>)new FormLink<IHeadPartGetter>(h.FormKey)));
        npc.HairColor.SetTo(patch.HairColor.FormKey);
        npc.WornArmor.SetTo(patch.WornArmor.FormKey);
        npc.HeadTexture.SetTo(patch.HeadTexture.FormKey);
        npc.TextureLighting = patch.TextureLighting;
        npc.Height = patch.Height;
        npc.Weight = patch.Weight;
        npc.Race.SetTo(patch.Race.FormKey);
        if (IsFemale(patch)) npc.Configuration.Flags |= NpcConfiguration.Flag.Female;
        else npc.Configuration.Flags &= ~NpcConfiguration.Flag.Female;
        return npc;
    }

    /// <summary>
    /// A face on another race than the one it was made for: what that race gives it that the new race wouldn't (its
    /// head parts the record doesn't name, like eyes and brows, its head skin, and its body when the face has none of
    /// its own). The game part makes the body's pieces fit the new race.
    /// </summary>
    internal static INpcGetter ForRace(INpcGetter face, FormKey race, ILinkCache<ISkyrimMod, ISkyrimModGetter> linkCache) =>
        ForRace(face, race, new RecordView(linkCache));

    internal static INpcGetter ForRace(INpcGetter face, FormKey race, RecordView records)
    {
        var npc = face.DeepCopy();
        if (records.TryResolve<IRaceGetter>(face.Race.FormKey, out var faceRace))
        {
            if (npc.WornArmor.IsNull && !faceRace.Skin.IsNull) npc.WornArmor.SetTo(faceRace.Skin.FormKey);
            if ((IsFemale(face) ? faceRace.HeadData?.Female : faceRace.HeadData?.Male) is { } head)
            {
                var types = npc.HeadParts.Select(h => records.TryResolve<IHeadPartGetter>(h.FormKey, out var p) ? p.Type : null).ToHashSet();
                foreach (var part in head.HeadParts)
                    if (records.TryResolve<IHeadPartGetter>(part.Head.FormKey, out var p) && types.Add(p.Type))
                        npc.HeadParts.Add(new FormLink<IHeadPartGetter>(p.FormKey));
                if (npc.HeadTexture.IsNull && head.DefaultFaceTexture is { IsNull: false } skin) npc.HeadTexture.SetTo(skin.FormKey);
            }
        }
        npc.Race.SetTo(race);
        return npc;
    }

    /// <summary>A copied face whose NPC has no body of its own: the race's body, not the target's own.</summary>
    internal static bool UsesRaceBody(bool copy, INpcGetter source) => copy && source.WornArmor.IsNull;

    /// <summary>
    /// The record version that goes with a look's face: an original's own source, the
    /// look's plugin, or for face files only the version whose head parts the face mesh was made with.
    /// </summary>
    private static INpcGetter? Appearance(NpcLook look, Source nif, RecordView records,
        Func<ModKey, bool> inGame, IReadOnlySet<ModKey> disabledPlugins, PicksReport report, string name)
    {
        var all = records.Versions<INpcGetter>(look.FaceNpc);
        if (look.RecordFrom is { } from)
        {
            var own = all.FirstOrDefault(c => from.Contains(c.ModKey));
            if (own == null) report.Warnings.Add($"Skipped {name} ({look.Npc}): its original record isn't readable.");
            return own?.Record;
        }
        if (look.SourcePlugin is { } plugin)
        {
            var src = all.FirstOrDefault(c => c.ModKey == plugin);
            if (src == null) report.Warnings.Add($"Skipped {name} ({look.Npc}): {plugin} isn't readable.");
            return src?.Record;
        }

        // Face files only: the version whose head parts the face mesh was made with. Versions in the game come
        // first, then ones from disabled mods faces are picked from.
        var inGameVersions = all.Where(c => inGame(c.ModKey)).ToList();
        var shapes = NifCache.Shapes(nif);
        var best = shapes == null ? null
            : FaceMeshParts.Best(inGameVersions.Concat(all.Where(c => disabledPlugins.Contains(c.ModKey))), c => c.Record, shapes, HeadPartsOf(records));
        if (best == null)
        {
            report.Warnings.Add($"{name} ({look.Npc}): no plugin has the head parts {look.ModName}'s face was made with, so hair or brows may not match the face.");
            best = inGameVersions.FirstOrDefault();
        }
        return best?.Record;
    }

    /// <summary>
    /// The textures a face mesh uses that <paramref name="anyoneHas"/> doesn't find (its face tint is left out: NAM serves
    /// that one itself).
    /// </summary>
    internal static List<string> MissingTextures(Source nif, Func<string, bool> anyoneHas) =>
        NifCache.Files(nif)
            .Where(f => f.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) && !f.Contains(@"\facegendata\", StringComparison.OrdinalIgnoreCase))
            .Where(f => !anyoneHas(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The plugins the face mods' plugins are built on, their masters' masters too, other than the game's own, each with the
    /// installed mod that has it: the one in the load order when it's on, else the highest priority one. A plugin no
    /// installed mod has isn't in the list.
    /// </summary>
    internal static Dictionary<ModKey, ModSummary> Resources(IEnumerable<ModSummary> faceMods, IReadOnlyList<ModSummary> mods, GameSetup setup)
    {
        var holders = mods.Where(m => !m.Mod.IsGameDataFolder)
            .SelectMany(m => m.Plugins.Select(p => (Plugin: p, Mod: m)))
            .GroupBy(x => x.Plugin.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        (PluginSummary Plugin, ModSummary Mod)? Holder(string plugin)
        {
            if (!holders.TryGetValue(plugin, out var list)) return null;
            var owner = setup.IsActive(plugin) ? setup.PluginOwner(plugin) : null;
            return list.FirstOrDefault(x => owner != null && x.Mod.Mod.Path == owner.Path) is { Mod: not null } own ? own
                : list.OrderByDescending(x => x.Mod.Mod.Priority).First();
        }

        var found = new Dictionary<ModKey, ModSummary>();
        var faceFolders = faceMods.Select(m => m.Mod.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(faceMods.SelectMany(m => m.Plugins).SelectMany(p => p.Masters));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count > 0)
        {
            var plugin = pending.Pop();
            if (!seen.Add(plugin) || PluginNames.IsBaseMaster(plugin) || OriginalSources.IsGamePlugin(plugin)) continue;
            if (Holder(plugin) is not { } holder) continue;
            foreach (var master in holder.Plugin.Masters) pending.Push(master);
            if (faceFolders.Contains(holder.Mod.Mod.Path)) continue; // the face mod's own plugin
            found[ModKey.FromFileName(plugin)] = holder.Mod;
        }
        return found;
    }

    private static Func<FormKey, IHeadPartGetter?> HeadPartsOf(RecordView view) => key => view.TryResolve<IHeadPartGetter>(key, out var part) ? part : null;

    /// <summary>"0x0001327E~Skyrim.esm", the way the game part reads a form.</summary>
    internal static string Key(FormKey key) => $"0x{key.ID:X6}~{key.ModKey.FileName}";

    // Plugins earlier versions of NAM built (the NAM merge): never read as a source of faces.
    private const string MergeSignature = "Built by NPC Appearance Manager";
    private const string OldMergeSignature = "Built by NPC Face Manager";

    public static bool IsBuiltByThisTool(ISkyrimModGetter mod) => mod.ModHeader.Description is MergeSignature or OldMergeSignature;

    /// <summary>The load order with the plugins of disabled mods added, each right after the last of its masters (only read, for their records).</summary>
    internal static List<ModKey> WithDisabledPlugins(IReadOnlyList<ModKey> loadOrder, IReadOnlyList<ModSummary> disabledMods)
    {
        var order = loadOrder.ToList();
        // A plugin more than one of those mods has goes in once (each mod's file of it is read on its own).
        var pending = disabledMods.OrderBy(m => m.Mod.Priority).SelectMany(m => m.Plugins)
            .Where(p => !order.Contains(ModKey.FromFileName(p.FileName))).DistinctBy(p => p.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        // Masters first: keep placing plugins whose masters are all placed (or missing anyway).
        while (pending.Count > 0)
        {
            var pendingNames = pending.Select(p => p.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var next = pending.FirstOrDefault(p => !p.Masters.Any(pendingNames.Contains)) ?? pending[0];
            pending.Remove(next);
            var after = next.Masters.Select(m => order.FindIndex(k => k.FileName.String.Equals(m, StringComparison.OrdinalIgnoreCase))).DefaultIfEmpty(-1).Max();
            var baseMasters = order.TakeWhile(k => PluginNames.IsBaseMaster(k.FileName)).Count();
            order.Insert(Math.Max(after + 1, baseMasters), ModKey.FromFileName(next.FileName));
        }
        return order;
    }

    /// <summary>
    /// Which mods have a folder, and which mods' archives have a file, kept while NAM runs (a reload of the mod list starts
    /// over). Looking for a folder in thousands of mods, or listing every mod's archives, is done once, not every Save.
    /// </summary>
    private sealed class ModFileIndex
    {
        private static ModFileIndex? _current;

        private readonly string _key;
        private readonly List<ModFolder> _mods;
        private readonly Dictionary<string, string[]> _foldersWith = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, List<(string Mod, Source Source)>>? _inArchives;

        private ModFileIndex(string key, List<ModFolder> mods)
        {
            _key = key;
            _mods = mods;
        }

        public static ModFileIndex For(GameSetup setup)
        {
            var mods = setup.AllMods.Where(m => !m.IsGameDataFolder && !m.TopLevelFiles.Any(OutputMarker.IsMarkerFile)).ToList();
            var key = string.Join("\n", mods.Select(m => m.Path));
            if (_current?._key != key) _current = new ModFileIndex(key, mods);
            return _current;
        }

        /// <summary>The mods with this folder, in the mod list's order.</summary>
        public string[] FoldersWith(string dir)
        {
            lock (_foldersWith)
            {
                if (!_foldersWith.TryGetValue(dir, out var having))
                    _foldersWith[dir] = having = _mods.AsParallel().AsOrdered().Select(m => m.Path).Where(f => Directory.Exists(Path.Combine(f, dir))).ToArray();
                return having;
            }
        }

        /// <summary>The mods whose archives (of their plugins, checked or not) have this file, in the mod list's order.</summary>
        public IReadOnlyList<(string Mod, Source Source)> InArchives(string path)
        {
            lock (_foldersWith)
            {
                if (_inArchives == null)
                {
                    _inArchives = new Dictionary<string, List<(string, Source)>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var mod in _mods)
                        foreach (var archive in ArchiveHelper.LoadedArchives(mod.Archives, mod.Plugins.ToList()))
                        {
                            var archivePath = Path.Combine(mod.Path, archive);
                            foreach (var file in ArchiveHelper.Open(archivePath)?.Files ?? [])
                            {
                                var entry = file.Path.Replace('/', '\\').TrimStart('\\');
                                if (!_inArchives.TryGetValue(entry, out var list)) _inArchives[entry] = list = [];
                                if (list.Count == 0 || list[^1].Item1 != mod.Path) list.Add((mod.Path, new Source(null, archivePath, entry)));
                            }
                        }
                }
                return _inArchives.TryGetValue(path, out var found) ? found : [];
            }
        }
    }

    private static readonly Dictionary<string, HashSet<string>> GameArchiveCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every file in the archives of the Data folder (Skyrim's own, the DLCs, Creation Club, and mods' when NAM runs in Mod Organizer).</summary>
    /// <summary>The files in the game's own archives: those in Data that no mod brings.</summary>
    private static HashSet<string> GameArchiveFiles(GameSetup setup, IReadOnlySet<string> modArchives)
    {
        lock (GameArchiveCache)
        {
            var key = $"{setup.DataFolder}|{modArchives.Count}";
            if (GameArchiveCache.TryGetValue(key, out var cached)) return cached;
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(setup.DataFolder))
                foreach (var archive in Directory.EnumerateFiles(setup.DataFolder, "*.bsa").Where(a => !modArchives.Contains(Path.GetFileName(a))))
                    if (ArchiveHelper.Open(archive) is { } reader)
                        foreach (var f in reader.Files) files.Add(f.Path.Replace('/', '\\').TrimStart('\\'));
            return GameArchiveCache[key] = files;
        }
    }

    /// <summary>Where a file the game part serves is: a loose file, or a file inside an archive (read from there in game).</summary>
    internal sealed record Source(string? Loose, string? Archive, string Entry)
    {
        /// <summary>Runs <paramref name="read"/> on the file; one inside an archive is read from a temporary copy that's deleted at once.</summary>
        public T? Read<T>(Func<string, T?> read)
        {
            if (Loose != null) return read(Loose);
            var entry = ArchiveHelper.Find(Archive!, Entry);
            if (entry == null) return default;
            var temp = Path.Combine(Path.GetTempPath(), "NAM faces", Guid.NewGuid().ToString("N") + Path.GetExtension(Entry));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                using (var src = entry.AsStream())
                using (var dst = File.Create(temp))
                    src.CopyTo(dst);
                return read(temp);
            }
            catch (IOException) { return default; }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    /// <summary>A file in a mod: loose, else in one of the archives the game loads with its plugins (null: it hasn't the file).</summary>
    private static Source? FindIn(ModSummary mod, string dataPath)
    {
        if (mod.Mod.IsGameDataFolder) return null;
        var loose = Path.Combine(mod.Mod.Path, dataPath);
        if (File.Exists(loose)) return new Source(loose, null, dataPath);
        foreach (var archive in ArchiveHelper.LoadedArchives(mod.Mod.Archives, mod.Plugins.Select(p => p.FileName).ToList()))
        {
            var path = Path.Combine(mod.Mod.Path, archive);
            if (ArchiveHelper.Find(path, dataPath) != null) return new Source(null, path, dataPath);
        }
        return null;
    }

    /// <summary>The face files and other files the game part serves, each straight from the mod it comes from.</summary>
    private sealed class Files(ListWriter writer, Func<string, bool> inGame, Func<string, Source?> otherModWith, Func<ModSummary, FormKey, Source, bool> usesAddOn,
        Func<string, Source?> resourceFile)
    {
        private readonly HashSet<string> _served = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<Source> _read = [];

        public int Count => _served.Count;

        /// <summary>
        /// Serves a face file at <paramref name="gamePath"/>. Returns where it is, or null. When it comes from an add-on
        /// (not the face mod's <paramref name="own"/> file), the face mod's own file goes with it, for when the add-on is off.
        /// </summary>
        public Source? Face(string entry, string? loose, string? archive, string gamePath, (string? Loose, string? Archive) own)
        {
            var source = Find(entry, loose, archive);
            if (source == null) return null;
            var addOn = (loose, archive) != own;
            if (_served.Add(gamePath)) writer.File(gamePath, source, addOn, addOn ? Find(entry, own.Loose, own.Archive) : null);
            return source;
        }

        private static Source? Find(string entry, string? loose, string? archive) =>
            loose != null && File.Exists(loose) ? new Source(loose, null, entry)
            : archive != null && ArchiveHelper.Find(archive, entry) != null ? new Source(null, archive, entry)
            : null;

        /// <summary>
        /// Serves a file a face uses from its mod, so it's there with the mod off. A file the game itself has (a vanilla
        /// texture the mod replaces) is left alone: the path is shared by every NPC, so serving it would change NPCs
        /// other than the picked ones. A file an enabled mod also has (a skin mod for the face mod, say) is that mod's
        /// when it's an add-on of the face mod: served while that mod is on, the face mod's own otherwise.
        /// </summary>
        public void FromMod(ModSummary mod, FormKey npc, string dataPath)
        {
            dataPath = NifTextures.NormalizeDataPath(dataPath);
            if (_served.Contains(dataPath) || inGame(dataPath)) return;
            var loose = Path.Combine(mod.Mod.Path, dataPath);
            Source? source = !mod.Mod.IsGameDataFolder && File.Exists(loose) ? new Source(loose, null, dataPath) : null;
            if (source == null)
                foreach (var archive in ArchiveHelper.LoadedArchives(mod.Mod.Archives, mod.Plugins.Select(p => p.FileName).ToList()))
                {
                    var path = Path.Combine(mod.Mod.Path, archive);
                    if (ArchiveHelper.Find(path, dataPath) != null) { source = new Source(null, path, dataPath); break; }
                }
            // Not the face mod's own file: from a mod its plugin is built on (a resource mod, on or off), else left to the game.
            if (source == null)
            {
                if (resourceFile(dataPath) is not { } fromResource) return;
                Serve(dataPath, fromResource);
                if (dataPath.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) TexturesOf(mod, npc, fromResource);
                return;
            }
            if (otherModWith(dataPath) is { } other && usesAddOn(mod, npc, other))
            {
                if (_served.Add(dataPath)) writer.File(dataPath, other, addOn: true, without: source);
            }
            else Serve(dataPath, source);
            if (dataPath.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) TexturesOf(mod, npc, source);
        }

        /// <summary>Serves what a mesh names (textures, physics settings) from the mod, and so on for meshes it names.</summary>
        public void TexturesOf(ModSummary mod, FormKey npc, Source nif)
        {
            if (!_read.Add(nif)) return;
            var files = NifCache.Files(nif);
            foreach (var file in files)
                FromMod(mod, npc, file);
        }

        private void Serve(string gamePath, Source source)
        {
            if (_served.Add(gamePath)) writer.File(gamePath, source);
        }
    }

    /// <summary>
    /// Records a look uses that aren't in the game (they come from a disabled mod's plugin), or come from the plugin of a
    /// mod a face is picked from: head parts, texture sets, hair colours, form lists and skins, described for the game
    /// part to make when they aren't in the game (it uses the plugin's own while it's on).
    /// </summary>
    internal sealed class FormList(RecordView records, Func<ModKey, bool> inGame, ListWriter writer, PicksReport report)
    {
        public FormList(ILinkCache<ISkyrimMod, ISkyrimModGetter> linkCache, Func<ModKey, bool> inGame, ListWriter writer, PicksReport report)
            : this(new RecordView(linkCache), inGame, writer, report) { }

        private readonly Dictionary<FormKey, IMajorRecordGetter> _needed = [];

        /// <summary>Where records are looked up: the files of the mod whose face is being saved.</summary>
        public RecordView Records { get; set; } = records;

        public int Count => _needed.Count;

        /// <summary>The NPC whose face is being saved (for <see cref="MissingPlugins"/>).</summary>
        public FormKey CurrentNpc { get; set; }

        /// <summary>Whether an installed mod (on or off) has this plugin; null: not asked.</summary>
        public Func<ModKey, bool>? Installed { get; init; }

        /// <summary>Plugins a face needs that no installed mod has, with the NPCs whose faces need them.</summary>
        public Dictionary<ModKey, HashSet<FormKey>> MissingPlugins { get; } = [];

        /// <summary>Notes a form a look uses, of the kind <paramref name="type"/>; returns its key for the list.</summary>
        public string Use(FormKey key, Type type)
        {
            Need(key, type);
            return Key(key);
        }

        /// <summary>Whether the game will have this form: in a plugin it loads, or made by NAM (noted here when it can be).</summary>
        public bool Has(FormKey key, Type type)
        {
            if (key.IsNull) return false;
            if (!FacePartLinks.Contains(type)) return inGame(key.ModKey);
            Need(key, type);
            return inGame(key.ModKey) || _needed.ContainsKey(key);
        }

        /// <summary>
        /// A colour in no plugin NAM can read (its mod isn't installed): made in game from the colour the face mesh was
        /// made with, under its own key.
        /// </summary>
        public void ColorFromFace(FormKey key, Func<System.Drawing.Color?> fromFace)
        {
            if (key.IsNull || _needed.ContainsKey(key) || inGame(key.ModKey) || Records.TryResolve(key, typeof(IColorRecordGetter), out _)) return;
            if (fromFace() is { } color) _needed[key] = new ColorRecord(key, SkyrimRelease.SkyrimSE) { Color = color };
        }

        /// <summary>
        /// Looked up by its kind: a look-up of any kind searches every kind of record in every plugin, which takes
        /// seconds in a big load order.
        /// </summary>
        private void Need(FormKey key, Type type)
        {
            if (key.IsNull || _needed.ContainsKey(key)) return;
            var inTheGame = inGame(key.ModKey);
            // The game's own plugins are always there. Any other plugin can be turned off or unchecked after Save, so what a face
            // uses from it is described: the game part makes it only when the game doesn't have it then.
            if (inTheGame && PluginNames.IsBaseMaster(key.ModKey.FileName)) return;
            var facePart = FacePartLinks.Contains(type);
            // While the plugin is on, the game has a record of another kind; turned off later, the NPC keeps its look from the game.
            if (!facePart && inTheGame) return;
            IMajorRecordGetter? record;
            if (!(facePart ? Records.TryResolve(key, type, out record) : Records.TryResolve(key, out record)))
            {
                if (inTheGame) return;
                if (Installed?.Invoke(key.ModKey) == false)
                {
                    if (!MissingPlugins.TryGetValue(key.ModKey, out var npcs)) MissingPlugins[key.ModKey] = npcs = [];
                    npcs.Add(CurrentNpc);
                    return;
                }
                report.Warnings.Add($"Couldn't find {key} in its plugin.");
                return;
            }
            if (!IsFacePart(record))
            {
                // A race: the NPC keeps its own, and Save says so for it.
                if (record is IRaceGetter) return;
                report.Warnings.Add($"{record.EditorID ?? key.ToString()} ({key}) only exists in a disabled mod, and NAM can't make that kind of record in game.");
                return;
            }
            _needed[key] = record;
            foreach (var link in record.EnumerateFormLinks()) Need(link.FormKey, link.Type);
        }

        /// <summary>The kinds of record a face is made of, and the only ones NAM makes in game.</summary>
        private static bool IsFacePart(IMajorRecordGetter record) =>
            record is IHeadPartGetter or ITextureSetGetter or IColorRecordGetter or IFormListGetter or IArmorGetter or IArmorAddonGetter;

        private static readonly HashSet<Type> FacePartLinks =
            [typeof(IHeadPartGetter), typeof(ITextureSetGetter), typeof(IColorRecordGetter), typeof(IFormListGetter), typeof(IArmorGetter), typeof(IArmorAddonGetter)];

        /// <summary>
        /// Every file a face's records use: its head parts, skin and textures, and the face parts those name. Races and
        /// other records they link to are left out; those link on to much of the game, and are never a face's own.
        /// </summary>
        public IEnumerable<string> AssetsOf(INpcGetter npc)
        {
            var seen = new HashSet<FormKey>();
            var stack = new Stack<IFormLinkGetter>(npc.HeadParts.Cast<IFormLinkGetter>().Append(npc.WornArmor).Append(npc.HeadTexture));
            while (stack.Count > 0)
            {
                var link = stack.Pop();
                if (link.IsNull || !seen.Add(link.FormKey) || !Records.TryResolve(link.FormKey, link.Type, out var record) || !IsFacePart(record)) continue;
                foreach (var asset in record.EnumerateAssetLinks(AssetLinkQuery.Listed))
                {
                    yield return asset.DataRelativePath.Path;
                    // A body part blended by weight is two meshes, "_0" (thin) and "_1" (heavy); the record names one.
                    if (record is IArmorAddonGetter && OtherWeight(asset.DataRelativePath.Path) is { } other) yield return other;
                }
                // Looked up only when it's a face part: the first look-up of each other kind of record reads every plugin.
                foreach (var child in record.EnumerateFormLinks())
                    if (FacePartLinks.Contains(child.Type)) stack.Push(child);
            }
        }

        /// <summary>"femalehands_1.nif" -> "femalehands_0.nif" and back; null for a mesh without a weight in its name.</summary>
        internal static string? OtherWeight(string path)
        {
            if (!path.EndsWith(".nif", StringComparison.OrdinalIgnoreCase) || path.Length < 7) return null;
            var at = path.Length - 6;
            if (path[at] != '_' || path[at + 1] is not ('0' or '1')) return null;
            return string.Concat(path.AsSpan(0, at + 1), path[at + 1] == '0' ? "1" : "0", path.AsSpan(at + 2));
        }

        public void WriteDefinitions()
        {
            foreach (var record in _needed.Values) writer.Form(record);
        }
    }

    /// <summary>The picks list, in the format NAM's game part reads.</summary>
    internal sealed class ListWriter
    {
        private readonly StringBuilder _files = new();
        private readonly StringBuilder _looks = new();
        private readonly StringBuilder _forms = new();

        /// <summary>NAM.log in NAM's saved-files folder, which the game part adds to.</summary>
        public string? Log { get; set; }

        /// <summary>The mod folder a served file is in (null: not in a mod, e.g. the game's Data folder).</summary>
        public Func<string, ModFolder?>? ModOf { get; init; }

        /// <summary>
        /// How the game part tells whether an add-on is on in the profile being played: Mod Organizer's ini (its
        /// selected profile) and profiles folder (that profile's mod list), or Vortex (what it deployed).
        /// </summary>
        public string? Mo2Ini { get; init; }
        public string? Mo2Profiles { get; init; }
        public bool Vortex { get; init; }

        public override string ToString() =>
            "# Written by NPC Appearance Manager. NAM's game part applies these picks when Skyrim starts.\n\n" +
            (Log == null ? "" : $"log = {Str(Log)}\n") +
            (Mo2Ini == null ? "" : $"mo2_ini = {Str(Mo2Ini)}\n") +
            (Mo2Profiles == null ? "" : $"mo2_profiles = {Str(Mo2Profiles)}\n") +
            (Vortex ? "vortex = true\n" : "") + "\n" +
            _files + _looks + _forms;

        /// <summary>A served file, from a face mod or an add-on, used in game whether its mod is enabled or disabled.</summary>
        public void File(string gamePath, Source source, bool addOn = false, Source? without = null)
        {
            _files.Append("[[files]]\ngame = ").Append(Str(gamePath)).Append("\nfrom = ").Append(Str(source.Loose ?? source.Archive!)).Append('\n');
            if (source.Archive != null) _files.Append("entry = ").Append(Str(source.Entry)).Append('\n');
            var path = source.Loose ?? source.Archive!;
            var mod = ModOf?.Invoke(path);
            if (mod is { NexusId: { } id })
                _files.Append("mod_id = ").Append(id).Append("\nin_mod = ").Append(Str(Path.GetRelativePath(mod.Path, path))).Append('\n');
            // An add-on's file is served like any other, whether its mod is enabled or disabled (as face mods' files are).
            _files.Append('\n');
        }

        /// <summary>
        /// A picked NPC's look. With a ticked add-on's plugin patch, the look is the patch's (used whether its mod is enabled
        /// or disabled).
        /// </summary>
        public void Look(FormKey target, INpcGetter source, FormList forms, bool raceBody, IReadOnlyList<string> faces, FormKey? speaksAs, string? name,
            IReadOnlyList<FormKey>? bodyRaces = null, IReadOnlySet<string>? faceShapes = null)
        {
            var s = _looks.Append("[[looks]]\ntarget = ").Append(Str(Key(target))).Append('\n');
            // Its face files: the game part leaves the NPC as it is when one of them can't be found.
            s.Append("faces = [").Append(string.Join(", ", faces.Select(Str))).Append("]\n");
            // The shapes its face mesh is made of: the game part checks the head drawn in game has them.
            if (faceShapes is { Count: > 0 })
                s.Append("face_shapes = [").Append(string.Join(", ", faceShapes.Order(StringComparer.OrdinalIgnoreCase).Select(Str))).Append("]\n");
            s.Append("head_parts = [").Append(string.Join(", ", source.HeadParts.Where(h => !h.IsNull).Select(h => Str(forms.Use(h.FormKey, typeof(IHeadPartGetter)))))).Append("]\n");
            // A hair colour the game won't have is left out: the NPC keeps its own, rather than the whole look.
            if (forms.Has(source.HairColor.FormKey, typeof(IColorRecordGetter))) Ref(s, "hair_color", source.HairColor.FormKey, typeof(IColorRecordGetter), forms);
            if (raceBody) s.Append("skin = \"none\"\n");
            else Ref(s, "skin", source.WornArmor.FormKey, typeof(IArmorGetter), forms);
            if (!raceBody && !source.WornArmor.IsNull && bodyRaces is { Count: > 0 })
                s.Append("body_races = [").Append(string.Join(", ", bodyRaces.Select(r => Str(Key(r))))).Append("]\n");
            Ref(s, "head_texture", source.HeadTexture.FormKey, typeof(ITextureSetGetter), forms);
            Ref(s, "race", source.Race.FormKey, typeof(IRaceGetter), forms);
            if (speaksAs is { } v) Ref(s, "speaks_as", v, typeof(IVoiceTypeGetter), forms);
            s.Append("height = ").Append(Num(source.Height)).Append('\n');
            s.Append("weight = ").Append(Num(source.Weight)).Append('\n');
            s.Append("female = ").Append(IsFemale(source) ? "true" : "false").Append('\n');
            if (source.TextureLighting is { } c) s.Append($"body_tint = [{c.R}, {c.G}, {c.B}]\n");
            if (name != null) s.Append("name = ").Append(Str(name)).Append('\n');
            s.Append('\n');
        }

        public void Rename(FormKey target, string name) =>
            _looks.Append("[[looks]]\ntarget = ").Append(Str(Key(target))).Append("\nname = ").Append(Str(name)).Append("\n\n");

        public void Form(IMajorRecordGetter record)
        {
            var s = _forms.Append("[[forms]]\nkey = ").Append(Str(Key(record.FormKey))).Append('\n');
            // Face meshes name each shape after its head part, so a made head part needs its own name.
            if (record.EditorID is { Length: > 0 } editorId) s.Append("editor_id = ").Append(Str(editorId)).Append('\n');
            switch (record)
            {
                case IHeadPartGetter part:
                    s.Append("type = \"HDPT\"\n");
                    s.Append("model = ").Append(Str(part.Model?.File.GivenPath ?? "")).Append('\n');
                    s.Append("part_type = ").Append((int)(part.Type ?? HeadPart.TypeEnum.Misc)).Append('\n');
                    s.Append("flags = ").Append((int)part.Flags).Append('\n');
                    Link(s, "texture_set", part.TextureSet.FormKey);
                    Link(s, "color", part.Color.FormKey);
                    Link(s, "valid_races", part.ValidRaces.FormKey);
                    var tris = new string[3];
                    foreach (var p in part.Parts)
                    {
                        var index = p.PartType switch { Part.PartTypeEnum.RaceMorph => 0, Part.PartTypeEnum.Tri => 1, Part.PartTypeEnum.ChargenMorph => 2, _ => -1 };
                        if (index >= 0) tris[index] = p.FileName?.GivenPath ?? "";
                    }
                    s.Append("tris = [").Append(string.Join(", ", tris.Select(t => Str(t ?? "")))).Append("]\n");
                    s.Append("extra_parts = [").Append(string.Join(", ", part.ExtraParts.Where(x => !x.IsNull).Select(x => Str(Key(x.FormKey))))).Append("]\n");
                    break;
                case ITextureSetGetter set:
                    s.Append("type = \"TXST\"\n");
                    s.Append("textures = [").Append(string.Join(", ", new[]
                    {
                        set.Diffuse, set.NormalOrGloss, set.EnvironmentMaskOrSubsurfaceTint, set.GlowOrDetailMap,
                        set.Height, set.Environment, set.Multilayer, set.BacklightMaskOrSpecular,
                    }.Select(t => Str(t?.GivenPath ?? "")))).Append("]\n");
                    // A texture set may have no flags at all; the game then reads them as none.
                    s.Append("flags = ").Append((int)(set.Flags ?? 0)).Append('\n');
                    break;
                case IColorRecordGetter color:
                    s.Append("type = \"CLFM\"\n");
                    s.Append($"rgb = [{color.Color.R}, {color.Color.G}, {color.Color.B}]\n");
                    s.Append("flags = ").Append(color.Playable ? 1 : 0).Append('\n');
                    break;
                case IFormListGetter list:
                    s.Append("type = \"FLST\"\n");
                    s.Append("forms = [").Append(string.Join(", ", list.Items.Where(x => !x.IsNull).Select(x => Str(Key(x.FormKey))))).Append("]\n");
                    break;
                case IArmorGetter armor:
                    s.Append("type = \"ARMO\"\n");
                    Link(s, "race", armor.Race.FormKey);
                    s.Append("slots = ").Append((uint)(armor.BodyTemplate?.FirstPersonFlags ?? 0)).Append('\n');
                    s.Append("armor_type = ").Append((int)(armor.BodyTemplate?.ArmorType ?? ArmorType.Clothing)).Append('\n');
                    s.Append("addons = [").Append(string.Join(", ", armor.Armature.Where(x => !x.IsNull).Select(x => Str(Key(x.FormKey))))).Append("]\n");
                    break;
                case IArmorAddonGetter addon:
                    s.Append("type = \"ARMA\"\n");
                    Link(s, "race", addon.Race.FormKey);
                    s.Append("slots = ").Append((uint)(addon.BodyTemplate?.FirstPersonFlags ?? 0)).Append('\n');
                    s.Append("models = [").Append(Str(addon.WorldModel?.Male?.File.GivenPath ?? "")).Append(", ").Append(Str(addon.WorldModel?.Female?.File.GivenPath ?? "")).Append("]\n");
                    s.Append("models_1st = [").Append(Str(addon.FirstPersonModel?.Male?.File.GivenPath ?? "")).Append(", ").Append(Str(addon.FirstPersonModel?.Female?.File.GivenPath ?? "")).Append("]\n");
                    s.Append("skins = [").Append(Str(KeyOrEmpty(addon.SkinTexture?.Male?.FormKey))).Append(", ").Append(Str(KeyOrEmpty(addon.SkinTexture?.Female?.FormKey))).Append("]\n");
                    s.Append($"priorities = [{addon.Priority.Male}, {addon.Priority.Female}]\n");
                    // Whether the body blends between its thin and heavy meshes by the NPC's weight.
                    s.Append($"weight_slider = [{(addon.WeightSliderEnabled.Male ? "true" : "false")}, {(addon.WeightSliderEnabled.Female ? "true" : "false")}]\n");
                    s.Append("detection_sound = ").Append(addon.DetectionSoundValue).Append('\n');
                    s.Append("weapon_adjust = ").Append(Num(addon.WeaponAdjust)).Append('\n');
                    s.Append("additional_races = [").Append(string.Join(", ", addon.AdditionalRaces.Where(x => !x.IsNull).Select(x => Str(Key(x.FormKey))))).Append("]\n");
                    break;
            }
            s.Append('\n');
        }

        private static string KeyOrEmpty(FormKey? key) => key is { IsNull: false } k ? Key(k) : "";

        private static void Ref(StringBuilder s, string field, FormKey key, Type type, FormList forms)
        {
            if (!key.IsNull) s.Append(field).Append(" = ").Append(Str(forms.Use(key, type))).Append('\n');
        }

        private static void Link(StringBuilder s, string field, FormKey key)
        {
            if (!key.IsNull) s.Append(field).Append(" = ").Append(Str(Key(key))).Append('\n');
        }

        private static string Num(float value) => value.ToString("0.0#####", CultureInfo.InvariantCulture);

        private static string Str(string value)
        {
            var b = new StringBuilder("\"");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '\\': b.Append(@"\\"); break;
                    case '"': b.Append("\\\""); break;
                    case < ' ': b.Append($"\\u{(int)c:X4}"); break;
                    default: b.Append(c); break;
                }
            }
            return b.Append('"').ToString();
        }
    }
}
