using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using NpcAppearanceManager.Core.Logging;

namespace NpcAppearanceManager.App;

/// <summary>
/// What you do in NAM, for NAM.log: every click on a button, tick box, menu item or face, every choice in a list, and
/// what's typed in a box when you leave it. Set up once for every window, so new buttons are in without more code.
/// </summary>
internal static class UiTrail
{
    public static void Start()
    {
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler((s, _) => Clicked((FrameworkElement)s)), true);
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler((s, _) => Clicked((FrameworkElement)s)), true);
        EventManager.RegisterClassHandler(typeof(Selector), Selector.SelectionChangedEvent, new SelectionChangedEventHandler(Selected), true);
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(MouseUp), true);
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Typed), true);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(Opened), true);
    }

    // Every window NAM opens (its own questions, Select Mod Manager), and that it was closed.
    private static void Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window || window == Application.Current?.MainWindow) return;
        NamLog.Write($"NAM opens the window '{Core.Text.ColorText.Plain(window.Title)}'.");
        window.Closed += (_, _) => NamLog.Write($"The window '{Core.Text.ColorText.Plain(window.Title)}' is closed{(window.DialogResult is { } ok ? ok ? " (accepted)" : " (cancelled)" : "")}.");
    }

    private static void Write(string line) => NamLog.Write("You: " + line);

    private static void Clicked(FrameworkElement element)
    {
        var state = element switch
        {
            ToggleButton t => t.IsChecked switch { true => " (now on)", false => " (now off)", _ => "" },
            MenuItem { IsCheckable: true } m => m.IsChecked ? " (now on)" : " (now off)",
            _ => "",
        };
        Write($"clicked {Label(element)}{state}{Where(element)}");
    }

    // Faces and NPC cards are clicked as a whole (not a button): the thing under the mouse that has its own data.
    private static void MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject hit || Up(hit).Any(d => d is ButtonBase or MenuItem or TextBoxBase or Selector or ScrollBar or Thumb)) return;
        var withCommand = Up(hit).OfType<UIElement>().FirstOrDefault(u => u.InputBindings.Count > 0);
        if (withCommand is FrameworkElement f) Write($"clicked {Describe(f.DataContext) ?? f.GetType().Name}{Where(f)}");
    }

    private static void Selected(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0 || sender is not Selector selector || !selector.IsLoaded) return;
        Write($"chose {Describe(e.AddedItems[0]) ?? e.AddedItems[0]?.ToString()} in {Label(selector)}{Where(selector)}");
    }

    private static readonly Dictionary<TextBox, string> Last = [];

    private static void Typed(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (Last.TryGetValue(box, out var before) && before == box.Text) return;
        if (!Last.ContainsKey(box) && box.Text.Length == 0) return;
        Last[box] = box.Text;
        Write($"typed \"{box.Text}\" in {Label(box)}{Where(box)}");
    }

    /// <summary>What a control says: its text, its name for screen readers, its tooltip, else what it shows.</summary>
    private static string Label(FrameworkElement element)
    {
        var text = element switch
        {
            MenuItem m => m.Header as string,
            ContentControl c => c.Content as string ?? (c.Content as TextBlock)?.Text,
            _ => null,
        };
        text ??= AutomationProperties.GetName(element) is { Length: > 0 } name ? name : null;
        text ??= element.ToolTip as string;
        text ??= Describe(element.DataContext is var dc && element is ContentControl cc && cc.Content != null && cc.Content != dc ? cc.Content : null);
        text ??= element.Name is { Length: > 0 } n ? n : element.GetType().Name;
        return $"'{Core.Text.ColorText.Plain(text)}'";
    }

    /// <summary>On whose card or row the control is (the NPC or face it belongs to), and the window when it's not the main one.</summary>
    private static string Where(FrameworkElement element)
    {
        var owner = Describe(element.DataContext);
        var window = Window.GetWindow(element);
        var inWindow = window != null && window != Application.Current.MainWindow ? $" in window '{window.Title}'" : "";
        return (owner != null ? $" on {owner}" : "") + inWindow;
    }

    private static readonly string[] Names = ["DisplayName", "Header", "ModName", "Name", "Title"];

    /// <summary>An NPC, face or mod a control shows, by its name (null for the window's own data).</summary>
    private static string? Describe(object? data)
    {
        if (data == null || data is string || data.GetType().Name is "MainViewModel") return data as string;
        var type = data.GetType();
        var parts = new List<string>();
        foreach (var name in Names)
            if (type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(data) is string { Length: > 0 } value && !parts.Contains(value))
            {
                parts.Add(value);
                if (parts.Count == 2) break;
            }
        if (type.GetProperty("Npc", BindingFlags.Public | BindingFlags.Instance)?.GetValue(data) is { } npc) parts.Add(npc.ToString()!);
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static IEnumerable<DependencyObject> Up(DependencyObject from)
    {
        for (var d = from; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            yield return d;
    }
}
