using System.Globalization;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// SkyPatcher's NPC files in a mod (SKSE\Plugins\SkyPatcher\npc), read the way SkyPatcher reads them. Some replacers give
/// an NPC another NPC's look through them instead of editing its record: "filterByNPCs=Daegon.esp|5900:copyVisualStyle=Replacer.esp|800",
/// often with the body, race, sex, height or weight on the same or other lines for the same NPCs. A line reaches the NPCs
/// it names and, with group rules (race, faction, editor ID, keyword...), every NPC of the game they match, as SkyPatcher
/// matches them. Random looks are left out: SkyPatcher rolls them in game.
/// </summary>
public static class SkyPatcher
{
    /// <summary>
    /// What one mod's SkyPatcher lines give one NPC, as SkyPatcher leaves the NPC after reading them all. Each value is null
    /// when the lines don't set it: then the look's own record has it (the NPC's own record without <see cref="Look"/>).
    /// </summary>
    public sealed record Changes
    {
        /// <summary>The NPC whose look it gets (copyVisualStyle): its face, head parts, hair colour, body tint, height and weight.</summary>
        public FormKey? Look { get; init; }

        /// <summary>The body skin is set: to <see cref="Skin"/>, or with "null" to none (the race's).</summary>
        public bool SetsSkin { get; init; }
        public FormKey? Skin { get; init; }
        public FormKey? Race { get; init; }
        public bool? Female { get; init; }
        public float? Height { get; init; }
        public float? Weight { get; init; }
        public FormKey? HairColor { get; init; }
        public FormKey? Voice { get; init; }

        /// <summary>The NPC's name in game with this look (Recast's name entries), null when the look keeps the NPC's own.</summary>
        public string? Name { get; init; }

        /// <summary>The RaceMenu overlays painted on the NPC with this look (Recast's overlays): warpaint, makeup...</summary>
        public IReadOnlyList<Recast.Layer>? Overlays { get; init; }

        /// <summary>From a Recast patch, not SkyPatcher's lines.</summary>
        public bool FromRecast { get; init; }

        /// <summary>
        /// Where SkyPatcher reads the last of these lines in game, null when it reads none of them: a later one wins (see
        /// <see cref="FileOrder"/>). SkyPatcher reads a file when its mod is on, no mod above it has a file at the same place,
        /// and a file named after a plugin ("LRiftenNpc.esp.ini") has that plugin on.
        /// </summary>
        public string? Order { get; init; }

        public bool InGame => Order != null;

        /// <summary>Changes what the NPC looks like at all (a line that only gives it a voice doesn't).</summary>
        public bool ChangesLook => Look != null || SetsSkin || Race != null || Female != null || Height != null || Weight != null || HairColor != null;
    }

