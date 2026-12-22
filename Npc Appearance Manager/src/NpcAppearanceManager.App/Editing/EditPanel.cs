#if DEBUG
using System.Windows;
using System.Windows.Controls;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Editing;

/// <summary>Texts to edit, each with what it is and where, and the color picker under them.</summary>
internal sealed class EditPanel : StackPanel
{
    private TextEditor? _current;

    public EditPanel(IReadOnlyList<string> keys)
    {
        var picker = new ColorPicker { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var key in keys)
        {
            var entry = NamText.EntryOf(key);
            var editor = new TextEditor(key) { Margin = new Thickness(0, 0, 0, 8) };
            var name = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            name.Inlines.Add(new System.Windows.Documents.Run(entry.Label) { FontWeight = FontWeights.SemiBold });
            name.Inlines.Add(new System.Windows.Documents.Run("   " + PlaceOf(entry)) { FontSize = 11, Foreground = (System.Windows.Media.Brush)FindResource("MutedTextBrush") });
            Children.Add(name);
            Children.Add(editor);
            if (NamText.Parts(key) is { Count: > 0 } parts)
            {
                var row = new WrapPanel { Margin = new Thickness(0, -2, 0, 8) };
                var before = new Words { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Style = (Style)FindResource("Muted") };
                LiveText.Set(before, "Put in", () => before.Text = NamText.Get("Edit texts / Put in"));
                row.Children.Add(before);
                foreach (var part in parts)
                {
                    var put = new Button { Content = part, MinWidth = 0, FontSize = 11, Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(6, 0, 0, 3), Focusable = false };
                    put.Click += (_, _) => editor.Insert("{" + part + "}");
                    row.Children.Add(put);
                }
                Children.Add(row);
            }
            void Use()
            {
                _current = editor;
                picker.Visibility = CanHaveColors(key) ? Visibility.Visible : Visibility.Collapsed;
            }
            editor.GotKeyboardFocus += (_, _) => Use();
            if (_current == null) Use();
        }
        picker.Picked += color => _current?.Paint(color);
        Children.Add(picker);
    }

    public TextEditor? First => Children.OfType<TextEditor>().FirstOrDefault();

    public static string PlaceOf(NamText.Entry entry) => $"{entry.Page[..1]}{entry.Page[1..].ToLowerInvariant()} · {entry.Section}";

    /// <summary>Windows draws window titles and pop-up messages: they can't have colors.</summary>
    public static bool CanHaveColors(string key) =>
        !key.Contains("(window title)") && !key.StartsWith("Pop-ups /") && !key.Contains("pop-ups /") && key != "Summary · Save / Saving failed";
}
#endif
