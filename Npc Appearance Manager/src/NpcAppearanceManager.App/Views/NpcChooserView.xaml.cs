using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NpcAppearanceManager.App.ViewModels;

namespace NpcAppearanceManager.App.Views;

public partial class NpcChooserView : UserControl
{
    private NpcChooserViewModel? _vm;
    private bool _syncing;

    public NpcChooserView()
    {
        // Before InitializeComponent: the page has its selection when its memory puts back the rest (see Remember.WhenBack).
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        // Your mods were read again while this page is open: it's filled anew.
        DataContextChanged += (_, _) => { if (IsLoaded) Dispatcher.BeginInvoke(DispatcherPriority.DataBind, Attach); };
        InitializeComponent();
    }

    private void Attach()
    {
        Detach();
        if (!IsLoaded || DataContext is not NpcChooserViewModel vm) return;
        _vm = vm;
        vm.ScrollToSelectedRequested += ShowSelected; // a click on the face that's already picked: the list goes to its NPC
        vm.PropertyChanged += SelectedNpcChanged;
        SelectInList(vm.SelectedNpc);
        // Selected on another page and out of view here: the list scrolls so the NPC is its first row. The
        // scroll position it has put back stays otherwise.
        if (vm.TakeSelectedElsewhere()) Remember.WhenBack(this, () => ListScrolling.ShowFirstIfHiddenNow(NpcList, NpcList.SelectedItem));
    }

    private void Detach()
    {
        if (_vm == null) return;
        _vm.ScrollToSelectedRequested -= ShowSelected;
        _vm.PropertyChanged -= SelectedNpcChanged;
        _vm = null;
    }

    private void ShowSelected() => ListScrolling.ShowFirstIfHidden(NpcList, _vm?.SelectedNpc);

    /// <summary>The NPC whose faces show changed (a click, or chosen elsewhere): the list selects it, unless it's already one of the selected.</summary>
    private void SelectedNpcChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NpcChooserViewModel.SelectedNpc)) return;
        _vm?.TakeSelectedElsewhere(); // this list shows it already
        if (!_syncing) SelectInList(_vm?.SelectedNpc);
    }

    private void SelectInList(NpcRowViewModel? row)
    {
        if (row != null && NpcList.SelectedItems.Contains(row)) return;
        _syncing = true;
        try { NpcList.SelectedItem = row; }
        finally { _syncing = false; }
        _vm?.SetSelectedRows(NpcList.SelectedItems.OfType<NpcRowViewModel>());
    }

    /// <summary>
    /// Several NPCs can be selected (Ctrl or Shift): then no faces show, and Reset pick undoes all their picks.
    /// </summary>
    private void NpcsSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || sender is not ListBox list || list.DataContext is not NpcChooserViewModel vm) return;
        var selected = list.SelectedItems.OfType<NpcRowViewModel>().ToList();
        vm.SetSelectedRows(selected);
        if (Remember.IsSelecting) return; // the NPCs you had selected, put back
        var shown = e.AddedItems.OfType<NpcRowViewModel>().LastOrDefault()
                    ?? (vm.SelectedNpc != null && selected.Contains(vm.SelectedNpc) ? vm.SelectedNpc : selected.FirstOrDefault());
        // Nothing selected because the list was filtered: the NPC stays shown (the list keeps it).
        if (shown == null || shown == vm.SelectedNpc) return;
        _syncing = true;
        try { vm.SelectedNpc = shown; }
        finally { _syncing = false; }
    }
}
