using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace NpcAppearanceManager.App.Views;

/// <summary>
/// A dropdown you can type in. Clicking it shows every choice with its text selected, so typing replaces it; what you type
/// narrows the list to choices whose name has it. A click on a choice, or Enter (the highlighted one), picks it; Escape
/// or clicking elsewhere puts back the one you had. Up and Down move through the list. Once something is picked, the
/// keyboard goes back to the list below it (as the other filter dropdowns do).
/// </summary>
public partial class SearchDropdown : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(nameof(ItemsSource), typeof(IList), typeof(SearchDropdown),
        new PropertyMetadata(null, (d, _) => ((SearchDropdown)d).UseItems()));

    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(nameof(SelectedItem), typeof(object), typeof(SearchDropdown),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((SearchDropdown)d).ShowSelected()));

    public IList? ItemsSource { get => (IList?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public object? SelectedItem { get => GetValue(SelectedItemProperty); set => SetValue(SelectedItemProperty, value); }

    private ListCollectionView? _view;
    private bool _settingText;
    private bool _picked;

    public SearchDropdown()
    {
        InitializeComponent();
        Input.PreviewMouseLeftButtonDown += InputPressed;
        Input.GotKeyboardFocus += (_, _) => Open();
        Input.LostKeyboardFocus += (_, _) => { if (!DropPopup.IsKeyboardFocusWithin) Cancel(); };
        Input.TextChanged += TextTyped;
        Input.PreviewKeyDown += KeyPressed;
        // The list stays open through the click that opened it; a click anywhere else in the window, or leaving the
        // window, closes it (keeping the choice you had).
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } window || window == _window) return;
            _window = window;
            window.PreviewMouseDown += ClickedElsewhere;
            window.Deactivated += WindowLeft;
            window.LocationChanged += WindowLeft;
        };
        Unloaded += (_, _) =>
        {
            DropPopup.IsOpen = false;
            if (_window == null) return;
            _window.PreviewMouseDown -= ClickedElsewhere;
            _window.Deactivated -= WindowLeft;
            _window.LocationChanged -= WindowLeft;
            _window = null;
        };
    }

    private void WindowLeft(object? sender, EventArgs e)
    {
        if (DropPopup.IsOpen) Cancel();
    }

    private Window? _window;

    private void ClickedElsewhere(object sender, MouseButtonEventArgs e)
    {
        if (!DropPopup.IsOpen || IsInside(e.OriginalSource as DependencyObject)) return;
        Cancel();
    }

    /// <summary>
    /// The element is part of this dropdown: its box, or its open list. The list sits in a window of its own, whose clicks
    /// also reach NAM's window: it's found through the list's owner (the logical parent), not only the visual tree.
    /// </summary>
    private bool IsInside(DependencyObject? element)
    {
        for (var d = element; d != null; d = (d as FrameworkElement)?.Parent ?? (d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d)))
            if (d == this || d == DropPopup) return true;
        return false;
    }

    private void UseItems()
    {
        _view = ItemsSource == null ? null : new ListCollectionView(ItemsSource);
        List.ItemsSource = _view;
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (Input.IsKeyboardFocusWithin && DropPopup.IsOpen) return; // typing: the text is yours until you pick or leave
        SetText(SelectedItem?.ToString() ?? "");
    }

    private void SetText(string text)
    {
        _settingText = true;
        try { Input.Text = Core.Text.ColorText.Plain(text); } // a text box can't show colors
        finally { _settingText = false; }
    }

    // A click on the box (not focused yet): it opens with the whole text selected, rather than putting the caret somewhere.
    private void InputPressed(object sender, MouseButtonEventArgs e)
    {
        if (Input.IsKeyboardFocusWithin)
        {
            if (!DropPopup.IsOpen) Open();
            return;
        }
        e.Handled = true;
        Input.Focus();
    }

    private void Open()
    {
        if (_view == null) return;
        _picked = false;
        _view.Filter = null;
        Input.SelectAll();
        DropPopup.IsOpen = true;
        List.SelectedItem = SelectedItem;
        if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
    }

    private void TextTyped(object sender, TextChangedEventArgs e)
    {
        if (_settingText || _view == null) return;
        var text = Input.Text.Trim();
        _view.Filter = text.Length == 0 ? null : o => o?.ToString() is { } name && Core.Text.ColorText.Plain(name).Contains(text, StringComparison.CurrentCultureIgnoreCase);
        DropPopup.IsOpen = true;
        List.SelectedIndex = List.Items.Count > 0 ? 0 : -1;
        if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up:
                if (!DropPopup.IsOpen) Open();
                var next = List.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
                if (next >= 0 && next < List.Items.Count)
                {
                    List.SelectedIndex = next;
                    List.ScrollIntoView(List.SelectedItem);
                }
                e.Handled = true;
                break;
            case Key.Enter:
                if ((List.SelectedItem ?? (List.Items.Count > 0 ? List.Items[0] : null)) is { } item) Pick(item);
                else Cancel();
                e.Handled = true;
                break;
            case Key.Escape:
                Cancel();
                FindNearestList(this)?.Focus();
                e.Handled = true;
                break;
        }
    }

    private void ListClicked(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(List, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: { } item }) Pick(item);
    }

    private void Pick(object item)
    {
        _picked = true;
        SelectedItem = item;
        DropPopup.IsOpen = false;
        if (_view != null) _view.Filter = null;
        SetText(SelectedItem?.ToString() ?? "");
        FindNearestList(this)?.Focus();
    }

    /// <summary>Nothing picked: the choice you had stays, and its name comes back.</summary>
    private void Cancel()
    {
        DropPopup.IsOpen = false;
        if (_view != null) _view.Filter = null;
        SetText(SelectedItem?.ToString() ?? "");
    }

    private void DropClosed(object? sender, EventArgs e)
    {
        if (!_picked && !Input.IsKeyboardFocusWithin) Cancel();
    }

    /// <summary>The list in the same column: the first one in the closest parent that has one.</summary>
    private static ListBox? FindNearestList(DependencyObject start)
    {
        for (var parent = VisualTreeHelper.GetParent(start); parent != null; parent = VisualTreeHelper.GetParent(parent))
            if (FindList(parent, start) is { } list) return list;
        return null;
    }

    private static ListBox? FindList(DependencyObject parent, DependencyObject skip)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child == skip) continue;
            if (child is ListBox list) return list;
            if (FindList(child, skip) is { } found) return found;
        }
        return null;
    }
}
