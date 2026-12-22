using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Text;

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
        var report = new ScanReport();
        var loadOrderIndex = setup.LoadOrder.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);
        var activePlugins = setup.LoadOrder.Select(k => k.FileName.String).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var looksByNpc = new Dictionary<FormKey, List<NpcLook>>();
        var details = new Dictionary<string, ModDetails>(StringComparer.OrdinalIgnoreCase);
        // No manager: loose faces in Data that a plugin's NPC edit has claimed (the plugin loading last that changes the look).
        var looseClaimed = new HashSet<string>();
        // NPCs a mod only adds to give their look to others through SkyPatcher: not NPCs to list.
        var lookAlikes = new HashSet<FormKey>();
        // What a mod's SkyPatcher files give NPCs without a face of the mod's own for them (a body, weight, race...): looks
        // made of the NPC's original face once that's known.
        var skyPatcherOnly = new List<(ModSummary Mod, FormKey Npc, SkyPatcher.Changes Changes)>();

        // SkyPatcher reads one file per place under its npc folder, the one of the mod highest in the list, and a file named
        // after a plugin only while that plugin is on. Read only when a mod has such files.
        Dictionary<string, string>? skyPatcherWinners = null;
        bool SkyPatcherReads(ModFolder mod, string relative)
        {
            if (!mod.IsEnabled) return false;
            if (skyPatcherWinners == null)
            {
                skyPatcherWinners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in setup.AllMods.Where(m => m.IsEnabled && !m.IsGameDataFolder).OrderBy(m => m.Priority))
                    if (Directory.Exists(SkyPatcher.NpcFolder(m)))
                        foreach (var (_, rel) in SkyPatcher.Files(SkyPatcher.NpcFolder(m))) skyPatcherWinners[rel] = m.Path;
            }
            if (!skyPatcherWinners.TryGetValue(relative, out var winner) || !winner.Equals(mod.Path, StringComparison.OrdinalIgnoreCase)) return false;
            return SkyPatcher.NamedAfter(Path.GetFileName(relative)) is not { } plugin || activePlugins.Contains(plugin);
        }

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
        // Races, bodies, hair colours and voice types by editor ID, for SkyPatcher lines that name them that way: the
        // load order's (the last plugin that has it wins, as in the game). Each kind read the first time it's named.
        var formEditorIds = new Dictionary<SkyPatcher.Kind, Dictionary<string, FormKey>>();
        FormKey? GameForm(SkyPatcher.Kind kind, string editorId)
        {
            if (!formEditorIds.TryGetValue(kind, out var ids))
            {
                formEditorIds[kind] = ids = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in setup.LoadOrder)
                    if (plugins.Get(key.FileName.String) is { } plugin)
                    {
                        IEnumerable<Mutagen.Bethesda.Plugins.Records.IMajorRecordGetter> records = kind switch
                        {
                            SkyPatcher.Kind.Race => plugin.Races,
                            SkyPatcher.Kind.Armor => plugin.Armors,
                            SkyPatcher.Kind.Color => plugin.Colors,
                            SkyPatcher.Kind.Voice => plugin.VoiceTypes,
                            SkyPatcher.Kind.Keyword => plugin.Keywords,
                            SkyPatcher.Kind.Faction => plugin.Factions,
                            SkyPatcher.Kind.Class => plugin.Classes,
                            SkyPatcher.Kind.Outfit => plugin.Outfits,
                            SkyPatcher.Kind.CombatStyle => plugin.CombatStyles,
                            SkyPatcher.Kind.Template => plugin.LeveledNpcs,
                            SkyPatcher.Kind.FormList => plugin.FormLists,
                            _ => [],
                        };
                        foreach (var record in records)
                            if (record.EditorID is { Length: > 0 } id) ids[id] = record.FormKey;
                    }
            }
            return ids.TryGetValue(editorId, out var found) ? found : null;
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

        // SkyPatcher's lines, read in its order across all mods; group rules match the game's NPCs as their plugins leave them
        // (the plugin loading last that has an NPC, a race), read only when a face mod has a group rule giving looks.
        // Only mods with a folder of their own have them: without a mod manager every face mod is in the one Data folder.
        var summaries = mods.Where(m => !m.Mod.IsGameDataFolder).ToDictionary(m => m.Mod.Path, StringComparer.OrdinalIgnoreCase);
        Dictionary<FormKey, SkyPatcher.RaceFacts>? raceFacts = null;
        var game = new SkyPatcher.Game
        {
            Npcs = () =>
            {
                var seen = new HashSet<FormKey>();
                var all = new List<SkyPatcher.Npc>();
                for (var i = setup.LoadOrder.Count - 1; i >= 0; i--)
                    if (plugins.Get(setup.LoadOrder[i].FileName.String) is { } plugin)
                        foreach (var npc in plugin.Npcs)
                            if (seen.Add(npc.FormKey))
                                try { all.Add(SkyPatcher.Npc.Of(npc)); }
                                catch (Exception failure) { Core.Logging.NamLog.Failed(failure); } // a record the reader can't take apart
                return all;
            },
            Race = race =>
            {
                if (raceFacts == null)
                {
                    raceFacts = [];
                    for (var i = setup.LoadOrder.Count - 1; i >= 0; i--)
                        if (plugins.Get(setup.LoadOrder[i].FileName.String) is { } plugin)
                            foreach (var r in plugin.Races)
                                if (!raceFacts.ContainsKey(r.FormKey))
                                    raceFacts[r.FormKey] = new(r.Keywords?.Select(k => k.FormKey).ToHashSet() ?? [], r.SkeletalModel?.Male?.File.GivenPath ?? "");
                }
                return raceFacts.GetValueOrDefault(race);
            },
            ByEditorId = (mod, kind, editorId) => kind switch
            {
                SkyPatcher.Kind.Npc => (summaries.TryGetValue(mod.Path, out var summary) ? OwnNpc(summary, editorId) : null) ?? GameNpc(editorId),
                SkyPatcher.Kind.Template => GameNpc(editorId) ?? GameForm(kind, editorId),
                _ => GameForm(kind, editorId),
            },
        };
        var skyPatcher = SkyPatcher.Read(mods.Select(m => m.Mod), setup.AllMods.Where(m => m.IsEnabled && !summaries.ContainsKey(m.Path)),
            game, SkyPatcherReads);

        // Recast's patches give NPCs looks of a face mod's own NPCs the same way (its copies win over SkyPatcher's in game).
        // Recast reads one file per place under its patches folder, the one of the mod highest in the list.
        Dictionary<string, string>? recastWinners = null;
        bool RecastReads(ModFolder mod, string relative)
        {
            if (!mod.IsEnabled) return false;
            if (recastWinners == null)
            {
                recastWinners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in setup.AllMods.Where(m => m.IsEnabled && !m.IsGameDataFolder).OrderBy(m => m.Priority))
                    if (Directory.Exists(Recast.PatchFolder(m)))
                        foreach (var file in Recast.Files(Recast.PatchFolder(m))) recastWinners[Path.GetRelativePath(Recast.PatchFolder(m), file)] = m.Path;
            }
            return recastWinners.TryGetValue(relative, out var winner) && winner.Equals(mod.Path, StringComparison.OrdinalIgnoreCase);
        }
        INpcGetter? NpcRecord(ModFolder mod, FormKey key)
        {
            if (summaries.TryGetValue(mod.Path, out var summary))
                foreach (var plugin in summary.Plugins.Where(p => p.HasNpcRecords))
                    if (PluginRecords.Npc(mod.IsGameDataFolder ? plugins.Get(plugin.FileName) : plugins.GetByPath(mod.PluginPath(plugin.FileName)), key) is { } own) return own;
            return FindRecord(plugins, key);
        }
        FormKey? OwnArmor(ModFolder mod, string editorId)
        {
            if (summaries.TryGetValue(mod.Path, out var summary))
                foreach (var plugin in summary.Plugins)
                    if ((mod.IsGameDataFolder ? plugins.Get(plugin.FileName) : plugins.GetByPath(mod.PluginPath(plugin.FileName))) is { } overlay)
                        foreach (var armor in overlay.Armors)
                            if (string.Equals(armor.EditorID, editorId, StringComparison.OrdinalIgnoreCase)) return armor.FormKey;
            return GameForm(SkyPatcher.Kind.Armor, editorId);
        }
        var recast = Recast.Read(mods.Select(m => m.Mod), setup.AllMods.Where(m => m.IsEnabled && !summaries.ContainsKey(m.Path)), new Recast.Game
        {
            Npc = (mod, editorId) => (summaries.TryGetValue(mod.Path, out var summary) ? OwnNpc(summary, editorId) : null) ?? GameNpc(editorId),
            Armor = OwnArmor,
            Record = NpcRecord,
        }, RecastReads);
        foreach (var (modPath, changes) in recast.Changes)
        {
            if (!skyPatcher.Changes.TryGetValue(modPath, out var all)) skyPatcher.Changes[modPath] = all = [];
            foreach (var (npc, change) in changes) all[npc] = change;
        }

        var randomFaced = RandomFaced(setup, plugins, skyPatcher.RandomLooks);

        // Every face mod's face files (loose and in archives) are read side by side, and meanwhile the plugin reader does
        // its one-time setup (about a second, the first time NAM reads any NPC): neither waits for the other.
        var faceFiles = new System.Collections.Concurrent.ConcurrentDictionary<ModSummary, Dictionary<string, FaceFiles>>();
        var indexing = Task.Run(() => Parallel.ForEach(mods, new ParallelOptions { CancellationToken = ct },
            mod => faceFiles[mod] = IndexFaceFiles(mod, activePlugins)), ct);
        foreach (var key in setup.LoadOrder)
            if (plugins.Get(key.FileName.String) is { } first) { _ = first.Npcs.FirstOrDefault(); break; }
        try { indexing.GetAwaiter().GetResult(); }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); }

        // Face files a mod has that are another "mod"'s to list (no manager: loose faces in Data, a plugin's archived ones).
        var elsewhere = new HashSet<(string Mod, string Key)>();
        // A look not listed, and why (in NAM.log): its NPC, and the face it is when SkyPatcher copies it onto that NPC.
        var leftLooks = new HashSet<(string Mod, string Key)>();
        void Leave(NpcLook look, string why, FormKey npc)
        {
            report.LeftOut.Add((look.ModName, look.LookOf is { } face ? $"{why} (the face of {face}, which a SkyPatcher line copies onto it)" : why, npc));
            leftLooks.Add((look.Source.Mod.Name, FaceGenPaths.Key(look.FaceNpc)));
        }
        foreach (var mod in mods.OrderByDescending(m => m.Mod.Priority))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(NamText.Get("Loading / Reading mod", ("mod", mod.Mod.Name)));
            var modStart = System.Diagnostics.Stopwatch.GetTimestamp();
            ReadMod(mod);
            timings?.Add($"the mod \"{mod.Mod.Name}\"", modStart);
        }

        void ReadMod(ModSummary mod)
        {
            var info = new ModDetails { Summary = mod };
            details[mod.Mod.Name] = info;

            var faces = faceFiles[mod];
            var claimed = new HashSet<string>();
            var changes = skyPatcher.Changes.GetValueOrDefault(mod.Mod.Path) ?? [];
            var copies = changes.Where(c => c.Value.Look != null).ToLookup(c => c.Value.Look!.Value, c => (Target: c.Key, Changes: c.Value));
            foreach (var copy in copies) lookAlikes.Add(copy.Key);
            // The NPCs this mod gives a look of its own here (a face of its own, or one SkyPatcher copies onto them).
            var looked = new HashSet<FormKey>();
            void AddLook(NpcLook look)
            {
                // SkyPatcher copies a look over the NPC's face, so the mod's own face for an NPC it copies a look onto never shows.
                if (look.LookOf == null && changes.GetValueOrDefault(look.Npc)?.Look != null)
                {
                    report.LeftOut.Add((mod.Mod.Name, "a SkyPatcher line of the mod copies another look over its NPC, so this face never shows", look.Npc));
                    return;
                }
                // A face of the mod's own goes with what its SkyPatcher lines give the NPC besides (a body, say).
                if (look.LookOf == null && changes.GetValueOrDefault(look.Npc) is { ChangesLook: true } extra) look = With(look, extra);
                if (looked.Add(look.Npc)) Add(looksByNpc, look);
            }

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
                            if (faceFiles.NifArchive == null)
                            {
                                elsewhere.Add((mod.Mod.Name, key));
                                continue;
                            }
                            faceFiles = new FaceFiles { NifArchive = faceFiles.NifArchive, DdsArchive = faceFiles.DdsArchive };
                        }
                    }
                    // Its own NPC's: not one of "Loose faces in Data" too.
                    else if (mod.Mod.IsGameDataFolder && faceFiles.NifLoosePath != null) looseClaimed.Add(key);
                    if (!claimed.Add(key)) continue; // an earlier (winning) plugin of this mod already supplied it

                    if (IsTemplatedForLooks(npc))
                    {
                        report.LeftOut.Add((mod.Mod.Name, "its NPC takes its look from a template", npc.FormKey));
                        continue;
                    }
                    // A look-alike: its look is the face of each NPC SkyPatcher gives it to.
                    if (copies.Contains(npc.FormKey))
                    {
                        foreach (var copy in copies[npc.FormKey])
                            AddLook(new NpcLook { Source = mod, Npc = copy.Target, SourcePlugin = pluginKey, Faces = faceFiles, LookOf = npc.FormKey, SkyPatcher = copy.Changes });
                        continue;
                    }
                    AddLook(new NpcLook { Source = mod, Npc = npc.FormKey, SourcePlugin = pluginKey, Faces = faceFiles });
                }
            }

            // Face files with no matching record in this mod: the mod reuses the existing NPC record as-is.
            foreach (var (key, faceFiles) in faces)
            {
                if (claimed.Contains(key) || !faceFiles.IsFace) continue;
                var parts = key.Split('|');
                // No manager: a plugin's "mod" only has the loose faces of its own NPCs; the rest go to "Loose faces in Data".
                if (mod.Mod.IsLooseFaces ? looseClaimed.Contains(key)
                    : mod.Mod.IsGameDataFolder && !mod.Plugins.Any(p => p.FileName.Equals(parts[0], StringComparison.OrdinalIgnoreCase)))
                {
                    elsewhere.Add((mod.Mod.Name, key));
                    continue;
                }
                var formKey = FaceGenPaths.ToFormKey(parts[0], parts[1]);
                // An NPC of a mod that's off counts too (its plugin is installed): its faces can be copied.
                if (formKey == null || (!activePlugins.Contains(formKey.Value.ModKey.FileName) && setup.PluginOwner(formKey.Value.ModKey.FileName) == null))
                {
                    report.LeftOut.Add((mod.Mod.Name, formKey == null ? $"face file name isn't an NPC ({parts[0]}\\{parts[1]})" : "its NPC's plugin isn't installed", formKey ?? default));
                    continue;
                }
                AddLook(new NpcLook { Source = mod, Npc = formKey.Value, SourcePlugin = null, Faces = faceFiles });
            }

            // What its SkyPatcher lines give NPCs it has no look for here: a body, race or weight on the NPC's own face.
            foreach (var (npc, change) in changes)
                if (change.Look == null && change.ChangesLook && !looked.Contains(npc)) skyPatcherOnly.Add((mod, npc, change));
        }

        var skyPatcherOnlyByNpc = skyPatcherOnly.ToLookup(x => x.Npc, x => (x.Mod, x.Changes));
        ModRoles.Assign(setup, details, looksByNpc.Values.SelectMany(l => l));

        // A disabled mod's own NPCs aren't in the game, but they're still listed (as NPCs from a disabled mod) with the
        // mod's face for them: see OnlyToCopy.

        var originals = OriginalSources.Build(setup, allMods, mods, timings);
        var ranking = new LookRanking(setup);

        // Every NPC in the game is listed ("All NPCs"), also the ones no mod gives a face: those only have their original.
        progress?.Report(NamText.Get("Loading / Listing every NPC"));
        timings?.Start("Listing every NPC");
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
                progress.Report(NamText.Get("Loading / Looking up NPC names", ("number", done.ToString("N0")), ("count", allNpcs.Count.ToString("N0"))));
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
                var copyOnly = OnlyToCopy(setup, plugins, formKey, looks, disabledPlugins.Contains(formKey.ModKey.FileName), originals);
                if (copyOnly != null) entries.Add(copyOnly);
                foreach (var look in looks.Where(l => copyOnly?.Looks.Contains(l) != true))
                    Leave(look, copyOnly == null
                        ? "its NPC isn't in the game, and no record of it NAM can copy the face with has a race NAM lists"
                        : "its NPC isn't in the game, and this face has no plugin record of it to be copied with", formKey);
                return;
            }
            var record = FindRecord(plugins, formKey);
            if (record == null)
            {
                // Face files for an NPC that doesn't exist in this load order.
                report.Unreadable++;
                foreach (var look in looks) Leave(look, "its NPC isn't in the load order", formKey);
                return;
            }
            // An NPC with no face race of its own (it takes its look from a template) that a mod's SkyPatcher lines give one,
            // with a look (Exquisite NPC's Caller: a High Elf): listed under that race.
            var raceLabel = plugins.RaceLabel(record.Race.FormKey) ??
                looks.Select(l => l.SkyPatcher?.Race).OfType<FormKey>().Select(plugins.RaceLabel).FirstOrDefault(r => r != null);
            if (raceLabel == null)
            {
                // Creatures and other races aren't listed. A race with a face that isn't one of NAM's is noted for NAM.log.
                var race = record.Race.IsNull ? null : PluginRecords.Race(plugins.Get(record.Race.FormKey.ModKey.FileName), record.Race.FormKey);
                if (race?.Flags.HasFlag(Race.Flag.FaceGenHead) == true)
                {
                    var raceName = race.EditorID + " \"" + plugins.RaceName(record.Race.FormKey) + "\"";
                    report.UnknownRaces[raceName] = report.UnknownRaces.GetValueOrDefault(raceName) + 1;
                }
                else report.Creatures++;
                foreach (var look in looks)
                    Leave(look, race == null ? "its NPC has no race" : race.Flags.HasFlag(Race.Flag.FaceGenHead) ? $"its NPC's race {race.EditorID} isn't one NAM lists"
                        : $"its NPC's race {race.EditorID} has no face (a creature's race)", formKey);
                return;
            }
            // An NPC that takes its look from a template ignores face files: only looks that come with a plugin
            // giving it a look of its own count (those were checked above).
            var templated = IsTemplatedForLooks(record);
            if (templated)
            {
                foreach (var look in looks.Where(l => l.SourcePlugin == null))
                    Leave(look, "its NPC takes its look from a template, and this face has no plugin record giving it a look of its own", formKey);
                looks.RemoveAll(l => l.SourcePlugin == null);
            }
            var sorted = looks.OrderByDescending(l => l.Source.Mod.Priority).ToList();
            NpcLook? original = null;
            string originalName;
            if (templated) originalName = originals.NameOf(formKey);
            else original = originals.Find(formKey, sorted, out originalName);
            // A mod's SkyPatcher changes without a face of its own: the NPC's original face with them.
            if (original != null && skyPatcherOnlyByNpc[formKey] is var only && only.Any())
            {
                foreach (var (mod, change) in only)
                    if (!sorted.Any(l => l.Source == mod)) sorted.Add(With(original, change, mod));
                sorted = sorted.OrderByDescending(l => l.Source.Mod.Priority).ToList();
            }
            var (borrowedFrom, random) = templated ? LookSource(plugins, record) : (null, false);
            var bySkyPatcher = SkyPatcherWinner(sorted);
            var (shown, shownWhy) = bySkyPatcher != null
                ? (bySkyPatcher, $"a SkyPatcher line of {bySkyPatcher.ModName} gives it this face in game (line order {bySkyPatcher.SkyPatcher!.Order})")
                : ranking.Explain(sorted);
            if (shownWhy.Contains("; TIED with", StringComparison.Ordinal))
                Logging.NamLog.Repeated("Faces tied", $"Faces tied for {SafeName(record) ?? record.EditorID} ({formKey}): {shown!.ModName}, {shownWhy}");
            entries.Add(new NpcEntry
            {
                FormKey = formKey,
                EditorId = record.EditorID,
                Name = SafeName(record),
                IsFemale = record.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female) ||
                    plugins.RaceLabel(record.Race.FormKey) == null && sorted.Any(l => l.SkyPatcher?.Female == true),
                IsNamed = IsNamed(record),
                Race = raceLabel,
                Looks = sorted,
                DefaultLook = shown,
                DefaultLookWhy = shownWhy,
                Original = original,
                OriginalName = originalName,
                OriginalPicture = borrowedFrom is { } from ? originals.Find(from, [], out _) : null,
                OriginalIsRandom = random,
                RandomLookBy = randomFaced.GetValueOrDefault(formKey),
                OriginalBorrowedFrom = borrowedFrom,
            });
        }

        // Every face found is listed or written down with why: one NAM drops with no reason written still shows in NAM.log, as such.
        var used = entries.SelectMany(e => e.Looks).Select(l => (l.Source.Mod.Name, FaceGenPaths.Key(l.FaceNpc))).ToHashSet();
        var explained = report.LeftOut.Select(x => (x.Mod, FaceGenPaths.Key(x.Npc))).Concat(leftLooks).ToHashSet();
        foreach (var mod in mods)
            foreach (var (key, files) in faceFiles[mod])
            {
                if (!files.IsFace || used.Contains((mod.Mod.Name, key)) || explained.Contains((mod.Mod.Name, key)) || elsewhere.Contains((mod.Mod.Name, key))) continue;
                var parts = key.Split('|');
                report.LeftOut.Add((mod.Mod.Name, $"no reason written by NAM (its face file {parts[0]}\\{parts[1]})", FaceGenPaths.ToFormKey(parts[0], parts[1]) ?? default));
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
        var ownRecord = PluginRecords.Npc(ownPlugin, formKey);
        var listed = ownRecord != null ? looks.OrderByDescending(l => l.Source.Mod.Priority).ToList() : withRecord;
        // Its original is the face of the mod that adds it, on or off, the same as for an NPC in the game.
        var original = originals.Find(formKey, listed, out var originalName);
        var records = (ownRecord != null ? new[] { ownRecord } : [])
            .Concat(withRecord.Select(look => PluginRecords.Npc(look.Source.Mod.IsGameDataFolder ? plugins.Get(look.SourcePlugin!.Value.FileName)
                : plugins.GetByPath(look.Source.Mod.PluginPath(look.SourcePlugin!.Value.FileName)), look.FaceNpc)));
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
        // Faces to copy keep the race filter they had: a known race's label, else by the words in the race's name.
        if (plugins.KnownRaceLabel(race) is { } label) return label;
        var record = race.IsNull ? null : PluginRecords.Race(plugins.Get(race.ModKey.FileName), race);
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
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); return true; }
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
            if (PluginRecords.HasLeveledNpc(mod, key)) return (null, true);
            if (PluginRecords.Npc(mod, key) is not { } next) return (null, false);
            current = next;
        }
        return IsTemplatedForLooks(current) ? (null, false) : (current.FormKey, false);
    }

    public static INpcGetter? FindRecord(PluginCache plugins, FormKey formKey)
    {
        var origin = plugins.Get(formKey.ModKey.FileName);
        if (origin == null) return null;
        return PluginRecords.Npc(origin, formKey);
    }

    /// <summary>A named character: marked Unique by the game, with a name of its own (not a bandit, guard or the like).</summary>
    public static bool IsNamed(INpcGetter npc) =>
        npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique) && !string.IsNullOrWhiteSpace(SafeName(npc));

    private static string? SafeName(INpcGetter npc)
    {
        try { return NameText.Fix(npc.Name?.String); }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); return null; } // localized plugin whose string files couldn't be read
    }

    /// <summary>
    /// The look the game shows from SkyPatcher: SkyPatcher gives NPCs their looks after the plugins load, so a face it
    /// copies onto an NPC wins over every plugin's, and of those the one it reads last. Null when it copies none.
    /// </summary>
    private static NpcLook? SkyPatcherWinner(IEnumerable<NpcLook> looks) =>
        looks.Where(l => l.LookOf != null && l.SkyPatcher is { InGame: true })
            .OrderByDescending(l => l.SkyPatcher!.Order, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// The NPCs whose faces SkyPatcher's random looks replace in game, with the mod giving them. SkyPatcher gives a random
    /// look to an NPC spawned from a leveled list (a bandit from LvlBanditMelee1H...) when a random look line reaches the
    /// NPC the list spawned, an NPC it takes its traits from, or the NPC placed in the world with that list as its template.
    /// The spawned NPC's face is that of the end of its chain of traits templates, so every NPC on the chain is one whose
    /// face doesn't show there. A line reaching the picked NPC itself is left out for it in game (NAM gives its face), so
    /// only the lines on the others count.
    /// </summary>
    internal static Dictionary<FormKey, string> RandomFaced(GameSetup setup, PluginCache plugins, Dictionary<FormKey, string> random)
    {
        var faced = new Dictionary<FormKey, string>();
        if (random.Count == 0) return faced;
        // The leveled lists and NPCs as the game has them (from the plugin loading last that has each).
        var lists = new Dictionary<FormKey, ILeveledNpcGetter>();
        var npcs = new Dictionary<FormKey, INpcGetter>();
        for (var i = setup.LoadOrder.Count - 1; i >= 0; i--)
            if (plugins.Get(setup.LoadOrder[i].FileName.String) is { } plugin)
            {
                foreach (var list in plugin.LeveledNpcs) lists.TryAdd(list.FormKey, list);
                foreach (var npc in plugin.Npcs) npcs.TryAdd(npc.FormKey, npc);
            }
        // The NPCs a list can spawn, through the lists in it.
        var spawns = new Dictionary<FormKey, List<FormKey>>();
        List<FormKey> Spawns(FormKey list, HashSet<FormKey> seen)
        {
            if (spawns.TryGetValue(list, out var known)) return known;
            var found = new List<FormKey>();
            if (seen.Add(list) && lists.TryGetValue(list, out var lvln))
                foreach (var entry in lvln.Entries ?? [])
                    if (entry.Data?.Reference.FormKey is { IsNull: false } spawned)
                    {
                        if (lists.ContainsKey(spawned)) found.AddRange(Spawns(spawned, seen));
                        else if (npcs.ContainsKey(spawned)) found.Add(spawned);
                    }
            return spawns[list] = found;
        }
        var placedThrough = new Dictionary<FormKey, List<FormKey>>();
        foreach (var (key, npc) in npcs)
            if (!npc.Template.IsNull && lists.ContainsKey(npc.Template.FormKey))
                foreach (var spawned in Spawns(npc.Template.FormKey, []))
                {
                    if (!placedThrough.TryGetValue(spawned, out var placers)) placedThrough[spawned] = placers = [];
                    placers.Add(key);
                }
        foreach (var (spawned, placers) in placedThrough)
        {
            var chain = new List<FormKey>();
            for (var at = spawned; chain.Count < 16 && npcs.TryGetValue(at, out var npc) && !chain.Contains(at); at = npc.Template.FormKey)
            {
                chain.Add(at);
                if (!npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Traits) || npc.Template.IsNull) break;
            }
            foreach (var npc in chain)
                if (placers.Concat(chain).Where(k => k != npc).Select(random.GetValueOrDefault).FirstOrDefault(m => m != null) is { } by)
                    faced.TryAdd(npc, by);
        }
        return faced;
    }

    /// <summary>A look with what a mod's SkyPatcher lines give the NPC besides; from <paramref name="mod"/> when it's another mod's face.</summary>
    private static NpcLook With(NpcLook look, SkyPatcher.Changes changes, ModSummary? mod = null) => new()
    {
        Source = mod ?? look.Source,
        Npc = look.Npc,
        SourcePlugin = look.SourcePlugin,
        Faces = look.Faces,
        RecordFrom = look.RecordFrom,
        LookOf = look.LookOf,
        SkyPatcher = changes,
    };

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
