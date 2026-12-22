using System.Globalization;
using System.Text;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// Recast's patch files in a mod (SKSE\Plugins\Recast\Patches, every .toml in it and its folders), read the way Recast
/// reads them. A Recast replacer leaves the game's NPC records alone and gives an NPC the look of an NPC of its own in game:
/// "target = Lydia, face = VIS2_FDN_Lydia", with the body and name on the same block. Recast copies that NPC's face, head
/// parts, hair colour, body tint, height, weight, body and sex onto the NPC, keeping its race; a body or sex entry wins over
/// the copied one. Of several entries for the same NPC, the file with the highest priority wins (then the file name, then
/// the line), across all mods.
/// </summary>
public static class Recast
{
    public static string PatchFolder(ModFolder mod) => Path.Combine(mod.Path, "SKSE", "Plugins", "Recast", "Patches");

    /// <summary>The records a patch names, as Recast finds them.</summary>
    public sealed class Game
    {
        /// <summary>An NPC by editor ID, as a file of that mod names it (its own plugins first, on or off, then the game's).</summary>
        public required Func<ModFolder, string, FormKey?> Npc { get; init; }

        /// <summary>A body (armor) by editor ID, the same way.</summary>
        public required Func<ModFolder, string, FormKey?> Armor { get; init; }

        /// <summary>An NPC's record, as that mod has it (its own plugins first, then the game's).</summary>
        public required Func<ModFolder, FormKey, INpcGetter?> Record { get; init; }
    }

    /// <summary>One value of one entry, with where it stands among Recast's entries for the same NPC.</summary>
    private sealed record Value<T>(T Data, int Priority, string FileName, int Line, bool InGame, string Mod);

    private sealed class Target
    {
        public Value<FormKey>? Face;
        public Value<FormKey>? Body;
        public Value<bool>? Female;
        public Value<string>? Name;
        public Value<IReadOnlyList<Layer>>? Overlays;
    }

    /// <summary>One RaceMenu overlay a Recast patch paints: its slot ("Face [Ovl0]"), texture, tint (ARGB) and alpha.</summary>
    public sealed record Layer(string Slot, string Texture, int? Tint, float Alpha);


    /// <summary>What Recast's patches give NPCs: see <see cref="Read"/>.</summary>
    public sealed class Result
    {
        /// <summary>What each face mod's files give each NPC, by mod folder.</summary>
        public Dictionary<string, Dictionary<FormKey, SkyPatcher.Changes>> Changes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }


