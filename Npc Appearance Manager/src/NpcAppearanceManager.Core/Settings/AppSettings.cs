using System.Text.Json;
using System.Text.Json.Serialization;

namespace NpcAppearanceManager.Core.Settings;

/// <summary>"Use own skin": what Save found for one face.</summary>
public enum OwnSkinFit
{
    /// <summary>Your skin fits it and changes it: its mod is listed in Settings.</summary>
    Fits,
    /// <summary>A head of its mod's own, laid out differently from the game's (COTR-style): its whole mod is left out of the list.</summary>
    OwnHead,
    /// <summary>Not for it otherwise (Khajiit and Argonians, a race NAM can't read, or a face that already uses your skin).</summary>
    Other,
}

public enum MugshotGeneratorKind
{
    Off,
    InternalRenderer,
    PortraitCreator,
}

/// <summary>A face copied from another NPC: that NPC (FormKey text) and the face (a pick key like in Choices).</summary>
public sealed class FaceCopy
{
    public string From { get; set; } = "";
    public string Face { get; set; } = "";
}

/// <summary>An NPC you set something for, as NAM last saw it: for when the mod that adds it isn't installed.</summary>
public sealed class KnownNpc
{
    public string Name { get; set; } = "";
    /// <summary>The mod that adds the NPC, and its Nexus number.</summary>
    public string Mod { get; set; } = "";
    public int? NexusId { get; set; }
    public string? EditorId { get; set; }
    public bool IsFemale { get; set; }
    public bool IsNamed { get; set; }
    public string? Race { get; set; }
}

/// <summary>Choices made for one MO2 profile (or one game folder without MO2).</summary>
public sealed class ProfileSelections
{
    /// <summary>NPC FormKey text → chosen mod name. An empty string means "keep the original look".</summary>
    public Dictionary<string, string> Choices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The NPC that was selected last (FormKey text).</summary>
    public string? LastSelectedNpc { get; set; }

    /// <summary>"Copy faces": NPC FormKey text → the NPC whose face it gets, and which of its faces.</summary>
    public Dictionary<string, FaceCopy> Copies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>NPC FormKey text → the name you gave it (shown as "Original (New)", and its name in the game).</summary>
    public Dictionary<string, string> Names { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>NPC FormKey text → who the NPC is and which mod adds it, for the NPCs above (see <see cref="KnownNpc"/>).</summary>
    public Dictionary<string, KnownNpc> KnownNpcs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pick mods' "Use" and "Don't use" mods → their Nexus number, for a link when one isn't installed.</summary>
    public Dictionary<string, int> KnownModIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// NPC keys are matched without regard to case: a plugin's name can come in different cases (skyrim.esm, Skyrim.esm), and
    /// the same NPC must keep its pick, copy and name whichever one NAM reads it as.
    /// </summary>
    public void IgnoreKeyCase()
    {
        Choices = Rewrap(Choices);
        Copies = Rewrap(Copies);
        Names = Rewrap(Names);
        KnownNpcs = Rewrap(KnownNpcs);
        OwnSkinChecked = Rewrap(OwnSkinChecked);
    }

    private static Dictionary<string, T> Rewrap<T>(Dictionary<string, T> source)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source) map[key] = value;
        return map;
    }

    /// <summary>Copy faces' last NPC 1 and NPC 2 (FormKey text).</summary>
    public string? LastCopyTarget { get; set; }
    public string? LastCopySource { get; set; }

    /// <summary>No manager: FaceFinder mods (FaceFinder ids) you said you copied into Data.</summary>
    public List<int> InstalledByHand { get; set; } = [];

    /// <summary>The picks, copies and names as last saved (Summary's Save), to tell what's new.</summary>
    public string? SavedPicks { get; set; }

    /// <summary>The add-ons you ticked in Save's question, each as "face mod|add-on".</summary>
    public List<string> AddOns { get; set; } = [];

    /// <summary>The add-ons Save's question has shown, ticked or not ("face mod|add-on"): it only asks again about new ones.</summary>
    public List<string> AddOnsAsked { get; set; } = [];

    /// <summary>The asked ones that looked like another face mod's face ("Probably not an add-on"), for Summary's "Add-ons".</summary>
    public List<string> AddOnsLikelyNot { get; set; } = [];

    /// <summary>
    /// "Use own skin" (Settings): the face mods you ticked, whose NPCs get your skin. Kept when a mod leaves the list
    /// (you stop using it, or uninstall it), for when it's back.
    /// </summary>
    public List<string> OwnSkinMods { get; set; } = [];

    /// <summary>"Use own skin": which way of telling a fit <see cref="OwnSkinChecked"/> was found with (see OwnSkinCheck.Rule).</summary>
    public int OwnSkinRule { get; set; }

    /// <summary>"Use own skin": what NAM found for each face ("mod|NPC"), under <see cref="OwnSkinRule"/>; Settings lists a face mod only from these.</summary>
    public Dictionary<string, OwnSkinFit> OwnSkinChecked { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Faces you saved as favorites, newest first: the NPC (FormKey text) and which of its faces (a pick key).</summary>
    public List<FaceCopy> Favorites { get; set; } = [];

    /// <summary>Pick mods' teal mods ("Use for its NPCs"), in the order you dragged them: a later one wins.</summary>
    public List<string> UseMods { get; set; } = [];

    /// <summary>Every mod that was teal in Pick mods, in Loadorder order: the teal ones, and each one turned off where it was.</summary>
    public List<string> UseOrderKept { get; set; } = [];

    /// <summary>The mod selected last in Pick mods.</summary>
    public string? LastPickedMod { get; set; }

    /// <summary>Pick mods' red mods ("Don't use for its NPCs"), in the order you set them.</summary>
    public List<string> DontUseMods { get; set; } = [];

    /// <summary>
    /// Picks the old right-click "Use / Don't use this mod for all its NPCs" saved for every NPC of the mod (not picked by
    /// you) were taken off, once, after Pick mods' toggles took over.
    /// </summary>
    public bool OldModPicksCleared { get; set; }
}

