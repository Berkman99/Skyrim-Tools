using System.Text.Json.Serialization;

namespace NpcAppearanceManager.Core.Settings;

/// <summary>
/// Everything on NAM's pages you can drag, scroll, open or select, by name: "Scroll/Pick mods/ModList" → 41. The pages fill
/// it by themselves (see Remember in the app), so a new list or divider is in it without anything being added here.
/// </summary>
public sealed class ViewState
{
    // What a page's own code keeps: sizes and folds that aren't a scrollbar, a divider or a list.
    public const string Size = "Size/", Open = "Open/";
    public const string ModMugshots = Size + "Pick mods/Mugshots", FaceMugshots = Size + "Pick faces/Mugshots", FavoritesPanel = Size + "Favorites/Panel";
    public const string UseMods = Open + "Summary/Use", DontUseMods = Open + "Summary/DontUse";
    public const string LastPage = "Page";

    /// <summary>How far each list is scrolled, and how wide each box is.</summary>
    public Dictionary<string, double> Numbers { get; set; } = [];

    /// <summary>What's selected in each list when it's more than one, and which folded lines are open.</summary>
    public Dictionary<string, List<string>> Lists { get; set; } = [];

    /// <summary>Only the box and mugshot sizes: what a new, empty NAM profile starts with.</summary>
    public ViewState Sizes() => new() { Numbers = Numbers.Where(n => n.Key.StartsWith(Size, StringComparison.Ordinal)).ToDictionary() };
}
