using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using NpcAppearanceManager.Core.Settings;

namespace NpcAppearanceManager.App.Views;

/// <summary>A list's item, by the name its selection is remembered under.</summary>
public interface IRemembered
{
    string RememberAs { get; }
}

/// <summary>Where a page's scrollbars, dividers, sizes, folds and selections are kept: a NAM profile's own, or (<see cref="Shared"/>) all of NAM's.</summary>
public sealed class ViewMemory(ViewState state, Action saveSoon)
{
    /// <summary>What isn't a NAM profile's: the pop-up windows' sizes, the Settings page's scrollbar, the page NAM opens on.</summary>
    public static ViewMemory? Shared { get; set; }

    public double? Number(string key) => state.Numbers.TryGetValue(key, out var value) ? value : null;

    public void Set(string key, double value)
    {
        if (!double.IsFinite(value) || Number(key) == value) return;
        state.Numbers[key] = value;
        saveSoon();
    }

    public IReadOnlyList<string> List(string key) => state.Lists.TryGetValue(key, out var list) ? list : [];

    public void Set(string key, IReadOnlyList<string> list)
    {
        if (List(key).SequenceEqual(list)) return;
        if (list.Count == 0) state.Lists.Remove(key);
        else state.Lists[key] = [.. list];
        saveSoon();
    }

    /// <summary>Adds a line to a list (it was opened), or takes it off.</summary>
    public void Set(string key, string item, bool on) => Set(key, List(key).Where(i => i != item).Concat(on ? [item] : []).ToList());
}

/// <summary>
/// The one rule for what NAM remembers: on a page with <c>Remember.Page="Pick mods" Remember.In="{Binding Memory}"</c>, every
/// scrollbar, every divider and every selection of several lines is kept as you change it and put back when the page is
/// shown again, before it's drawn: the first thing you see is the page as you left it. Nothing on the page says so for itself; it only needs an x:Name (a test fails when one is missing).
/// A window that can be resized has <c>Remember.Window</c> for its size.
/// </summary>
public static class Remember
{
    public static readonly DependencyProperty PageProperty = DependencyProperty.RegisterAttached("Page", typeof(string), typeof(Remember),
        new PropertyMetadata(null, (d, _) => { if (KeeperOf(d) == null) d.SetValue(KeeperProperty, new Keeper((FrameworkElement)d)); }));

    public static readonly DependencyProperty InProperty = DependencyProperty.RegisterAttached("In", typeof(ViewMemory), typeof(Remember),
        new PropertyMetadata(null, (d, _) => KeeperOf(d)?.PutBack()));

    public static readonly DependencyProperty WindowProperty = DependencyProperty.RegisterAttached("Window", typeof(string), typeof(Remember),
        new PropertyMetadata(null, (d, e) => KeepSize((Window)d, (string)e.NewValue)));

    private static readonly DependencyProperty KeeperProperty = DependencyProperty.RegisterAttached("Keeper", typeof(Keeper), typeof(Remember));

    public static string? GetPage(DependencyObject d) => (string?)d.GetValue(PageProperty);
    public static void SetPage(DependencyObject d, string value) => d.SetValue(PageProperty, value);
    public static ViewMemory? GetIn(DependencyObject d) => (ViewMemory?)d.GetValue(InProperty);
    public static void SetIn(DependencyObject d, ViewMemory? value) => d.SetValue(InProperty, value);
    public static string? GetWindow(DependencyObject d) => (string?)d.GetValue(WindowProperty);
    public static void SetWindow(DependencyObject d, string value) => d.SetValue(WindowProperty, value);

    /// <summary>A list is being given its selected lines back: not a click of yours.</summary>
    public static bool IsSelecting { get; private set; }

    /// <summary>
    /// Runs once the page is back as you left it, before it's drawn (a list going to an NPC chosen on another page). Asked
    /// for while the page is shown: its own Loaded handler comes before InitializeComponent, so before the page's memory.
    /// </summary>
    public static void WhenBack(FrameworkElement page, Action action) => KeeperOf(page)!.Then = action;

    private static Keeper? KeeperOf(DependencyObject d) => (Keeper?)d.GetValue(KeeperProperty);