/// <summary>Settings saved next to the program as NpcAppearanceManager.settings.json.</summary>
public sealed class AppSettings
{
    public const string AppName = "NPC Appearance Manager";

    /// <summary>The mod manager picked on first start ("Select Mod Manager"); null until then.</summary>
    public Environment.ModManager? Manager { get; set; }

    public string? Mo2IniPath { get; set; }

    /// <summary>
    /// Settings' "MO2 profile" / "Vortex profile" when you chose one: the MO2 (its ini) or "vortex" → the profile NAM stays on.
    /// None: Automatic, NAM follows the one that's active.
    /// </summary>
    public Dictionary<string, string> FixedProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? GameFolder { get; set; }

    // Remembered UI state.
    public string NpcSearch { get; set; } = "";
    public string? NpcModFilter { get; set; }
    /// <summary>"Hide NPCs with single face" in Pick faces and Copy faces' NPC 1 list (off: every NPC shows).</summary>
    public bool HideSingleLookNpcs { get; set; }

    /// <summary>"Show generic NPCs" in Pick faces and Copy faces' NPC 1 list (off: only named characters).</summary>
    public bool ShowGenericNpcs { get; set; }

    /// <summary>"Show picks only": shared by Pick faces and Copy faces' NPC 1 list.</summary>
    public bool ShowPicksOnly { get; set; }

    /// <summary>"Hide disabled" (NPCs a disabled mod adds) and "Hide picked" (amber or teal NPCs): shared by Pick faces and Copy faces' NPC 1 list.</summary>
    public bool HideDisabledNpcs { get; set; }
    public bool HidePickedNpcs { get; set; }

    /// <summary>Gender and race filters, shared by Pick faces and Copy faces' NPC 1 list (null: all).</summary>
    public string? NpcGenderFilter { get; set; }
    public string? NpcRaceFilter { get; set; }

    // "Copy faces": the NPC 2 list has its own search and filters.
    public string CopySearch { get; set; } = "";
    public string? CopyModFilter { get; set; }
    public bool CopyHideSingleLookNpcs { get; set; }

    /// <summary>"Show generic NPCs" in Copy faces' NPC 2 list.</summary>
    public bool CopyShowGenericNpcs { get; set; }

    /// <summary>"Show picks only" on Copy faces' NPC 2 list (its own).</summary>
    public bool CopyShowPicksOnly { get; set; }

    /// <summary>"Hide disabled" and "Hide picked" on Copy faces' NPC 2 list (its own).</summary>
    public bool CopyHideDisabledNpcs { get; set; }
    public bool CopyHidePickedNpcs { get; set; }

    /// <summary>"Hide used" on Copy faces' NPC 2 list: leaves out NPCs with no free face.</summary>
    public bool CopyHideUsedNpcs { get; set; }
    public string? CopyGenderFilter { get; set; }
    public string? CopyRaceFilter { get; set; }

