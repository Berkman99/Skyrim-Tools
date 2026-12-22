using System.Runtime.CompilerServices;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// A plugin's NPCs, leveled NPCs and races by form key, read once for each open plugin. The plugin reader reads a whole group of
/// records again each time it's asked for one (thousands of NPCs, every time), so each group is gone through once here.
/// </summary>
public static class PluginRecords
{
    private sealed class Records(ISkyrimModGetter mod)
    {
        private Dictionary<FormKey, INpcGetter>? _npcs;
        private HashSet<FormKey>? _leveled;
        private Dictionary<FormKey, IRaceGetter>? _races;

        public Dictionary<FormKey, IRaceGetter> Races
        {
            get
            {
                lock (this)
                {
                    if (_races != null) return _races;
                    var races = new Dictionary<FormKey, IRaceGetter>();
                    foreach (var race in mod.Races) races.TryAdd(race.FormKey, race);
                    return _races = races;
                }
            }
        }

        public Dictionary<FormKey, INpcGetter> Npcs
        {
            get
            {
                lock (this)
                {
                    if (_npcs != null) return _npcs;
                    var npcs = new Dictionary<FormKey, INpcGetter>();
                    foreach (var npc in mod.Npcs) npcs.TryAdd(npc.FormKey, npc);
                    return _npcs = npcs;
                }
            }
        }

        public HashSet<FormKey> Leveled
        {
            get
            {
                lock (this) return _leveled ??= mod.LeveledNpcs.Select(l => l.FormKey).ToHashSet();
            }
        }
    }

    private static readonly ConditionalWeakTable<ISkyrimModGetter, Records> Read = new();

    private static Records Of(ISkyrimModGetter mod) => Read.GetValue(mod, m => new Records(m));

    /// <summary>The plugin's NPC record with this key (null: it has none).</summary>
    public static INpcGetter? Npc(ISkyrimModGetter? mod, FormKey key) =>
        mod != null && Of(mod).Npcs.TryGetValue(key, out var npc) ? npc : null;

    /// <summary>The plugin's race record with this key (null: it has none).</summary>
    public static IRaceGetter? Race(ISkyrimModGetter? mod, FormKey key) =>
        mod != null && Of(mod).Races.TryGetValue(key, out var race) ? race : null;

    /// <summary>Whether the plugin has a leveled NPC with this key.</summary>
    public static bool HasLeveledNpc(ISkyrimModGetter mod, FormKey key) => Of(mod).Leveled.Contains(key);
}
