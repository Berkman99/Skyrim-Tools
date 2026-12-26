using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace NpcAppearanceManager.App.Views;

/// <summary>
/// Cards of one size, side by side and then on the next line (like a WrapPanel), of which only the ones on screen are
/// drawn: a mod with thousands of NPCs opens at once. It scrolls with the page it's in.
/// </summary>
public sealed class CardPanel : VirtualizingPanel
{
    private ScrollViewer? _viewer;
    private Size _card;
    private int _columns = 1, _first, _last = -1;

    public CardPanel()
    {
        Loaded += (_, _) => FindViewer();
        Unloaded += (_, _) =>
        {
            if (_viewer != null) _viewer.ScrollChanged -= Scrolled;
            _viewer = null;
        };
    }

    private void FindViewer()
    {
        if (_viewer != null) return;
        for (DependencyObject? d = this; d != null && _viewer == null; d = VisualTreeHelper.GetParent(d)) _viewer = d as ScrollViewer;
        if (_viewer == null) return;
        _viewer.ScrollChanged += Scrolled;
        InvalidateMeasure();
    }

    private int Count => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;

    private void Scrolled(object sender, ScrollChangedEventArgs e)
    {
        if (IsVisible && OnScreen() != (_first, _last)) InvalidateMeasure();
    }

    /// <summary>The cards on the lines on screen, with one line more above and below.</summary>
    private (int First, int Last) OnScreen()
    {
        if (Count == 0 || _card.Height <= 0) return (0, -1);
        var top = _viewer != null && IsAncestorOf(_viewer, this) ? -TransformToAncestor(_viewer).Transform(default).Y : 0;
        var height = _viewer?.ViewportHeight is > 0 and var h ? h : SystemParameters.PrimaryScreenHeight;
        var from = Math.Max(0, (int)Math.Floor(top / _card.Height) - 1);
        var to = (int)Math.Floor((top + height) / _card.Height) + 1;
        return to < 0 || from * _columns >= Count ? (0, -1) : (from * _columns, Math.Min(Count, (to + 1) * _columns) - 1);
    }

    private static bool IsAncestorOf(Visual parent, Visual child) => child.IsDescendantOf(parent);

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren; // asked for first: the generator is only there after that
        if (Count == 0) return default;
        FindViewer(); // the first cards drawn are already the ones on screen
        if (_card.Height <= 0) // every card is the size of the first
        {
            Realize(0, 0);
            children[0].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _card = children[0].DesiredSize;
        }
        _columns = double.IsInfinity(available.Width) || _card.Width <= 0 ? Count : Math.Max(1, (int)((available.Width + 0.01) / _card.Width));
        (_first, _last) = OnScreen();
        Realize(_first, _last);
        foreach (UIElement child in children) child.Measure(_card);
        return new Size(Math.Min(_columns, Count) * _card.Width, (Count + _columns - 1) / _columns * _card.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var at = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            InternalChildren[i].Arrange(new Rect(new Point(at % _columns * _card.Width, at / _columns * _card.Height), _card));
        }
        return final;
    }

    /// <summary>Makes the cards from <paramref name="first"/> to <paramref name="last"/>, and takes the others away.</summary>
    private void Realize(int first, int last)
    {
        var generator = ItemContainerGenerator;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            if (generator.IndexFromGeneratorPosition(position) is var at && at >= first && at <= last) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
        if (last < first) return;
        var start = generator.GeneratorPositionFromIndex(first);
        var child = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, true))
            for (var i = first; i <= last; i++, child++)
            {
                var card = (UIElement)generator.GenerateNext(out var made);
                if (!made) continue;
                if (child >= InternalChildren.Count) AddInternalChild(card);
                else InsertInternalChild(child, card);
                generator.PrepareItemContainer(card);
            }
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move && args.ItemUICount > 0)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
        InvalidateMeasure();
    }
}
