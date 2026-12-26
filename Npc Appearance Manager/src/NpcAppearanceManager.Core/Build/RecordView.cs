using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Build;

/// <summary>One mod's file of a plugin: two mods can have different files of the same name.</summary>
internal sealed record PluginCopy(ModKey Plugin, ModFolder Owner, ISkyrimModGetter File);

/// <summary>
/// The records Save reads for one mod: the plugin list, with that mod's own file of each plugin another mod also has.
/// Only those few files are looked up on their own; everything else comes from the plugin list, already looked up once.
/// A mod with no such plugin reads the plugin list as it is.
/// </summary>
internal sealed class RecordView
{
    /// <summary>The plugin list: the game's plugins, and one file of each other plugin read.</summary>
    public ILinkCache<ISkyrimMod, ISkyrimModGetter> All { get; }

    private readonly ILinkCache<ISkyrimMod, ISkyrimModGetter>? _own;
    private readonly HashSet<ModKey> _swapped = [];
    private readonly int _lastSwapped = -1;
    private readonly ModFolder? _mod;
    private readonly IReadOnlyDictionary<ModKey, int> _place;
    private readonly Func<ModKey, ModFolder?> _ownerInAll;
    private readonly IReadOnlyList<List<PluginCopy>> _shared;

    /// <summary>The plugin list alone (no mod's own files, nor what mod each plugin is from).</summary>
    public RecordView(ILinkCache<ISkyrimMod, ISkyrimModGetter> all) : this(all, new Dictionary<ModKey, int>(), _ => null, [], null, []) { }

    /// <param name="place">Each plugin's place in the load order (the ones read from mods included).</param>
    /// <param name="ownerInAll">The mod whose file of a plugin is in the plugin list.</param>
    /// <param name="shared">The plugins more than one mod has a file of, each with every mod's file.</param>
    /// <param name="mod">The mod whose own files are in <paramref name="own"/>.</param>
    public RecordView(ILinkCache<ISkyrimMod, ISkyrimModGetter> all, IReadOnlyDictionary<ModKey, int> place, Func<ModKey, ModFolder?> ownerInAll,
        IReadOnlyList<List<PluginCopy>> shared, ModFolder? mod, IReadOnlyList<PluginCopy> own)
    {
        All = all;
        _place = place;
        _ownerInAll = ownerInAll;
        _shared = shared;
        _mod = mod;
        if (own.Count == 0) return;
        _own = own.OrderBy(c => Place(c.Plugin)).Select(c => c.File).ToImmutableLinkCache<ISkyrimMod, ISkyrimModGetter>();
        _swapped = own.Select(c => c.Plugin).ToHashSet();
        _lastSwapped = _swapped.Max(Place);
    }

    /// <summary>
    /// A face part no plugin read here has, from any other installed mod's file of its plugin (two mods can have different
    /// files of the same name, and only one of them is read).
    /// </summary>
    public Func<FormKey, Type, IMajorRecordGetter?>? Elsewhere { get; init; }

    private int Place(ModKey plugin) => _place.TryGetValue(plugin, out var at) ? at : -1;

    /// <summary>The mod whose file of a plugin this view reads (null: the game's own, or not known).</summary>
    public ModFolder? OwnerOf(ModKey plugin) => _swapped.Contains(plugin) ? _mod : _ownerInAll(plugin);

    /// <summary>Every version of a record, the winning one first.</summary>
    public List<IModContext<T>> Versions<T>(FormKey key) where T : class, IMajorRecordGetter
    {
        var all = All.ResolveAllSimpleContexts<T>(key);
        if (_own == null) return all.ToList();
        return all.Where(c => !_swapped.Contains(c.ModKey)).Concat(_own.ResolveAllSimpleContexts<T>(key))
            .OrderByDescending(c => Place(c.ModKey)).ToList();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<FormKey, IMajorRecordGetter?> _game = [];

    /// <summary>A record as the game itself has it, whatever a mod made of it; one only mods have, as they have it.</summary>
    public T? OfGame<T>(FormKey key) where T : class, IMajorRecordGetter =>
        _game.GetOrAdd(key, _ => All.ResolveAllSimpleContexts<T>(key).FirstOrDefault(c => PluginNames.IsBaseMaster(c.ModKey.FileName))?.Record
            ?? (TryResolve<T>(key, out var record) ? record : null)) as T;

    // Every head part by name, the plugin list's (read once for all mods) and this mod's own files'.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Dictionary<string, List<FormKey>>> NamedIn = new();
    private static Dictionary<string, List<FormKey>> Named(ILinkCache<ISkyrimMod, ISkyrimModGetter> plugins) => NamedIn.GetValue(plugins, _ =>
    {
        var named = new Dictionary<string, List<FormKey>>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in plugins.ListedOrder.OfType<ISkyrimModGetter>())
            foreach (var part in plugin.HeadParts)
            {
                if (part.EditorID is not { Length: > 0 } name) continue;
                if (!named.TryGetValue(name, out var keys)) named[name] = keys = [];
                if (!keys.Contains(part.FormKey)) keys.Add(part.FormKey);
            }
        return named;
    });

