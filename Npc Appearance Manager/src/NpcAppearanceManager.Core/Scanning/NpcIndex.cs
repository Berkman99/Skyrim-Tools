using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>Where one NPC's face mesh and face tint live inside one mod.</summary>
public sealed class FaceFiles
{
    public string? NifLoosePath { get; set; }
    public string? DdsLoosePath { get; set; }
    public string? NifArchive { get; set; }
    public string? DdsArchive { get; set; }

    public bool HasNif => NifLoosePath != null || NifArchive != null;
    public bool HasDds => DdsLoosePath != null || DdsArchive != null;

    /// <summary>
    /// A face: the face mesh is the face, so a mod with only face meshes (Botox, say) has faces too; those go with the NPC's
    /// own face tint. A face tint alone is an add-on's part.
    /// </summary>
    public bool IsFace => HasNif;
}

/// <summary>One available look for an NPC: "this NPC as it appears in this mod".</summary>
public sealed class NpcLook
{
    public required ModSummary Source { get; init; }
    public required FormKey Npc { get; init; }

    /// <summary>The mod's plugin that edits this NPC, or null when the mod only ships face files.</summary>
    public ModKey? SourcePlugin { get; init; }

    public required FaceFiles Faces { get; init; }

    /// <summary>The NPC's own look from where it comes from: Skyrim Special Edition or the mod that adds it (see <see cref="OriginalSources"/>).</summary>
    public bool IsOriginal { get; init; }

    /// <summary>For an original look: the plugins whose (latest) version of the NPC record goes with its face.</summary>
    public IReadOnlySet<ModKey>? RecordFrom { get; init; }

    /// <summary>
    /// A look the mod gives this NPC from another NPC of its own (SkyPatcher's copyVisualStyle): that NPC, whose record
    /// and face files it is. Null for a look of the NPC's own.
    /// </summary>
    public FormKey? LookOf { get; init; }

    /// <summary>The NPC whose record and face files the look is: <see cref="LookOf"/>, else <see cref="Npc"/>.</summary>
    public FormKey FaceNpc => LookOf ?? Npc;

    /// <summary>
    /// What the mod's SkyPatcher files give the NPC on top of this look (its race, sex, body, height, weight, hair colour,
    /// voice): picking the look gives the NPC those too, as SkyPatcher would. With <see cref="LookOf"/> the look is the
    /// one SkyPatcher copies onto it.
    /// </summary>
    public SkyPatcher.Changes? SkyPatcher { get; init; }

    public string ModName => Source.Mod.Name;
    public bool IsFacesOnly => SourcePlugin == null;
}

public sealed class NpcEntry
{
    public required FormKey FormKey { get; init; }
    public string? EditorId { get; init; }
    public string? Name { get; init; }

    /// <summary>The name NAM gives it when it has none of its own (in NAM text.nam's words as they are now).</summary>
    public Func<string>? NameText { get; init; }
    public bool IsFemale { get; init; }

    /// <summary>A named character: the game marks it Unique (Lydia, Aela) and it has a name of its own. Bandits, guards and the like aren't.</summary>
    public bool IsNamed { get; init; }

    /// <summary>The in-game name of the NPC's race, as its own record has it (before any face copy).</summary>
    public string? Race { get; init; }

    /// <summary>Available looks, highest mod priority first.</summary>
    public required List<NpcLook> Looks { get; init; }

    /// <summary>
    /// The NPC's own look: from Skyrim Special Edition (the game and Creation Club) or the mod that adds it. When that mod has a face for it this is one of
    /// <see cref="Looks"/>; null when its source has no face for it.
    /// </summary>
    public NpcLook? Original { get; init; }

    /// <summary>Where the NPC comes from: a mod's name or "Skyrim Special Edition".</summary>
    public required string OriginalName { get; init; }

    /// <summary>
    /// For an NPC that takes its look from another NPC (a template): that NPC's own face, used only for the
    /// picture of the original tile.
    /// </summary>
    public NpcLook? OriginalPicture { get; init; }

    /// <summary>
    /// The mod whose SkyPatcher lines give this NPC a random look in game each time it spawns from a leveled list, over
    /// whatever face it has (also a picked one): null when none does.
    /// </summary>
    public string? RandomLookBy { get; init; }

    /// <summary>The NPC's template is a leveled list: the game gives it one of several faces at random.</summary>
    public bool OriginalIsRandom { get; init; }

    /// <summary>The NPC whose look a templated NPC uses (its picture is that NPC's), when it isn't random.</summary>
    public FormKey? OriginalBorrowedFrom { get; init; }

    /// <summary>The look the game shows right now (null: none of the looks, so the original). Picks start here.</summary>
    public NpcLook? DefaultLook { get; init; }

    /// <summary>Why <see cref="DefaultLook"/> is the face the game shows (for NAM.log).</summary>
    public string? DefaultLookWhy { get; init; }

    /// <summary>Not in the game (its mod isn't installed or is off): only a face to copy onto NPCs that are.</summary>
    public bool OnlyToCopy { get; init; }

    /// <summary>Added by a mod that isn't installed at all: kept in the list (as NAM last saw it) because you set something for it.</summary>
    public bool NotInstalled { get; init; }

    /// <summary>Added by a mod that's installed but disabled ("Hide disabled" hides it; it's in the game once the mod is on).</summary>
    public bool FromDisabledMod { get; init; }

    /// <summary>The original is one of the loaded looks (the NPC's own mod has a face for it).</summary>
    public bool OriginalIsLook => Original != null && Looks.Contains(Original);

    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name! : NameText?.Invoke() ?? EditorId ?? FormKey.ToString();

    public override string ToString() => DisplayName;
}

/// <summary>Per-mod facts discovered while reading a mod's plugins and faces.</summary>
public sealed class ModDetails
{
    public required ModSummary Summary { get; init; }

    /// <summary>Overhaul, NPC mod or both (see <see cref="ModRoles"/>).</summary>
    public ModRole Role { get; set; }

    /// <summary>Looks for NPCs the mod adds itself, and for NPCs from elsewhere.</summary>
    public int OwnLooks { get; set; }
    public int OthersLooks { get; set; }
}

public sealed class NpcIndex
{
    public required IReadOnlyList<NpcEntry> Npcs { get; init; }
    public required IReadOnlyDictionary<string, ModDetails> Mods { get; init; }

    /// <summary>What reading the NPCs left out, and why (written to NAM.log).</summary>
    public ScanReport Report { get; init; } = new();
}

/// <summary>NPCs reading left out, by reason, for NAM.log.</summary>
public sealed class ScanReport
{
    /// <summary>Load order plugins that couldn't be opened (their NPCs are missing).</summary>
    public List<string> UnreadablePlugins { get; } = [];

    /// <summary>NPCs of creature races (not listed on purpose).</summary>
    public int Creatures { get; set; }

    /// <summary>Races with a face (not creatures) that aren't one of NAM's races: race → how many NPCs.</summary>
    public Dictionary<string, int> UnknownRaces { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>NPCs whose record couldn't be read.</summary>
    public int Unreadable { get; set; }

    /// <summary>A mod's face that isn't listed for its NPC, and why (for NAM.log).</summary>
    public List<(string Mod, string Why, Mutagen.Bethesda.Plugins.FormKey Npc)> LeftOut { get; } = [];

    /// <summary>NPCs that aren't in the game (their plugin is off or missing), listed only as faces to copy, or not at all.</summary>
    public int NotInGame { get; set; }
}
