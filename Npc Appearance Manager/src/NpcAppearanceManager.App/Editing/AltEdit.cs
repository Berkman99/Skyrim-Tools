#if DEBUG
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace NpcAppearanceManager.App.Editing;

/// <summary>Hold Alt: a dashed box is around the text under the mouse. Left-click it: the edit box opens. Only in the Dev copy.</summary>
internal static class AltEdit
{
    private static readonly DispatcherTimer Watch = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private static Popup? _dashes;
    private static Rect _shown = Rect.Empty;
    private static EditBox? _box;
    private static FrameworkElement? _edited;
    private static bool _swallowUp;

    public static void Start()
    {
        InputManager.Current.PreProcessInput += Input;
        Watch.Tick += (_, _) => Follow();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Core.Text.NamText.WriteEdits();
    }

    private static bool IsAltDown => (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Control)) == ModifierKeys.Alt;

    internal static void Input(object sender, PreProcessInputEventArgs e)
    {
        switch (e.StagingItem.Input)
        {
            // Alt by itself would close an open menu and go to the window's own menu.
            case KeyEventArgs { Key: Key.System, SystemKey: Key.LeftAlt or Key.RightAlt } alt:
                alt.Handled = true;
                if (alt.IsDown) Watch.Start();
                break;
            case MouseButtonEventArgs { ChangedButton: MouseButton.Left } click when click.RoutedEvent == Mouse.PreviewMouseDownEvent:
                _swallowUp = false;
                if (!IsAltDown || UnderMouse() is not { } found) break;
                e.Cancel(); // the button isn't pressed, the row isn't selected
                _swallowUp = true;
                Application.Current.Dispatcher.BeginInvoke(() => Open(found), DispatcherPriority.Input);
                break;
            case MouseButtonEventArgs { ChangedButton: MouseButton.Left } up when _swallowUp && up.RoutedEvent == Mouse.PreviewMouseUpEvent:
                e.Cancel();
                _swallowUp = false;
                break;
        }
    }

    /// <summary>Where the mouse is, in pixels (a test gives its own place).</summary>
    internal static Func<EditBox.Pixel?> MouseAt { get; set; } = () => GetCursorPos(out var mouse) ? mouse : null;

    private static TextFinder.Found? UnderMouse()
    {
        if (MouseAt() is not { } mouse || HwndSource.FromHwnd(WindowFromPoint(mouse)) is not { RootVisual: UIElement root }) return null;
        if (root is EditBox or AllTextsWindow || !Application.Current.Windows.OfType<Window>().Any(w => w.IsActive)) return null;
        return TextFinder.At(root, root.PointFromScreen(new Point(mouse.X, mouse.Y)));
    }

    private static void Open(TextFinder.Found found)
    {
        if (PlaceOf(found.Element) is not { } place) return;
        _box?.Close();
        _edited = found.Element;
        var box = _box = new EditBox(found.Keys, place) { Owner = Window.GetWindow(found.Element) ?? Application.Current.MainWindow };
        box.Closed += (_, _) => { if (_box == box) (_box, _edited) = (null, null); };
        box.Show();
        box.Activate();
        Watch.Start();
    }

    /// <summary>The dashes go to the text under the mouse while Alt is held, else to the one being edited; then away.</summary>
    private static void Follow()
    {
        var element = IsAltDown ? UnderMouse()?.Element ?? _edited : _edited;
        var place = element == null ? null : PlaceOf(element);
        if (place == null) Hide();
        else if (place != _shown) Show(place.Value);
        if (_edited == null && !IsAltDown) Watch.Stop();
    }

    /// <summary>Where the element's text is on screen, in pixels (null: it isn't visible).</summary>
    internal static Rect? PlaceOf(FrameworkElement element)
    {
        if (!element.IsVisible || PresentationSource.FromVisual(element) is not HwndSource { RootVisual: { } root }) return null;
        var area = new Rect(element.RenderSize);
        if (element is TextBlock && VisualTreeHelper.GetDescendantBounds(element) is { IsEmpty: false } drawn) area.Intersect(drawn);
        for (DependencyObject? up = element; up != null && up != root; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollContentPresenter seen) area.Intersect(seen.TransformToDescendant(element) is { } to ? to.TransformBounds(new Rect(seen.RenderSize)) : area);
        if (area.IsEmpty || area.Width < 1 || area.Height < 1) return null;
        return new Rect(element.PointToScreen(area.TopLeft), element.PointToScreen(area.BottomRight));
    }

    private static void Show(Rect place)
    {
        if (_dashes == null)
        {
            var line = new Rectangle { StrokeThickness = 1.5, StrokeDashArray = [4, 3], IsHitTestVisible = false };
            line.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
            _dashes = new Popup { AllowsTransparency = true, Placement = PlacementMode.AbsolutePoint, Focusable = false, IsHitTestVisible = false, Child = line };
            // Clicks go through it to what's under it.
            _dashes.Opened += (_, _) =>
            {
                if (PresentationSource.FromVisual(line) is HwndSource own) SetWindowLong(own.Handle, -20, GetWindowLong(own.Handle, -20) | 0x20 | 0x08000000);
            };
        }
        // Around the text, not on it. A popup's place and size are in WPF's units, not pixels.
        var unit = Application.Current.MainWindow is { } window && PresentationSource.FromVisual(window) is { CompositionTarget: { } target } ? target.TransformFromDevice.M11 : 1;
        _shown = place;
        var dashes = (Rectangle)_dashes.Child;
        dashes.Width = place.Width * unit + 8;
        dashes.Height = place.Height * unit + 6;
        _dashes.HorizontalOffset = place.X * unit - 4;
        _dashes.VerticalOffset = place.Y * unit - 3;
        _dashes.IsOpen = true;
    }

    private static void Hide()
    {
        if (_dashes != null) _dashes.IsOpen = false;
        _shown = Rect.Empty;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out EditBox.Pixel point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(EditBox.Pixel point);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int value);
}
#endif