    /// <summary>The head part of a name: this mod's own, else one from the preferred plugins, else the first in the load order.</summary>
    public IHeadPartGetter? PartNamed(string name, IReadOnlySet<ModKey>? preferred = null)
    {
        List<FormKey> own = _own != null && Named(_own).TryGetValue(name, out var o) ? o : [], all = Named(All).TryGetValue(name, out var a) ? a : [];
        foreach (var key in own.Concat(preferred == null ? all : all.OrderByDescending(k => preferred.Contains(k.ModKey))))
            if (TryResolve<IHeadPartGetter>(key, out var part) && string.Equals(part.EditorID, name, StringComparison.OrdinalIgnoreCase)) return part;
        return null;
    }

    /// <summary>The head parts a face file names, or null when it names one nobody has (its names say nothing then).</summary>
    public List<IHeadPartGetter>? PartsOf(IReadOnlySet<string> shapes)
    {
        var parts = new List<IHeadPartGetter>();
        foreach (var shape in shapes)
        {
            if (PartNamed(shape) is not { } part) return null;
            parts.Add(part);
        }
        return parts;
    }

    private IEnumerable<IModContext<IMajorRecordGetter>> Versions(FormKey key, Type type) =>
        All.ResolveAllSimpleContexts(key, type).Where(c => !_swapped.Contains(c.ModKey)).Concat(_own!.ResolveAllSimpleContexts(key, type))
            .OrderByDescending(c => Place(c.ModKey));

    // The plugin list's winner stands when it's above every plugin this mod has its own file of (most look-ups).
    private bool Stands(ModKey winner) => !_swapped.Contains(winner) && Place(winner) > _lastSwapped;

    public bool TryResolve<T>(FormKey key, out T record) where T : class, IMajorRecordGetter
    {
        if (Read(key, out record)) return true;
        record = (Elsewhere?.Invoke(key, typeof(T)) as T)!;
        return record != null;
    }

    public bool TryResolve(FormKey key, Type type, out IMajorRecordGetter record)
    {
        if (Read(key, type, out record)) return true;
        record = Elsewhere?.Invoke(key, type)!;
        return record != null;
    }

    private bool Read<T>(FormKey key, out T record) where T : class, IMajorRecordGetter
    {
        if (_own == null) return All.TryResolve(key, out record!);
        if (All.TryResolveSimpleContext<T>(key, out var winner) && Stands(winner.ModKey))
        {
            record = winner.Record;
            return true;
        }
        record = Versions<T>(key).FirstOrDefault()?.Record!;
        return record != null;
    }

    private bool Read(FormKey key, Type type, out IMajorRecordGetter record)
    {
        if (_own == null) return All.TryResolve(key, type, out record!);
        if (All.TryResolveSimpleContext(key, type, out var winner) && Stands(winner.ModKey))
        {
            record = winner.Record;
            return true;
        }
        record = Versions(key, type).FirstOrDefault()?.Record!;
        return record != null;
    }

    /// <summary>
    /// A record of any kind. Looking up every version of any kind reads every plugin, so this mod's own file is asked
    /// after the plugin list's winner only.
    /// </summary>
    public bool TryResolve(FormKey key, out IMajorRecordGetter record)
    {
        if (_own == null) return All.TryResolve<IMajorRecordGetter>(key, out record!);
        var found = All.TryResolveSimpleContext<IMajorRecordGetter>(key, out var winner);
        if (found && Stands(winner!.ModKey))
        {
            record = winner.Record;
            return true;
        }
        if (_own.TryResolve<IMajorRecordGetter>(key, out record!)) return true;
        record = found && !_swapped.Contains(winner!.ModKey) ? winner.Record : null!;
        return record != null;
    }

    /// <summary>
    /// The versions of an NPC in other mods' files of plugins this view reads another mod's file of, with their place in
    /// the load order (the plugin's).
    /// </summary>
    public IEnumerable<(ModKey Plugin, INpcGetter Record, ModFolder Owner, int Place)> OtherCopies(FormKey npc)
    {
        foreach (var copies in _shared)
        {
            var read = OwnerOf(copies[0].Plugin);
            foreach (var copy in copies)
                if (!string.Equals(copy.Owner.Path, read?.Path, StringComparison.OrdinalIgnoreCase) && Scanning.PluginRecords.Npc(copy.File, npc) is { } record)
                    yield return (copy.Plugin, record, copy.Owner, Place(copy.Plugin));
        }
    }

    /// <summary>A plugin's place in the load order (-1: not in it).</summary>
    public int PlaceOf(ModKey plugin) => Place(plugin);
}
