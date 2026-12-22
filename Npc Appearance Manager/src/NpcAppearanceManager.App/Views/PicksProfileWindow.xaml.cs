using System.Windows;
using System.Windows.Controls;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Views;

/// <summary>Settings, "Picks profile": a new one's name and what it starts with, or another name for one.</summary>
public partial class PicksProfileWindow : Window
{
    private readonly IReadOnlyList<string> _taken;

    public string PickedName => NameBox.Text.Trim();
    public bool CopiesCurrent => CopyCurrent.IsChecked == true;

    /// <param name="taken">The other picks profiles' names.</param>
    /// <param name="copyOf">New: the picks profile in use, which it can start as a copy of.</param>
    /// <param name="rename">Its name now: only a new name is asked.</param>
    public PicksProfileWindow(IReadOnlyList<string> taken, string? copyOf = null, string? rename = null)
    {
        InitializeComponent();
        _taken = taken;
        if (rename != null)
        {
            LiveText.Set(this, "Title", () => Title = ColorText.Plain(NamText.Get("Picks profile window / Rename picks profile (window title)")));
            Start.Visibility = Create.Visibility = Visibility.Collapsed;
            Create.IsDefault = false;
            Rename.Visibility = Visibility.Visible;
            Rename.IsDefault = true;
            NameBox.Text = rename;
            NameBox.SelectAll();
        }
        else LiveText.Set(this, "Copy", () => CopyText.Text = NamText.Get("Picks profile window / Copy the one in use", ("name", copyOf)));
        Loaded += (_, _) => NameBox.Focus();
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
    }

    private void NameTyped(object sender, TextChangedEventArgs e) => Problem.Visibility = Visibility.Collapsed;

    private void Done(object sender, RoutedEventArgs e)
    {
        if (PickedName.Length > 0 && !_taken.Contains(PickedName, StringComparer.CurrentCultureIgnoreCase)) { DialogResult = true; return; }
        LiveText.Set(this, "Problem", () => Problem.Text = PickedName.Length == 0 ? NamText.Get("Picks profile window / No name") : NamText.Get("Picks profile window / Name taken"));
        Problem.Visibility = Visibility.Visible;
        NameBox.Focus();
    }
}
