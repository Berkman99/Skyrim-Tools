using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NpcAppearanceManager.App.ViewModels;

namespace NpcAppearanceManager.App.Views;

public partial class ModPickerView : UserControl
{
    private Point _dragStart;
    private ModItem? _pressed;
    private bool _dropped;
    private bool _syncing;
    private ModPickerViewModel? _vm;

    public ModPickerView()
    {
        // Before InitializeComponent: the page has its selection when its memory puts back the rest (see Remember.WhenBack).
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        // Your mods were read again while this page is open: it's filled anew.
        DataContextChanged += (_, _) => { if (IsLoaded) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, Attach); };
        InitializeComponent();
    }

    private void Attach()
    {
        Detach();
        if (!IsLoaded || DataContext is not ModPickerViewModel vm) return;
        _vm = vm;
        vm.PropertyChanged += SelectedModChanged;
        vm.SizeChanged += Refit;
        vm.LoadOrder.CollectionChanged += LoadOrderChanged;
        SyncModList(scroll: false); // the list stays where you scrolled it
        SyncLoadOrder();
        Refit();
    }

    private void Detach()
    {
        if (_vm == null) return;
        _vm.PropertyChanged -= SelectedModChanged;
        _vm.SizeChanged -= Refit;
        _vm.LoadOrder.CollectionChanged -= LoadOrderChanged;
        _vm = null;
    }

    private void SelectedModChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ModPickerViewModel.SelectedMod)) return;
        SyncModList();
        SyncLoadOrder();
    }

    // Loadorder rebuilt (a switch was flipped): the selected mod is highlighted there again once it's refilled.
    private void LoadOrderChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Dispatcher.BeginInvoke(SyncLoadOrder);

    /// <summary>Loadorder highlights the selected mod when it's in there (nothing otherwise). It never changes which mod is selected.</summary>
    private void SyncLoadOrder()
    {
        if (Vm is not { } vm) return;
        var mod = vm.SelectedMod != null && vm.LoadOrder.Contains(vm.SelectedMod) ? vm.SelectedMod : null;
        if (LoadOrderList.SelectedItem == mod) return;
        _syncing = true;
        try { LoadOrderList.SelectedItem = mod; }
        finally { _syncing = false; }
    }

    /// <summary>A click on a mod in Loadorder selects it (in the face mod list too, which scrolls to it).</summary>
    private void LoadOrderClicked(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Vm is not { } vm || LoadOrderList.SelectedItem is not ModItem mod) return;
        vm.SelectedMod = mod;
    }

    private void Refit() => FitColumns(this, null!);

    private ModPickerViewModel? Vm => DataContext as ModPickerViewModel;

    /// <summary>The selected mod chosen elsewhere (a click in Loadorder): the face mod list selects it and scrolls to it, unless it's already one of the selected.</summary>
    private void SyncModList(bool scroll = true)
    {
        if (Vm is not { } vm || vm.SelectedMod is not { } mod) return;
        if (!ModList.SelectedItems.Contains(mod))
        {
            _syncing = true;
            try { ModList.SelectedItem = mod; }
            finally { _syncing = false; }
            vm.SetSelectedMods(ModList.SelectedItems.OfType<ModItem>());
        }
        if (scroll) ModList.ScrollIntoView(mod);
    }

    /// <summary>
    /// The face mod list: several mods can be selected (Ctrl or Shift), then no faces show and a switch flipped on one of
    /// them sets them all. The one clicked last is the selected mod.
    /// </summary>
    private void ShowSelectedMod(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Vm is not { } vm) return;
        var selected = ModList.SelectedItems.OfType<ModItem>().ToList();
        vm.SetSelectedMods(selected);
        if (Remember.IsSelecting) return; // the mods you had selected, put back
        var shown = e.AddedItems.OfType<ModItem>().LastOrDefault()
                    ?? (vm.SelectedMod != null && selected.Contains(vm.SelectedMod) ? vm.SelectedMod : selected.FirstOrDefault());
        if (shown == null || shown == vm.SelectedMod) return; // nothing selected because the list was filtered: the mod stays
        _syncing = true;
        try { vm.SelectedMod = shown; }
        finally { _syncing = false; }
        SyncLoadOrder();
    }

    /// <summary>The face area fits as many faces a line as its width allows.</summary>
    private void FitColumns(object sender, SizeChangedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var tile = vm.PictureSize + 12 + 4; // the face, its gap, its border
        vm.SetColumns((int)((TileArea.ActualWidth - SystemParameters.VerticalScrollBarWidth) / tile));
    }

    /// <summary>A line of faces came on screen: its mugshots load.</summary>
    private void LineShown(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TileLine line) Vm?.LoadLine(line);
    }

    /// <summary>Loadorder: a press on a teal mod may start dragging it.</summary>
    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _pressed = ItemAt(e.OriginalSource) is { Toggle: ModToggle.Use } mod ? mod : null;
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (_pressed == null || Vm is not { } vm || e.LeftButton != MouseButtonState.Pressed) return;
        var moved = e.GetPosition(null) - _dragStart;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = _pressed;
        _pressed = null;
        _dropped = false;
        item.IsDragging = true;
        try { DragDrop.DoDragDrop(LoadOrderList, item, DragDropEffects.Move); }
        finally
        {
            item.IsDragging = false;
            if (!_dropped) vm.CancelMove(); // let go outside Loadorder, or Escape: back where it was
        }
    }

    /// <summary>While dragging, the mod moves through Loadorder to where it would be dropped.</summary>
    private void DragMod(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (Vm is not { } vm || e.Data.GetData(typeof(ModItem)) is not ModItem item) return;
        e.Effects = DragDropEffects.Move;
        var over = ItemAt(e.OriginalSource);
        // Over a teal mod: takes its place. Over a red mod or the empty space below: the bottom of the teal mods (it wins).
        var index = over is { Toggle: ModToggle.Use } ? vm.LoadOrder.IndexOf(over) : over == null && IsAboveItems(e) ? 0 : vm.UseCount - 1;
        vm.PreviewMove(item, index);
    }

    private void DropMod(object sender, DragEventArgs e)
    {
        if (Vm is not { } vm || e.Data.GetData(typeof(ModItem)) is null) return;
        _dropped = true;
        vm.CommitOrder();
    }

    /// <summary>The pointer is above the first mod (the list's top padding).</summary>
    private bool IsAboveItems(DragEventArgs e) =>
        LoadOrderList.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement first && e.GetPosition(first).Y < 0;

    /// <summary>The Loadorder mod under an element (null: none).</summary>
    private static ModItem? ItemAt(object source)
    {
        for (var d = source as DependencyObject; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBoxItem { DataContext: ModItem mod }) return mod;
        return null;
    }
}