    /// <summary>
    /// The files SkyPatcher reads in a mod, in its order: a folder's own files first (A–Z), then its folders, each level
    /// before the next. Only names with ".ini" in them count, as in SkyPatcher. Each comes with its place under the npc folder.
    /// </summary>
    internal static IEnumerable<(string File, string Relative)> Files(string npcFolder)
    {
        var folders = new Queue<string>([npcFolder]);
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(folder); }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); continue; }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); continue; }
            // NTFS lists a folder by upper-case name, as SkyPatcher gets it.
            Array.Sort(entries, (a, b) => string.CompareOrdinal(Path.GetFileName(a).ToUpperInvariant(), Path.GetFileName(b).ToUpperInvariant()));
            foreach (var entry in entries)
            {
                if (Directory.Exists(entry)) folders.Enqueue(entry);
                else if (Path.GetFileName(entry).Contains(".ini", StringComparison.Ordinal))
                    yield return (entry, Path.GetRelativePath(npcFolder, entry));
            }
        }
    }

    /// <summary>
    /// A file's place in SkyPatcher's reading across all mods: by folder depth, then by path, as SkyPatcher walks the folders.
    /// Compared with string.CompareOrdinal.
    /// </summary>
    internal static string FileOrder(string relative)
    {
        var parts = relative.Split(Path.DirectorySeparatorChar);
        return $"{parts.Length:D3}\u0001{string.Join('\u0001', parts.Select(p => p.ToUpperInvariant()))}";
    }

    /// <summary>The plugin a file is named after ("LRiftenNpc.esp" of "LRiftenNpc.esp.ini"), when it is: then SkyPatcher only reads it while that plugin is on.</summary>
    internal static string? NamedAfter(string fileName)
    {
        var stem = fileName[..fileName.IndexOf(".ini", StringComparison.Ordinal)];
        var lower = stem.ToLowerInvariant();
        return lower.Contains(".esp") || lower.Contains(".esl") || lower.Contains(".esm") ? stem : null;
    }

    /// <summary>The kinds of records a line names, for those named by editor ID. <see cref="Template"/>: an NPC or a leveled NPC.</summary>
    public enum Kind { Npc, Race, Armor, Color, Voice, Keyword, Faction, Class, Outfit, CombatStyle, Template, FormList }

    public static string NpcFolder(ModFolder mod) => Path.Combine(mod.Path, "SKSE", "Plugins", "SkyPatcher", "npc");

    /// <summary>
    /// An NPC as SkyPatcher's group rules see it: its record in the game (from the plugin loading last that has it), with
    /// what SkyPatcher lines read before have changed. Editor ID in lower case.
    /// </summary>
    public sealed class Npc
    {
        public required FormKey Key { get; init; }
        public string EditorId = "";
        public string Plugin = "";
        public FormKey Race, Class, Outfit, CombatStyle, Voice, Template;
        public HashSet<FormKey> Keywords = [];
        public HashSet<FormKey> Factions = [];
        public uint Flags, TemplateFlags;
        /// <summary>Skill values by SkyPatcher's name for the skill ("onehanded", "marksman", "speechcraft"...).</summary>
        public Dictionary<string, int> Skills = [];

        public Npc Copy()
        {
            var copy = (Npc)MemberwiseClone();
            copy.Keywords = [.. Keywords];
            copy.Factions = [.. Factions];
            return copy;
        }

        public static Npc Of(INpcGetter npc)
        {
            var skills = new Dictionary<string, int>();
            if (npc.PlayerSkills?.SkillValues is { } values)
                foreach (var (skill, value) in values)
                    if (SkillNames.TryGetValue(skill, out var name)) skills[name] = value;
            return new Npc
            {
                Key = npc.FormKey,
                EditorId = (npc.EditorID ?? "").ToLowerInvariant(),
                Plugin = npc.FormKey.ModKey.FileName,
                Race = npc.Race.FormKey,
                Class = npc.Class.FormKey,
                Outfit = npc.DefaultOutfit.FormKey,
                CombatStyle = npc.CombatStyle.FormKey,
                Voice = npc.Voice.FormKey,
                Template = npc.Template.FormKey,
                Keywords = npc.Keywords?.Select(k => k.FormKey).ToHashSet() ?? [],
                Factions = npc.Factions.Select(f => f.Faction.FormKey).ToHashSet(),
                Flags = unchecked((uint)(long)npc.Configuration.Flags),
                TemplateFlags = unchecked((uint)(long)npc.Configuration.TemplateFlags),
                Skills = skills,
            };
        }

        private static readonly Dictionary<Skill, string> SkillNames = new()
        {
            [Skill.OneHanded] = "onehanded", [Skill.TwoHanded] = "twohanded", [Skill.Archery] = "marksman", [Skill.Block] = "block",
            [Skill.Smithing] = "smithing", [Skill.HeavyArmor] = "heavyarmor", [Skill.LightArmor] = "lightarmor", [Skill.Pickpocket] = "pickpocket",
            [Skill.Lockpicking] = "lockpicking", [Skill.Sneak] = "sneak", [Skill.Alchemy] = "alchemy", [Skill.Speech] = "speechcraft",
            [Skill.Alteration] = "alteration", [Skill.Conjuration] = "conjuration", [Skill.Destruction] = "destruction",
            [Skill.Illusion] = "illusion", [Skill.Restoration] = "restoration", [Skill.Enchanting] = "enchanting",
        };
    }

    /// <summary>A race as SkyPatcher's group rules see it: its keywords (they count as the NPC's) and its male skeleton's path.</summary>
    public sealed record RaceFacts(IReadOnlySet<FormKey> Keywords, string MaleModel);

    /// <summary>The game, for SkyPatcher's lines.</summary>
    public sealed class Game
    {
        /// <summary>Every NPC of the game, as its plugins leave it. Asked only when a mod has group rules that give looks.</summary>
        public required Func<IEnumerable<Npc>> Npcs { get; init; }
        public required Func<FormKey, RaceFacts?> Race { get; init; }
        /// <summary>The record of that kind with that editor ID, as a file of that mod names it: SkyPatcher also takes
        /// them by editor ID ("filterByNpcs=Belethor:copyVisualStyle=AZ_ExN_Belethor:race=HighElfRace", as Exquisite NPC does).</summary>
        public required Func<ModFolder, Kind, string, FormKey?> ByEditorId { get; init; }
    }

    private static readonly FormKey Player = FormKey.Factory("000007:Skyrim.esm");

    /// <summary>What SkyPatcher's lines give NPCs: see <see cref="Read"/>.</summary>
    public sealed class Result
    {
        /// <summary>What the lines of each face mod give each NPC, by mod folder.</summary>
        public Dictionary<string, Dictionary<FormKey, Changes>> Changes { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// NPCs that get a random look in game (setRandomVisualStyle, addRandomVisualStyle), with the mod giving it: SkyPatcher
        /// rolls one each time such an NPC spawns from a leveled list, on the spawned NPC, so no face picked for it shows there.
        /// </summary>
        public Dictionary<FormKey, string> RandomLooks { get; } = [];

    }

    /// <summary>
    /// What the SkyPatcher lines of each face mod give each NPC, by mod folder, and the NPCs any mod gives random looks. Lines are read in SkyPatcher's order across
    /// all mods: a group rule matches an NPC as the lines read before it have left it (a race one gives, say). For that the
    /// lines of the other mods that are on count too, as far as they change what such a rule filters on.
    /// </summary>
    /// <param name="inGame">Whether SkyPatcher reads a file of this mod in game (its place under the npc folder and its name).</param>
    public static Result Read(IEnumerable<ModFolder> lookMods, IEnumerable<ModFolder> otherMods, Game game, Func<ModFolder, string, bool> inGame)
    {
        var result = new Result();
        var lines = new List<Line>();
        foreach (var mod in lookMods)
        {
            result.Changes[mod.Path] = [];
            lines.AddRange(Lines(mod, true, game, inGame));
        }
        foreach (var mod in otherMods)
            lines.AddRange(Lines(mod, false, game, inGame).Where(l => l.InGame));
        Run(lines, game, result);
        return result;
    }

    private static IEnumerable<Line> Lines(ModFolder mod, bool looksMod, Game game, Func<ModFolder, string, bool> inGame)
    {
        if (mod.IsGameDataFolder) yield break;
        var folder = NpcFolder(mod);
        if (!Directory.Exists(folder)) yield break;
        foreach (var (file, relative) in Files(folder))
        {
            string[] texts;
            try { texts = File.ReadAllLines(file); }
            catch (IOException failure) { Core.Logging.NamLog.Failed(failure); continue; }
            catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); continue; }
            var order = FileOrder(relative);
            var counts = inGame(mod, relative);
            var n = 0;
            foreach (var text in texts)
            {
                var place = $"{order}\u0002{n++:D6}";
                if (Parse(text, (kind, id) => game.ByEditorId(mod, kind, id), game.Race) is not { } line) continue;
                if (!(looksMod && line.ChangesLook) && line.Mutates == Field.None && !line.RandomLook) continue;
                line.Mod = mod;
                line.LooksMod = looksMod;
                line.Order = place;
                line.InGame = counts;
                yield return line;
            }
        }
    }

    /// <summary>
    /// The lines in SkyPatcher's order, each on the NPCs it names, then (with group rules) on every other NPC they match.
    /// A line of a face mod gives looks; any line changes what later group rules see (race, faction, keyword...), kept only
    /// as far as a group rule giving looks, or a rule changing what that one filters on, depends on it.
    /// </summary>
    internal static void Run(List<Line> lines, Game game, Result result)
    {
        bool Counts(Line line) => (line.LooksMod && line.ChangesLook) || (line.RandomLook && line.InGame);
        var needed = Field.None;
        foreach (var line in lines)
            if (Counts(line) && line.Group is { } group) needed |= group.Uses;
        for (var grew = needed != Field.None; grew;)
        {
            grew = false;
            foreach (var line in lines)
                if ((line.Mutates & needed) != 0 && line.Group is { } group && (group.Uses & ~needed) != 0)
                {
                    needed |= group.Uses;
                    grew = true;
                }
        }

        Dictionary<FormKey, Npc>? start = null;
        Dictionary<FormKey, Npc> Start() => start ??= game.Npcs().GroupBy(n => n.Key).ToDictionary(g => g.Key, g => g.First());
        // Changed by lines read in game; a face mod's lines SkyPatcher doesn't read change its own view over the game's.
        var now = new Dictionary<FormKey, Npc>();
        var offNow = new Dictionary<string, Dictionary<FormKey, Npc>>(StringComparer.OrdinalIgnoreCase);
        Npc? State(Line line, FormKey key)
        {
            if (!line.InGame && offNow.GetValueOrDefault(line.Mod!.Path)?.GetValueOrDefault(key) is { } off) return off;
            return now.GetValueOrDefault(key) ?? Start().GetValueOrDefault(key);
        }
        void Change(Line line, FormKey key)
        {
            if (State(line, key) is not { } state) return;
            Dictionary<FormKey, Npc> into;
            if (line.InGame) into = now;
            else if (!offNow.TryGetValue(line.Mod!.Path, out into!)) offNow[line.Mod.Path] = into = [];
            if (!into.TryGetValue(key, out var own)) into[key] = own = state.Copy();
            line.Mutate.Value(own);
        }
        void Patch(Line line, FormKey key)
        {
            if (line.LooksMod && line.ChangesLook) Give(line, result.Changes[line.Mod!.Path], key);
            if (line.RandomLook && line.InGame) result.RandomLooks.TryAdd(key, line.Mod!.Name);
            if ((line.Mutates & needed) != 0) Change(line, key);
        }

        foreach (var line in lines.Where(l => Counts(l) || (l.Mutates & needed) != 0).OrderBy(l => l.Order, StringComparer.Ordinal))
        {
            var patched = new HashSet<FormKey>();
            foreach (var npc in line.Npcs)
                if (patched.Add(npc)) Patch(line, npc);
            if (line.Group is not { } group) continue;
            foreach (var key in Start().Keys)
            {
                if (key == Player || patched.Contains(key) || State(line, key) is not { } state) continue;
                if (group.ModNames.Count > 0 && !group.ModNames.Contains(state.Plugin, StringComparer.OrdinalIgnoreCase)) continue;
                if (group.Matches(state)) Patch(line, key);
            }
        }
    }

    /// <summary>One line, on the NPCs it names (not its group rules), after what the lines before it gave each NPC.</summary>
    internal static void Read(string text, Dictionary<FormKey, Changes> all, Func<Kind, string, FormKey?>? byEditorId = null, string order = "", bool inGame = true)
    {
        if (Parse(text, byEditorId) is not { } line) return;
        line.Order = order;
        line.InGame = inGame;
        foreach (var npc in line.Npcs) Give(line, all, npc);
    }

    /// <summary>What a line gives one NPC's look, in the order SkyPatcher applies a line's keys.</summary>
    private static void Give(Line line, Dictionary<FormKey, Changes> all, FormKey npc)
    {
        var was = all.GetValueOrDefault(npc);
        // The keys a line changes, each in SkyPatcher's order: skin, race, hair colour, voice, weight, height, flags,
        // and the copied look last (it brings the look's height and weight; a hair colour rule wins over its hair colour).
        var now = (was ?? new Changes()) with { Order = line.InGame ? line.Order : was?.Order };
        if (line.SetsSkin) now = now with { SetsSkin = true, Skin = line.Skin };
        if (line.Race != null) now = now with { Race = line.Race };
        if (line.HairColor != null) now = now with { HairColor = line.HairColor };
        if (line.Voice != null) now = now with { Voice = line.Voice };
        if (line.Weight != null) now = now with { Weight = line.Weight };
        if (line.Height != null) now = now with { Height = line.Height };
        if (line.Female != null) now = now with { Female = line.Female };
        if (line.Look != null && line.Look != npc) now = now with { Look = line.Look, Height = null, Weight = null };
        if (was == null && !now.ChangesLook && now.Voice == null) return;
        all[npc] = now;
    }

    /// <summary>What a group rule filters on, and what a line changes that one could filter on.</summary>
    [Flags]
    internal enum Field { None = 0, Race = 1, Class = 2, Outfit = 4, Voice = 8, Keywords = 16, Factions = 32, Flags = 64, TemplateFlags = 128, Other = 256 }

    /// <summary>One SkyPatcher line: the NPCs it names, its group rule, and what it gives the NPCs it reaches.</summary>
    internal sealed class Line
    {
        public ModFolder? Mod;
        public bool LooksMod = true;
        public string Order = "";
        public bool InGame = true;
        public List<FormKey> Npcs = [];
        /// <summary>The group rule SkyPatcher runs over every NPC: null for a line that only names NPCs.</summary>
        public Filter? Group;

        public FormKey? Look, Skin, Race, HairColor, Voice;
        public bool SetsSkin;
        public float? Height, Weight;
        public bool? Female;

        /// <summary>Gives the NPCs it reaches a random look in game.</summary>
        public bool RandomLook;

        public Field Mutates;
        public Lazy<Action<Npc>> Mutate = new(() => _ => { });

        public bool ChangesLook => Look != null || SetsSkin || Race != null || HairColor != null || Height != null || Weight != null || Female != null || Voice != null;
    }

    private static readonly HashSet<string> ListKeys =
    [
        "filterbynpcs", "filterbynpcsexcluded", "filterbydefaultoutfits", "filterbykeywords", "filterbykeywordsor", "filterbykeywordsexcluded",
        "filterbyraces", "restricttoraces", "filterbyclass", "filterbycombatstyle", "filterbyclassexclude", "filterbyfactions",
        "filterbyfactionsor", "filterbyfactionsexcluded", "restricttomalemodelcontains", "restricttocombatstyle", "restricttokeywords",
        "filterbymodnames", "filterbyeditoridcontains", "filterbyeditoridcontainsor", "filterbyeditoridcontainsexcluded",
        "restricttovoicetype", "restricttoflags", "restricttotemplateflags", "filterbytemplate", "filterbytemplateflagexclude",
        "keywordstoadd", "keywordstoremove", "factionstoremove", "settemplateflags", "removetemplateflags", "setflags", "removeflags",
    ];

    private static readonly string[] PositiveKeys =
    [
        "filterbykeywords", "filterbykeywordsor", "filterbyraces", "filterbyclass", "filterbycombatstyle", "filterbytemplate",
        "filterbyfactions", "filterbyfactionsor", "filterbydefaultoutfits", "filterbyeditoridcontains", "filterbyeditoridcontainsor",
    ];

    private static readonly Dictionary<string, uint> BaseFlags = new()
    {
        ["female"] = 1u << 0, ["essential"] = 1u << 1, ["ischargenfacepreset"] = 1u << 2, ["respawn"] = 1u << 3,
        ["autocalcstats"] = 1u << 4, ["unique"] = 1u << 5, ["doesntaffectstealthmeter"] = 1u << 6, ["pclevelmult"] = 1u << 7,
        ["usestemplate"] = 1u << 8, ["calcfalltemplates"] = 1u << 9, ["protected"] = 1u << 11, ["norumors"] = 1u << 13,
        ["summonable"] = 1u << 14, ["doesntbleed"] = 1u << 16, ["bleedoutoverride"] = 1u << 18, ["oppositegenderanims"] = 1u << 19,
        ["simpleactor"] = 1u << 20, ["loopedscript"] = 1u << 21, ["noactivation"] = 1u << 28, ["loopedaudio"] = 1u << 29,
        ["isghost"] = 1u << 30, ["invulnerable"] = 1u << 31,
    };

    private static readonly Dictionary<string, uint> TemplateFlagBits = new()
    {
        ["traits"] = 1u << 0, ["stats"] = 1u << 1, ["factions"] = 1u << 2, ["spells"] = 1u << 3, ["aidata"] = 1u << 4,
        ["aipackages"] = 1u << 5, ["unused"] = 1u << 6, ["basedata"] = 1u << 7, ["inventory"] = 1u << 8, ["script"] = 1u << 9,
        ["aidefpacklist"] = 1u << 10, ["attackdata"] = 1u << 11, ["keywords"] = 1u << 12, ["copiedtemplate"] = 1u << 13,
    };

    /// <summary>A line read as SkyPatcher reads it; null when it has nothing.</summary>
    internal static Line? Parse(string text, Func<Kind, string, FormKey?>? byEditorId, Func<FormKey, RaceFacts?>? race = null)
    {
        text = StripComment(text);
        if (text.Length == 0) return null;
        var lists = new Dictionary<string, List<string>>();
        var values = new Dictionary<string, string>();
        foreach (var part in text.Split(':'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToLowerInvariant();
            var value = part[(eq + 1)..].Trim();
            if (ListKeys.Contains(key))
            {
                if (!lists.TryGetValue(key, out var list)) lists[key] = list = [];
                list.AddRange(value.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0 && v != "none"));
            }
            else values[key] = value;
        }
        List<string> L(string key) => lists.GetValueOrDefault(key) ?? [];
        string V(string key) => values.GetValueOrDefault(key) ?? "";
        FormKey? Form(string value, Kind kind) => value.Contains('|') ? SkyPatcher.Form(value) : value.Length > 0 ? byEditorId?.Invoke(kind, value) : null;
        List<FormKey> Forms(string key, Kind kind) => L(key).Select(v => Form(v, kind)).OfType<FormKey>().ToList();
        static bool Set(string value) => value.Length > 0 && !value.Equals("none", StringComparison.OrdinalIgnoreCase);
        static float? Number(string value) => Set(value) && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null;

        var line = new Line { Npcs = Forms("filterbynpcs", Kind.Npc).Distinct().ToList() };
        if (Set(V("copyvisualstyle"))) line.Look = Form(V("copyvisualstyle"), Kind.Npc);
        var skin = V("skin");
        if (Set(skin) && skin.Equals("null", StringComparison.OrdinalIgnoreCase)) line.SetsSkin = true;
        else if (Set(skin) && Form(skin, Kind.Armor) is { } skinForm) (line.SetsSkin, line.Skin) = (true, skinForm);
        if (Set(V("race"))) line.Race = Form(V("race"), Kind.Race);
        if (Set(V("haircolor"))) line.HairColor = Form(V("haircolor"), Kind.Color);
        if (Set(V("voicetype"))) line.Voice = Form(V("voicetype"), Kind.Voice);
        line.Height = Number(V("height"));
        line.Weight = Number(V("weight"));
        var setFlags = L("setflags").Select(f => f.ToLowerInvariant()).ToList();
        var removeFlags = L("removeflags").Select(f => f.ToLowerInvariant()).ToList();
        line.Female = setFlags.Contains("female") ? true : removeFlags.Contains("female") ? false : null;
        // "setRandomVisualStyle=List~chance~...": the form list of looks to roll from, the first of the line's entries.
        line.RandomLook = new[] { "setrandomvisualstyle", "addrandomvisualstyle" }
            .Any(k => V(k).Split(',')[0].Split('~')[0].Trim() is { Length: > 0 } list && list != "none" && Form(list, Kind.FormList) != null);

        // What it changes that a group rule read after it could filter on.
        if (line.Race != null) line.Mutates |= Field.Race;
        if (Set(V("class"))) line.Mutates |= Field.Class;
        if (Set(V("outfitdefault"))) line.Mutates |= Field.Outfit;
        if (line.Voice != null) line.Mutates |= Field.Voice;
        if (L("keywordstoadd").Count > 0 || L("keywordstoremove").Count > 0) line.Mutates |= Field.Keywords;
        if (Set(V("factionstoadd")) || L("factionstoremove").Count > 0) line.Mutates |= Field.Factions;
        if (setFlags.Count > 0 || removeFlags.Count > 0 || Set(V("setessential")) || Set(V("setprotected")) || Set(V("setautocalcstats")) || Set(V("setpclevelmult")))
            line.Mutates |= Field.Flags;
        if (L("settemplateflags").Count > 0 || L("removetemplateflags").Count > 0) line.Mutates |= Field.TemplateFlags;
        if (line.Mutates != Field.None)
            line.Mutate = new(() => Mutation(line, L, V, Form, Forms, setFlags, removeFlags));

        var npcsNamed = L("filterbynpcs").Count > 0;
        var positive = PositiveKeys.Any(k => L(k).Count > 0);
        if (!npcsNamed || positive) line.Group = new Filter(L, V, Form, Forms, race, catchAll: !npcsNamed && !positive);
        return line.Npcs.Count > 0 || line.Group != null ? line : null;
    }

    /// <summary>What a line changes on an NPC that later group rules see, in SkyPatcher's order.</summary>
    private static Action<Npc> Mutation(Line line, Func<string, List<string>> L, Func<string, string> V, Func<string, Kind, FormKey?> Form,
        Func<string, Kind, List<FormKey>> Forms, List<string> setFlags, List<string> removeFlags)
    {
        static bool Yes(string v) => v.Equals("yes", StringComparison.OrdinalIgnoreCase) || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        static bool No(string v) => v.Equals("no", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase);
        var flagSteps = new List<(bool Set, uint Bits)>();
        void Switch(string value, uint bit)
        {
            if (Yes(value)) flagSteps.Add((true, bit));
            else if (No(value)) flagSteps.Add((false, bit));
        }
        Switch(V("setautocalcstats"), BaseFlags["autocalcstats"]);
        Switch(V("setpclevelmult").Split(',')[0].Split('=')[0].Trim(), BaseFlags["pclevelmult"]);
        Switch(V("setessential"), BaseFlags["essential"]);
        Switch(V("setprotected"), BaseFlags["protected"]);
        foreach (var f in removeFlags) if (BaseFlags.TryGetValue(f, out var bit)) flagSteps.Add((false, bit));
        foreach (var f in setFlags) if (BaseFlags.TryGetValue(f, out var bit)) flagSteps.Add((true, bit));
        var templateSet = L("settemplateflags").Select(f => TemplateFlagBits.GetValueOrDefault(f.ToLowerInvariant())).Aggregate(0u, (a, b) => a | b);
        var templateClear = L("removetemplateflags").Select(f => TemplateFlagBits.GetValueOrDefault(f.ToLowerInvariant())).Aggregate(0u, (a, b) => a | b);
        var keywordsAdd = Forms("keywordstoadd", Kind.Keyword);
        var keywordsRemove = Forms("keywordstoremove", Kind.Keyword);
        var factionsRemove = Forms("factionstoremove", Kind.Faction);
        // "Plugin|ID=rank~rank, ...": SkyPatcher only takes factions named by plugin and ID, with a rank.
        var factionsAdd = V("factionstoadd").Split(',')
            .Select(e => e.IndexOf('=') is var eq and > 0 ? e[..eq].Trim() : "")
            .Where(name => name.Contains('|')).Select(name => Form(name, Kind.Faction)).OfType<FormKey>().ToList();
        var outfit = V("outfitdefault") is { Length: > 0 } o && o != "none" ? Form(o, Kind.Outfit) : null;
        var npcClass = V("class") is { Length: > 0 } c && c != "none" ? Form(c, Kind.Class) : null;
        return npc =>
        {
            foreach (var (set, bits) in flagSteps) npc.Flags = set ? npc.Flags | bits : npc.Flags & ~bits;
            foreach (var k in keywordsAdd) npc.Keywords.Add(k);
            foreach (var k in keywordsRemove) npc.Keywords.Remove(k);
            foreach (var f in factionsRemove) npc.Factions.Remove(f);
            foreach (var f in factionsAdd) npc.Factions.Add(f);
            if (outfit is { } of) npc.Outfit = of;
            if (line.Race is { } r) npc.Race = r;
            if (npcClass is { } cl) npc.Class = cl;
            if (line.Voice is { } v) npc.Voice = v;
            npc.TemplateFlags = (npc.TemplateFlags | templateSet) & ~templateClear;
        };
    }

    /// <summary>
    /// A line's group rule, matched as SkyPatcher matches it: the NPC passes one of its group filters (keywords, race,
    /// default outfit, class, combat style or template; else editor ID or factions), or the line has none and no NPCs named
    /// (it's for every NPC); and it passes every restriction (excluded NPCs, keywords, factions, classes, sex, flags...).
    /// </summary>
    internal sealed class Filter
    {
        public readonly Field Uses;
        public readonly List<string> ModNames;
        private readonly Lazy<(List<Func<Npc, bool>[]> First, List<Func<Npc, bool>[]> Second, List<Func<Npc, bool>> Restrictions)> _program;
        private readonly bool _catchAll;

        public Filter(Func<string, List<string>> L, Func<string, string> V, Func<string, Kind, FormKey?> Form,
            Func<string, Kind, List<FormKey>> Forms, Func<FormKey, RaceFacts?>? race, bool catchAll)
        {
            _catchAll = catchAll;
            ModNames = L("filterbymodnames");
            var uses = Field.None;
            void Use(string key, Field field) { if (L(key).Count > 0) uses |= field; }
            Use("filterbykeywords", Field.Keywords | Field.Race); Use("filterbykeywordsor", Field.Keywords | Field.Race);
            Use("filterbykeywordsexcluded", Field.Keywords | Field.Race); Use("restricttokeywords", Field.Keywords | Field.Race);
            Use("filterbyraces", Field.Race); Use("restricttoraces", Field.Race); Use("restricttomalemodelcontains", Field.Race);
            Use("filterbydefaultoutfits", Field.Outfit);
            Use("filterbyclass", Field.Class); Use("filterbyclassexclude", Field.Class);
            Use("filterbyfactions", Field.Factions); Use("filterbyfactionsor", Field.Factions); Use("filterbyfactionsexcluded", Field.Factions);
            Use("restricttovoicetype", Field.Voice);
            Use("restricttoflags", Field.Flags);
            Use("restricttotemplateflags", Field.TemplateFlags); Use("filterbytemplateflagexclude", Field.TemplateFlags);
            foreach (var key in new[] { "filterbygender", "restricttogender", "filterbypclevelmult", "filterbyautocalc", "filterbyessential", "filterbyprotected" })
                if (Live(V(key))) uses |= Field.Flags;
            Uses = uses;
            _program = new(() => Build(L, V, Forms, race));
        }

        private static bool Live(string value) => value.Length > 0 && value != "none";

        public bool Matches(Npc npc)
        {
            var (first, second, restrictions) = _program.Value;
            var found = first.Any(d => d.All(p => p(npc))) || second.Any(d => d.All(p => p(npc))) || _catchAll;
            return found && restrictions.All(p => p(npc));
        }

        private static (List<Func<Npc, bool>[]>, List<Func<Npc, bool>[]>, List<Func<Npc, bool>>) Build(
            Func<string, List<string>> L, Func<string, string> V, Func<string, Kind, List<FormKey>> Forms, Func<FormKey, RaceFacts?>? race)
        {
            bool HasKeyword(Npc n, FormKey k) => n.Keywords.Contains(k) || (race?.Invoke(n.Race)?.Keywords.Contains(k) ?? false);
            static Func<Npc, bool> All<T>(List<T> ops, Func<Npc, T, bool> holds) => ops.Count == 0 ? _ => false : n => ops.All(o => holds(n, o));
            static Func<Npc, bool> Any<T>(List<T> ops, Func<Npc, T, bool> holds) => n => ops.Any(o => holds(n, o));
            static Func<Npc, bool> None<T>(List<T> ops, Func<Npc, T, bool> holds) => n => !ops.Any(o => holds(n, o));
            static Func<Npc, bool> Flag(uint bit, bool set) => n => ((n.Flags & bit) != 0) == set;
            static bool Polarity(string value, string set, string clear, out bool expectSet)
            {
                var lower = value.ToLowerInvariant();
                expectSet = lower == set;
                return lower == set || lower == clear;
            }
            List<string> Needles(string key) => L(key).Select(s => s.ToLowerInvariant()).ToList();
            static string ModelPath(string path) => path.Trim(' ').ToLowerInvariant().Replace('\\', '/');

            var first = new List<Func<Npc, bool>[]>();
            var second = new List<Func<Npc, bool>[]>();
            var restrictions = new List<Func<Npc, bool>>();
            void Disjunct(List<Func<Npc, bool>[]> stage, params Func<Npc, bool>?[] predicates)
            {
                var some = predicates.OfType<Func<Npc, bool>>().ToArray();
                if (some.Length > 0) stage.Add(some);
            }

            Disjunct(first,
                L("filterbykeywords").Count > 0 ? All(Forms("filterbykeywords", Kind.Keyword), HasKeyword) : null,
                L("filterbykeywordsor").Count > 0 ? Any(Forms("filterbykeywordsor", Kind.Keyword), HasKeyword) : null);
            if (L("filterbyraces").Count > 0) Disjunct(first, Any(Forms("filterbyraces", Kind.Race), (n, r) => n.Race == r));
            if (L("filterbydefaultoutfits").Count > 0) Disjunct(first, Any(Forms("filterbydefaultoutfits", Kind.Outfit), (n, o) => n.Outfit == o));
            if (L("filterbyclass").Count > 0) Disjunct(first, Any(Forms("filterbyclass", Kind.Class), (n, c) => n.Class == c));
            if (L("filterbycombatstyle").Count > 0) Disjunct(first, Any(Forms("filterbycombatstyle", Kind.CombatStyle), (n, c) => n.CombatStyle == c));
            if (L("filterbytemplate").Count > 0) Disjunct(first, Any(Forms("filterbytemplate", Kind.Template), (n, t) => n.Template == t));

            Disjunct(second,
                L("filterbyeditoridcontains").Count > 0 ? All(Needles("filterbyeditoridcontains"), (n, s) => n.EditorId.Contains(s, StringComparison.Ordinal)) : null,
                L("filterbyeditoridcontainsor").Count > 0 ? Any(Needles("filterbyeditoridcontainsor"), (n, s) => n.EditorId.Contains(s, StringComparison.Ordinal)) : null);
            Disjunct(second,
                L("filterbyfactions").Count > 0 ? All(Forms("filterbyfactions", Kind.Faction), (n, f) => n.Factions.Contains(f)) : null,
                L("filterbyfactionsor").Count > 0 ? Any(Forms("filterbyfactionsor", Kind.Faction), (n, f) => n.Factions.Contains(f)) : null);

            foreach (var (key, flag) in new[] { ("filterbypclevelmult", "pclevelmult"), ("filterbyautocalc", "autocalcstats"), ("filterbyessential", "essential"), ("filterbyprotected", "protected") })
                if (Live(V(key)) && Polarity(V(key), "true", "false", out var expect)) restrictions.Add(Flag(BaseFlags[flag], expect));
            if (Live(V("filterbygender")) && Polarity(V("filterbygender"), "female", "male", out var female)) restrictions.Add(Flag(BaseFlags["female"], female));
            if (L("filterbykeywordsexcluded").Count > 0) restrictions.Add(None(Forms("filterbykeywordsexcluded", Kind.Keyword), HasKeyword));
            if (L("filterbyfactionsexcluded").Count > 0) restrictions.Add(None(Forms("filterbyfactionsexcluded", Kind.Faction), (n, f) => n.Factions.Contains(f)));
            if (L("filterbyeditoridcontainsexcluded").Count > 0) restrictions.Add(None(Needles("filterbyeditoridcontainsexcluded"), (n, s) => n.EditorId.Contains(s, StringComparison.Ordinal)));
            if (L("filterbyclassexclude").Count > 0) restrictions.Add(None(Forms("filterbyclassexclude", Kind.Class), (n, c) => n.Class == c));
            if (L("filterbynpcsexcluded").Count > 0) restrictions.Add(None(Forms("filterbynpcsexcluded", Kind.Npc), (n, k) => n.Key == k));
            var skills = new List<(string Skill, int Low, int High)>();
            foreach (var entry in V("restricttoskill").Split(',').Select(e => e.Split('~').Select(p => p.Trim()).ToArray()))
                if (entry.Length >= 3 && int.TryParse(entry[1], CultureInfo.InvariantCulture, out var low) && int.TryParse(entry[2], CultureInfo.InvariantCulture, out var high) &&
                    low >= 0 && high >= 0 && SkillNamesKnown.Contains(entry[0].ToLowerInvariant()))
                    skills.Add((entry[0].ToLowerInvariant(), low, high));
            if (skills.Count > 0) restrictions.Add(All(skills, (n, s) => n.Skills.GetValueOrDefault(s.Skill) is var v && v >= s.Low && v <= s.High));
            if (L("restricttomalemodelcontains").Count > 0)
            {
                var needles = L("restricttomalemodelcontains").Select(ModelPath).ToList();
                restrictions.Add(All(needles, (n, s) => n.Race.IsNull || ModelPath(race?.Invoke(n.Race)?.MaleModel ?? "").Contains(s, StringComparison.Ordinal)));
            }
            if (Live(V("restricttogender")) && Polarity(V("restricttogender"), "female", "male", out var onlyFemale)) restrictions.Add(Flag(BaseFlags["female"], onlyFemale));
            var mustTemplate = L("restricttotemplateflags").Select(f => TemplateFlagBits.GetValueOrDefault(f.ToLowerInvariant())).Where(b => b != 0).ToList();
            if (mustTemplate.Count > 0) restrictions.Add(All(mustTemplate, (n, b) => (n.TemplateFlags & b) != 0));
            var notInherited = L("filterbytemplateflagexclude").Select(f => TemplateFlagBits.GetValueOrDefault(f.ToLowerInvariant())).Where(b => b != 0).ToList();
            if (notInherited.Count > 0) restrictions.Add(None(notInherited, (n, b) => !n.Template.IsNull && (n.TemplateFlags & b) != 0));
            var mustFlags = L("restricttoflags").Select(f => BaseFlags.GetValueOrDefault(f.ToLowerInvariant())).Where(b => b != 0).ToList();
            if (mustFlags.Count > 0) restrictions.Add(All(mustFlags, (n, b) => (n.Flags & b) != 0));
            if (L("restricttocombatstyle").Count > 0) restrictions.Add(Any(Forms("restricttocombatstyle", Kind.CombatStyle), (n, c) => n.CombatStyle == c));
            if (L("restricttoraces").Count > 0) restrictions.Add(Any(Forms("restricttoraces", Kind.Race), (n, r) => n.Race == r));
            if (L("restricttovoicetype").Count > 0) restrictions.Add(Any(Forms("restricttovoicetype", Kind.Voice), (n, v) => n.Voice == v));
            if (L("restricttokeywords").Count > 0) restrictions.Add(Any(Forms("restricttokeywords", Kind.Keyword), HasKeyword));
            return (first, second, restrictions);
        }

        private static readonly HashSet<string> SkillNamesKnown =
        [
            "onehanded", "twohanded", "marksman", "block", "smithing", "heavyarmor", "lightarmor", "pickpocket", "lockpicking", "sneak",
            "alchemy", "speechcraft", "alteration", "conjuration", "destruction", "illusion", "restoration", "enchanting",
        ];
    }

    /// <summary>As SkyPatcher: a ";" at the start of a line or after a space or tab starts a comment.</summary>
    internal static string StripComment(string line)
    {
        var text = line.AsSpan();
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        for (var i = 0; i < text.Length; i++)
            if (text[i] == ';' && (i == 0 || text[i - 1] == ' ' || text[i - 1] == '\t')) { text = text[..i]; break; }
        return text.Trim().ToString();
    }

    /// <summary>"Plugin.esp|5900" (the ID in hex, with or without 0x).</summary>
    private static FormKey? Form(string text)
    {
        var bar = text.IndexOf('|');
        if (bar <= 0) return null;
        var plugin = text[..bar].Trim();
        var id = text[(bar + 1)..].Trim();
        if (id.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) id = id[2..];
        if (!PluginNames.IsPlugin(plugin) || !uint.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number)) return null;
        try { return new FormKey(ModKey.FromFileName(plugin), number & 0x00FFFFFF); }
        catch (ArgumentException failure) { Core.Logging.NamLog.Failed(failure); return null; }
    }
}