    /// <summary>The favorites panel is open (shared by Pick faces and Copy faces).</summary>
    public bool FavoritesOpen { get; set; }

    // Where the NPC lists' dividers and scroll bars were left.
    public double NpcListWidth { get; set; } = 340;
    public double CopyListsWidth { get; set; } = 560;
    public double FavoritesWidth { get; set; } = 360;
    public double NpcListScroll { get; set; }
    public double CopyTargetScroll { get; set; }
    public double CopySourceScroll { get; set; }
    public double PictureSize { get; set; } = 230;

    /// <summary>Pick mods' own mugshot size (not shared with Pick faces and Copy faces).</summary>
    public double ModPictureSize { get; set; } = 230;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    /// <summary>A mugshots folder you picked (null: the default one in NAM's saved files).</summary>
    public string? MugshotsFolder { get; set; }

    /// <summary>The folder mugshots are read from: the one you picked, or the default when you picked none or it's gone.</summary>
    [JsonIgnore]
    public string EffectiveMugshotsFolder => !MugshotsFolderMissing && !string.IsNullOrWhiteSpace(MugshotsFolder) ? MugshotsFolder : DefaultMugshotsFolder;

    /// <summary>You picked a mugshots folder that isn't there anymore.</summary>
    [JsonIgnore]
    public bool MugshotsFolderMissing => !string.IsNullOrWhiteSpace(MugshotsFolder) && !Directory.Exists(MugshotsFolder);
    /// <summary>
    /// "Use FaceFinder". Saved under a new name: while FaceFinder waited for a key it was always saved as off, and
    /// that old value shouldn't keep it off now that it works.
    /// </summary>
    [JsonPropertyName("FaceFinderOn")]
    public bool UseFaceFinder { get; set; } = true;

    /// <summary>"Download all FaceFinder pictures": saves every picture in the background, not just the NPCs you open.</summary>
    public bool DownloadAllFaceFinder { get; set; }

    /// <summary>"Hide mods not installed": FaceFinder faces of mods you don't have aren't shown (a picked one still is).</summary>
    public bool HideNotInstalled { get; set; }

    /// <summary>What draws the mugshots that neither your folder nor FaceFinder has. On from the start, so nobody opens NAM to empty pages.</summary>
    public MugshotGeneratorKind Generator { get; set; } = MugshotGeneratorKind.InternalRenderer;

    /// <summary>"Render all NPCs": renders every missing mugshot in the background, not just the NPC you open.</summary>
    public bool RenderAllNpcs { get; set; }

    /// <summary>
    /// The old "Use own skin" checkbox (on for every face mod at once). Read once: with it on, every face mod in Settings'
    /// "Use own skin" list starts ticked (<see cref="ProfileSelections.OwnSkinMods"/>), then it's turned off.
    /// </summary>
    public bool UseOwnSkin { get; set; }

    /// <summary>"Exclude height": picked NPCs keep the height they have in the game instead of their face mod's.</summary>
    public bool ExcludeHeight { get; set; }

    /// <summary>Mod name → folder name inside the mugshots folder, when they differ.</summary>
    public Dictionary<string, string> MugshotFolderLinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The picks, copies, names and favorites of the "Default" picks profile: every modlist's, until you choose another for it.</summary>
    public ProfileSelections? Picks { get; set; }

    /// <summary>The picks profiles you made in Settings.</summary>
    public List<PicksProfile> PicksProfiles { get; set; } = [];

