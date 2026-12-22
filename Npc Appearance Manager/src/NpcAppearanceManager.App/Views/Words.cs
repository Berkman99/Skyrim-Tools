using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Views;

/// <summary>A text on screen whose words can have colors (<see cref="ColorText"/>). With no text it takes no space.</summary>
public sealed class Words : TextBlock
{
    /// <summary>Its line stays free while it has no text (rows and cards that must keep the same height).</summary>
    public bool KeepsSpace
    {
        get => _keepsSpace;
        set { _keepsSpace = value; CoerceValue(VisibilityProperty); }
    }

    private bool _keepsSpace;

    static Words()
    {
        TextProperty.OverrideMetadata(typeof(Words), new FrameworkPropertyMetadata("", null, (d, text) => ((Words)d).Colored((string?)text ?? "")));
        VisibilityProperty.OverrideMetadata(typeof(Words), new FrameworkPropertyMetadata(Visibility.Visible, null,
            (d, visibility) => d is Words { _keepsSpace: false, _isEmpty: true } ? Visibility.Collapsed : visibility));
    }

    public Words() => CoerceValue(VisibilityProperty);

    private bool _isEmpty = true;

    /// <summary>Its text with the color tags.</summary>
    public string Raw { get; private set; } = "";

    private string Colored(string text)
    {
        Raw = text;
        var plain = text;
        TextEffectCollection? effects = null;
        if (text.Contains('<'))
        {
            var pieces = ColorText.Pieces(text);
            plain = string.Concat(pieces.Select(p => p.Text));
            var at = 0;
            foreach (var piece in pieces)
            {
                if (piece.Color != null) (effects ??= []).Add(new TextEffect { PositionStart = at, PositionCount = piece.Text.Length, Foreground = Brush(piece.Color) });
                at += piece.Text.Length;
            }
        }
        if (effects != null) TextEffects = effects;
        else if (_hasColors) ClearValue(TextEffectsProperty);
        _hasColors = effects != null;
        if (_isEmpty != (plain.Length == 0))
        {
            _isEmpty = !_isEmpty;
            CoerceValue(VisibilityProperty);
        }
        return plain;
    }

    private bool _hasColors;

    private static readonly Dictionary<string, Brush> Codes = [];

    private static Brush Brush(string color)
    {
        if (color[0] != '#')
            return Application.Current?.TryFindResource(color switch
            {
                "gray" => "MutedTextBrush", "amber" => "AccentBrush", "teal" => "TealBrush", "red" => "RedToggleBrush",
                "yellow" => "WarningBrush", "green" => "GoodBrush", _ => "TextBrush",
            }) as Brush ?? Brushes.White;
        lock (Codes)
        {
            if (Codes.TryGetValue(color, out var known)) return known;
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return Codes[color] = brush;
        }
    }
}

/// <summary>Windows' own pop-up messages: they can't have colors, so color tags are left out.</summary>
public static class Message
{
    public static MessageBoxResult Show(Window owner, string text, string title, MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None, MessageBoxResult preset = MessageBoxResult.None) =>
        Logged(text, () => MessageBox.Show(owner, ColorText.Plain(text), title, buttons, image, preset));

    public static MessageBoxResult Show(string text, string title, MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None, MessageBoxResult preset = MessageBoxResult.None) =>
        Logged(text, () => MessageBox.Show(ColorText.Plain(text), title, buttons, image, preset));

    // Every message NAM shows is in NAM.log, with your answer.
    private static MessageBoxResult Logged(string text, Func<MessageBoxResult> show)
    {
        Core.Logging.NamLog.Write("NAM shows a message: " + ShownLog.OneLine(text));
        var answer = show();
        Core.Logging.NamLog.Write($"You: answered {answer}");
        return answer;
    }
}
