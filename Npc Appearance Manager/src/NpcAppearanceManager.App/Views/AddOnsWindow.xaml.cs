using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Views;

public sealed partial class AddOnOption(string key, string name, bool isTicked, Func<string>? note = null) : ObservableObject
{
    public string Key { get; } = key;
    public string Name { get; } = name;

    /// <summary>Why it's probably not an add-on, shown on its tag (null: no tag).</summary>
    public string? Note => note?.Invoke();
    [ObservableProperty] private bool _isTicked = isTicked;
}

/// <summary>One face mod's card: its likely add-ons, then the ones that probably aren't, folded.</summary>
public sealed partial class AddOnGroupView(string faceMod, IReadOnlyList<AddOnOption> options) : ObservableObject
{
    public string FaceMod { get; } = faceMod;
    public IReadOnlyList<AddOnOption> Options { get; } = options;
    public IReadOnlyList<AddOnOption> Likely { get; } = options.Where(o => o.Note == null).ToList();
    public IReadOnlyList<AddOnOption> Unlikely { get; } = options.Where(o => o.Note != null).ToList();
    public bool HasUnlikely => Unlikely.Count > 0;
    public string UnlikelyHeader => NamText.Get("Add-ons window / Probably not add-ons", ("count", Unlikely.Count));

    /// <summary>The folded line is open (it starts open when one of them is ticked, or you left it open).</summary>
    [ObservableProperty] private bool _isUnlikelyOpen = options.Any(o => o.Note != null && o.IsTicked) || ViewMemory.Shared?.List(Opened).Contains(faceMod) == true;

    private const string Opened = Core.Settings.ViewState.Open + "Add-ons window/Unlikely";

    partial void OnIsUnlikelyOpenChanged(bool value) => ViewMemory.Shared?.Set(Opened, FaceMod, value);
}

/// <summary>
/// Save's question: mods that change the faces you picked, which NAM couldn't link to their face mod. Tick the ones to use.
/// With <c>editing</c>, the add-ons you answered before, from Summary's "Add-ons", to change your answers.
/// </summary>
public partial class AddOnsWindow : Window
{
    private readonly List<AddOnGroupView> _groups;

    public AddOnsWindow(IReadOnlyList<AddOnGroup> asked, IReadOnlyCollection<string> ticked, bool editing = false)
    {
        InitializeComponent();
        if (editing)
        {
            LiveText.Set(this, "Heading", () => Heading.Text = NamText.Get("Add-ons window / Your add-ons (from Summary)"));
            LiveText.Set(this, "Explanation", () => Explanation.Text = NamText.Get("Add-ons window / Your add-ons explanation (from Summary)"));
            LiveText.Set(this, "Ok", () => OkButton.Content = NamText.Get("Add-ons window / Done (from Summary)"));
        }
        _groups = asked.Select(g => new AddOnGroupView(g.FaceMod, g.AddOns
            .Select(a => new AddOnOption(AddOnScan.Key(g.FaceMod, a), a, ticked.Contains(AddOnScan.Key(g.FaceMod, a)),
                g.LikeAnotherFace.Contains(a) ? () => NamText.Get("Add-ons window / Another face mod's look (tooltip)") : null)).ToList())).ToList();
        Groups.ItemsSource = _groups;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
    }

    /// <summary>The add-ons ticked, each as <see cref="AddOnScan.Key"/>.</summary>
    public IEnumerable<string> Ticked => _groups.SelectMany(g => g.Options).Where(o => o.IsTicked).Select(o => o.Key);

    private void Save(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