    /// <summary>Modlist (<see cref="Core.Settings.PicksProfiles.KeyOf(Environment.GameSetup)"/>) → the picks profile (its id) you last chose there. None: "Default".</summary>
    public Dictionary<string, string> PicksProfileOf { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The modlist NAM has open.</summary>
    [JsonIgnore]
    public string? Modlist { get; set; }

    /// <summary>The picks profile the open modlist uses (null: "Default").</summary>
    [JsonIgnore]
    public PicksProfile? PicksProfileInUse =>
        Modlist != null && PicksProfileOf.TryGetValue(Modlist, out var id) ? PicksProfiles.FirstOrDefault(p => p.Id == id) : null;

    /// <summary>The picks of the open modlist's picks profile.</summary>
    [JsonIgnore]
    public ProfileSelections Selected => PicksProfileInUse?.Picks ?? Shared;

    /// <summary>Picks kept per profile before they were shared; read once into <see cref="Picks"/>, left as they were.</summary>
    public Dictionary<string, ProfileSelections> Profiles { get; set; } = [];

    [JsonIgnore]
    public static string AppFolder => AppContext.BaseDirectory;

    /// <summary>The settings file, in the folder NAM keeps its saved files in (see <see cref="StorageLocation"/>).</summary>
    [JsonIgnore]
    public static string FilePath => Path.Combine(StorageLocation.Current, "NpcAppearanceManager.settings.json");

    /// <summary>The list of picks the game part reads.</summary>
    [JsonIgnore]
    public static string PicksFile => Path.Combine(StorageLocation.Current, "Picks.toml");

    /// <summary>Where downloaded and generated pictures are cached.</summary>
    [JsonIgnore]
    public static string CacheFolder => Path.Combine(StorageLocation.Current, "Mugshot Cache");

    /// <summary>The tool's own mugshot folder, used until you pick another.</summary>
    [JsonIgnore]
    public static string DefaultMugshotsFolder => Path.Combine(CacheFolder, "Mugshots");

    /// <summary>NPC Portrait Creator, shipped in its own folder next to the exe.</summary>
    [JsonIgnore]
    public static string PortraitCreatorExe => Path.Combine(AppFolder, "NPC Portrait Creator", "NPCPortraitCreator.exe");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load() => Load(FilePath);

    internal static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
                if (loaded != null)
                {
                    loaded.MugshotFolderLinks = new Dictionary<string, string>(loaded.MugshotFolderLinks, StringComparer.OrdinalIgnoreCase);
                    foreach (var profile in loaded.Profiles.Values) profile.IgnoreKeyCase();
                    loaded.Picks?.IgnoreKeyCase();
                    foreach (var profile in loaded.PicksProfiles) profile.Picks.IgnoreKeyCase();
                    loaded.PicksProfileOf = new Dictionary<string, string>(loaded.PicksProfileOf, StringComparer.OrdinalIgnoreCase);
                    loaded.FixedProfiles = new Dictionary<string, string>(loaded.FixedProfiles, StringComparer.OrdinalIgnoreCase);
                    loaded.Picks ??= Merge(loaded.Profiles.Values);
                    return loaded;
                }
            }
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure);
            // A damaged settings file shouldn't stop the program; start fresh and keep a copy of the old one.
            try { File.Copy(FilePath, FilePath + ".broken", true); } catch (Exception copyFailure) { Core.Logging.NamLog.Failed(copyFailure); }
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>The "Default" picks (made on first use).</summary>
    [JsonIgnore]
    public ProfileSelections Shared => Picks ??= new ProfileSelections();

    /// <summary>
    /// The picks of the old per-profile settings as one set: the profile with the most picks, copies and names first,
    /// then whatever only the others have.
    /// </summary>
    internal static ProfileSelections Merge(IEnumerable<ProfileSelections> profiles)
    {
        var ordered = profiles.OrderByDescending(p => p.Choices.Count + p.Copies.Count + p.Names.Count).ToList();
        var merged = new ProfileSelections();
        if (ordered.Count == 0) return merged;
        var first = ordered[0];
        merged.LastSelectedNpc = first.LastSelectedNpc;
        merged.LastCopyTarget = first.LastCopyTarget;
        merged.LastCopySource = first.LastCopySource;
        merged.SavedPicks = first.SavedPicks;
        foreach (var p in ordered)
        {
            foreach (var (k, v) in p.Choices) merged.Choices.TryAdd(k, v);
            foreach (var (k, v) in p.Copies) merged.Copies.TryAdd(k, v);
            foreach (var (k, v) in p.Names) merged.Names.TryAdd(k, v);
            foreach (var id in p.InstalledByHand) if (!merged.InstalledByHand.Contains(id)) merged.InstalledByHand.Add(id);
            foreach (var a in p.AddOns) if (!merged.AddOns.Contains(a, StringComparer.OrdinalIgnoreCase)) merged.AddOns.Add(a);
            foreach (var a in p.AddOnsAsked) if (!merged.AddOnsAsked.Contains(a, StringComparer.OrdinalIgnoreCase)) merged.AddOnsAsked.Add(a);
            foreach (var a in p.AddOnsLikelyNot) if (!merged.AddOnsLikelyNot.Contains(a, StringComparer.OrdinalIgnoreCase)) merged.AddOnsLikelyNot.Add(a);
            foreach (var f in p.Favorites)
                if (!merged.Favorites.Any(m => string.Equals(m.From, f.From, StringComparison.OrdinalIgnoreCase) && m.Face == f.Face)) merged.Favorites.Add(f);
        }
        return merged;
    }
}
