using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NpcAppearanceManager.App.ViewModels;

namespace NpcAppearanceManager.App.Views;

public partial class FaceCopyView : UserControl
{
    private FaceCopyViewModel? _vm;

    public FaceCopyView()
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
        if (!IsLoaded || DataContext is not FaceCopyViewModel vm) return;
        _vm = vm;
        vm.ScrollToPickedRequested += ShowPicked;
        vm.ScrollToSourceRequested += ShowSource;
        // Opened for a face copied from a favorite: both lists go to their NPCs, after they put back their scroll.
        if (vm.TakeScrollOnShow()) Remember.WhenBack(this, () =>
        {
            ListScrolling.ShowFirstIfHiddenNow(TargetList, vm.Target);
            ListScrolling.ShowFirstIfHiddenNow(SourceList, vm.Source);
        });
    }

    private void Detach()
    {
        if (_vm == null) return;
        _vm.ScrollToPickedRequested -= ShowPicked;
        _vm.ScrollToSourceRequested -= ShowSource;
        _vm = null;
    }

    /// <summary>The face that's already NPC 1's (or one copied from a favorite): each list goes to its NPC.</summary>
    private void ShowPicked()
    {
        ListScrolling.ShowFirstIfHidden(TargetList, _vm?.Target);
        ListScrolling.ShowFirstIfHidden(SourceList, _vm?.Source);
    }

    /// <summary>NPC 1 was selected and has a copied face: NPC 2's list goes to the NPC it came from.</summary>
    private void ShowSource() => ListScrolling.ShowFirstIfHidden(SourceList, _vm?.Source);

    /// <summary>NPC 2 picked for you (NPC 1's copied face comes from it): its list goes to it if it isn't on screen.</summary>
    private void ShowSelected(object sender, SelectionChangedEventArgs e)
    {
        CountSelected(sender, e);
        if (sender is ListBox { SelectedItem: { } item, IsLoaded: true } list && list.SelectedItems.Count == 1) ListScrolling.ShowFirstIfHidden(list, item);
    }

    /// <summary>Several NPCs selected in a list (Ctrl or Shift): no faces show; Reset copy takes off all their copied faces.</summary>
    private void CountSelected(object sender, SelectionChangedEventArgs e) =>
        (DataContext as FaceCopyViewModel)?.SetSelected(TargetList?.SelectedItems.OfType<NpcRowViewModel>() ?? [], SourceList?.SelectedItems.Count ?? 0);

    /// <summary>
    /// A click on an NPC 1 that has a copied face: NPC 2 is the NPC it came from (also when NPC 1 was selected already,
    /// where the click doesn't change the selection), and its list goes to it.
    /// </summary>
    private void NpcOneClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(TargetList, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        // The row is taken now: the list may be redrawn before the click is handled, and a recycled row then shows another NPC.
        var row = item.DataContext;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (DataContext is not FaceCopyViewModel vm || vm.Target != row) return;
            vm.GoToCopySource();
            ListScrolling.ShowFirstIfHidden(SourceList, vm.Source);
        });
    }
}
