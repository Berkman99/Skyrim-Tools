#if DEBUG
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using NpcAppearanceManager.App.ViewModels;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Editing;

/// <summary>Which of NAM's texts something on screen shows.</summary>
internal static class TextFinder
{
    /// <summary>What was found: where it is, the texts it shows, then its hover texts.</summary>
    public sealed record Found(FrameworkElement Element, IReadOnlyList<string> Keys);

    /// <summary>The visible thing at this point of a window (or an open menu), and the texts it or what it's in shows.</summary>
    public static Found? At(Visual root, Point point)
    {
        DependencyObject? hit = null;
        VisualTreeHelper.HitTest(root,
            d => d is UIElement { IsVisible: false } ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
            r => { hit = r.VisualHit; return HitTestResultBehavior.Stop; }, new PointHitTestParameters(point));
        return hit == null ? null : Of(hit);
    }

    public static Found? Of(DependencyObject hit)
    {
        FrameworkElement? element = null;
        List<string> shown = [], hover = [];
        for (DependencyObject? d = hit; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is not FrameworkElement f) continue;
            if (f is Window or UserControl) break;
            if (shown.Count == 0 && (shown = ShownBy(f)).Count > 0) element = f;
            if (hover.Count == 0 && (hover = KeysOf(f, FrameworkElement.ToolTipProperty)).Count > 0) element ??= f;
            if (hover.Count > 0 || shown.Count > 0 && (f is ButtonBase or MenuItem or TextBox or ListBoxItem)) break;
        }
        return element == null ? null : new(element, [.. shown.Concat(hover).Distinct()]);
    }

    private static List<string> ShownBy(FrameworkElement f)
    {
        switch (f)
        {
            case Words w:
                if (w.Raw.Length == 0) return [];
                if (w.TemplatedParent is TickDropdown ticks) return [.. ticks.ShownFrom.SelectMany(s => KeysOf(s.Item1, s.Item2)).Distinct()];
                // A text on a button, tick box, menu or in a list is given to it by what it's in.
                var from = BindingOperations.GetBindingExpression(w, TextBlock.TextProperty);
                if (w.TemplatedParent is FrameworkElement around && (from == null || string.IsNullOrEmpty(from.ParentBinding.Path?.Path) && from.ParentBinding.ConverterParameter == null))
                    return Given(around is ContentPresenter { TemplatedParent: FrameworkElement owner } ? owner : around, w.Raw);
                return KeysOf(w, TextBlock.TextProperty);
            case TextBox box:
                return box.Text.Length == 0 ? KeysOf(box, FrameworkElement.TagProperty) : FilterKeys(box.Text);
            case MenuItem item: return KeysOf(item, HeaderedItemsControl.HeaderProperty);
            case ButtonBase button: return KeysOf(button, ContentControl.ContentProperty);
            default: return [];
        }
    }

    private static List<string> Given(FrameworkElement owner, string raw)
    {
        foreach (var property in new[] { ContentControl.ContentProperty, HeaderedItemsControl.HeaderProperty, FrameworkElement.TagProperty })
            if (owner.GetValue(property) as string == raw) return KeysOf(owner, property);
        return FilterKeys(raw); // a dropdown's choice
    }

    // Kept by NAM as they were put together (progress, status lines): only their words say which text they are.
    private static readonly HashSet<string> Kept =
    [
        "Status", "SetupDescription", "VortexWarning", "Mo2Problem", "BusyMessage", "ProgressText", "SavedMessage", "UpdatingText", "PictureStatus", "PictureStatusHover", "RendererProblem", "PictureProgress",
        "FaceFinderNotice", "FaceFinderStatus", "FaceFinderPicturesStatus", "InUseText", "Summary", "DisplayName",
    ];

    /// <summary>The texts this property of an element shows (none: it's a name, or empty).</summary>
    private static List<string> KeysOf(FrameworkElement f, DependencyProperty property)
    {
        var shown = f is Words w && property == TextBlock.TextProperty ? w.Raw : f.GetValue(property) as string;
        if (string.IsNullOrEmpty(shown)) return [];
        var binding = BindingOperations.GetBindingExpression(f, property);
        if (binding?.ParentBinding.ConverterParameter is T.Reader reader) return In(shown, () => reader.Read());
        if (binding?.ResolvedSource is { } source && binding.ResolvedSourcePropertyName is { Length: > 0 } name)
        {
            var keys = In(shown, () => source.GetType().GetProperty(name)?.GetValue(source));
            if (keys.Count == 0 && LiveText.Shown(source, name) is { } show) keys = In(shown, show);
            if (keys.Count == 0 && Kept.Contains(name)) keys = [.. shown.Split('\n').Prepend(shown).Select(l => NamText.Like(l).FirstOrDefault()).OfType<string>().Distinct()];
            return keys;
        }
        if (binding != null) return [];
        if (FilterKeys(shown) is { Count: > 0 } filter) return filter;
        // Set by a small window's own code.
        return Window.GetWindow(f) is { } window ? In(shown, () => { foreach (var set in LiveText.AllOf(window)) set(); }) : [];
    }

    private static List<string> In(string shown, Action read) =>
        [.. NamText.Trace(read).Where(u => u.Shown.Trim().Length > 0 && shown.Contains(u.Shown.Trim())).Select(u => u.Key).Distinct()];

    private static List<string> FilterKeys(string choice) =>
        [.. NamText.Trace(() => NpcChooserViewModel.FilterWords.Read()).Where(u => u.Shown == choice || ColorText.Plain(u.Shown) == choice).Select(u => u.Key).Take(1)];
}
#endif