    private static void KeepSize(Window window, string name)
    {
        window.Initialized += (_, _) =>
        {
            if (ViewMemory.Shared is not { } memory) return;
            if (memory.Number($"Size/{name}/Width") is { } width && memory.Number($"Size/{name}/Height") is { } height)
            {
                window.SizeToContent = SizeToContent.Manual;
                (window.Width, window.Height) = (width, height);
            }
            window.SizeChanged += (_, _) =>
            {
                // A window as high as what's in it isn't your size; once you drag its edge it's Manual.
                if (!window.IsLoaded || window.SizeToContent != SizeToContent.Manual || window.WindowState != WindowState.Normal) return;
                memory.Set($"Size/{name}/Width", window.ActualWidth);
                memory.Set($"Size/{name}/Height", window.ActualHeight);
            };
        };
    }

    /// <summary>One page's: hears every scroll, drag and selection inside it, and puts them back when it's shown.</summary>
    private sealed class Keeper
    {
        // Still to be scrolled to: the list wasn't long enough yet (its lines come later).
        private static readonly DependencyProperty WantedProperty = DependencyProperty.RegisterAttached("Wanted", typeof(double), typeof(Keeper), new PropertyMetadata(double.NaN));

        private readonly FrameworkElement _root;
        private readonly Dictionary<string, double> _ownWidths = []; // a divider's place when none was kept
        private bool _live;
        private int _turn;

        /// <summary>See <see cref="WhenBack"/>.</summary>
        public Action? Then { get; set; }

