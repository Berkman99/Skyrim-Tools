using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Views;

/// <summary>
/// A text from "NAM text.nam" in a window: <c>Content="{v:T 'Settings / Exclude height'}"</c>. It changes on screen as
/// soon as the file is saved.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class T : MarkupExtension
{
    public T() { }
    public T(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    /// <summary>A second text, on the line under the first, and a third right after that one (either can be removed).</summary>
    public string? Under { get; set; }
    public string? End { get; set; }

    // A window's title is drawn by Windows: it can't have colors.
    private string Read(bool plain)
    {
        var text = NamText.Get(Key);
        var under = (Under == null ? "" : NamText.Get(Under)) + (End == null ? "" : NamText.Get(End));
        if (under.Trim().Length > 0) text += (text.Length > 0 ? "\n" : "") + under.TrimStart();
        return plain ? ColorText.Plain(text) : text;
    }

    public override object ProvideValue(IServiceProvider services)
    {
        var plain = (services.GetService(typeof(IProvideValueTarget)) as IProvideValueTarget)?.TargetProperty == Window.TitleProperty;
        return new Binding(nameof(TextVersion.Version))
        {
            Source = TextVersion.Instance, Mode = BindingMode.OneWay, Converter = KeyText.Instance, ConverterParameter = new Reader(this, plain),
        }.ProvideValue(services);
    }

    /// <summary>What a binding made by this reads.</summary>
    public sealed record Reader(T Text, bool Plain)
    {
        public string Read() => Text.Read(Plain);
    }

    private sealed class KeyText : IValueConverter
    {
        public static readonly KeyText Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => ((Reader)parameter).Read();
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary>Goes up each time "NAM text.nam" is saved, so every text in NAM's windows is read again.</summary>
public sealed class TextVersion : INotifyPropertyChanged
{
    public static readonly TextVersion Instance = new();

    private TextVersion() =>
        NamText.Changed += () =>
        {
            // Several changes right after each other (typing in a text) are shown together.
            if (Application.Current is { } app && Interlocked.Exchange(ref _waiting, 1) == 0) app.Dispatcher.BeginInvoke(ReadAgain, System.Windows.Threading.DispatcherPriority.Background);
        };

    private int _waiting;

    private void ReadAgain()
    {
        _waiting = 0;
        Version++;
        LiveText.RunAll();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Version)));
        Refreshed?.Invoke();
        foreach (Window window in Application.Current.Windows) ReadBindingsAgain(window);
    }

    /// <summary>Every text on screen that NAM puts together (counts, notes, tooltips) is read again.</summary>
    private static void ReadBindingsAgain(DependencyObject window)
    {
        var seen = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var next = new Stack<DependencyObject>([window]);
        while (next.TryPop(out var element))
        {
            if (!seen.Add(element)) continue;
            var values = element.GetLocalValueEnumerator();
            var bound = new List<BindingExpressionBase>();
            while (values.MoveNext())
                if (BindingOperations.GetBindingExpressionBase(element, values.Current.Property) is { } binding) bound.Add(binding);
            foreach (var binding in bound) binding.UpdateTarget();
            // A tooltip, right-click menu or dropdown list isn't inside its window: it's read from where it's opened.
            if (element is FrameworkElement { ToolTip: DependencyObject tip }) next.Push(tip);
            if (element is FrameworkElement { ContextMenu: { } menu }) next.Push(menu);
            if (element is System.Windows.Controls.Primitives.Popup { Child: { } inside }) next.Push(inside);
            foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>()) next.Push(child);
            if (element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
                for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
                    next.Push(System.Windows.Media.VisualTreeHelper.GetChild(element, i));
        }
    }

    public int Version { get; private set; }

    /// <summary>After the windows' texts were read again: texts NAM put together itself are read again too.</summary>
    public event Action? Refreshed;

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// The texts NAM shows about what it's doing or couldn't do, for NAM.log: each different one once until a setup is read again
/// (a count going up is the same text). Every text NAM keeps goes through <see cref="LiveText.Set"/>, so a new one is in by itself.
/// </summary>
public static class ShownLog
{
    // Only how far it is: NAM.log has these steps with their times.
    private static readonly HashSet<string> Progress = ["ProgressText", "PictureProgress", "UpdatingText"];
    private static readonly HashSet<string> Shown = new(StringComparer.Ordinal);
    private static readonly Dictionary<(Type, string), System.Reflection.PropertyInfo?> Texts = [];

    public static void StartOver()
    {
        lock (Shown) Shown.Clear();
    }

    internal static void Note(object owner, string slot)
    {
        if (Progress.Contains(slot)) return;
        System.Reflection.PropertyInfo? property;
        lock (Shown)
            if (!Texts.TryGetValue((owner.GetType(), slot), out property))
                Texts[(owner.GetType(), slot)] = property = owner.GetType().GetProperty(slot) is { CanRead: true } p && p.PropertyType == typeof(string) ? p : null;
        var text = property != null ? property.GetValue(owner) as string
            : owner is FrameworkElement window && window.FindName(slot) is System.Windows.Controls.TextBlock block ? block.Text : null;
        if (string.IsNullOrWhiteSpace(text)) return;
        var same = string.Concat(slot, "\n", string.Concat(text.Where(c => !char.IsDigit(c) && c is not (',' or '.'))));
        lock (Shown) if (!Shown.Add(same)) return;
        Core.Logging.NamLog.Write($"NAM shows ({slot}): {OneLine(text)}");
    }

    internal static string OneLine(string text) => text.ReplaceLineEndings(" / ");
}

/// <summary>
/// A text NAM keeps (a status line, a window's heading): <see cref="Set"/> shows it now and again, with the new
/// wording, each time "NAM text.nam" is saved.
/// </summary>
public static class LiveText
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Dictionary<string, Action>> Owners = new();
    private static readonly List<Action> Firsts = [];

    /// <summary>Runs <paramref name="first"/> each time the file is saved, before the others (words every page shares).</summary>
    public static void First(Action first)
    {
        lock (Owners) Firsts.Add(first);
    }

    public static void Set(object owner, string slot, Action show)
    {
        show();
        ShownLog.Note(owner, slot);
        lock (Owners) Owners.GetOrCreateValue(owner)[slot] = show;
    }

    /// <summary>Runs <paramref name="again"/> each time the file is saved (not now).</summary>
    public static void OnSave(object owner, string slot, Action again)
    {
        lock (Owners) Owners.GetOrCreateValue(owner)[slot] = again;
    }

    /// <summary>What shows the text in this slot (null: nothing was set).</summary>
    internal static Action? Shown(object owner, string slot)
    {
        lock (Owners) return Owners.TryGetValue(owner, out var slots) ? slots.GetValueOrDefault(slot) : null;
    }

    internal static List<Action> AllOf(object owner)
    {
        lock (Owners) return Owners.TryGetValue(owner, out var slots) ? [.. slots.Values] : [];
    }

    internal static void RunAll()
    {
        List<Action> all;
        lock (Owners) all = [.. Firsts, .. Owners.SelectMany(o => o.Value.Values)];
        foreach (var show in all)
            try { show(); }
            catch (Exception failure) { Core.Logging.NamLog.Failed(failure); }
    }
}
