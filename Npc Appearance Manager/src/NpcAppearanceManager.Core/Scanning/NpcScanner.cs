using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// Reads every mod with faces and builds the list of NPCs with all their available looks, which look the game shows
/// right now, and what each mod is (overhaul, NPC mod or both).
/// </summary>
public static class NpcScanner
{
    public static NpcIndex Scan(GameSetup setup, IReadOnlyList<ModSummary> mods, IReadOnlyList<ModSummary> allMods, PluginCache plugins,
        IProgress<string>? progress = null, CancellationToken ct = default, LoadTimings? timings = null)
    {
        timings?.Start("Reading mods with faces");
        var loadOrderIndex = setup.LoadOrder.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);
        var activePlugins = setup.LoadOrder.Select(k => k.FileName.String).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var looksByNpc = new Dictionary<FormKey, List<NpcLook>>();
        var details = new Dictionary<string, ModDetails>(StringComparer.OrdinalIgnoreCase);
        // No manager: loose faces in Data that a plugin's NPC edit has claimed (the plugin loading last that changes the look).
        var looseClaimed = new HashSet<string>();
        // NPCs a mod only adds to give their look to others through SkyPatcher: not NPCs to list.
        var lookAlikes = new HashSet<FormKey>();

        // NPCs by editor ID, for SkyPatcher files that name them that way: the mod's own plugins (on or off) first,
        // then the game's. Read only when a mod has such a file.
        Dictionary<string, FormKey>? gameEditorIds = null;
        FormKey? GameNpc(string editorId)
        {
            if (gameEditorIds == null)
            {
                gameEditorIds = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in setup.LoadOrder)
                    if (plugins.Get(key.FileName.String) is { } plugin)
                        foreach (var npc in plugin.Npcs)
                            if (npc.FormKey.ModKey == key && npc.EditorID is { Length: > 0 } id) gameEditorIds[id] = npc.FormKey;
            }
            return gameEditorIds.TryGetValue(editorId, out var found) ? found : null;
        }
        (ModSummary Mod, Dictionary<string, FormKey> Ids)? ownEditorIds = null;
        FormKey? OwnNpc(ModSummary mod, string editorId)
        {
            if (ownEditorIds?.Mod != mod)
            {
                var ids = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
                foreach (var plugin in mod.Plugins.Where(p => p.HasNpcRecords))
                    if ((mod.Mod.IsGameDataFolder ? plugins.Get(plugin.FileName) : plugins.GetByPath(mod.Mod.PluginPath(plugin.FileName))) is { } overlay)
                        foreach (var npc in overlay.Npcs)
                            if (npc.EditorID is { Length: > 0 } id) ids.TryAdd(id, npc.FormKey);
                ownEditorIds = (mod, ids);
            }
            return ownEditorIds.Value.Ids.TryGetValue(editorId, out var found) ? found : null;
        }

        foreach (var mod in mods.OrderByDescending(m => m.Mod.Priority))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Reading {mod.Mod.Name}...");
            var modStart = System.Diagnostics.Stopwatch.GetTimestamp();
            ReadMod(mod);
            timings?.Add($"the mod \"{mod.Mod.Name}\"", modStart);
        }

        void ReadMod(ModSummary mod)
        {
            var info = new ModDetails { Summary = mod };
            details[mod.Mod.Name] = info;

            var faces = IndexFaceFiles(mod, activePlugins);
            var claimed = new HashSet<string>();
            var copies = SkyPatcher.VisualCopies(mod.Mod, editorId => OwnNpc(mod, editorId) ?? GameNpc(editorId)).ToLookup(c => c.Look);
            foreach (var copy in copies) lookAlikes.Add(copy.Key);

            // NPC records the mod's plugins edit. Later plugins in the load order win, so walk them last-first.
            var modPlugins = mod.Plugins.Where(p => p.HasNpcRecords)
                .OrderByDescending(p => loadOrderIndex.GetValueOrDefault(ModKey.FromFileName(p.FileName), int.MaxValue));
            foreach (var plugin in modPlugins)
            {
                var pluginKey = ModKey.FromFileName(plugin.FileName);
                var overlay = mod.Mod.IsGameDataFolder
                    ? plugins.Get(plugin.FileName)
                    : plugins.GetByPath(mod.Mod.PluginPath(plugin.FileName));
                if (overlay == null) continue;

                foreach (var npc in overlay.Npcs)
                {
                    var key = FaceGenPaths.Key(npc.FormKey);
                    // A face needs the face mesh; a mod with only the face tint is an add-on (see AddOnScan), never a look.
                    if (!faces.TryGetValue(key, out var faceFiles) || !faceFiles.IsFace) continue;
                    if (mod.Mod.IsGameDataFolder && faceFiles.NifLoosePath != null && npc.FormKey.ModKey != pluginKey &&
                        !mod.Plugins.Any(p => p.FileName.Equals(npc.FormKey.ModKey.FileName.String, StringComparison.OrdinalIgnoreCase)))
                    {
                        // No manager: a loose face in Data for another plugin's NPC is this plugin's only if it changes
                        // that NPC's look and no plugin loading later already took it. Otherwise only its archived face counts.
                        if (!LookChanged(plugins, npc) || !looseClaimed.Add(key))
                        {
                            if (faceFiles.NifArchive == null) continue;
                            faceFiles = new FaceFiles { NifArchive = faceFiles.NifArchive, DdsArchive = faceFiles.DdsArchive };
                        }
                    }
                    if (!claimed.Add(key)) continue; // an earlier (winning) plugin of this mod already supplied it

                    if (IsTemplatedForLooks(npc)) continue;
                    // A look-alike: its look is the face of each NPC SkyPatcher gives it to.
                    if (copies.Contains(npc.FormKey))
                    {
                        foreach (var copy in copies[npc.FormKey])
                            Add(looksByNpc, new NpcLook { Source = mod, Npc = copy.Target, SourcePlugin = pluginKey, Faces = faceFiles, LookOf = npc.FormKey, Skin = copy.Skin });
                        continue;
                    }
                    Add(looksByNpc, new NpcLook { Source = mod, Npc = npc.FormKey, SourcePlugin = pluginKey, Faces = faceFiles });
                }
            }

            // Face files with no matching record in this mod: the mod reuses the existing NPC record as-is.
            foreach (var (key, faceFiles) in faces)
            {
                if (claimed.Contains(key) || !faceFiles.IsFace) continue;
                var parts = key.Split('|');
                // No manager: a plugin's "mod" only has the loose faces of its own NPCs; the rest go to "Loose faces in Data".
                if (mod.Mod.IsLooseFaces ? looseClaimed.Contains(key)
                    : mod.Mod.IsGameDataFolder && !mod.Plugins.Any(p => p.FileName.Equals(parts[0], StringComparison.OrdinalIgnoreCase))) continue;
                var formKey = FaceGenPaths.ToFormKey(parts[0], parts[1]);
                // An NPC of a mod that's off counts too (its plugin is installed): its faces can be copied.
                if (formKey == null || (!activePlugins.Contains(formKey.Value.ModKey.FileName) && setup.PluginOwner(formKey.Value.ModKey.FileName) == null)) continue;
                Add(looksByNpc, new NpcLook { Source = mod, Npc = formKey.Value, SourcePlugin = null, Faces = faceFiles });
            }
        }

        ModRoles.Assign(setup, details, looksByNpc.Values.SelectMany(l => l));

        // A disabled mod's own NPCs aren't in the game, but they're still listed (as NPCs from a disabled mod) with the
        // mod's face for them: see OnlyToCopy.

        var originals = OriginalSources.Build(setup, allMods, mods, timings);
        var ranking = new LookRanking(setup);

        // Every NPC in the game is listed ("All NPCs"), also the ones no mod gives a face: those only have their original.
        progress?.Report("Listing every NPC...");
        timings?.Start("Listing every NPC");
        var report = new ScanReport();
        var allNpcs = new HashSet<FormKey>(looksByNpc.Keys);
        foreach (var key in setup.LoadOrder)
        {
            ct.ThrowIfCancellationRequested();
            var pluginStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (plugins.Get(key.FileName.String) is not { } plugin)
            {
                var found = setup.ResolvePluginPath(key.FileName.String);
                report.UnreadablePlugins.Add(key.FileName.String + (found == null ? " (not found)" : " (" + (plugins.ErrorOf(found) ?? "can't be opened") + ")"));
                continue;
            }
            foreach (var npc in plugin.Npcs)
                if (npc.FormKey.ModKey == key) allNpcs.Add(npc.FormKey); // added by this plugin (not an edit of another's)
            timings?.Add($"listing the NPCs in {key.FileName}", pluginStart);
        }

        // Plugins of mods that are installed but disabled: the NPCs they add are listed as "from a disabled mod".
        var disabledPlugins = setup.AllMods.Where(m => !m.IsEnabled)
            .SelectMany(m => m.TopLevelFiles.Where(f => f.EndsWith(".esp", StringComparison.OrdinalIgnoreCase) ||
                                                         f.EndsWith(".esm", StringComparison.OrdinalIgnoreCase) ||
                                                         f.EndsWith(".esl", StringComparison.OrdinalIgnoreCase)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The count keeps moving, so a long load can be told from a stuck one.
        timings?.Start("Looking up NPC names");
        var entries = new List<NpcEntry>(allNpcs.Count);
        var done = 0;
        var lastReport = 0L;
        foreach (var formKey in allNpcs)
        {
            ct.ThrowIfCancellationRequested();
            if (progress != null && (done == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 250))
            {
                lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
                progress.Report($"Looking up NPC names... {done:N0} of {allNpcs.Count:N0}");
            }
            done++;
            var npcStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var nestedBefore = timings?.Nested ?? 0;
            try { LookUp(formKey); }
            finally { timings?.AddOwn($"reading NPCs from {formKey.ModKey.FileName}", npcStart, nestedBefore); }
        }
        timings?.End();

        void LookUp(FormKey formKey)
        {
            if (lookAlikes.Contains(formKey)) return;
            var looks = looksByNpc.GetValueOrDefault(formKey) ?? [];
            // An NPC whose own mod isn't installed (or is off): a face mod's version of it can still be copied onto NPCs
            // that are in the game, so it's listed for that only.
            if (!activePlugins.Contains(formKey.ModKey.FileName))
            {
                report.NotInGame++;
                if (OnlyToCopy(setup, plugins, formKey, looks, disabledPlugins.Contains(formKey.ModKey.FileName), originals) is { } copyOnly) entries.Add(copyOnly);
                return;
            }
            var record = FindRecord(plugins, formKey);
            if (record == null) { report.Unreadable++; return; } // face files for an NPC that doesn't exist in this load order
            if (plugins.RaceLabel(record.Race.FormKey) is not { } raceLabel)
            {
                // Creatures and other races aren't listed. A race with a face that isn't one of NAM's is noted for NAM.log.
                var race = record.Race.IsNull ? null : plugins.Get(record.Race.FormKey.ModKey.FileName)?.Races.RecordCache.TryGetValue(record.Race.FormKey);
                if (race?.Flags.HasFlag(Race.Flag.FaceGenHead) == true)
                {
                    var raceName = race.EditorID + " \"" + plugins.RaceName(record.Race.FormKey) + "\"";
                    report.UnknownRaces[raceName] = report.UnknownRaces.GetValueOrDefault(raceName) + 1;
                }
                else report.Creatures++;
                return;
            }
            // An NPC that takes its look from a template ignores face files: only looks that come with a plugin
            // giving it a look of its own count (those were checked above).
            var templated = IsTemplatedForLooks(record);
            if (templated) looks.RemoveAll(l => l.SourcePlugin == null);
            var sorted = looks.OrderByDescending(l => l.Source.Mod.Priority).ToList();
            NpcLook? original = null;
            string originalName;
            if (templated) originalName = originals.NameOf(formKey);
            else original = originals.Find(formKey, sorted, out originalName);
            var (borrowedFrom, random) = templated ? LookSource(plugins, record) : (null, false);
            entries.Add(new NpcEntry
            {
                FormKey = formKey,
                EditorId = record.EditorID,
                Name = SafeName(record),
                IsFemale = record.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female),
                IsNamed = IsNamed(record),
                Race = raceLabel,
                Looks = sorted,
                DefaultLook = ranking.Winner(sorted.Where(l => l.Source.Mod.IsEnabled)),
                Original = original,
                OriginalName = originalName,
                OriginalPicture = borrowedFrom is { } from ? originals.Find(from, [], out _) : null,
                OriginalIsRandom = random,
                OriginalBorrowedFrom = borrowedFrom,
            });
        }

        return new NpcIndex
        {
            Npcs = entries.OrderBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList(),
            Mods = details,
            Report = report,
        };
    }

    /// <summary>
    /// An NPC that isn't in the game, as a face to copy: its looks that come with a plugin's record of it (that record
    /// is all there is of it). Its race may be a face mod's own: then it's filed under a game race its name has in it
    /// ("CK_Nord_Daegon" under Nord), else under its own name.
    /// </summary>
    private static NpcEntry? OnlyToCopy(GameSetup setup, PluginCache plugins, FormKey formKey, List<NpcLook> looks, bool fromDisabledMod, OriginalSources originals)
    {
        var withRecord = looks.Where(l => l.SourcePlugin != null).OrderByDescending(l => l.Source.Mod.Priority).ToList();
        // The NPC's own record, from the installed mod that adds it (on or off): with it, faces without a plugin of
        // their own count too, the same as for an NPC in the game.
        var ownerMod = setup.PluginOwner(formKey.ModKey.FileName);
        var ownPlugin = ownerMod == null ? null : plugins.GetByPath(ownerMod.PluginPath(formKey.ModKey.FileName));
        var ownRecord = ownPlugin?.Npcs.RecordCache.TryGetValue(formKey);
        var listed = ownRecord != null ? looks.OrderByDescending(l => l.Source.Mod.Priority).ToList() : withRecord;
        // Its original is the face of the mod that adds it, on or off, the same as for an NPC in the game.
        var original = originals.Find(formKey, listed, out var originalName);
        var records = (ownRecord != null ? new[] { ownRecord } : [])
            .Concat(withRecord.Select(look => (look.Source.Mod.IsGameDataFolder ? plugins.Get(look.SourcePlugin!.Value.FileName)
                : plugins.GetByPath(look.Source.Mod.PluginPath(look.SourcePlugin!.Value.FileName)))?.Npcs.RecordCache.TryGetValue(look.FaceNpc)));
        foreach (var record in records)
        {
            if (record == null || IsTemplatedForLooks(record)) continue;
            if (CopyRaceLabel(plugins, record.Race.FormKey) is not { } raceLabel) return null;
            return new NpcEntry
            {
                FormKey = formKey,
                EditorId = record.EditorID,
                Name = SafeName(record),
                IsFemale = record.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female),
                IsNamed = IsNamed(record),
                Race = raceLabel,
                Looks = listed,
                Original = original,
                OriginalName = originalName,
                OnlyToCopy = true,
                FromDisabledMod = fromDisabledMod,
            };
        }
        return null;
    }

    private static string? CopyRaceLabel(PluginCache plugins, FormKey race)
    {
        if (plugins.RaceLabel(race) is { } label) return label;
        var record = race.IsNull ? null : plugins.Get(race.ModKey.FileName)?.Races.RecordCache.TryGetValue(race);
        if (record == null || !record.Flags.HasFlag(Race.Flag.FaceGenHead)) return null; // creatures
        var name = plugins.RaceName(race);
        var words = $"{record.EditorID} {name}".Replace(" ", "");
        return NpcRaces.Labels.FirstOrDefault(l => words.Contains(l.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)) ?? name;
    }

    /// <summary>Whether a plugin's version of an NPC looks different from the NPC's own (head parts, face shape, hair, skin).</summary>
    private static bool LookChanged(PluginCache plugins, INpcGetter npc)
    {
        if (FindRecord(plugins, npc.FormKey) is not { } own) return true;
        try
        {
            static HashSet<FormKey> Parts(INpcGetter n) => n.HeadParts.Where(h => !h.IsNull).Select(h => h.FormKey).ToHashSet();
            return !Parts(npc).SetEquals(Parts(own)) ||
                   npc.HairColor.FormKey != own.HairColor.FormKey ||
                   npc.HeadTexture.FormKey != own.HeadTexture.FormKey ||
                   !Equals(npc.FaceMorph, own.FaceMorph) ||
                   !Equals(npc.FaceParts, own.FaceParts) ||
                   npc.TintLayers.Count != own.TintLayers.Count;
        }
        catch { return true; }
    }

    public static bool IsTemplatedForLooks(INpcGetter npc) =>
        !npc.Template.IsNull && npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Traits);

    /// <summary>
    /// Where a templated NPC's look comes from in game: the NPC its template leads to (followed through templates
    /// of templates), or <c>Random</c> when it leads to a leveled list, so the game picks one of several faces each
    /// time the NPC appears.
    /// </summary>
    public static (FormKey? From, bool Random) LookSource(PluginCache plugins, INpcGetter npc)
    {
        var current = npc;
        for (int hops = 0; hops < 8 && IsTemplatedForLooks(current); hops++)
        {
            var key = current.Template.FormKey;
            var mod = plugins.Get(key.ModKey.FileName);
            if (mod == null) return (null, false);
            if (mod.LeveledNpcs.RecordCache.TryGetValue(key) != null) return (null, true);
            if (mod.Npcs.RecordCache.TryGetValue(key) is not { } next) return (null, false);
            current = next;
        }
        return IsTemplatedForLooks(current) ? (null, false) : (current.FormKey, false);
    }

    public static INpcGetter? FindRecord(PluginCache plugins, FormKey formKey)
    {
        var origin = plugins.Get(formKey.ModKey.FileName);
        if (origin == null) return null;
        return origin.Npcs.RecordCache.TryGetValue(formKey);
    }

    /// <summary>A named character: marked Unique by the game, with a name of its own (not a bandit, guard or the like).</summary>
    public static bool IsNamed(INpcGetter npc) =>
        npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique) && !string.IsNullOrWhiteSpace(SafeName(npc));

    private static string? SafeName(INpcGetter npc)
    {
        try { return NameText.Fix(npc.Name?.String); }
        catch { return null; } // localized plugin whose string files couldn't be read
    }

    private static void Add(Dictionary<FormKey, List<NpcLook>> map, NpcLook look)
    {
        if (!map.TryGetValue(look.Npc, out var list)) map[look.Npc] = list = [];
        list.Add(look);
    }

    /// <summary>Finds every face mesh/tint the mod provides, loose or inside its loaded archives (<paramref name="archives"/>: false reads loose files only).</summary>
    internal static Dictionary<string, FaceFiles> IndexFaceFiles(ModSummary mod, HashSet<string> activePlugins, string? alsoForPlugin = null, bool archives = true)
    {
        var result = new Dictionary<string, FaceFiles>();
        FaceFiles Get(string plugin, string id8)
        {
            var key = FaceGenPaths.Key(plugin, id8);
            if (!result.TryGetValue(key, out var f)) result[key] = f = new FaceFiles();
            return f;
        }

        // Archives load for the mod's own plugins, and for a plugin of the same name in another mod (an update can replace it).
        var ownPlugins = mod.Plugins.Select(p => p.FileName).Append(alsoForPlugin).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var archive in archives ? ArchiveHelper.LoadedArchives(mod.Mod.Archives, ownPlugins) : Enumerable.Empty<string>())
        {
            var archivePath = Path.Combine(mod.Mod.Path, archive);
            foreach (var entry in ArchiveHelper.FaceGenEntries(archivePath))
            {
                if (!FaceGenPaths.TryParse(entry, out var plugin, out var id8, out var isNif)) continue;
                if (mod.Mod.IsGameDataFolder && !ownPlugins.Contains(plugin, StringComparer.OrdinalIgnoreCase)) continue;
                var f = Get(plugin, id8);
                if (isNif) f.NifArchive ??= archivePath; else f.DdsArchive ??= archivePath;
            }
        }

        // Loose files beat archives, same as in the game. Loose face files in Skyrim's Data folder come from mods, so
        // they're not the game's own.
        if (mod.Mod.IgnoreLooseFaces) return result;
        foreach (var (folder, isNif, ext) in new[] { (FaceGenPaths.GeomFolder, true, "*.nif"), (FaceGenPaths.TintFolder, false, "*.dds") })
        {
            var root = Path.Combine(mod.Mod.Path, folder);
            if (!Directory.Exists(root)) continue;
            foreach (var pluginDir in Directory.EnumerateDirectories(root))
            {
                var plugin = Path.GetFileName(pluginDir);
                foreach (var found in Directory.EnumerateFiles(pluginDir, ext))
                {
                    var id8 = Path.GetFileNameWithoutExtension(found);
                    if (!FaceGenPaths.TryParseId(id8, out _)) continue;
                    var f = Get(plugin, id8);
                    if (isNif) f.NifLoosePath = found; else f.DdsLoosePath = found;
                }
            }
        }
        return result;
    }
}
