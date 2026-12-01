using System.Collections.Concurrent;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Environment;
using NpcAppearanceManager.Core.Scanning;

namespace NpcAppearanceManager.Core.Build;

/// <summary>
/// Possible add-ons, for the question Save asks: one group per face mod you picked from. The ones
/// in <see cref="LikeAnotherFace"/> look like another face mod's face for the NPC (its own record, say, in an esp merge).
/// </summary>
public sealed record AddOnGroup(string FaceMod, IReadOnlyList<string> AddOns)
{
    public IReadOnlySet<string> LikeAnotherFace { get; init; } = new HashSet<string>();
}

/// <summary>
/// Mods (enabled or disabled: add-ons work either way) that change the face files of an NPC you picked a face for, without being a face of their own (makeup
/// removers, colour textures, .tri files). A mod with both the face mesh and the face tint of an NPC is a face mod for it,
/// not an add-on. One that sits above the face's mod is asked about in <see cref="Ask"/> and counts for the face when
/// ticked: none is linked by itself.
/// </summary>
public sealed class AddOnScan
{
    private sealed record Candidate(ModSummary AddOn, FaceFiles Files);

    public static readonly AddOnScan None = new([], []);

    private readonly Dictionary<(ModSummary Face, FormKey Npc), List<Candidate>> _candidates;

    private AddOnScan(Dictionary<(ModSummary, FormKey), List<Candidate>> candidates, IReadOnlyList<AddOnGroup> ask)
    {
        _candidates = candidates;
        Ask = ask;
    }

    /// <summary>The possible add-ons, by the face mod they sit above.</summary>
    public IReadOnlyList<AddOnGroup> Ask { get; }

    /// <summary>How a ticked add-on is remembered.</summary>
    public static string Key(string faceMod, string addOn) => faceMod + "|" + addOn;

    public static AddOnScan Find(GameSetup setup, IReadOnlyList<ModSummary> allMods, NpcIndex index,
        IReadOnlyDictionary<FormKey, NpcLook> picks, CancellationToken ct = default)
    {
        // The faces picked from a mod (a copied face is the other NPC's). The game's own faces have no add-ons.
        var faces = picks.Values.Where(l => !l.Source.Mod.IsGameDataFolder).Select(l => (l.Source, Npc: l.FaceNpc)).Distinct().ToList();
        if (faces.Count == 0) return None;
        var needed = faces.Select(f => FaceGenPaths.Key(f.Npc)).ToHashSet();
        var active = setup.LoadOrder.Select(k => k.FileName.String).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // What each mod (enabled or disabled) has of those NPCs' face files, leaving out mods that have both files of an NPC.
        var found = new ConcurrentDictionary<ModSummary, Dictionary<string, FaceFiles>>();
        Parallel.ForEach(allMods.Where(m => !m.Mod.IsGameDataFolder),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, mod =>
            {
                var files = NpcScanner.IndexFaceFiles(mod, active, archives: mod.IsAppearanceMod)
                    .Where(f => needed.Contains(f.Key) && !(f.Value.HasNif && f.Value.HasDds))
                    .ToDictionary(f => f.Key, f => f.Value);
                if (files.Count > 0) found[mod] = files;
            });

        var candidates = new Dictionary<(ModSummary, FormKey), List<Candidate>>();
        foreach (var (face, npc) in faces)
        {
            var key = FaceGenPaths.Key(npc);
            foreach (var (addOn, files) in found)
            {
                if (addOn == face || addOn.Mod.Priority <= face.Mod.Priority || !files.TryGetValue(key, out var addOnFiles)) continue;
                if (!candidates.TryGetValue((face, npc), out var list)) candidates[(face, npc)] = list = [];
                list.Add(new Candidate(addOn, addOnFiles));
            }
        }

        var ask = candidates.GroupBy(c => c.Key.Item1)
            .Select(g => (Face: g.Key, Names: g.SelectMany(c => c.Value).Select(c => c.AddOn.Mod.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList()))
            .Where(g => g.Names.Count > 0)
            .OrderBy(g => g.Face.Mod.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new AddOnGroup(g.Face.Mod.Name, g.Names))
            .ToList();
        return new AddOnScan(candidates, ask);
    }

    /// <summary>
    /// A picked face's files with its add-ons in: for the mesh and for the tint, the file of the highest add-on you
    /// ticked for the face's mod, else the face mod's own.
    /// </summary>
    public FaceFiles Apply(NpcLook look, IReadOnlySet<string> ticked)
    {
        if (!_candidates.TryGetValue((look.Source, look.FaceNpc), out var list)) return look.Faces;
        var use = list.Where(c => ticked.Contains(Key(look.ModName, c.AddOn.Mod.Name)))
            .OrderByDescending(c => c.AddOn.Mod.Priority).ToList();
        var nif = use.FirstOrDefault(c => c.Files.HasNif)?.Files;
        var dds = use.FirstOrDefault(c => c.Files.HasDds)?.Files;
        if (nif == null && dds == null) return look.Faces;
        return new FaceFiles
        {
            NifLoosePath = nif != null ? nif.NifLoosePath : look.Faces.NifLoosePath,
            NifArchive = nif != null ? nif.NifArchive : look.Faces.NifArchive,
            DdsLoosePath = dds != null ? dds.DdsLoosePath : look.Faces.DdsLoosePath,
            DdsArchive = dds != null ? dds.DdsArchive : look.Faces.DdsArchive,
        };
    }
}
