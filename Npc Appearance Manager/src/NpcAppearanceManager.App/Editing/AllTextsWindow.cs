#if DEBUG
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Editing;

/// <summary>Every text NAM shows, with a search box: for the ones you can't click, like pop-ups.</summary>
internal sealed class AllTextsWindow : Window
{
    private sealed class Row(NamText.Entry entry) : INotifyPropertyChanged
    {
        public NamText.Entry Entry => entry;
        public string Label => entry.Label;
        public string Place => EditPanel.PlaceOf(entry);
        public string Text => ColorText.ForSpot(NamText.Raw(entry.Key), null).Replace('\n', ' ');
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Again() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
    }

    private static AllTextsWindow? _open;
    private readonly List<Row> _rows = [.. NamText.Entries.Select(e => new Row(e))];
    private readonly ListBox _list = new();

    public static void Open(string key)
    {
        if (_open == null)
        {
            // A small window that's waiting for an answer keeps the others from being used: this one belongs to it.
            var owner = Application.Current.Windows.OfType<Window>().LastOrDefault(w => w is not EditBox && w.IsVisible && w.IsEnabled) ?? Application.Current.MainWindow;
            _open = new AllTextsWindow { Owner = owner };
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        _open.Activate();
        _open._list.SelectedItem = _open._rows.FirstOrDefault(r => r.Entry.Key == key);
        _open._list.ScrollIntoView(_open._list.SelectedItem);
    }

    public AllTextsWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        (Width, Height, MinWidth, MinHeight) = (980, 640, 760, 400);
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        LiveText.Set(this, "Title", () => Title = ColorText.Plain(NamText.Get("Edit texts / All texts (window title)")));

        var search = new TextBox { Margin = new Thickness(0, 0, 0, 10) };
        LiveText.Set(this, "Search", () => search.Tag = NamText.Get("Edit texts / Search (hint)"));
        var view = new ListCollectionView(_rows);
        search.TextChanged += (_, _) =>
        {
            var looked = search.Text.Trim();
            view.Filter = looked.Length == 0 ? null : r => r is Row row && (Has(ColorText.Plain(row.Text)) || Has(row.Label) || Has(row.Place));
            bool Has(string words) => words.Contains(looked, StringComparison.CurrentCultureIgnoreCase);
        };
        _list.ItemsSource = view;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemTemplate = (DataTemplate)XamlReader.Parse($$"""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:t="clr-namespace:NpcAppearanceManager.App.Views;assembly={{typeof(Words).Assembly.GetName().Name}}">
                <StackPanel>
                    <DockPanel>
                        <TextBlock DockPanel.Dock="Right" Text="{Binding Place}" FontSize="11" Foreground="{DynamicResource MutedTextBrush}" Margin="12,0,0,0" />
                        <TextBlock Text="{Binding Label}" FontSize="11" Foreground="{DynamicResource MutedTextBrush}" TextTrimming="CharacterEllipsis" />
                    </DockPanel>
                    <t:Words Text="{Binding Text}" KeepsSpace="True" TextTrimming="CharacterEllipsis" />
                </StackPanel>
            </DataTemplate>
            """);
        var edit = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(16, 0, 0, 0) };
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is Row row) edit.Content = new EditPanel([row.Entry.Key]); };

        var left = new DockPanel();
        DockPanel.SetDock(search, Dock.Top);
        left.Children.Add(search);
        left.Children.Add(_list);
        Grid.SetColumn(edit, 1);
        Content = new Grid
        {
            Margin = new Thickness(16), Children = { left, edit },
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = new GridLength(420) } },
        };
        void Again() { foreach (var row in _rows) row.Again(); }
        TextVersion.Instance.Refreshed += Again;
        Closed += (_, _) => { TextVersion.Instance.Refreshed -= Again; Task.Run(NamText.WriteEdits); };
        Closing += (_, _) => { if (IsActive) Owner?.Activate(); }; // back to NAM, not to another program
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }
}
#endif