        public Keeper(FrameworkElement root)
        {
            _root = root;
            root.Loaded += (_, _) => PutBackNow(); // the page is laid out, and not drawn yet
            root.Unloaded += (_, _) => _live = false;
            root.DataContextChanged += (_, _) => PutBack(); // filled again: another NAM profile, or your mods were read again
            root.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Scrolled), true);
            root.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler((_, e) => Dragged(e.OriginalSource)), true);
            root.AddHandler(UIElement.KeyUpEvent, new System.Windows.Input.KeyEventHandler((_, e) => Dragged(e.OriginalSource)), true);
            root.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(Selected), true);
        }

        /// <summary>The page on screen shows something else now: once it's filled with that, and before it's drawn.</summary>
        public void PutBack()
        {
            _live = false; // what the lists report until then isn't a choice of yours
            if (!_root.IsLoaded)
            {
                PutBackDividers(_root); // before the page is laid out for the first time: it isn't laid out twice
                return;
            }
            var turn = ++_turn;
            _root.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () => { if (turn == _turn && _root.IsLoaded) PutBackNow(); });
        }

        private void PutBackNow()
        {
            _live = false;
            _turn++;
            var then = Then;
            Then = null;
            if (GetIn(_root) is not { } memory) return;
            _root.UpdateLayout(); // the lists are there
            var parts = Parts(_root).ToList();
            PutBackDividers(_root); // now that the page's width is known, and for another NAM profile's
            foreach (var list in parts.OfType<ListBox>()) PutBack(list, memory);
            _root.UpdateLayout(); // as wide as you left them: how far they scroll depends on it
            foreach (var viewer in parts.OfType<ScrollViewer>()) PutBack(viewer, memory);
            _live = true;
            _root.UpdateLayout(); // scrolled. Lines that come later are waited for (see WantedProperty).
            if (then == null) return;
            then();
            _root.UpdateLayout();
        }

        private string Key(string kind, string name) => $"{kind}/{GetPage(_root)}/{name}";

        // --- Scrollbars

        private static string? NameOf(ScrollViewer viewer) => viewer.TemplatedParent switch
        {
            TextBoxBase => null, // a text box's own
            FrameworkElement { Name.Length: > 0 } list => list.Name,
            _ => viewer.Name.Length > 0 ? viewer.Name : null,
        };

        private void PutBack(ScrollViewer viewer, ViewMemory memory)
        {
            if (NameOf(viewer) is not { } name) return;
            if (memory.Number(Key("Scroll", name)) is not { } offset)
            {
                // Never scrolled: the list shows what's selected in it.
                viewer.ClearValue(WantedProperty);
                if (viewer.TemplatedParent is ListBox { SelectedItem: { } item } list) list.ScrollIntoView(item);
                else viewer.ScrollToTop();
                return;
            }
            viewer.SetValue(WantedProperty, offset);
            viewer.ScrollToVerticalOffset(offset);
        }

        private void Scrolled(object sender, ScrollChangedEventArgs e)
        {
            if (!_live || e.OriginalSource is not ScrollViewer viewer || NameOf(viewer) is not { } name || !IsMine(viewer) || GetIn(_root) is not { } memory) return;
            // Up while its lines are still coming: that's you, it stays there.
            if (e.VerticalChange < 0 && e.ExtentHeightChange >= 0 && e.ViewportHeightChange <= 0) viewer.ClearValue(WantedProperty);
            if ((double)viewer.GetValue(WantedProperty) is var wanted && !double.IsNaN(wanted))
            {
                if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) { viewer.ScrollToVerticalOffset(wanted); return; } // its lines came: on to where it was
                var there = Math.Abs(e.VerticalOffset - wanted) < 0.5;
                if (there || Math.Abs(e.VerticalOffset - viewer.ScrollableHeight) >= 0.5) viewer.ClearValue(WantedProperty);
                if (there || e.VerticalOffset < wanted && Math.Abs(e.VerticalOffset - viewer.ScrollableHeight) < 0.5) return; // as far as it goes for now
            }
            if (e.VerticalChange != 0) memory.Set(Key("Scroll", name), e.VerticalOffset);
        }

        // --- Dividers

        /// <summary>The box a divider makes wider or narrower: the one next to it that has a width of its own.</summary>
        private static (ColumnDefinition Box, Grid Grid)? BoxOf(GridSplitter divider)
        {
            if (divider.Name.Length == 0 || divider.Parent is not Grid grid) return null;
            var at = Grid.GetColumn(divider);
            foreach (var i in new[] { at - 1, at + 1 })
                if (i >= 0 && i < grid.ColumnDefinitions.Count && grid.ColumnDefinitions[i].Width.IsAbsolute) return (grid.ColumnDefinitions[i], grid);
            return null;
        }

        private void PutBackDividers(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
                if (child is GridSplitter divider) PutBack(divider);
                else if (GetPage(child) == null) PutBackDividers(child);
        }

        private void PutBack(GridSplitter divider)
        {
            if (BoxOf(divider) is not var (box, grid)) return;
            if (!_ownWidths.TryGetValue(divider.Name, out var own)) _ownWidths[divider.Name] = own = box.Width.Value;
            var width = GetIn(_root)?.Number(Key("Size", divider.Name)) ?? own;
            // A smaller window than when it was dragged: the divider stays on screen (what's kept doesn't change).
            var others = grid.ColumnDefinitions.Where(c => c != box).Sum(c => c.Width.IsAbsolute ? c.Width.Value : Math.Max(150, c.MinWidth));
            if (grid.ActualWidth > 0) width = Math.Min(width, grid.ActualWidth - others);
            width = Math.Max(width, box.MinWidth);
            if (box.Width.Value != width) box.Width = new GridLength(width);
        }

        private void Dragged(object source)
        {
            if (!_live || source is not GridSplitter divider || !IsMine(divider) || BoxOf(divider) is not var (box, _)) return;
            // The divider moves its box in this same event, maybe after this.
            _root.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => { if (_live) GetIn(_root)?.Set(Key("Size", divider.Name), box.Width.Value); });
        }

        // --- Several selected lines (the one clicked last is the page's own to keep)

        private void PutBack(ListBox list, ViewMemory memory)
        {
            if (list.Name.Length == 0 || list.SelectionMode == SelectionMode.Single || memory.List(Key("Selected", list.Name)) is not { Count: > 1 } kept) return;
            var names = kept.ToHashSet(StringComparer.OrdinalIgnoreCase);
            IsSelecting = true;
            try
            {
                foreach (var item in list.Items.OfType<IRemembered>().Where(i => names.Contains(i.RememberAs)).ToList())
                    if (!list.SelectedItems.Contains(item)) list.SelectedItems.Add(item);
            }
            finally { IsSelecting = false; }
        }

        private void Selected(object sender, SelectionChangedEventArgs e)
        {
            if (!_live || e.OriginalSource is not ListBox { Name.Length: > 0 } list || list.SelectionMode == SelectionMode.Single || !IsMine(list)) return;
            GetIn(_root)?.Set(Key("Selected", list.Name), list.SelectedItems.Count > 1 ? list.SelectedItems.OfType<IRemembered>().Select(i => i.RememberAs).ToList() : []);
        }

        // --- What's on the page

        /// <summary>On this page itself: not in a page inside it, nor in a dropdown over it.</summary>
        private bool IsMine(DependencyObject part)
        {
            for (DependencyObject? d = part; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : null)
                if (GetPage(d) != null) return d == _root;
            return false;
        }

        /// <summary>The page's lists, scrollbars and dividers. The lines in a list have none.</summary>
        private static IEnumerable<DependencyObject> Parts(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ItemsPresenter || GetPage(child) != null) continue;
                if (child is ListBox or ScrollViewer or GridSplitter) yield return child;
                foreach (var inside in Parts(child)) yield return inside;
            }
        }
    }
}
