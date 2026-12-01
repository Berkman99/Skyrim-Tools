using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NpcAppearanceManager.App.ViewModels;

namespace NpcAppearanceManager.App.Views;

public partial class NpcChooserView : UserControl
{
    private NpcChooserViewModel? _vm;
    private ListBox? _list;
    private bool _syncing;

    public NpcChooserView()
    {
        InitializeComponent();
        // A click on the face that's already picked: the list goes to its NPC.
        Loaded += (_, _) =>
        {
            if (DataContext is not NpcChooserViewModel vm) return;
            _vm = vm;
            vm.ScrollToSelectedRequested += ShowSelected;
            vm.PropertyChanged += SelectedNpcChanged;
        };
        Unloaded += (_, _) =>
        {
            if (_vm != null)
            {
                _vm.ScrollToSelectedRequested -= ShowSelected;
                _vm.PropertyChanged -= SelectedNpcChanged;
            }
            _vm = null;
        };
    }

    private void ShowSelected()
    {
        if (_list != null) ListScrolling.ShowFirstIfHidden(_list, _vm?.SelectedNpc);
    }

    /// <summary>
    /// Opening the step with the selected NPC out of view (it was selected in Copy faces): the list scrolls so the NPC
    /// is its first row. Runs after the list has put back its scroll position.
    /// </summary>
    private void ShowSelectedFirst(object sender, RoutedEventArgs e)
    {
        if (sender is not ListBox list) return;
        _list = list;
        SelectInList((DataContext as NpcChooserViewModel)?.SelectedNpc);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => ListScrolling.ShowFirstIfHidden(list, list.SelectedItem));
    }

    /// <summary>The NPC whose faces show changed (a click, or chosen elsewhere): the list selects it, unless it's already one of the selected.</summary>
    private void SelectedNpcChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NpcChooserViewModel.SelectedNpc) && !_syncing) SelectInList(_vm?.SelectedNpc);
    }

    private void SelectInList(NpcRowViewModel? row)
    {
        if (_list == null || (row != null && _list.SelectedItems.Contains(row))) return;
        _syncing = true;
        try { _list.SelectedItem = row; }
        finally { _syncing = false; }
        _vm?.SetSelectedRows(_list.SelectedItems.OfType<NpcRowViewModel>());
    }

    /// <summary>
    /// Several NPCs can be selected (Ctrl or Shift): then no faces show, and Reset pick undoes all their picks.
    /// </summary>
    private void NpcsSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || sender is not ListBox list || list.DataContext is not NpcChooserViewModel vm) return;
        var selected = list.SelectedItems.OfType<NpcRowViewModel>().ToList();
        vm.SetSelectedRows(selected);
        var shown = e.AddedItems.OfType<NpcRowViewModel>().LastOrDefault()
                    ?? (vm.SelectedNpc != null && selected.Contains(vm.SelectedNpc) ? vm.SelectedNpc : selected.FirstOrDefault());
        // Nothing selected because the list was filtered: the NPC stays shown (the list keeps it).
        if (shown == null || shown == vm.SelectedNpc) return;
        _syncing = true;
        try { vm.SelectedNpc = shown; }
        finally { _syncing = false; }
    }
}
