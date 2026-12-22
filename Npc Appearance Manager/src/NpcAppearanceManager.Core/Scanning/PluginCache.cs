using System.Collections.Concurrent;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>Opens plugins read-only on demand and keeps them open until disposed.</summary>
public sealed class PluginCache : IDisposable
{
    private readonly GameSetup _setup;
    private readonly ConcurrentDictionary<string, ISkyrimModDisposableGetter?> _byPath = new(StringComparer.OrdinalIgnoreCase);

    public PluginCache(GameSetup setup) => _setup = setup;

    /// <summary>Opens the winning copy of a plugin by file name (mods, then the game Data folder).</summary>
    public ISkyrimModGetter? Get(string pluginFileName)
    {
        var path = _setup.ResolvePluginPath(pluginFileName);
        return path == null ? null : GetByPath(path);
    }

    public ISkyrimModGetter? GetByPath(string path) =>
        _byPath.GetOrAdd(path, p =>
        {
            // Opened so Vortex can still deploy (replace the plugin in Data) while NAM is open.
            try { return SkyrimMod.CreateFromBinaryOverlay(p, GameSetup.Release, new BinaryReadParameters { FileSystem = SharedFileSystem.Instance }); }
            catch (Exception ex) { Core.Logging.NamLog.Failed(ex);
                _errors[p] = ex.Message;
                return null;
            }
        });

    private readonly ConcurrentDictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Why a plugin couldn't be opened (null: it could, or it wasn't tried).</summary>
    public string? ErrorOf(string path) => _errors.GetValueOrDefault(path);

    private readonly ConcurrentDictionary<FormKey, string?> _raceNames = new();

    /// <summary>A race's in-game name (its editor ID if it has none), from the plugin that adds it.</summary>
    public string? RaceName(FormKey race) =>
        race.IsNull ? null : _raceNames.GetOrAdd(race, r =>
        {
            var record = PluginRecords.Race(Get(r.ModKey.FileName), r);
            if (record == null) return null;
            string? name;
            try { name = NameText.Fix(record.Name?.String); }
            catch (Exception failure) { Core.Logging.NamLog.Failed(failure); name = null; } // localized plugin whose string files couldn't be read
            return string.IsNullOrWhiteSpace(name) ? record.EditorID : name.Trim();
        });

    private readonly ConcurrentDictionary<FormKey, string?> _raceLabels = new();

    /// <summary>The race filter's label for a race (see <see cref="NpcRaces"/>), or null when its NPCs aren't listed.</summary>
    public string? RaceLabel(FormKey race) =>
        race.IsNull ? null : _raceLabels.GetOrAdd(race, r =>
            PluginRecords.Race(Get(r.ModKey.FileName), r) is { } record ? NpcRaces.LabelOf(record, RaceName(r), GameRaceNames) : null);

    /// <summary>The race filter's label for a race NAM knows (see <see cref="NpcRaces.KnownLabelOf"/>), or null.</summary>
    public string? KnownRaceLabel(FormKey race) =>
        race.IsNull ? null : PluginRecords.Race(Get(race.ModKey.FileName), race) is { } record ? NpcRaces.KnownLabelOf(record, RaceName(race), GameRaceNames) : null;

    private IReadOnlyDictionary<string, string>? _gameRaceNames;

    /// <summary>What Skyrim's and Saints &amp; Seducers' own races are called in the game's language, with their labels.</summary>
    private IReadOnlyDictionary<string, string> GameRaceNames => LazyInitializer.EnsureInitialized(ref _gameRaceNames, () =>
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in NpcRaces.GameRacePlugins)
            if (Get(file) is { } plugin)
                foreach (var race in plugin.Races)
                    if (race.FormKey.ModKey == plugin.ModKey && NpcRaces.BaseLabelOf(race) is { } label && RaceName(race.FormKey) is { } name)
                        names.TryAdd(name, label);
        return names;
    })!;

    public void Dispose()
    {
        foreach (var mod in _byPath.Values) mod?.Dispose();
        _byPath.Clear();
    }
}
