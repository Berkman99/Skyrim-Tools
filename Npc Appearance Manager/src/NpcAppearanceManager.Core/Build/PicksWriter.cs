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
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;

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

    /// <summary>The folder of the picks profile being saved: its picks list and own skin faces go there (null: <see cref="SavedFolder"/>, "Default").</summary>
    public string? ListFolder { get; init; }

    /// <summary>The add-ons of the picked faces (null: none), and the ones you ticked for Save's question (<see cref="AddOnScan.Key"/>).</summary>
    public AddOnScan? AddOns { get; init; }
    public IReadOnlySet<string> AddOnTicks { get; init; } = new HashSet<string>();

    /// <summary>The add-ons Save's question has shown before, ticked or not (<see cref="AddOnScan.Key"/>).</summary>
    public IReadOnlySet<string> AddOnsAsked { get; init; } = new HashSet<string>();

    /// <summary>The mods as NAM read them (their plugins and masters), to tell which face mod an add-on belongs to.</summary>
    public IReadOnlyList<ModSummary> Mods { get; init; } = [];

    /// <summary>
    /// "Use own skin": the NPCs it can be for (your picks, teal faces and copies; null: none). Those whose face mod is in
    /// <see cref="OwnSkinMods"/> get the game's normal face and body skin instead of their face mod's, where it fits.
    /// </summary>
    public IReadOnlySet<FormKey>? OwnSkin { get; init; }

    /// <summary>"Use own skin": the face mods ticked for it in Settings.</summary>
    public IReadOnlySet<string> OwnSkinMods { get; init; } = new HashSet<string>();

    /// <summary>What earlier Saves found, by <see cref="OwnSkinKey"/>. A face whose mod isn't ticked is only checked when it isn't known yet.</summary>
    public IReadOnlyDictionary<string, OwnSkinFit> OwnSkinKnown { get; init; } = new Dictionary<string, OwnSkinFit>();

    /// <summary>How "Use own skin" remembers a face: its mod and its NPC ("mod|NPC").</summary>
    public static string OwnSkinKey(string mod, FormKey npc) => mod + "|" + npc;

    /// <summary>The NPCs you set (picks, teal mods' faces, copies): always written, whatever the game shows now.</summary>
    public IReadOnlySet<FormKey>? Yours { get; init; }

    /// <summary>
    /// NPCs a "Don't use" mod has a face for (not set by you): each of their other faces, highest priority first, with
    /// its mod's folder name ("" for the NPC's original, always there). All are written; in game the game part uses the
    /// one from the highest mod that's on in the profile being played, so a Save is the same in every profile.
    /// </summary>
    public IReadOnlyDictionary<FormKey, IReadOnlyList<(NpcLook Look, string Mod)>>? NextInLine { get; init; }

    /// <summary>"Exclude height": no height is written, so picked NPCs keep the one they have in the game.</summary>
    public bool ExcludeHeight { get; init; }
}

public sealed class PicksReport
{
    public int NpcsChanged { get; set; }
    public int FacesCopied { get; set; }
    public int NpcsRenamed { get; set; }
    public int FilesServed { get; set; }
    public int FormsMade { get; set; }
    public List<string> Warnings { get; } = [];

