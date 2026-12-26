using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace NpcAppearanceManager.App.Views;

/// <summary>
/// A dropdown with tick boxes in it (its items). It stays open while you tick, and closes with a click anywhere else or
/// Escape. Closed, it names the ticked ones, or says <see cref="All"/> when every one is ticked.
/// </summary>
public sealed class TickDropdown : ItemsControl
{
    public static readonly DependencyProperty AllProperty = DependencyProperty.Register(nameof(All), typeof(string), typeof(TickDropdown), new PropertyMetadata(""));

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(TickDropdown), new PropertyMetadata(false));

    /// <summary>What the closed dropdown says.</summary>
    public static readonly DependencyProperty ShownProperty = DependencyProperty.Register(nameof(Shown), typeof(string), typeof(TickDropdown),
        new PropertyMetadata("", (d, _) => ((TickDropdown)d).IsFiltering = ((TickDropdown)d).Ticks.Any(t => t.IsChecked != true)));

    /// <summary>Something is unticked, so the list leaves something out.</summary>
    public static readonly DependencyProperty IsFilteringProperty = DependencyProperty.Register(nameof(IsFiltering), typeof(bool), typeof(TickDropdown), new PropertyMetadata(false));

    public string All { get => (string)GetValue(AllProperty); set => SetValue(AllProperty, value); }
    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public string Shown { get => (string)GetValue(ShownProperty); set => SetValue(ShownProperty, value); }
    public bool IsFiltering { get => (bool)GetValue(IsFilteringProperty); set => SetValue(IsFilteringProperty, value); }

    private IEnumerable<CheckBox> Ticks => Items.OfType<CheckBox>();

    /// <summary>The elements and properties whose texts the closed dropdown shows now.</summary>
    internal IEnumerable<(FrameworkElement, DependencyProperty)> ShownFrom =>
        IsFiltering ? Ticks.Where(t => t.IsChecked == true).Select(t => ((FrameworkElement)t, ContentControl.ContentProperty)) : [(this, AllProperty)];

    private Popup? _drop;

    public TickDropdown() => _ = new ClickElsewhere(this, () => _drop, () => IsOpen = false);

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        // Read again when a tick or one of the texts changes.
        var shown = new MultiBinding { Converter = new Names(this), Mode = BindingMode.OneWay };
        shown.Bindings.Add(new Binding(nameof(All)) { Source = this });
        foreach (var tick in Ticks)
        {
            shown.Bindings.Add(new Binding(nameof(CheckBox.Content)) { Source = tick });
            shown.Bindings.Add(new Binding(nameof(CheckBox.IsChecked)) { Source = tick });
        }
        SetBinding(ShownProperty, shown);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        // The keyboard goes back to the list below, as with the other filter dropdowns, unless the click gave it to something else.
        _drop = GetTemplateChild("Drop") as Popup;
        if (_drop != null) _drop.Closed += (_, _) => { if (IsKeyboardFocusWithin) NoArrowKeys.FindNearestList(this)?.Focus(); };
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsOpen)
        {
            IsOpen = false;
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private sealed class Names(TickDropdown owner) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            owner.Ticks.All(t => t.IsChecked == true) ? owner.All : string.Join(", ", owner.Ticks.Where(t => t.IsChecked == true).Select(t => t.Content as string));
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