    /// <summary>
    /// What each face mod's Recast files give each NPC, by mod folder, as SkyPatcher changes: a face is the look of the
    /// NPC it names (<see cref="SkyPatcher.Changes.Look"/>). A look is in game when its mod is on, Recast reads its file (no
    /// mod above it has a file at the same place) and its entry wins over every other mod's.
    /// </summary>
    /// <param name="inGame">Whether Recast reads that file of that mod in game (its place under the patches folder).</param>
    public static Result Read(IEnumerable<ModFolder> lookMods, IEnumerable<ModFolder> otherMods,
        Game game, Func<ModFolder, string, bool> inGame)
    {
        var own = new Dictionary<string, Dictionary<FormKey, Target>>(StringComparer.OrdinalIgnoreCase);
        var winners = new Dictionary<FormKey, Target>();
        var looks = lookMods.ToList();
        foreach (var mod in looks.Concat(otherMods.Where(m => m.IsEnabled)).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (mod.IsGameDataFolder || !Directory.Exists(PatchFolder(mod))) continue;
            var isLooks = looks.Contains(mod);
            var mine = new Dictionary<FormKey, Target>();
            foreach (var file in Files(PatchFolder(mod)))
            {
                var relative = Path.GetRelativePath(PatchFolder(mod), file);
                var counts = inGame(mod, relative);
                if (!isLooks && !counts) continue;
                foreach (var entry in Entries(file, mod, game, counts))
                {
                    if (isLooks) Merge(mine, entry.Npc, entry.Set);
                    if (counts) Merge(winners, entry.Npc, entry.Set);
                }
            }
            if (isLooks) own[mod.Path] = mine;
        }

        var result = new Result();
        foreach (var mod in looks)
        {
            var changes = result.Changes[mod.Path] = [];
            if (!own.TryGetValue(mod.Path, out var mine)) continue;
            foreach (var (npc, target) in mine)
            {
                if (target.Face is not { } face)
                {
                    // A body alone goes on the NPC's own face; a sex or name alone changes nothing NAM gives.
                    if (target.Body is { } only)
                        changes[npc] = new SkyPatcher.Changes { FromRecast = true, SetsSkin = true, Skin = only.Data, Order = Wins(only, winners.GetValueOrDefault(npc)?.Body) ? Order(only) : null };
                    continue;
                }
                var record = game.Record(mod, face.Data);
                var won = Wins(face, winners.GetValueOrDefault(npc)?.Face);
                changes[npc] = new SkyPatcher.Changes
                {
                    FromRecast = true,
                    Look = face.Data,
                    SetsSkin = true,
                    Skin = target.Body?.Data ?? (record == null || record.WornArmor.IsNull ? null : record.WornArmor.FormKey),
                    Female = target.Female?.Data ?? record?.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female),
                    Name = target.Name?.Data,
                    Overlays = target.Overlays?.Data,
                    Order = won ? Order(face) : null,
                };
            }
        }
        return result;
    }

    /// <summary>After SkyPatcher's: Recast gives its looks again on every game load, so they win over SkyPatcher's.</summary>
    private static string Order<T>(Value<T> value) => $"~recast\u0001{(long)value.Priority + int.MaxValue + 1:D10}\u0001{value.FileName}\u0001{value.Line:D6}";

    private static bool Wins<T>(Value<T> mine, Value<T>? winner) =>
        mine.InGame && winner != null && winner.Priority == mine.Priority && winner.FileName == mine.FileName && winner.Line == mine.Line;

    private static void Merge(Dictionary<FormKey, Target> into, FormKey npc, Action<Target> set)
    {
        if (!into.TryGetValue(npc, out var target)) into[npc] = target = new Target();
        set(target);
    }

    /// <summary>Whether <paramref name="value"/> wins over <paramref name="was"/>, as Recast settles two entries for the same NPC.</summary>
    private static bool Beats<T>(Value<T> value, Value<T>? was)
    {
        if (was == null) return true;
        if (value.Priority != was.Priority) return value.Priority > was.Priority;
        var byName = string.CompareOrdinal(value.FileName, was.FileName);
        return byName != 0 ? byName > 0 : value.Line > was.Line;
    }

    /// <summary>Every .toml under the folder and its folders, as Recast finds them (sorted by path).</summary>
    internal static IEnumerable<string> Files(string folder)
    {
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => Path.GetExtension(f).Equals(".toml", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); yield break; }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); yield break; }
        files.Sort(StringComparer.Ordinal);
        foreach (var file in files) yield return file;
    }

    private sealed record Entry(FormKey Npc, Action<Target> Set);

    /// <summary>The entries of one patch file, each giving one NPC one value.</summary>
    private static IEnumerable<Entry> Entries(string file, ModFolder mod, Game game, bool inGame)
    {
        Toml.Document doc;
        try { doc = Toml.Parse(File.ReadAllText(file)); }
        catch (IOException failure) { Core.Logging.NamLog.Failed(failure); yield break; }
        catch (UnauthorizedAccessException failure) { Core.Logging.NamLog.Failed(failure); yield break; }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); yield break; } // a file it can't read: Recast skips it too
        if (doc.Table("manifest") is not { } manifest || manifest.Integer("api_version") != 1) yield break;
        var priority = (int)Math.Clamp(manifest.Integer("priority") ?? 0, int.MinValue, int.MaxValue);
        var name = Path.GetFileName(file);

        FormKey? Npc(Toml.Item? item) => Select(item, id => game.Npc(mod, id));
        FormKey? Armor(Toml.Item? item) => Select(item, id => game.Armor(mod, id));
        Entry Face(FormKey npc, FormKey face, int line) => new(npc, t => { var v = new Value<FormKey>(face, priority, name, line, inGame, mod.Path); if (Beats(v, t.Face)) t.Face = v; });
        Entry Body(FormKey npc, FormKey body, int line) => new(npc, t => { var v = new Value<FormKey>(body, priority, name, line, inGame, mod.Path); if (Beats(v, t.Body)) t.Body = v; });
        Entry Sex(FormKey npc, bool female, int line) => new(npc, t => { var v = new Value<bool>(female, priority, name, line, inGame, mod.Path); if (Beats(v, t.Female)) t.Female = v; });
        Entry Painted(FormKey npc, IReadOnlyList<Layer> slots, int line) => new(npc, t => { var v = new Value<IReadOnlyList<Layer>>(slots, priority, name, line, inGame, mod.Path); if (Beats(v, t.Overlays)) t.Overlays = v; });
        Entry Named(FormKey npc, string text, int line) => new(npc, t => { var v = new Value<string>(text, priority, name, line, inGame, mod.Path); if (Beats(v, t.Name)) t.Name = v; });

        foreach (var block in doc.Arrays("recasts"))
            if (Npc(block.Get("target")) is { } target && Npc(block.Get("source")) is { } source)
                yield return Face(target, source, block.Line);
        if (doc.Table("replacements") is { } replacements)
            foreach (var (key, value) in replacements.Items)
                if (Select(new Toml.Item(key, value.Line), id => game.Npc(mod, id)) is { } target && Npc(value) is { } source)
                    yield return Face(target, source, value.Line);
        if (doc.Table("bodies") is { } bodies)
            foreach (var (key, value) in bodies.Items)
                if (Npc(new Toml.Item(key, value.Line)) is { } target && Armor(value) is { } body)
                    yield return Body(target, body, value.Line);
        if (doc.Table("sexes") is { } sexes)
            foreach (var (key, value) in sexes.Items)
                if (Npc(new Toml.Item(key, value.Line)) is { } target && SexOf(value) is { } female)
                    yield return Sex(target, female, value.Line);
        foreach (var block in doc.Arrays("npcs"))
        {
            if (Npc(block.Get("target")) is not { } target) continue;
            var faceItem = block.Get("face");
            var sourceItem = block.Get("source");
            if (faceItem != null && sourceItem != null) continue; // Recast skips a block naming both
            if (Npc(faceItem ?? sourceItem) is { } face) yield return Face(target, face, (faceItem ?? sourceItem)!.Line);
            if (block.Get("body") is { } bodyItem && Armor(bodyItem) is { } body) yield return Body(target, body, bodyItem.Line);
            if (block.Get("sex") is { } sexItem && SexOf(sexItem) is { } female) yield return Sex(target, female, sexItem.Line);
            if (block.Get("name") is { Value: string text } nameItem && text.Length > 0) yield return Named(target, text, nameItem.Line);
            if (block.Get("overlays") is { Value: List<object?> layers } paintItem && Layers(layers) is { Count: > 0 } slots) yield return Painted(target, slots, paintItem.Line);
        }
    }

    /// <summary>
    /// The slots of an overlay list Recast paints: "&lt;Body|Hands|Feet|Face&gt; [OvlN]" within RaceMenu's slots (6 on the
    /// body, 3 on the others), each with a texture.
    /// </summary>
    private static List<Layer> Layers(List<object?> layers)
    {
        var slots = new List<Layer>();
        foreach (var layer in layers)
        {
            if (layer is not Dictionary<string, Toml.Item> table || table.GetValueOrDefault("node")?.Value is not string node ||
                table.GetValueOrDefault("texture")?.Value is not string { Length: > 0 } texture) continue;
            var match = System.Text.RegularExpressions.Regex.Match(node, @"^(Body|Hands|Feet|Face) \[Ovl(\d{1,2})\]$");
            if (match.Success && int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) < (match.Groups[1].Value == "Body" ? 6 : 3) && !slots.Any(l => l.Slot == node))
                slots.Add(new Layer(node, texture,
                    table.GetValueOrDefault("tint")?.Value is long tint ? unchecked((int)(uint)(tint & 0xFFFFFFFF)) : null,
                    table.GetValueOrDefault("alpha")?.Value switch { double d => (float)Math.Clamp(d, 0, 1), long l => Math.Clamp(l, 0, 1), _ => 1f }));
        }
        return slots;
    }

    private static bool? SexOf(Toml.Item item) => item.Value switch
    {
        bool b => b,
        string s when s.Equals("female", StringComparison.OrdinalIgnoreCase) || s.Equals("f", StringComparison.OrdinalIgnoreCase) => true,
        string s when s.Equals("male", StringComparison.OrdinalIgnoreCase) || s.Equals("m", StringComparison.OrdinalIgnoreCase) => false,
        _ => null,
    };

    /// <summary>
    /// A record a patch names: "0x&lt;hex&gt;~Plugin.esp" (or { form_id = ... }) by form ID, anything else (or { editor_id = ... })
    /// by editor ID.
    /// </summary>
    internal static FormKey? Select(Toml.Item? item, Func<string, FormKey?> byEditorId)
    {
        switch (item?.Value)
        {
            case string text when text.Length > 0:
                if (FormId(text) is { } key) return key;
                return text.Contains('~') ? null : byEditorId(text);
            case Dictionary<string, Toml.Item> table:
                if (table.TryGetValue("form_id", out var id) && table.ContainsKey("editor_id")) return null;
                if (id?.Value is string formId) return FormId(formId);
                if (table.TryGetValue("editor_id", out var editor) && editor.Value is string editorId && editorId.Length > 0) return byEditorId(editorId);
                return null;
            default:
                return null;
        }
    }

    /// <summary>"0x000A2C8E~Skyrim.esm": the local form ID (the plugin's index left out) in that plugin.</summary>
    internal static FormKey? FormId(string text)
    {
        var tilde = text.IndexOf('~');
        if (text.Length < 4 || text[0] != '0' || (text[1] != 'x' && text[1] != 'X') || tilde <= 2 || tilde >= text.Length - 1) return null;
        var hex = text[2..tilde];
        if (hex.Length > 8 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)) return null;
        id = (id & 0xFF000000u) == 0xFE000000u ? id & 0xFFFu : id & 0xFFFFFFu;
        try { return new FormKey(ModKey.FromFileName(text[(tilde + 1)..]), id); }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); return null; } // not a plugin name
    }

    /// <summary>
    /// The part of TOML Recast's patches use: tables, arrays of tables, and keys with strings, numbers, true/false and
    /// inline tables. Other values (arrays) are skipped.
    /// </summary>
    internal static class Toml
    {
        public sealed record Item(object? Value, int Line);

        public sealed class Table
        {
            public int Line { get; init; }

            public List<(string Key, Item Value)> Items { get; } = [];
            public Item? Get(string key) => Items.LastOrDefault(i => i.Key == key).Value;
            public long? Integer(string key) => Get(key)?.Value as long?;
        }

        public sealed class Document
        {
            public Dictionary<string, Table> Tables { get; } = [];
            public Dictionary<string, List<Table>> ArraysOf { get; } = [];
            public Table? Table(string name) => Tables.GetValueOrDefault(name);
            public IEnumerable<Table> Arrays(string name) => ArraysOf.GetValueOrDefault(name) ?? [];
        }

        public static Document Parse(string text)
        {
            var doc = new Document();
            Table? current = null; // null: the root, which Recast's patches don't use
            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (var n = 0; n < lines.Length; n++)
            {
                var line = Uncomment(lines[n]).Trim();
                if (line.Length == 0) continue;
                var at = n + 1;
                if (line.StartsWith("[[", StringComparison.Ordinal))
                {
                    var close = line.IndexOf("]]", StringComparison.Ordinal);
                    if (close < 2) throw new FormatException($"line {at}: unclosed [[");
                    var name = Unquote(line[2..close].Trim());
                    if (!doc.ArraysOf.TryGetValue(name, out var list)) doc.ArraysOf[name] = list = [];
                    list.Add(current = new Table { Line = at });
                    continue;
                }
                if (line.StartsWith('['))
                {
                    var close = line.IndexOf(']');
                    if (close < 1) throw new FormatException($"line {at}: unclosed [");
                    var name = Unquote(line[1..close].Trim());
                    doc.Tables[name] = current = new Table { Line = at };
                    continue;
                }
                var eq = KeyEnd(line);
                if (eq < 0) throw new FormatException($"line {at}: not a key = value");
                var key = Unquote(line[..eq].Trim());
                var rest = line[(eq + 1)..].Trim();
                // An array (an overlay list, say) may span lines: read on until its brackets close.
                while (Depth(rest) > 0 && n + 1 < lines.Length) rest += "\n" + Uncomment(lines[++n]);
                var pos = 0;
                var value = ParseValue(rest, ref pos);
                current?.Items.Add((key, new Item(value, at)));
            }
            return doc;
        }

        private static int Depth(string s)
        {
            var depth = 0;
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c is '"' or '\'') i = SkipString(s, i);
                else if (c is '[' or '{') depth++;
                else if (c is ']' or '}') depth--;
            }
            return depth;
        }

        private static int SkipString(string s, int start)
        {
            var quote = s[start];
            for (var i = start + 1; i < s.Length; i++)
            {
                if (quote == '"' && s[i] == '\\') { i++; continue; }
                if (s[i] == quote) return i;
            }
            return s.Length;
        }

        private static string Uncomment(string line)
        {
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] is '"' or '\'') i = SkipString(line, i);
                else if (line[i] == '#') return line[..i];
            }
            return line;
        }

        private static int KeyEnd(string line)
        {
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] is '"' or '\'') i = SkipString(line, i);
                else if (line[i] == '=') return i;
            }
            return -1;
        }

        private static string Unquote(string key)
        {
            if (key.Length >= 2 && (key[0] == '"' || key[0] == '\''))
            {
                var pos = 0;
                return (string)ParseValue(key, ref pos)!;
            }
            return key;
        }

        private static void SkipSpace(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        }

        private static object? ParseValue(string s, ref int pos)
        {
            SkipSpace(s, ref pos);
            if (pos >= s.Length) throw new FormatException("missing value");
            var c = s[pos];
            if (c == '"') return BasicString(s, ref pos);
            if (c == '\'')
            {
                var end = s.IndexOf('\'', pos + 1);
                if (end < 0) throw new FormatException("unclosed string");
                var literal = s[(pos + 1)..end];
                pos = end + 1;
                return literal;
            }
            if (c == '{')
            {
                pos++;
                var table = new Dictionary<string, Item>();
                for (;;)
                {
                    SkipSpace(s, ref pos);
                    if (pos >= s.Length) throw new FormatException("unclosed inline table");
                    if (s[pos] == '}') { pos++; return table; }
                    if (s[pos] == ',') { pos++; continue; }
                    var eq = s.IndexOf('=', pos);
                    if (eq < 0) throw new FormatException("inline table without =");
                    var key = Unquote(s[pos..eq].Trim());
                    pos = eq + 1;
                    table[key] = new Item(ParseValue(s, ref pos), 0);
                }
            }
            if (c == '[')
            {
                pos++;
                var list = new List<object?>();
                for (;;)
                {
                    SkipSpace(s, ref pos);
                    if (pos >= s.Length) throw new FormatException("unclosed array");
                    if (s[pos] == ']') { pos++; return list; }
                    if (s[pos] == ',') { pos++; continue; }
                    list.Add(ParseValue(s, ref pos));
                }
            }
            var start = pos;
            while (pos < s.Length && s[pos] is not (',' or '}' or ']') && !char.IsWhiteSpace(s[pos])) pos++;
            var word = s[start..pos];
            if (word == "true") return true;
            if (word == "false") return false;
            var digits = word.Replace("_", "");
            if (long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)) return integer;
            if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(digits[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)) return hex;
            if (double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return number;
            throw new FormatException($"unknown value {word}");
        }

        private static string BasicString(string s, ref int pos)
        {
            var text = new StringBuilder();
            for (var i = pos + 1; i < s.Length; i++)
            {
                var c = s[i];
                if (c == '"') { pos = i + 1; return text.ToString(); }
                if (c != '\\') { text.Append(c); continue; }
                if (++i >= s.Length) break;
                switch (s[i])
                {
                    case 'n': text.Append('\n'); break;
                    case 't': text.Append('\t'); break;
                    case 'r': text.Append('\r'); break;
                    case 'b': text.Append('\b'); break;
                    case 'f': text.Append('\f'); break;
                    case 'u' when i + 4 < s.Length:
                        text.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; break;
                    case 'U' when i + 8 < s.Length:
                        text.Append(char.ConvertFromUtf32(Convert.ToInt32(s.Substring(i + 1, 8), 16))); i += 8; break;
                    default: text.Append(s[i]); break;
                }
            }
            throw new FormatException("unclosed string");
        }
    }
}
