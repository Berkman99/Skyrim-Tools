using System.Text;
using System.Text.Json;
using NpcAppearanceManager.Core.Environment;

namespace NpcAppearanceManager.Core.Settings;

/// <summary>A picks profile you made in Settings: its own picks, copies, names, favorites and mods. "Default" isn't one of these.</summary>
public sealed class PicksProfile
{
    /// <summary>Its folder's name in NAM's saved files. Never changes, so a new name moves nothing.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ProfileSelections Picks { get; set; } = new();
}

/// <summary>
/// Which picks profile each modlist uses (a modlist: one MO2, one Vortex profile, or the game without a mod manager), and
/// where each profile's saved list is. "Default" keeps its list where NAM always kept it.
/// </summary>
public static class PicksProfiles
{
    public const string FolderName = "Picks profiles";

    /// <summary>Tells NAM's game part which modlists don't use "Default". Not there while every one does.</summary>
    public const string MapName = "Picks profiles.toml";

    private const string VortexStart = "vortex:";

    /// <summary>How the settings name the modlist a setup is.</summary>
    public static string KeyOf(GameSetup setup) =>
        setup.Mo2 is { } mo2 ? KeyOf(mo2) : setup.IsVortex ? VortexStart + setup.VortexProfileId : "none";

    public static string KeyOf(Mo2Instance mo2) => Path.GetFullPath(mo2.IniPath);

    /// <summary>The folder a picks profile's saved list is in (null: "Default").</summary>
    public static string FolderOf(string? id) => id == null ? StorageLocation.Current : Path.Combine(StorageLocation.Current, FolderName, id);

    /// <summary>A copy that shares nothing with the original. It was never saved for the game.</summary>
    public static ProfileSelections Copy(ProfileSelections picks)
    {
        var copy = JsonSerializer.Deserialize<ProfileSelections>(JsonSerializer.Serialize(picks))!;
        copy.IgnoreKeyCase();
        copy.SavedPicks = null;
        copy.NotUsed = [];
        return copy;
    }

    /// <summary>Writes the game part's list of modlists (only when it changed).</summary>
    public static void WriteMap(AppSettings settings)
    {
        var path = Path.Combine(StorageLocation.Current, MapName);
        var text = MapText(settings);
        try
        {
            if (text.Length == 0) { if (File.Exists(path)) File.Delete(path); return; }
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            Directory.CreateDirectory(StorageLocation.Current);
            var temp = path + ".tmp"; // the game never sees half a list
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Logging.NamLog.Failed(failure, "telling the game which picks profile each modlist uses");
        }
    }

    internal static string MapText(AppSettings settings)
    {
        static string Str(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var text = new StringBuilder();
        foreach (var (modlist, id) in settings.PicksProfileOf.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (settings.PicksProfiles.FirstOrDefault(p => p.Id == id) is not { } profile) continue;
            text.Append("[[modlists]]\n");
            if (modlist.StartsWith(VortexStart, StringComparison.Ordinal)) text.Append("vortex = ").Append(Str(modlist[VortexStart.Length..])).Append('\n');
            else if (modlist == "none") text.Append("no_manager = true\n");
            else
            {
                text.Append("mo2_ini = ").Append(Str(modlist)).Append('\n');
                try { if (File.Exists(modlist)) text.Append("mo2_mods = ").Append(Str(Mo2Instance.Load(modlist).ModsDirectory)).Append('\n'); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException) { Logging.NamLog.Failed(failure); }
            }
            text.Append("name = ").Append(Str(profile.Name)).Append('\n');
            text.Append("folder = ").Append(Str(FolderName + "\\" + id)).Append("\n\n");
        }
        return text.Length == 0 ? "" : "# Written by NPC Appearance Manager. The modlists that use a picks profile of their own.\n\n" + text;
    }
}
