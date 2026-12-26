using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace NpcAppearanceManager.App.Views;

/// <summary>
/// Closes a dropdown's open list: a click anywhere else in the window, or leaving or moving the window. The list stays open
/// through clicks on the dropdown itself.
/// </summary>
internal sealed class ClickElsewhere
{
    private readonly FrameworkElement _dropdown;
    private readonly Func<Popup?> _popup;
    private readonly Action _close;
    private Window? _window;

    public ClickElsewhere(FrameworkElement dropdown, Func<Popup?> popup, Action close)
    {
        (_dropdown, _popup, _close) = (dropdown, popup, close);
        dropdown.Loaded += (_, _) =>
        {
            if (Window.GetWindow(dropdown) is not { } window || window == _window) return;
            _window = window;
            window.PreviewMouseDown += Clicked;
            window.Deactivated += WindowLeft;
            window.LocationChanged += WindowLeft;
        };
        dropdown.Unloaded += (_, _) =>
        {
            if (popup() is { IsOpen: true }) close();
            if (_window == null) return;
            _window.PreviewMouseDown -= Clicked;
            _window.Deactivated -= WindowLeft;
            _window.LocationChanged -= WindowLeft;
            _window = null;
        };
    }

    private void WindowLeft(object? sender, EventArgs e)
    {
        if (_popup() is { IsOpen: true }) _close();
    }

    private void Clicked(object sender, MouseButtonEventArgs e)
    {
        if (_popup() is { IsOpen: true } && !IsInside(e.OriginalSource as DependencyObject)) _close();
    }

    /// <summary>
    /// The element is part of the dropdown: its box, or its open list. The list sits in a window of its own, whose clicks
    /// also reach NAM's window: it's found through the list's owner (the logical parent), not only the visual tree.
    /// </summary>
    private bool IsInside(DependencyObject? element)
    {
        for (var d = element; d != null; d = (d as FrameworkElement)?.Parent ?? (d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d)))
            if (d == _dropdown || d == _popup()) return true;
        return false;
    }
}