    /// <summary>"Use own skin": what this Save found for each face it checked, by <see cref="PicksRequest.OwnSkinKey"/>.</summary>
    public Dictionary<string, OwnSkinFit> OwnSkinChecked { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long each part of Save took, for NAM.log.</summary>
    public List<(string Step, double Seconds)> Timings { get; } = [];

    /// <summary>Face meshes read this Save, and reads that came from what earlier Saves remembered.</summary>
    public int MeshesRead { get; set; }
    public int MeshesReused { get; set; }

    /// <summary>Add-ons Save hasn't asked about yet, by face mod: nothing was written; ask, then <see cref="Finish"/> (none
    /// ticked) or save again.</summary>
    public List<AddOnGroup> Questions { get; } = [];

    /// <summary>With <see cref="Questions"/>: writes the list as worked out, each add-on asked about left out.</summary>
    public Action? Finish { get; set; }

    /// <summary>Every add-on looked at that looks like another face mod's face ("face mod|add-on"), asked about or not.</summary>
    public HashSet<string> LikelyNotAddOns { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Writes the list of picks NAM's game part applies when Skyrim starts. For each picked NPC the
/// list holds the face files to load (straight from the picked mod: its loose files, or files inside its archives, which
/// the game part reads from there) and the look values of the record that goes with that face. The head parts, skins and
/// the like a face takes from its own mod are described too, with the files they use served from that mod, so the face
/// still works when the mod is turned off after Save (the game part makes what isn't in the game). Which mods
/// are on doesn't matter.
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
        var listFolder = request.ListFolder ?? request.SavedFolder;
        Directory.CreateDirectory(listFolder);
        NifCache.Begin(request.SavedFolder); // meshes read by earlier Saves aren't read again

        // NPCs to write: everything you set, and of the others those that differ from what the game shows.
        var entries = request.Index.Npcs.ToDictionary(n => n.FormKey);
        var picks = PicksToWrite(request.Index, request.Choices, report.Warnings, request.Yours);
        // Each face written: the picks, then every face next in line of a "Don't use" mod's NPCs (tagged with its mod).
        var work = new List<(FormKey Npc, NpcLook Look, string? Mod)>();
        foreach (var npc in request.NextInLine?.Keys ?? []) picks.Remove(npc);
        work.AddRange(picks.Select(p => (p.Key, p.Value, (string?)null)));
        foreach (var (npc, faces) in request.NextInLine ?? new Dictionary<FormKey, IReadOnlyList<(NpcLook, string)>>())
            work.AddRange(faces.Select(f => (npc, f.Look, (string?)f.Mod)));
        var written = work.Select(w => w.Look).ToList();
        // "Use own skin" faces are written once and kept while in use: those this Save's list doesn't use are deleted once
        // it's written (with it off, none are left).
        var ownSkinFolder = Path.Combine(listFolder, OwnSkin.FolderName);
        var ownSkinUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Took("picks");

        // Plugins: the load order, plus those of disabled mods faces are picked from, and the unchecked plugins with NPCs
        // of every other mod, enabled or disabled (an add-on's plugin counts either way, as face mods' do). Only read, for
        // their records.
        progress?.Report(NamText.Get("Summary · Save / Reading plugins"));
        bool InGame(ModKey plugin) => setup.IsActive(plugin.FileName);
        // The mods faces are picked from whose plugins aren't in the game: a disabled mod, or an enabled one with its plugin
        // unchecked (only those plugins). Both are read the same way.
        var disabledMods = written.Select(l => l.Source).Distinct()
            .Select(s => !s.Mod.IsEnabled ? s : s.Mod.IsGameDataFolder ? null : new ModSummary
            {
                Mod = s.Mod, Kind = s.Kind, FaceFileCount = s.FaceFileCount, FacesInArchives = s.FacesInArchives, FacePlugins = s.FacePlugins,
                Plugins = s.Plugins.Where(p => !InGame(ModKey.FromFileName(p.FileName))).ToList(),
            })
            .OfType<ModSummary>().Where(s => !s.Mod.IsEnabled || s.Plugins.Count > 0).ToList();
        var pickedMods = written.Select(l => l.Source.Mod.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
        var resources = Resources(written.Select(l => l.Source).Where(s => !s.Mod.IsGameDataFolder).Distinct(), request.Mods, setup);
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
        var npcOwners = written.Select(l => l.FaceNpc.ModKey).Where(k => !InGame(k)).Distinct()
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
        var pickedFolders = written.Select(l => l.Source.Mod.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modArchives = setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.Archives).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gameArchives = GameArchiveFiles(setup, modArchives);
        var deployed = setup.IsVortex ? Vortex.ReadDeployment(setup.GameFolder)?.Files : null;
        bool GameHas(string path) => gameArchives.Contains(path)
            || (!setup.IsMo2 && File.Exists(Path.Combine(setup.DataFolder, path)) && deployed?.ContainsKey(path) != true);
        // A file in the game's own archives (a race's head mesh, say), or null.
        var gameFiles = new Dictionary<string, Source?>(StringComparer.OrdinalIgnoreCase);
        Source? GameFile(string path) => gameFiles.TryGetValue(path, out var found) ? found : gameFiles[path] = !gameArchives.Contains(path) ? null
            : Directory.EnumerateFiles(setup.DataFolder, "*.bsa").Where(a => !modArchives.Contains(Path.GetFileName(a)))
                .Where(a => ArchiveHelper.Find(a, path) != null).Select(a => new Source(null, a, path)).LastOrDefault();

        // The mods no face is picked from (enabled or disabled), highest priority first: one that has a file of a picked
        // face's (a skin mod for the face mod, say) is an add-on for it. A loose file wins over any archive's, as in the game.
        var otherMods = setup.AllMods.Where(m => !m.IsGameDataFolder && !m.TopLevelFiles.Any(OutputMarker.IsMarkerFile) && !pickedFolders.Contains(m.Path)).ToList();
        // Most mods have none of the folders a face's files are in: each folder is looked for once in every mod, and a
        // file only in the mods that have its folder (thousands of mods, hundreds of files).
        // What's found is remembered for the next Save (for every mod, so picking from another mod doesn't start over).
        var index = ModFileIndex.For(setup);
        index.BeginSave();
        ModFileIndex.LookupSeconds = 0;
        ModFileIndex.Lookups = 0;
        var isOther = otherMods.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Source? OtherModWith(string path)
        {
            if (index.FoldersWith(Path.GetDirectoryName(path) ?? "").FirstOrDefault(f => isOther.Contains(f) && index.HasFile(f, path)) is { } folder)
                return new Source(Path.Combine(folder, path), null, path);
            return index.InArchives(path).FirstOrDefault(a => isOther.Contains(a.Mod)).Source;
        }
        // Which mod the game takes a file from with your mod list: the enabled mod with the highest priority that has it
        // loose, else the archives (yours or the game's), as NAM.log's game part names them. Null: none has it.
        var modByPath = setup.AllMods.GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var winners = new Dictionary<string, (string Who, Source File)?>(StringComparer.OrdinalIgnoreCase);
        (string Who, Source File)? WinnerOf(string path)
        {
            if (winners.TryGetValue(path, out var known)) return known;
            (string Who, Source File)? found = null;
            var loose = index.FoldersWith(Path.GetDirectoryName(path) ?? "").Where(f => index.HasFile(f, path))
                .Select(f => modByPath.GetValueOrDefault(f)).OfType<ModFolder>().Where(m => m.IsEnabled && !m.IsGameDataFolder).MaxBy(m => m.Priority);
            if (loose != null) found = (loose.Name, new Source(Path.Combine(loose.Path, path), null, path));
            else if (File.Exists(Path.Combine(setup.DataFolder, path)) && !setup.IsMo2) found = ("Skyrim's Data folder", new Source(Path.Combine(setup.DataFolder, path), null, path));
            else if ((index.InArchives(path).Where(a => modByPath.GetValueOrDefault(a.Mod)?.IsEnabled == true).Select(a => a.Source).LastOrDefault() ?? GameFile(path)) is { } archived)
                found = ("the game's archives", archived);
            return winners[path] = found;
        }
        // The textures a body mesh is drawn with, read once per Save.
        var bodyMeshTextures = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        // Its body as the game draws it: the pieces of its body skin (its own, its face's, or its race's) for its race and
        // sex, every texture they're drawn with, and the mod each comes from with your mod list.
        // planned: the files this NPC's Save already lists with where they come from (NAM serves them from the face's mods).
        List<string> BodyFiles(IFormLinkGetter<IArmorGetter> worn, FormKey raceKey, bool female, RecordView records, IReadOnlySet<string> planned,
            IReadOnlyList<FormKey>? fitRaces = null)
        {
            var lines = new List<string>();
            if (!records.TryResolve<IRaceGetter>(raceKey, out var race)) return lines;
            var skinKey = !worn.IsNull ? worn.FormKey : race.Skin.FormKey;
            if (skinKey.IsNull || !records.TryResolve<IArmorGetter>(skinKey, out var skin)) return lines;
            var races = new HashSet<FormKey> { raceKey };
            if (!race.ArmorRace.IsNull) races.Add(race.ArmorRace.FormKey);
            var textures = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var pieces = new List<string> { $"body skin: {skinKey}" };
            var addons = skin.Armature.Select(a => records.TryResolve<IArmorAddonGetter>(a.FormKey, out var piece) ? piece : null).OfType<IArmorAddonGetter>().ToList();
            foreach (var addon in PiecesShown(addons, races, fitRaces))
            {
                var own = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var mesh = "";
                if ((female ? addon.WorldModel?.Female : addon.WorldModel?.Male)?.File.DataRelativePath.Path is { Length: > 0 } model)
                {
                    mesh = NifTextures.NormalizeDataPath(model);
                    if (!mesh.StartsWith(@"meshes\", StringComparison.OrdinalIgnoreCase)) mesh = @"meshes\" + mesh;
                    if (!bodyMeshTextures.TryGetValue(mesh, out var named))
                        bodyMeshTextures[mesh] = named = WinnerOf(mesh) is { } nif ? nif.File.Read(NifTextures.Read) ?? [] : [];
                    own.UnionWith(named.Where(t => !t.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)));
                    // The mesh goes in the list of its files with their mods, as its textures do.
                    textures.Add(mesh);
                }
                var set = female ? addon.SkinTexture?.Female : addon.SkinTexture?.Male;
                if (set is { IsNull: false } && records.TryResolve<ITextureSetGetter>(set.FormKey, out var textureSet))
                    foreach (var asset in textureSet.EnumerateAssetLinks(AssetLinkQuery.Listed)) own.Add(NifTextures.Normalize(asset.DataRelativePath.Path));
                textures.UnionWith(own);
                // The slots it fills (30 + the flag's place), the mesh and every texture it's drawn with.
                var flags = (uint)(addon.BodyTemplate?.FirstPersonFlags ?? 0);
                var slots = Enumerable.Range(0, 32).Where(i => (flags & (1u << i)) != 0).Select(i => (30 + i).ToString());
                pieces.Add($"body piece: {addon.FormKey}; slots {string.Join(" ", slots)}; mesh {mesh}; textures {string.Join(", ", own)}");
            }
            textures.RemoveWhere(planned.Contains);
            foreach (var group in textures.GroupBy(t => WinnerOf(t)?.Who))
                lines.AddRange(group.Key != null ? [$"body: from {group.Key}: {string.Join(", ", group)}"]
                    : group.Select(t => $"body: no mod that's on has: {Path.GetFileName(t)}: {t}"));
            lines.AddRange(pieces);
            return lines;
        }
        // A file the game, or any installed mod (on or off, loose or in its archives), has.
        bool AnyoneHas(string path) => GameHas(path) || File.Exists(Path.Combine(setup.DataFolder, path))
            || index.FoldersWith(Path.GetDirectoryName(path) ?? "").Any(f => index.HasFile(f, path))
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
        // A file of a resource mod's is served from it, whichever mods are on.
        // Then from the mods that have the face mod's other hair, eyes and head part files (its resource mods however
        // they're linked), the one with the most of them first.
        Source? ResourceFile(ModSummary face, string path)
        {
            foreach (var mod in resourceMods)
                if (FindIn(mod, path) is { } source) return source;
            foreach (var mod in ResourceModsOf(setup, cache, face.Mod))
                if (FindIn(mod, path) is { } source) return source;
            // Else from whichever installed mod has it, on or off: the face mesh names every file the face uses.
            return HolderOf(setup, cache, face.Mod, path) is { } holder ? FindIn(holder, path) : null;
        }
        var files = new Files(writer, GameHas, OtherModWith, UsesFile, ResourceFile) { AnyoneHas = AnyoneHas };
        // A plugin no installed mod has: its faces are counted, and Save says so once for the plugin.
        var installedPlugins = request.Mods.SelectMany(m => m.Plugins).Select(p => p.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var forms = new FormList(all, InGame, writer, report)
        {
            Installed = plugin => InGame(plugin) || installedPlugins.Contains(plugin.FileName),
        };
        Took("game archives");

        // The NPC's versions in the game, the winning one first. An NPC whose own mod is off is written too, by that mod's own
        // record of it: the game part skips it while it isn't there, and it has its face as soon as the mod is on.
        List<IModContext<ISkyrimMod, ISkyrimModGetter, INpc, INpcGetter>> TargetsOf(FormKey npc)
        {
            var found = linkCache.ResolveAllContexts<INpc, INpcGetter>(npc).ToList();
            return InGame(npc.ModKey) ? found.Where(c => InGame(c.ModKey)).ToList() : found.Where(c => c.ModKey == npc.ModKey).ToList();
        }

        int n = 0;
        // Where the time for faces goes, for NAM.log.
        var parts = new Dictionary<string, double>();
        var lap = new System.Diagnostics.Stopwatch();
        void Lap(string part)
        {
            parts[part] = parts.GetValueOrDefault(part) + lap.Elapsed.TotalSeconds;
            lap.Restart();
        }
        var saved = new Dictionary<string, List<string>>();
        var opened = SaveRecord.Opened();
        foreach (var (npcKey, look, nextMod) in work)
        {
            ct.ThrowIfCancellationRequested();
            lap.Restart();
            if (++n % 50 == 1) progress?.Report(NamText.Get("Summary · Save / Saving NPC", ("number", n), ("count", work.Count)));
            // A face next in line: its files and look are tagged with its mod, for the game part to choose from.
            writer.Choice = nextMod == null ? null : (npcKey, nextMod);
            files.Tag = nextMod == null ? "" : $"{npcKey}|{nextMod}";
            var name = entries.TryGetValue(npcKey, out var entry) ? entry.DisplayName : npcKey.ToString();
            var copy = look.Npc != npcKey;
            files.StartFace();
            var notes = new List<string>();
            var mark = writer.Mark;

            var targets = TargetsOf(npcKey);
            if (targets.Count == 0)
            {
                report.Warnings.Add($"Skipped {name} ({npcKey}): its record isn't in the game.");
                continue;
            }

            Lap("records");
            // Face files, at the paths the game uses for this NPC: the picked mod's, with its add-ons in.
            var faceFiles = request.AddOns?.Apply(look, request.AddOnTicks) ?? look.Faces;
            var ownFiles = look.Faces;
            // With "Use own skin" the face mesh is served once its race is known: with the race's normal skin in it.
            // Checked where its mod is ticked, or where it isn't known yet whether your skin fits it (for Settings' list).
            var ownSkinKey = PicksRequest.OwnSkinKey(look.ModName, npcKey);
            var ownSkinTicked = request.OwnSkinMods.Contains(look.ModName);
            var ownSkin = request.OwnSkin?.Contains(npcKey) == true && (ownSkinTicked || !request.OwnSkinKnown.ContainsKey(ownSkinKey));
            // A face made for another NPC is served once it names this NPC's own face tint (see OwnSkin.WithTint).
            var borrowed = look.FaceNpc != npcKey;
            var nif = files.Face(FaceGenPaths.NifPath(look.FaceNpc), faceFiles.NifLoosePath, faceFiles.NifArchive, FaceGenPaths.NifPath(npcKey), (ownFiles.NifLoosePath, ownFiles.NifArchive),
                serve: !ownSkin && !borrowed);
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

            Lap("face files");
            // The face's records come from its own mod's files.
            var view = ViewFor(look.Source.Mod);
            forms.Records = view;
            forms.CurrentNpc = npcKey;

            var own = Appearance(look, nif, view, InGame, disabledPlugins, report, name);
            if (own == null) continue;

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
                    notes.Add($"look from {version.Plugin.FileName} ({patchMod}) while that mod is on");
                    break;
                }
            }

            // What the face's SkyPatcher lines give the NPC with it, as SkyPatcher leaves it in game.
            if (look.SkyPatcher is { } changes)
            {
                var same = ReferenceEquals(source, own);
                var target = look.LookOf != null ? targets[0].Record : null;
                own = WithSkyPatcher(own, changes, target);
                notes.Add($"with its {(changes.FromRecast ? "Recast" : "SkyPatcher")} changes");
                source = same ? own : WithSkyPatcher(source, changes, target);
            }

            Lap("look and patches");
            // A copied face never changes the NPC's race. A picked face keeps the NPC's race only when its own race
            // isn't in the game (its plugin can't load). A hair colour no plugin has comes from the face mesh.
            var ownRace = targets[0].Record.Race.FormKey;
            IReadOnlyList<FormKey>? bodyRaces = null;
            // A picked face with a race of a mod's own is written both ways: with that race, used while the race's mod is on,
            // and on the NPC's own race, used while it's off. Which one the game gets is settled when it starts, never by Save.
            INpcGetter? withRace = null, onOwnRace = null;
            IReadOnlyList<FormKey>? RacesOfBody(FormKey faceRace) =>
                view.TryResolve<IRaceGetter>(faceRace, out var race) && !race.ArmorRace.IsNull ? [faceRace, race.ArmorRace.FormKey] : [faceRace];
            if (!copy && !source.Race.IsNull && source.Race.FormKey != ownRace && !OriginalSources.IsGamePlugin(source.Race.FormKey.ModKey.FileName))
            {
                withRace = source;
                onOwnRace = ForRace(source, ownRace, view);
            }
            if (!source.Race.IsNull && source.Race.FormKey != ownRace && (copy || !forms.Has(source.Race.FormKey, typeof(IRaceGetter))))
            {
                // The races its body was made for (the face's and the one it takes armor pieces of): in game, the body's
                // pieces for those fit the NPC's race too.
                var faceRace = source.Race.FormKey;
                bodyRaces = RacesOfBody(faceRace);
                source = ForRace(source, ownRace, view);
                notes.Add($"made for race {faceRace}, given to race {ownRace}");
                // The face mod's own look, used while a patch's mod is off, gets what the face's race gives it too.
                if (patchMod != null) own = ForRace(own, ownRace, view);
                if (!copy) report.Warnings.Add($"{name} ({npcKey}) keeps its own race while the mod with the race {look.ModName}'s face was made for is off.");
            }
            forms.ColorFromFace(source.HairColor.FormKey, () => NifCache.HairTint(nif));

            // "Use own skin", as player-skin patches do: a face mesh with skin files of its own gets its race's normal head
            // skin in it (one already on the game's files stays as it is), and a body skin the face brings is dropped, so
            // the race's is used. The face skin on the record is never changed. Khajiit, Argonians and faces with a head of
            // their own (one that doesn't lay its skin out as the game's head does) keep theirs.
            bool RaceBody(INpcGetter face) => UsesRaceBody(copy, face) ||
                // A face without a body of its own on an NPC a face mod's SkyPatcher lines give a body in game (Girls of
                // Riften's Haelga): the race's body, as the face was made for, not that mod's.
                face.WornArmor.IsNull && entry != null && entry.Looks.Any(l => l.SkyPatcher is { InGame: true, SetsSkin: true, FromRecast: false });
            // Only a body skin of a mod's own changes with own skin: one of the game's (an old or a vampire NPC's, say) stays.
            static bool OwnBody(INpcGetter face) => !face.WornArmor.IsNull && !PluginNames.IsBaseMaster(face.WornArmor.FormKey.ModKey.FileName);
            var raceBody = RaceBody(source);
            var dropsBody = false;
            if (ownSkin)
            {
                var race = view.TryResolve<IRaceGetter>(source.Race.FormKey, out var r) ? r : null;
                var gameHead = race == null ? null : OwnSkin.GameHeadMesh(race, IsFemale(source), view) is { } headMesh ? GameFile(headMesh) : null;
                var gameLayout = race != null && !OwnSkin.IsBeast(race) && gameHead != null ? OwnSkin.SameSkinLayout(nif, gameHead) : (bool?)null;
                var fits = gameLayout == true;
                lock (report.OwnSkinChecked) report.OwnSkinChecked[ownSkinKey] =
                    gameLayout == false ? OwnSkinFit.OwnHead : fits && !OwnSkin.HasGameSkin(nif, GameHas) ? OwnSkinFit.Fits : OwnSkinFit.Other;
                if (fits && !ownSkinTicked) notes.Add($"own skin: not ticked for {look.ModName} in Settings, keeps its face mod's skin");
                else if (fits)
                {
                    if (!OwnSkin.HasGameSkin(nif, GameHas))
                    {
                        var headSkin = race == null ? null : OwnSkin.HeadSkin(race, IsFemale(source), view);
                        if (headSkin != null && OwnSkin.Make(nif, headSkin, GameHas, ownSkinFolder, ownSkinUsed) is { } skinned)
                        {
                            nif = skinned;
                            notes.Add("own skin");
                        }
                        else report.Warnings.Add($"{name} ({npcKey}) from {look.ModName} keeps its face mod's face skin: NAM couldn't find its race's normal skin, or its face mesh has no head skin.");
                    }
                    else notes.Add("own skin: its face mesh already uses the game's skin files");
                    dropsBody = true;
                    if (OwnBody(source)) raceBody = true;
                }
                // "Use own skin" is on but not used for this face: why, so NAM.log says it.
                else notes.Add(race != null && OwnSkin.IsBeast(race) ? "own skin: not for Khajiit and Argonians, keeps its face mod's skin"
                    : race != null && gameHead != null ? "own skin: not for a custom head, keeps its face mod's head skin"
                    : $"own skin left out: its race {source.Race.FormKey} {(race == null ? "isn't in the game" : "has no normal head mesh to take the skin of")}, keeps its face mod's head skin");
            }
            if (borrowed)
            {
                if (OwnSkin.WithTint(nif, FaceGenPaths.DdsPath(npcKey), ownSkinFolder, ownSkinUsed) is { } tinted)
                {
                    if (tinted != nif) notes.Add($"its face mesh, made for {look.FaceNpc}, names its own face tint");
                    nif = tinted;
                }
                else report.Warnings.Add($"{name} ({npcKey}) from {look.ModName}: its face mesh, made for {look.FaceNpc}, can't be read, so it may show that NPC's face tint in game (a neck seam).");
            }
            if (ownSkin || borrowed) files.ServeFace(FaceGenPaths.NifPath(npcKey), nif);

            Lap("race and own skin");
            // Textures the face mesh uses that nothing installed has: the face shows pink in game.
            var noTexture = MissingTextures(nif, AnyoneHas);
            if (noTexture.Count > 0)
                report.Warnings.Add($"{name} ({npcKey}) from {look.ModName}: its face uses {noTexture.Count} texture{(noTexture.Count == 1 ? "" : "s")} no installed mod has ({string.Join(", ", noTexture.Select(Path.GetFileName))}). Those parts may show pink or look wrong in game.");

            Lap("missing textures");
            var faceShapes = NifCache.Shapes(nif);
            // A Recast face's own RaceMenu overlays are painted with it (Recast leaves NPCs NAM gives a face alone).
            var paintOwn = look.SkyPatcher?.Overlays is { Count: > 0 };
            Lap("face shapes");
            // An opposite-sex copy keeps the NPC's own voice on its record, so the game picks the same lines; the game
            // part plays each line from the new sex's voice instead, or unvoiced when that voice has no recording of it.
            // A copied face brings its NPC's body; one without a body of its own gets its race's, as in the game. The
            // NPC's own body may be made for another race or sex, and then has no pieces the game can draw.
            var speaksAs = (copy || (look.LookOf != null && look.SkyPatcher?.Voice == null)) && IsFemale(source) != IsFemale(targets[0].Record) ? source.Voice.FormKey : (FormKey?)null;
            var newName = request.Names.GetValueOrDefault(npcKey);
            // Which body skin it gets, and why: what meets its head at the neck in game.
            notes.Add(raceBody
                ? (source.WornArmor.IsNull
                    ? "body: its face brings no body skin of its own, so it gets its race's normal body (your skin mods' files)"
                    : $"body: its race's normal body (your skin mods' files) instead of its face's own body skin {source.WornArmor.FormKey}, as own skin gives it")
                : source.WornArmor.IsNull
                    ? "body: its face brings no body skin, so it uses your skin"
                    : $"body: its face's own body skin {source.WornArmor.FormKey}");
            bool BodyOf(INpcGetter face) => RaceBody(face) || dropsBody && OwnBody(face);
            writer.Look(npcKey, onOwnRace ?? source, forms,
                raceBody: onOwnRace != null ? BodyOf(onOwnRace) : raceBody,
                withRace: withRace == null ? null : (withRace, BodyOf(withRace), InGame(withRace.Race.FormKey.ModKey)),
                height: !request.ExcludeHeight,
                faces: dds == null ? [FaceGenPaths.NifPath(npcKey)] : [FaceGenPaths.NifPath(npcKey), FaceGenPaths.DdsPath(npcKey)],
                speaksAs: speaksAs,
                voice: look.SkyPatcher?.Voice,
                name: newName ?? look.SkyPatcher?.Name,
                renamed: newName != null,
                bodyRaces: withRace != null ? RacesOfBody(withRace.Race.FormKey) : bodyRaces,
                faceShapes: faceShapes,
                paintOverlays: paintOwn ? look.SkyPatcher!.Overlays : null);

            Lap("look written");
            // The overlays a Recast face is painted with: their textures from its mod's folder, so they're there with it off.
            if (paintOwn)
                foreach (var layer in look.SkyPatcher!.Overlays!)
                {
                    var texture = NifTextures.NormalizeDataPath(layer.Texture);
                    files.FromMod(look.Source, look.Npc, texture.StartsWith(@"textures\", StringComparison.OrdinalIgnoreCase) ? texture : @"textures\" + texture);
                }
            // What this face uses comes from its mod's folder, so it's there with the mod turned off (now or later).
            // With a patch's or the face race's parts in, those too (from the face mod's folder, where it has them).
            foreach (var asset in forms.AssetsOf(own).Concat(ReferenceEquals(source, own) ? [] : forms.AssetsOf(source))
                         .Concat(onOwnRace == null ? [] : forms.AssetsOf(onOwnRace)))
                files.FromMod(look.Source, look.Npc, asset);
            Lap("parts' files");
            files.TexturesOf(look.Source, look.Npc, nif);
            Lap("face textures");

            if (copy) report.FacesCopied++;
            else if (nextMod == null) report.NpcsChanged++;
            notes.AddRange(files.Summary());
            NamLog.Write($"Save: {name} ({npcKey}) ← {(copy ? $"face of {look.Npc} from " : "")}{look.ModName}{(nextMod != null ? $" (next in line: {nextMod})" : "")}: " +
                         $"{files.Own} file{(files.Own == 1 ? "" : "s")} from it{(notes.Count > 0 ? "; " + string.Join("; ", notes) : "")}.");
            // Everything this face's Save handed the game part, kept for NAM.log (written now for NPCs you opened,
            // otherwise when you open the NPC; a missing file is already named on the line above).
            // How its face is drawn, for the game part to compare with what it draws: each hair shape's colour, as stored
            // in the face mesh the game gets.
            var drawn = NifCache.ShapeHairTints(nif).OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase)
                .Select(t => $"hair colour on {t.Key.ToLowerInvariant()}: {t.Value.R}, {t.Value.G}, {t.Value.B}").ToList();
            // Its body's files and their mods, for the game part to compare with what it draws.
            var body = BodyFiles(raceBody ? new FormLink<IArmorGetter>() : source.WornArmor,
                source.Race.FormKey, IsFemale(source), view, files.Record.Select(f => NifTextures.NormalizeDataPath(f.File)).ToHashSet(StringComparer.OrdinalIgnoreCase),
                raceBody || source.WornArmor.IsNull ? null : bodyRaces);
            var record = Record(look, nextMod, files.Record, writer.Since(mark), notes, drawn, body);
            if (!saved.TryGetValue(npcKey.ToString(), out var kept)) saved[npcKey.ToString()] = kept = [];
            kept.AddRange(record);
            if (opened.Contains(npcKey.ToString()))
                foreach (var line in record) NamLog.Write(line);
        }
        writer.Choice = null;
        files.Tag = "";
        report.NpcsChanged += request.NextInLine?.Count ?? 0;
        SaveRecord.Store(saved, listFolder);

        Took($"{work.Count} faces");
        report.Timings.AddRange(parts.OrderByDescending(p => p.Value).Select(p => ($"  of which {p.Key}", p.Value)));
        report.Timings.Add(($"  (looking for {ModFileIndex.Lookups} folders in every mod", ModFileIndex.LookupSeconds));

        // Renames of NPCs whose face stays.
        foreach (var (npcKey, newName) in request.Names.Where(x => !work.Any(w => w.Npc == x.Key)))
        {
            if (TargetsOf(npcKey).Count == 0)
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
            // Everything is worked out as if each add-on asked about isn't one: you answer, and when you tick none the list
            // is written as it is, without working it all out again.
            report.Finish = Finish;
            return report;
        }
        Finish();
        return report;

        void Finish()
        {
        foreach (var (plugin, npcs) in forms.MissingPlugins.OrderBy(p => p.Key.FileName.String, StringComparer.OrdinalIgnoreCase))
            report.Warnings.Add($"{npcs.Count} face{(npcs.Count == 1 ? "" : "s")} need {plugin.FileName}, which no installed mod has. Those NPCs keep their look from the game.");

        forms.WriteDefinitions();

        progress?.Report(NamText.Get("Summary · Save / Writing picks list"));
        var listPath = Path.Combine(listFolder, ListFile);
        var temp = listPath + ".tmp"; // the game never sees half a list
        File.WriteAllText(temp, writer.ToString(), new UTF8Encoding(false));
        File.Move(temp, listPath, overwrite: true);
        OwnSkin.DeleteUnused(ownSkinFolder, ownSkinUsed);
        report.FilesServed = files.Count;
        report.FormsMade = forms.Count;
        NifCache.End();
        report.MeshesRead = NifCache.Read;
        report.MeshesReused = NifCache.Reused;
        Took("writing");
        progress?.Report(NamText.Get("Summary · Save / Done"));
        }
    }

    /// <summary>
    /// The faces Save writes: every NPC you set (<paramref name="yours"/>: your picks, teal mods' faces and copies), whatever
    /// the game shows now, so a Save comes out the same in every profile; and of the others, those whose face differs from
    /// what the game shows now (a "Don't use" mod's NPCs) and the original of an NPC left out of the choices.
    /// </summary>
    public static Dictionary<FormKey, NpcLook> PicksToWrite(NpcIndex index, IReadOnlyDictionary<FormKey, NpcLook> choices, List<string>? warnings = null,
        IReadOnlySet<FormKey>? yours = null)
    {
        var entries = index.Npcs.ToDictionary(n => n.FormKey);
        var picks = new Dictionary<FormKey, NpcLook>();
        foreach (var (key, look) in choices)
        {
            var always = yours?.Contains(key) == true;
            if (!always && look.Npc == key && entries.TryGetValue(key, out var e) && e.DefaultLook == look) continue;
            if (!always && look.Npc == key && entries.TryGetValue(key, out var e2) && e2.DefaultLook == null && look == e2.Original) continue;
            picks[key] = look;
        }
        // An NPC missing from the choices has its original picked: written when the game shows another face now, and
        // always when you picked it and a face mod has a face for it.
        foreach (var entry in index.Npcs.Where(n => !choices.ContainsKey(n.FormKey)
                     && (n.DefaultLook != null || yours?.Contains(n.FormKey) == true && n.Looks.Any(l => l != n.Original))))
        {
            if (entry.DefaultLook == null) { if (entry.Original != null) picks[entry.FormKey] = entry.Original; continue; }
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
    /// A look with what SkyPatcher's lines give the NPC, as SkyPatcher leaves it: a look it copies onto
    /// <paramref name="target"/> brings the face, head parts, hair colour, body tint, height and weight, and the NPC keeps its
    /// own race, sex and body; then each value the lines set.
    /// </summary>
    internal static INpcGetter WithSkyPatcher(INpcGetter look, SkyPatcher.Changes changes, INpcGetter? target)
    {
        var npc = look.DeepCopy();
        static void SetFemale(Npc npc, bool female)
        {
            if (female) npc.Configuration.Flags |= NpcConfiguration.Flag.Female;
            else npc.Configuration.Flags &= ~NpcConfiguration.Flag.Female;
        }
        if (target != null)
        {
            npc.Race.SetTo(target.Race.FormKey);
            SetFemale(npc, IsFemale(target));
            npc.WornArmor.SetTo(target.WornArmor.FormKey);
        }
        if (changes.Race is { } race) npc.Race.SetTo(race);
        if (changes.Female is { } female) SetFemale(npc, female);
        if (changes.SetsSkin)
        {
            if (changes.Skin is { } skin) npc.WornArmor.SetTo(skin);
            else npc.WornArmor.Clear();
        }
        if (changes.Height is { } height) npc.Height = height;
        if (changes.Weight is { } weight) npc.Weight = weight;
        if (changes.HairColor is { } hair) npc.HairColor.SetTo(hair);
        if (changes.Voice is { } voice) npc.Voice.SetTo(voice);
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

    /// <summary>
    /// The pieces of a body skin an NPC shows: those for its race, or with a face made for another race
    /// (<paramref name="faceRaces"/>), the ones the face's owner shows. The game part does the same (FitBody in Looks.cpp).
    /// </summary>
    internal static List<IArmorAddonGetter> PiecesShown(IReadOnlyList<IArmorAddonGetter> pieces, IReadOnlyCollection<FormKey> npcRaces, IReadOnlyCollection<FormKey>? faceRaces)
    {
        List<IArmorAddonGetter> For(IReadOnlyCollection<FormKey> races) =>
            pieces.Where(p => races.Contains(p.Race.FormKey) || p.AdditionalRaces.Any(r => races.Contains(r.FormKey))).ToList();
        return faceRaces is { Count: > 0 } && For(faceRaces) is { Count: > 0 } shown ? shown : For(npcRaces);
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

        // Face files only: the version whose head parts the face mesh was made with, of every installed mod, on or off
        // (Pandorable's alternative faces go with Pandorable's NPCs). When two fit as well, one in the game comes first,
        // then one from a mod faces are picked from.
        var versions = all.OrderBy(c => inGame(c.ModKey) ? 0 : disabledPlugins.Contains(c.ModKey) ? 1 : 2).ToList();
        var shapes = NifCache.Shapes(nif);
        var best = shapes == null ? null
            : FaceMeshParts.Best(versions, c => c.Record, shapes, HeadPartsOf(records));
        if (best == null)
        {
            report.Warnings.Add($"{name} ({look.Npc}): no plugin has the head parts {look.ModName}'s face was made with, so hair or brows may not match the face.");
            best = versions.FirstOrDefault();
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

    private static readonly Dictionary<string, IReadOnlyList<ModFolder>> ResourceModCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The installed mods (on or off) that have the files a face mod's own hair, eyes and other head parts name, when the
    /// face mod and the game haven't: its resource mods, however they're linked (a resource mod's plugin needn't be a
    /// master). The mod with the most of them first; a file two of them have is taken from the first.
    /// </summary>
    public static IReadOnlyList<ModFolder> ResourceModsOf(GameSetup setup, PluginCache cache, ModFolder faceMod)
    {
        if (faceMod.IsGameDataFolder) return [];
        lock (ResourceModCache)
        {
            if (ResourceModCache.TryGetValue(faceMod.Path, out var known)) return known;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? path)
            {
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(NifTextures.NormalizeDataPath(path));
            }
            foreach (var plugin in faceMod.Plugins)
            {
                if (cache.GetByPath(faceMod.PluginPath(plugin)) is not { } mod) continue;
                foreach (var part in mod.HeadParts)
                {
                    Add(part.Model?.File.DataRelativePath.Path);
                    foreach (var p in part.Parts) Add(p.FileName?.DataRelativePath.Path);
                }
                foreach (var set in mod.TextureSets)
                    foreach (var t in new[] { set.Diffuse, set.NormalOrGloss, set.EnvironmentMaskOrSubsurfaceTint, set.GlowOrDetailMap,
                                 set.Height, set.Environment, set.Multilayer, set.BacklightMaskOrSpecular })
                        Add(t?.DataRelativePath.Path);
            }
            var modArchives = setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.Archives).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var gameArchives = GameArchiveFiles(setup, modArchives);
            var index = ModFileIndex.For(setup);
            var faceArchives = ArchiveHelper.LoadedArchives(faceMod.Archives, faceMod.Plugins.ToList())
                .Select(a => Path.Combine(faceMod.Path, a)).ToList();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (gameArchives.Contains(path) || File.Exists(Path.Combine(faceMod.Path, path))
                    || faceArchives.Any(a => ArchiveHelper.Find(a, path) != null)) continue;
                var having = index.FoldersWith(Path.GetDirectoryName(path) ?? "").Where(f => index.HasFile(f, path))
                    .Concat(index.InArchives(path).Select(a => a.Mod))
                    .Where(f => !f.Equals(faceMod.Path, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var folder in having) counts[folder] = counts.GetValueOrDefault(folder) + 1;
            }
            var byPath = setup.AllMods.ToDictionary(m => m.Path, StringComparer.OrdinalIgnoreCase);
            return ResourceModCache[faceMod.Path] = counts.Where(c => byPath.ContainsKey(c.Key))
                .Select(c => (Mod: byPath[c.Key], Count: c.Value))
                .OrderByDescending(x => x.Count).ThenByDescending(x => x.Mod.Priority)
                .Select(x => x.Mod).ToList();
        }
    }

    /// <summary>
    /// The installed mod (on or off) a face's file comes from when neither its face mod nor the game has it: of the mods
    /// with the file, the face mod's resource mod with the most of its files, else an enabled one, else the highest
    /// priority one. Null when no installed mod has it.
    /// </summary>
    public static ModFolder? HolderOf(GameSetup setup, PluginCache cache, ModFolder faceMod, string dataPath)
    {
        dataPath = NifTextures.NormalizeDataPath(dataPath);
        if (dataPath.Length == 0 || FindIn(faceMod, dataPath) != null) return null;
        var modArchives = setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.Archives).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (GameArchiveFiles(setup, modArchives).Contains(dataPath) || (!setup.IsMo2 && File.Exists(Path.Combine(setup.DataFolder, dataPath)))) return null;
        var index = ModFileIndex.For(setup);
        var having = index.FoldersWith(Path.GetDirectoryName(dataPath) ?? "").Where(f => index.HasFile(f, dataPath))
            .Concat(index.InArchives(dataPath).Select(a => a.Mod))
            .Where(f => !f.Equals(faceMod.Path, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (having.Count == 0) return null;
        return ResourceModsOf(setup, cache, faceMod).FirstOrDefault(m => having.Contains(m.Path))
            ?? setup.AllMods.Where(m => having.Contains(m.Path)).OrderByDescending(m => m.IsEnabled).ThenByDescending(m => m.Priority).FirstOrDefault();
    }

    /// <summary>Who has a face's file, for NAM.log: its face mod, the game, another installed mod (on or off), or null when none.</summary>
    public static string? WhoHas(GameSetup setup, PluginCache cache, ModFolder faceMod, string dataPath)
    {
        dataPath = NifTextures.NormalizeDataPath(dataPath);
        if (dataPath.Length == 0) return null;
        if (FindIn(faceMod, dataPath) != null) return faceMod.Name;
        var modArchives = setup.AllMods.Where(m => !m.IsGameDataFolder).SelectMany(m => m.Archives).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (GameArchiveFiles(setup, modArchives).Contains(dataPath) || (!setup.IsMo2 && File.Exists(Path.Combine(setup.DataFolder, dataPath)))) return "the game";
        return HolderOf(setup, cache, faceMod, dataPath) is { } holder ? holder.Name + (holder.IsEnabled ? "" : " (off)") : null;
    }

    /// <summary>The mods that are on whose loose copies of these files the game uses: for each file, the highest priority one that has it.</summary>
    public static IReadOnlyList<ModFolder> LooseWinners(GameSetup setup, IEnumerable<string> dataPaths)
    {
        var index = ModFileIndex.For(setup);
        var on = setup.Mods.Where(m => !m.IsGameDataFolder).GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return dataPaths.Where(p => !Path.IsPathRooted(p)).Select(NifTextures.NormalizeDataPath).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => index.FoldersWith(Path.GetDirectoryName(p) ?? "").Where(f => on.ContainsKey(f) && index.HasFile(f, p)).Select(f => on[f]).MaxBy(m => m.Priority))
            .OfType<ModFolder>().Distinct().ToList();
    }

    /// <summary>The mods <see cref="HolderOf"/> gives for the files a face mesh names, each once.</summary>
    public static IReadOnlyList<ModFolder> HoldersOf(GameSetup setup, PluginCache cache, ModFolder faceMod, IEnumerable<string> dataPaths) =>
        faceMod.IsGameDataFolder ? []
            : dataPaths.Select(p => HolderOf(setup, cache, faceMod, p)).OfType<ModFolder>().Distinct().ToList();

    /// <summary>A file in a mod, on or off: loose, else in the archives of its plugins.</summary>
    private static Source? FindIn(ModFolder mod, string dataPath)
    {
        var loose = Path.Combine(mod.Path, dataPath);
        if (File.Exists(loose)) return new Source(loose, null, dataPath);
        foreach (var archive in ArchiveHelper.LoadedArchives(mod.Archives, mod.Plugins.ToList()))
        {
            var path = Path.Combine(mod.Path, archive);
            if (ArchiveHelper.Find(path, dataPath) != null) return new Source(null, path, dataPath);
        }
        return null;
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
    /// <summary>Your mods changed while NAM is open: the next Save looks at their folders and archives again.</summary>
    public static void ForgetModFiles()
    {
        ModFileIndex.Forget();
        lock (ResourceModCache) ResourceModCache.Clear();
    }

    private sealed class ModFileIndex
    {
        private static ModFileIndex? _current;

        public static void Forget() => _current = null;

        private readonly string _key;
        private readonly List<ModFolder> _mods;
        private readonly Dictionary<string, string[]> _foldersWith = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, List<(string Mod, Source Source)>>? _inArchives;

        /// <summary>Time spent looking for folders in every mod, and how many folders, for NAM.log.</summary>
        public static double LookupSeconds;
        public static int Lookups;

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
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var steps = dir.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                    _foldersWith[dir] = having = _mods.AsParallel().AsOrdered().Select(m => m.Path).Where(f => Has(f, steps)).ToArray();
                    LookupSeconds += clock.Elapsed.TotalSeconds;
                    Lookups++;
                }
                return having;
            }
        }

        // Each folder's subfolders in each mod, read once: most mods don't have a face's folders, and are ruled out by the
        // first or second step without reading the disk again.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _subfolders = new(StringComparer.OrdinalIgnoreCase);

        private bool Has(string mod, string[] steps)
        {
            var at = mod;
            foreach (var step in steps)
            {
                if (!Subfolders(at).Contains(step)) return false;
                at = Path.Combine(at, step);
            }
            return true;
        }

        private HashSet<string> Subfolders(string folder) => _subfolders.GetOrAdd(folder, f =>
        {
            try { return Directory.EnumerateDirectories(f).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase); }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        });

        // Each folder's files, read once a Save (a mod's files can change between Saves): a file is then looked up in
        // memory, however many faces use it.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _files = new(StringComparer.OrdinalIgnoreCase);

        public void BeginSave() => _files.Clear();

        /// <summary>Whether the mod has the file loose (in its folder <paramref name="mod"/>).</summary>
        public bool HasFile(string mod, string path)
        {
            var full = Path.Combine(mod, path);
            var folder = Path.GetDirectoryName(full);
            if (folder == null) return false;
            return _files.GetOrAdd(folder, f =>
            {
                try { return Directory.EnumerateFiles(f).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase); }
                catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
                catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
            }).Contains(Path.GetFileName(full));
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
    internal static HashSet<string> GameArchiveFiles(GameSetup setup, IReadOnlySet<string> modArchives)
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
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); return default; }
            finally
            {
                try { File.Delete(temp); } catch (IOException failure) { Core.Logging.NamLog.Failed(failure); }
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
        Func<ModSummary, string, Source?> resourceFile)
    {
        private readonly HashSet<string> _served = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(string, Source)> _read = [];

        public int Count => _served.Count;

        /// <summary>For NAM.log: the current face's files out of the ordinary (from an add-on, another mod, or none), and how many came from its mod.</summary>
        public List<string> Notes { get; } = [];

        /// <summary>Whether the game or any installed mod has a file (for NAM.log: a file nothing has is named).</summary>
        public Func<string, bool>? AnyoneHas { get; init; }
        public int Own { get; set; }
        private readonly Dictionary<string, string?> _how = new(StringComparer.OrdinalIgnoreCase);
        private string ModName(Source source) => writer.ModOf?.Invoke(source.Loose ?? source.Archive!)?.Name ?? Path.GetFileName(source.Archive ?? source.Loose ?? "");

        /// <summary>For NAM.log: every file of the current face, with where it came from (null: its own mod).</summary>
        public List<(string File, string? How)> Record { get; } = [];

        private void Note(string key, string? note)
        {
            Record.Add((Tag.Length == 0 ? key : key[(Tag.Length + 1)..], note));
            _how[key] = note;
            if (note == null) Own++;
            else Notes.Add(note);
        }

        /// <summary>The notes, a count per mod ("7 from Exquisite NPC - Assets"), and the files left to the game by name.</summary>
        public IEnumerable<string> Summary() =>
            Notes.Where(n => n.StartsWith("from ", StringComparison.Ordinal)).GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Count()} {g.Key}")
                .Concat(Notes.Where(n => !n.StartsWith("from ", StringComparison.Ordinal)).GroupBy(n => n[..(n.IndexOf(": ", StringComparison.Ordinal) + 2)])
                    .Select(g => g.Key + string.Join(", ", g.Select(n => n[g.Key.Length..]).Distinct(StringComparer.OrdinalIgnoreCase))));

        /// <summary>A face starts: its notes start over.</summary>
        public void StartFace()
        {
            Notes.Clear();
            Record.Clear();
            Own = 0;
        }

        /// <summary>The face next in line being written ("" for none): its files are listed apart from every other face's.</summary>
        public string Tag { get; set; } = "";

        /// <summary>A file's place among those served: next-in-line faces each have their own.</summary>
        private string Key(string gamePath) => Tag.Length == 0 ? gamePath : Tag + "|" + gamePath;

        /// <summary>
        /// Serves a face file at <paramref name="gamePath"/>. Returns where it is, or null. When it comes from an add-on
        /// (not the face mod's <paramref name="own"/> file), the face mod's own file goes with it, for when the add-on is off.
        /// </summary>
        public Source? Face(string entry, string? loose, string? archive, string gamePath, (string? Loose, string? Archive) own, bool serve = true)
        {
            var source = Find(entry, loose, archive);
            if (source == null) return null;
            var addOn = (loose, archive) != own;
            if (serve && _served.Add(Key(gamePath))) writer.File(gamePath, source, addOn, addOn ? Find(entry, own.Loose, own.Archive) : null);
            Note(Key(gamePath), addOn ? $"from add-on {ModName(source)}" : null);
            return source;
        }

        /// <summary>Serves a face file found by <see cref="Face"/> with serve off (or made from it) at <paramref name="gamePath"/>.</summary>
        public void ServeFace(string gamePath, Source source) => Serve(gamePath, source);

        private static Source? Find(string entry, string? loose, string? archive) =>
            loose != null && File.Exists(loose) ? new Source(loose, null, entry)
            : archive != null && ArchiveHelper.Find(archive, entry) != null ? new Source(null, archive, entry)
            : null;

        /// <summary>
        /// Serves a file a face uses from its mod, so it's there with the mod off. A file the game itself has (a vanilla
        /// texture the mod replaces) is left alone: the path is shared by every NPC, so serving it would change NPCs
        /// other than the picked ones. A file another mod has too is that mod's when you ticked it as an add-on of the face
        /// mod, else the face mod's own. Which mods are on never matters.
        /// </summary>
        public void FromMod(ModSummary mod, FormKey npc, string dataPath)
        {
            dataPath = NifTextures.NormalizeDataPath(dataPath);
            if (inGame(dataPath))
            {
                Record.Add((dataPath, "the game's own file, left to it"));
                return;
            }
            if (_served.Contains(Key(dataPath)) || _how.ContainsKey(Key(dataPath)))
            {
                if (_how.TryGetValue(Key(dataPath), out var known)) Note(Key(dataPath), known);
                return;
            }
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
                if (resourceFile(mod, dataPath) is not { } fromResource)
                {
                    Note(Key(dataPath), AnyoneHas?.Invoke(dataPath) != false ? "from your mod list (the game shows the file it gives)" : "no installed mod has: " + Path.GetFileName(dataPath));
                    return;
                }
                Note(Key(dataPath), $"from {ModName(fromResource)}");
                Serve(dataPath, fromResource);
                if (dataPath.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) TexturesOf(mod, npc, fromResource);
                return;
            }
            if (otherModWith(dataPath) is { } other && usesAddOn(mod, npc, other))
            {
                Note(Key(dataPath), $"from add-on {ModName(other)}");
                if (_served.Add(Key(dataPath))) writer.File(dataPath, other, addOn: true, without: source);
            }
            else
            {
                Note(Key(dataPath), null);
                Serve(dataPath, source);
            }
            if (dataPath.EndsWith(".nif", StringComparison.OrdinalIgnoreCase)) TexturesOf(mod, npc, source);
        }

        /// <summary>Serves what a mesh names (textures, physics settings) from the mod, and so on for meshes it names.</summary>
        public void TexturesOf(ModSummary mod, FormKey npc, Source nif)
        {
            if (!_read.Add((Tag, nif))) return;
            var files = NifCache.Files(nif);
            foreach (var file in files)
                FromMod(mod, npc, file);
        }

        private void Serve(string gamePath, Source source)
        {
            if (_served.Add(Key(gamePath))) writer.File(gamePath, source);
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
            // Only ever looked up by kind: the first look-up of any kind reads every record of every plugin (seconds, on
            // each Save). One that isn't of a kind NAM makes (nor a race) counts as one NAM can't make.
            IMajorRecordGetter? record = null;
            var found = facePart ? Records.TryResolve(key, type, out record)
                : FacePartLinks.Append(typeof(IRaceGetter)).Any(kind => Records.TryResolve(key, kind, out record));
            if (!found && !facePart && !inTheGame && Installed?.Invoke(key.ModKey) != false)
            {
                report.Warnings.Add($"{key} only exists in a disabled mod, and NAM can't make that kind of record in game.");
                return;
            }
            if (!found || record == null)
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
    /// <summary>One face's Save for NAM.log: its files grouped by where they came from, then what the game part gets.</summary>
    private static List<string> Record(NpcLook look, string? nextMod, List<(string File, string? How)> files, string handedOver, IReadOnlyList<string> decided,
        IReadOnlyList<string>? drawn = null, IReadOnlyList<string>? body = null)
    {
        var who = nextMod == null ? $"face from {look.ModName}" : $"next-in-line face from {nextMod}";
        // What Save decided for it and why (own skin, its body, its race...), so its record has the reasons with the files.
        var reasons = decided.Select(d => $"  Save, {who}, decided: {d}").ToList();
        var lines = files.GroupBy(f => f.How ?? $"from {look.ModName}")
            .Select(g => $"  Save, {who}: {g.Key}: {string.Join(", ", g.Select(f => f.File).Distinct(StringComparer.OrdinalIgnoreCase))}").ToList();
        lines.InsertRange(0, reasons);
        lines.AddRange((drawn ?? []).Select(d => $"  Save, {who}, drawn: {d}"));
        lines.AddRange((body ?? []).Select(b => $"  Save, {who}, {b}"));
        lines.AddRange(SaveRecord.Blocks(handedOver).Select(b => $"  Save, {who}, for the game: {b}"));
        return lines;
    }

    internal sealed class ListWriter
    {
        private readonly StringBuilder _files = new();
        private readonly StringBuilder _looks = new();
        private readonly StringBuilder _forms = new();

        /// <summary>Where the looks and records written so far end (for NAM.log: what one NPC's Save handed over).</summary>
        public (int Looks, int Forms) Mark => (_looks.Length, _forms.Length);

        /// <summary>The looks and records written since <paramref name="mark"/>.</summary>
        public string Since((int Looks, int Forms) mark) => _looks.ToString(mark.Looks, _looks.Length - mark.Looks) + _forms.ToString(mark.Forms, _forms.Length - mark.Forms);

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

        /// <summary>
        /// The face next in line being written (null: none): its files and look say which NPC and mod, and the game part
        /// uses only those of the NPC's highest mod that's on.
        /// </summary>
        public (FormKey Npc, string Mod)? Choice { get; set; }

        private void Tag(StringBuilder s)
        {
            if (Choice is { } c) s.Append("choice = ").Append(Str(Key(c.Npc))).Append("\nchoice_mod = ").Append(Str(c.Mod)).Append('\n');
        }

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
            Tag(_files);
            _files.Append('\n');
        }

        /// <summary>
        /// A picked NPC's look. With a ticked add-on's plugin patch, the look is the patch's (used whether its mod is enabled
        /// or disabled).
        /// </summary>
        public void Look(FormKey target, INpcGetter source, FormList forms, bool raceBody, IReadOnlyList<string> faces, FormKey? speaksAs, string? name,
            IReadOnlyList<FormKey>? bodyRaces = null, IReadOnlySet<string>? faceShapes = null, bool height = true, FormKey? voice = null,
            IReadOnlyList<Recast.Layer>? paintOverlays = null, bool renamed = false, (INpcGetter Face, bool RaceBody, bool On)? withRace = null)
        {
            var s = _looks.Append("[[looks]]\ntarget = ").Append(Str(Key(target))).Append('\n');
            Tag(s);
            // Its face files: the game part leaves the NPC as it is when one of them can't be found.
            s.Append("faces = [").Append(string.Join(", ", faces.Select(Str))).Append("]\n");
            // The shapes its face mesh is made of: the game part checks the head drawn in game has them.
            if (faceShapes is { Count: > 0 })
                s.Append("face_shapes = [").Append(string.Join(", ", faceShapes.Order(StringComparer.OrdinalIgnoreCase).Select(Str))).Append("]\n");
            if (paintOverlays is { Count: > 0 })
                s.Append("paint_overlays = [").Append(string.Join(", ", paintOverlays.Select(l =>
                    $"{{ node = {Str(l.Slot)}, texture = {Str(l.Texture)}{(l.Tint is { } t ? $", tint = {t}" : "")}, alpha = {Num(l.Alpha)} }}"))).Append("]\n");
            s.Append("head_parts = [").Append(string.Join(", ", source.HeadParts.Where(h => !h.IsNull).Select(h => Str(forms.Use(h.FormKey, typeof(IHeadPartGetter)))))).Append("]\n");
            // A hair colour the game won't have is left out: the NPC keeps its own, rather than the whole look.
            if (forms.Has(source.HairColor.FormKey, typeof(IColorRecordGetter))) Ref(s, "hair_color", source.HairColor.FormKey, typeof(IColorRecordGetter), forms);
            if (raceBody) s.Append("skin = \"none\"\n");
            else Ref(s, "skin", source.WornArmor.FormKey, typeof(IArmorGetter), forms);
            if (!raceBody && !source.WornArmor.IsNull && bodyRaces is { Count: > 0 })
                s.Append("body_races = [").Append(string.Join(", ", bodyRaces.Select(r => Str(Key(r))))).Append("]\n");
            Ref(s, "head_texture", source.HeadTexture.FormKey, typeof(ITextureSetGetter), forms);
            Ref(s, "race", source.Race.FormKey, typeof(IRaceGetter), forms);
            // The same look with a mod's own race: the game part uses these instead of the ones above while that race is in the game.
            if (withRace is { } custom)
                s.Append("with_race = { race = ").Append(Str(Key(custom.Face.Race.FormKey)))
                    .Append(", head_parts = [").Append(string.Join(", ", custom.Face.HeadParts.Where(h => !h.IsNull).Select(h => Str(forms.Use(h.FormKey, typeof(IHeadPartGetter))))))
                    .Append("], skin = ").Append(Str(custom.RaceBody ? "none" : custom.Face.WornArmor.IsNull ? "" : forms.Use(custom.Face.WornArmor.FormKey, typeof(IArmorGetter))))
                    .Append(", head_texture = ").Append(Str(custom.Face.HeadTexture.IsNull ? "" : forms.Use(custom.Face.HeadTexture.FormKey, typeof(ITextureSetGetter))))
                    .Append(", body_races = [], on = ").Append(custom.On ? "true" : "false").Append(" }\n"); // on: at this Save
            if (speaksAs is { } v) Ref(s, "speaks_as", v, typeof(IVoiceTypeGetter), forms);
            if (voice is { } own) Ref(s, "voice", own, typeof(IVoiceTypeGetter), forms);
            if (height) s.Append("height = ").Append(Num(source.Height)).Append('\n');
            s.Append("weight = ").Append(Num(source.Weight)).Append('\n');
            s.Append("female = ").Append(IsFemale(source) ? "true" : "false").Append('\n');
            if (source.TextureLighting is { } c) s.Append($"body_tint = [{c.R}, {c.G}, {c.B}]\n");
            if (name != null) s.Append("name = ").Append(Str(name)).Append('\n');
            // A name you gave: Recast's and SkyPatcher's names for it are left out in game, as with a face.
            if (renamed) s.Append("renamed = true\n");
            s.Append('\n');
        }

        public void Rename(FormKey target, string name)
        {
            _looks.Append("[[looks]]\ntarget = ").Append(Str(Key(target))).Append("\nname = ").Append(Str(name)).Append("\nrenamed = true\n\n");
        }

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
