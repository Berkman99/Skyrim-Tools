using System.Text;
using System.Text.RegularExpressions;

namespace NpcAppearanceManager.Core.Text;

/// <summary>
/// Colors in NAM's texts: &lt;teal&gt;words&lt;/teal&gt;, or a color code like &lt;#FF8800&gt;. Tags can sit inside each other;
/// one that isn't closed goes on to the end. A tag with a name NAM doesn't know is shown as it's written.
/// </summary>
public static partial class ColorText
{
    /// <summary>A stretch of the text without its tags, and its color (null: the color of its spot on screen).</summary>
    public readonly record struct Piece(string Text, string? Color);

    [GeneratedRegex(@"<(?:/\s*(?:white|gray|amber|teal|red|yellow|green|#[0-9a-f]{6}|#[0-9a-f]{3})?|(white|gray|amber|teal|red|yellow|green|#[0-9a-f]{6}|#[0-9a-f]{3}))\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    /// <summary>The text without its color tags.</summary>
    public static string Plain(string text) => text.Contains('<') ? Tag().Replace(text, "") : text;

    public static List<Piece> Pieces(string text)
    {
        var pieces = new List<Piece>();
        var colors = new Stack<string>();
        var at = 0;
        void Add(int end)
        {
            if (end <= at) return;
            var color = colors.Count > 0 ? colors.Peek() : null;
            var piece = text[at..end];
            if (pieces.Count > 0 && pieces[^1].Color == color) pieces[^1] = new(pieces[^1].Text + piece, color);
            else pieces.Add(new(piece, color));
        }
        foreach (Match tag in Tag().Matches(text))
        {
            Add(tag.Index);
            at = tag.Index + tag.Length;
            if (tag.Groups[1].Success) colors.Push(tag.Groups[1].Value.ToLowerInvariant());
            else colors.TryPop(out _);
        }
        Add(text.Length);
        return pieces;
    }

    /// <summary>
    /// The text for a spot on screen that has a color of its own: words in that color need no tag there, and words without
    /// a tag are white.
    /// </summary>
    public static string ForSpot(string text, string? spotColor)
    {
        if (text.Length == 0) return text;
        if (string.IsNullOrWhiteSpace(Plain(text))) return ""; // only tags left: the text was removed
        if (spotColor == null) return text;
        var shown = new StringBuilder(text.Length + 16);
        foreach (var piece in Pieces(text))
        {
            var color = piece.Color ?? "white";
            if (color == spotColor || string.IsNullOrWhiteSpace(piece.Text)) shown.Append(piece.Text);
            else shown.Append('<').Append(color).Append('>').Append(piece.Text).Append("</").Append(color).Append('>');
        }
        return shown.ToString();
    }
}
