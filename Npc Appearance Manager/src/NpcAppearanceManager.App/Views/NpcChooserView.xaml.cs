using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NpcAppearanceManager.App.ViewModels;

namespace NpcAppearanceManager.App.Views;

public partial class NpcChooserView : UserControl
{
    private NpcChooserViewModel? _vm;
    private ListBox? _list;

    public NpcChooserView()
    {
        InitializeComponent();
        // A click on the face that's already picked: the list goes to its NPC.
        Loaded += (_, _) =>
        {
            if (DataContext is not NpcChooserViewModel vm) return;
            _vm = vm;
            vm.ScrollToSelectedRequested += ShowSelected;
        };
        Unloaded += (_, _) =>
        {
            if (_vm != null) _vm.ScrollToSelectedRequested -= ShowSelected;
            _vm = null;
        };
    }

    private void ShowSelected()
    {
        if (_list != null) ListScrolling.ShowFirstIfHidden(_list, _list.SelectedItem);
    }

    /// <summary>
    /// Opening the step with the selected NPC out of view (it was selected in Copy faces): the list scrolls so the NPC
    /// is its first row. Runs after the list has put back its scroll position.
    /// </summary>
    private void ShowSelectedFirst(object sender, RoutedEventArgs e)
    {
        if (sender is not ListBox list) return;
        _list = list;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => ListScrolling.ShowFirstIfHidden(list, list.SelectedItem));
    }
}
