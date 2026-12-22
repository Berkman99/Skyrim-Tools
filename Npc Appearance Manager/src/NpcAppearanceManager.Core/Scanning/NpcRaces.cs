using Mutagen.Bethesda.Skyrim;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// The race filter's races, in the order it shows them. NAM lists every NPC whose race has a face (the game marks those
/// races; creatures' don't). A race is one of these when its race record says so: a race the game flags as a child's is
/// "Child", Skyrim's and Saints &amp; Seducers' own races (and their variants) by editor ID, and a mod's race by its
/// in-game name when that's the name of one of those, in English or in the game's language. Any other race with a face
/// is listed under its own in-game name.
/// </summary>
public static class NpcRaces
{
    public static readonly IReadOnlyList<string> Labels =
    [
        "Nord", "Imperial", "Breton", "Redguard", "Dark Elf", "High Elf", "Wood Elf", "Orc", "Argonian", "Khajiit",
        "Elder", "Child", "Dremora", "Snow Elf", "Golden Saint", "Dark Seducer",
    ];

    /// <summary>Where a race filter choice sits in <see cref="Labels"/> (the others after them).</summary>
    public static int OrderOf(string label)
    {
        for (var i = 0; i < Labels.Count; i++)
            if (string.Equals(Labels[i], label, StringComparison.CurrentCultureIgnoreCase)) return i;
        return Labels.Count;
    }

    /// <summary>
    /// The game's own races by editor ID (also their vampire and other variants, "NordRaceVampire"): known in every
    /// language, where the in-game name is translated.
    /// </summary>
    private static readonly (string EditorId, string Label)[] GameRaces =
    [
        ("NordRace", "Nord"), ("ImperialRace", "Imperial"), ("BretonRace", "Breton"), ("RedguardRace", "Redguard"),
        ("DarkElfRace", "Dark Elf"), ("HighElfRace", "High Elf"), ("WoodElfRace", "Wood Elf"), ("OrcRace", "Orc"),
        ("ArgonianRace", "Argonian"), ("KhajiitRace", "Khajiit"), ("ElderRace", "Elder"), ("DremoraRace", "Dremora"),
        // Creation Club's Saints & Seducers
        ("ccBGSSSE025_GoldenSaintRace", "Golden Saint"), ("ccBGSSSE025_DarkSeducerRace", "Dark Seducer"),
    ];

    /// <summary>The plugins that add the races in <see cref="GameRaces"/>.</summary>
    public static readonly IReadOnlyList<string> GameRacePlugins = ["Skyrim.esm", "ccbgssse025-advdsgs.esm"];

    /// <summary>
    /// Each of the game's own races (by exact editor ID: "NordRace", not its variants) with its label, to learn what
    /// they're called in the game's language.
    /// </summary>
    public static string? BaseLabelOf(IRaceGetter race) =>
        GameRaces.FirstOrDefault(g => string.Equals(race.EditorID, g.EditorId, StringComparison.OrdinalIgnoreCase)).Label;

    /// <summary>Skyrim's own races that have a face but no people: leveled NPCs' and sound templates' "Default Race", and "Invisible Race".</summary>
    public static bool IsPlaceholder(IRaceGetter race) =>
        race.FormKey.ModKey.FileName.String.Equals("Skyrim.esm", StringComparison.OrdinalIgnoreCase) &&
        race.EditorID is "DefaultRace" or "InvisibleRace";

    /// <summary>
    /// The race filter's label for a race NAM knows (see the class summary), or null. <paramref name="gameNames"/>: the
    /// game's own races' names in the game's language, with their labels.
    /// </summary>
    public static string? KnownLabelOf(IRaceGetter race, string? name, IReadOnlyDictionary<string, string>? gameNames = null)
    {
        if (race.Flags.HasFlag(Race.Flag.Child) && race.Flags.HasFlag(Race.Flag.FaceGenHead)) return "Child";
        if (race.EditorID?.Contains("SnowElfRace", StringComparison.OrdinalIgnoreCase) == true) return "Snow Elf";
        foreach (var (editorId, label) in GameRaces)
            if (race.EditorID?.StartsWith(editorId, StringComparison.OrdinalIgnoreCase) == true) return label;
        // Other races (a mod's own) by their in-game name.
        if (string.Equals(name, "Old People Race", StringComparison.OrdinalIgnoreCase)) return "Elder";
        return Labels.FirstOrDefault(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase) && l is not ("Elder" or "Child" or "Snow Elf"))
               ?? (name != null && gameNames != null ? gameNames.GetValueOrDefault(name) : null);
    }

    /// <summary>
    /// The race filter's label for a race, or null when its NPCs aren't listed: a race NAM knows by its label, any other
    /// race with a face under its own in-game name.
    /// </summary>
    public static string? LabelOf(IRaceGetter race, string? name, IReadOnlyDictionary<string, string>? gameNames = null)
    {
        if (IsPlaceholder(race)) return null;
        if (KnownLabelOf(race, name, gameNames) is { } label) return label;
        return race.Flags.HasFlag(Race.Flag.FaceGenHead) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;
    }
}
