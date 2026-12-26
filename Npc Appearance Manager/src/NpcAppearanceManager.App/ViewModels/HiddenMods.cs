using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>
/// The mods hidden with "Hide this mod's faces": their faces don't show in Pick faces and Copy faces. It only changes what
/// NAM shows; Pick mods, Save and the game do as before.
/// </summary>
public sealed class HiddenMods
{
    public static readonly HiddenMods None = new([], _ => null, name => name, _ => false);

    private readonly HashSet<string> _names, _folders, _online;
    private readonly HashSet<int> _pages = [];

    /// <param name="names">The mods' names (Skyrim Special Edition: the game's own faces).</param>
    /// <param name="pageOf">A mod's Nexus number, when it's known.</param>
    /// <param name="folderOf">Its folder among your mugshots.</param>
    public HiddenMods(IReadOnlyCollection<string> names, Func<string, int?> pageOf, Func<string, string> folderOf, Func<string, bool> isInstalled)
    {
        _names = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _folders = names.Concat(names.Select(folderOf)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // FaceFinder names a mod as its Nexus page does, not as your folder was called. Only for one that isn't installed:
        // another mod of the page an installed one is from isn't that mod.
        var gone = names.Where(n => !isInstalled(n)).ToList();
        _online = gone.Select(FaceFinderCatalog.Normalize).ToHashSet();
        foreach (var name in gone) if (pageOf(name) is { } page) _pages.Add(page);
    }

    public bool Any => _names.Count > 0;
    public bool Has(string mod) => _names.Contains(mod);
    public bool HasFolder(string mugshotFolder) => _folders.Contains(mugshotFolder);
    public bool Has(FaceFinderMod mod) => _online.Contains(FaceFinderCatalog.Normalize(mod.Name)) || mod.NexusId is { } page && _pages.Contains(page);
}
