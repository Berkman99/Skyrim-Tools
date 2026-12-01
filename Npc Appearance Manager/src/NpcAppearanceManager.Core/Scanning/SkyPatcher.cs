using System.Globalization;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// SkyPatcher's NPC files in a mod (SKSE\Plugins\SkyPatcher\npc). Some replacers give an NPC another NPC's look
/// through them instead of editing its record: "filterByNPCs=Daegon.esp|5900:copyVisualStyle=Replacer.esp|800", often
/// with the body on another line for the same NPCs ("…:skin=Replacer.esp|801").
/// </summary>
public static class SkyPatcher
{
    /// <summary>A look a mod gives an NPC: that of <paramref name="Look"/>, with the body <paramref name="Skin"/> if it names one.</summary>
    public sealed record VisualCopy(FormKey Target, FormKey Look, FormKey? Skin);

    /// <param name="byEditorId">The NPC with that editor ID: SkyPatcher also takes NPCs by editor ID
    /// ("filterByNpcs=Belethor:copyVisualStyle=AZ_ExN_Belethor", as Exquisite NPC does).</param>
    public static IReadOnlyList<VisualCopy> VisualCopies(ModFolder mod, Func<string, FormKey?> byEditorId)
    {
        if (mod.IsGameDataFolder) return [];
        var folder = Path.Combine(mod.Path, "SKSE", "Plugins", "SkyPatcher", "npc");
        if (!Directory.Exists(folder)) return [];
        var looks = new Dictionary<FormKey, FormKey>();
        var skins = new Dictionary<FormKey, FormKey>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.ini", SearchOption.AllDirectories))
                foreach (var line in File.ReadLines(file))
                    Read(line, looks, skins, byEditorId);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return looks.Select(l => new VisualCopy(l.Key, l.Value, skins.TryGetValue(l.Key, out var s) ? s : null)).ToList();
    }

    internal static void Read(string line, Dictionary<FormKey, FormKey> looks, Dictionary<FormKey, FormKey> skins, Func<string, FormKey?>? byEditorId = null)
    {
        FormKey? Form(string text) => text.Contains('|') ? SkyPatcher.Form(text) : text.Length > 0 ? byEditorId?.Invoke(text) : null;
        var text = line.Split(';', 2)[0].Trim();
        if (text.Length == 0) return;
        List<FormKey>? npcs = null;
        FormKey? look = null, skin = null;
        foreach (var part in text.Split(':'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim();
            if (key.Equals("filterByNPCs", StringComparison.OrdinalIgnoreCase))
                npcs = value.Split(',').Select(v => Form(v.Trim())).OfType<FormKey>().ToList();
            else if (key.Equals("copyVisualStyle", StringComparison.OrdinalIgnoreCase)) look = Form(value);
            else if (key.Equals("skin", StringComparison.OrdinalIgnoreCase)) skin = Form(value);
        }
        if (npcs == null) return;
        foreach (var npc in npcs)
        {
            if (look is { } l) looks[npc] = l;
            if (skin is { } s) skins[npc] = s;
        }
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
        catch (ArgumentException) { return null; }
    }
}
