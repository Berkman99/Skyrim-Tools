#if DEBUG
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Editing;

/// <summary>One of NAM's texts to edit, in its colors; the parts NAM fills in are small blocks. Every change shows in NAM at once.</summary>
internal sealed partial class TextEditor : RichTextBox
{
    private const string CopyFormat = "NAM text";

    // What was changed, for Ctrl+Z: kept while NAM is open, so it works after closing the box too.
    private sealed class Past
    {
        public readonly List<(string Text, int Caret)> Steps = [];
        public int At;
        public DateTime Typed;
    }

    private static readonly Dictionary<string, Past> Pasts = new(StringComparer.Ordinal);

    public string Key { get; }
    private string _text;
    private bool _building;

    public TextEditor(string key)
    {
        Key = key;
        _text = NamText.Raw(key);
        if (!Pasts.TryGetValue(key, out var past) || past.Steps[past.At].Text != _text) Pasts[key] = past = new Past { Steps = { (_text, 0) } };
        IsUndoEnabled = false; // its own cannot bring back the blocks
        AcceptsReturn = true;
        AllowDrop = false;
        AutoWordSelection = false; // letters can be selected, not only whole words
        IsInactiveSelectionHighlightEnabled = true; // the words stay marked while you pick a color
        SpellCheck.SetIsEnabled(this, false);
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        MaxHeight = 220;
        Padding = new Thickness(3, 5, 3, 5);
        Background = Look("SurfaceBrush");
        Foreground = Base;
        CaretBrush = Look("TextBrush");
        SelectionBrush = Look("AccentBrush");
        BorderBrush = Look("BorderBrush");
        Show(_text);
        TextChanged += (_, _) => { if (!_building) Changed(typing: true); };
        CommandManager.AddPreviewExecutedHandler(this, Command);
        CommandManager.AddPreviewCanExecuteHandler(this, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Paste || e.Command == ApplicationCommands.Undo || e.Command == ApplicationCommands.Redo) e.CanExecute = e.Handled = true;
        });
    }

    private static Brush Look(string name) => Application.Current?.TryFindResource(name) as Brush ?? Brushes.Gray;

    // Words without a color of their own; white that was picked is one shade off, so the two can be told apart.
    private static readonly SolidColorBrush Base = Solid(Color.FromRgb(0xE4, 0xEC, 0xEC));
    private static readonly Dictionary<string, Color> Named = new()
    {
        ["white"] = Color.FromRgb(0xE4, 0xEC, 0xED), ["gray"] = Color.FromRgb(0x9A, 0xB2, 0xB4), ["amber"] = Color.FromRgb(0xE8, 0xA3, 0x3D),
        ["teal"] = Color.FromRgb(0x14, 0xC9, 0xA8), ["red"] = Color.FromRgb(0xFF, 0x5A, 0x5A), ["yellow"] = Color.FromRgb(0xF0, 0xB2, 0x32), ["green"] = Color.FromRgb(0x4C, 0xC3, 0x8A),
    };

    /// <summary>NAM's own colors.</summary>
    public static IEnumerable<string> Names => Named.Keys;

    public static Color ColorOf(string color) => Named.TryGetValue(color, out var named) ? named : (Color)ColorConverter.ConvertFromString(color);

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string? NameOf(Brush? brush)
    {
        if (brush is not SolidColorBrush { Color: var c } || c == Base.Color) return null;
        return Named.FirstOrDefault(n => n.Value == c).Key ?? $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    [GeneratedRegex(@"\{([^{}\n]+)\}|\n")]
    private static partial Regex Special();

    private void Show(string text)
    {
        var parts = NamText.Parts(Key);
        var line = new Paragraph { Margin = new Thickness(0) };
        foreach (var piece in ColorText.Pieces(text))
        {
            var brush = piece.Color == null ? Base : Solid(ColorOf(piece.Color));
            var at = 0;
            void Add(int end)
            {
                if (end > at) line.Inlines.Add(new Run(piece.Text[at..end]) { Foreground = brush });
            }
            foreach (Match m in Special().Matches(piece.Text))
            {
                if (m.Value != "\n" && !parts.Contains(m.Groups[1].Value)) continue; // just words in braces
                Add(m.Index);
                at = m.Index + m.Length;
                line.Inlines.Add(m.Value == "\n" ? new LineBreak() : Block(m.Groups[1].Value, brush));
            }
            Add(piece.Text.Length);
        }
        _building = true;
        try { Document = new FlowDocument(line) { PagePadding = new Thickness(0), Foreground = Base, FontFamily = FontFamily, FontSize = FontSize }; }
        finally { _building = false; }
    }

    private static InlineUIContainer Block(string name, Brush brush) => new(new Border
    {
        Background = Look("TagBrush"), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(1, 0, 1, -3),
        Child = new TextBlock { Text = name, Foreground = brush, FontSize = 12 },
    }) { Tag = name, Foreground = brush };

    /// <summary>The text between two places, with its tags; a sign, a new line and a block each count as one.</summary>
    private static (string Text, int Count) Read(TextPointer from, TextPointer to)
    {
        var text = new StringBuilder();
        string? open = null;
        int count = 0, newLines = 0;
        void Add(string words, string? color)
        {
            if (color != open && open != null) text.Append("</").Append(open).Append('>');
            text.Append('\n', newLines); // a color ends before the new line, not after it
            newLines = 0;
            if (color != open && color != null) text.Append('<').Append(color).Append('>');
            open = color;
            text.Append(words);
        }
        for (var at = from; at != null && at.CompareTo(to) < 0; at = at.GetNextContextPosition(LogicalDirection.Forward))
        {
            switch (at.GetPointerContext(LogicalDirection.Forward))
            {
                case TextPointerContext.Text:
                    var run = at.GetTextInRun(LogicalDirection.Forward);
                    if (at.GetPositionAtOffset(run.Length) is { } end && end.CompareTo(to) > 0) run = run[..at.GetOffsetToPosition(to)];
                    Add(run, NameOf((at.Parent as TextElement)?.Foreground));
                    count += run.Length;
                    break;
                case TextPointerContext.ElementStart when at.GetAdjacentElement(LogicalDirection.Forward) is LineBreak:
                    newLines++;
                    count++;
                    break;
                case TextPointerContext.ElementStart when at.GetAdjacentElement(LogicalDirection.Forward) is Paragraph { PreviousBlock: not null }:
                    newLines++;
                    count++;
                    break;
                case TextPointerContext.EmbeddedElement when at.Parent is InlineUIContainer { Tag: string name } block:
                    Add("{" + name + "}", NameOf(block.Foreground));
                    count++;
                    break;
            }
        }
        Add("", null);
        return (text.ToString(), count);
    }

    private TextPointer Place(int count)
    {
        for (var at = Document.ContentStart; at != null; at = at.GetNextContextPosition(LogicalDirection.Forward))
            switch (at.GetPointerContext(LogicalDirection.Forward))
            {
                case TextPointerContext.Text:
                    var length = at.GetTextRunLength(LogicalDirection.Forward);
                    if (count <= length) return at.GetPositionAtOffset(count) ?? at;
                    count -= length;
                    break;
                case TextPointerContext.ElementStart when at.GetAdjacentElement(LogicalDirection.Forward) is LineBreak:
                case TextPointerContext.EmbeddedElement:
                    if (count == 0) return at.GetInsertionPosition(LogicalDirection.Backward);
                    count--;
                    break;
            }
        return Document.ContentEnd;
    }

    private void Changed(bool typing)
    {
        var text = Read(Document.ContentStart, Document.ContentEnd).Text;
        if (text == _text) return;
        _text = text;
        var past = Pasts[Key];
        past.Steps.RemoveRange(past.At + 1, past.Steps.Count - past.At - 1);
        var step = (text, Read(Document.ContentStart, CaretPosition).Count);
        // What's typed without a pause is one step.
        if (typing && past.At > 0 && DateTime.UtcNow - past.Typed < TimeSpan.FromMilliseconds(700)) past.Steps[past.At] = step;
        else
        {
            past.Steps.Add(step);
            past.At++;
        }
        past.Typed = typing ? DateTime.UtcNow : default;
        NamText.Edit(Key, text);
    }

    private void Step(int by)
    {
        var past = Pasts[Key];
        if (past.At + by < 0 || past.At + by >= past.Steps.Count) return;
        past.At += by;
        past.Typed = default;
        (_text, var caret) = past.Steps[past.At];
        Show(_text);
        CaretPosition = Place(caret);
        NamText.Edit(Key, _text);
    }

    /// <summary>Puts text (with its tags) in place of what's selected.</summary>
    public void Insert(string text, bool select = false)
    {
        var (before, start) = Read(Document.ContentStart, Selection.Start);
        var (after, left) = Read(Selection.End, Document.ContentEnd);
        Show(before + text + after);
        var all = Read(Document.ContentStart, Document.ContentEnd).Count;
        if (select) Selection.Select(Place(start), Place(all - left));
        else CaretPosition = Place(all - left);
        Changed(typing: false);
    }

    /// <summary>Colors what's selected, or the whole text when nothing is (null: no color).</summary>
    public void Paint(string? color)
    {
        var all = Selection.IsEmpty;
        var caret = Read(Document.ContentStart, CaretPosition).Count;
        if (all) SelectAll();
        var words = ColorText.Plain(Read(Selection.Start, Selection.End).Text);
        if (words.Length > 0) Insert(color == null ? words : $"<{color}>{words}</{color}>", select: true);
        if (all) CaretPosition = Place(caret);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (e.Key == System.Windows.Input.Key.Enter) { Insert("\n"); e.Handled = true; }
        else if (control && (e.Key is System.Windows.Input.Key.Z or System.Windows.Input.Key.Y))
        {
            Step(e.Key == System.Windows.Input.Key.Y || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : -1);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void Command(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command == ApplicationCommands.Undo) Step(-1);
        else if (e.Command == ApplicationCommands.Redo) Step(1);
        else if (e.Command == ApplicationCommands.Copy || e.Command == ApplicationCommands.Cut)
        {
            if (!Selection.IsEmpty)
            {
                var text = Read(Selection.Start, Selection.End).Text;
                try
                {
                    var data = new DataObject(CopyFormat, text);
                    data.SetText(ColorText.Plain(text));
                    Clipboard.SetDataObject(data, copy: true);
                    if (e.Command == ApplicationCommands.Cut) Insert("");
                }
                catch (System.Runtime.InteropServices.ExternalException failure) { Core.Logging.NamLog.Failed(failure); } // another program is using the clipboard
            }
        }
        else if (e.Command == ApplicationCommands.Paste)
        {
            try
            {
                var data = Clipboard.GetDataObject();
                var text = data?.GetData(CopyFormat) as string ?? data?.GetData(DataFormats.UnicodeText) as string;
                if (!string.IsNullOrEmpty(text)) Insert(text.Replace("\r\n", "\n").Replace('\r', '\n'));
            }
            catch (System.Runtime.InteropServices.ExternalException failure) { Core.Logging.NamLog.Failed(failure); }
        }
        else if (e.Command is RoutedCommand { OwnerType: var owner, Name: var name } && owner == typeof(EditingCommands)
                 && (name.StartsWith("Toggle") && name != "ToggleInsert" || name.StartsWith("Align") || name.Contains("Font") || name.Contains("Indentation") || name.StartsWith("Enter")))
        { } // bold, lists and the like: NAM's texts don't have them
        else return;
        e.Handled = true;
    }
}
#endif
