using System.Windows;
using System.Windows.Controls;

namespace NpcAppearanceManager.App.Views;

/// <summary>
/// The place of a mugshot on a card: as high as the card leaves it wide, whatever its border takes. Mugshots are square, so
/// all of it shows. (One height for all cards cut a strip off the side: a card's border is inside its width.)
/// </summary>
public sealed class MugshotFrame : Grid
{
    protected override Size MeasureOverride(Size available)
    {
        var square = new Size(available.Width, available.Width);
        base.MeasureOverride(square);
        return square;
    }
}

/// <summary>
/// Puts the "FF" tag over the tag FaceFinder draws into some of its mugshots, which is always in the same place: the bottom
/// right corner. It grows and shrinks with the mugshot as that one does, but stays big enough to read and click.
/// </summary>
public sealed class FaceFinderCorner : Decorator
{
    // Parts of the mugshot's size, measured on FaceFinder's mugshots (500 and 750 pixels): a bit more than its tag takes.
    private const double Wide = 0.139, High = 0.0913, Edge = 0.0152, SmallestWidth = 26;

    public static Rect PlaceIn(double mugshot)
    {
        var scale = Math.Max(1, SmallestWidth / (mugshot * Wide));
        var (width, height, edge) = (mugshot * Wide * scale, mugshot * High * scale, mugshot * Edge);
        return new Rect(mugshot - edge - width, mugshot - edge - height, width, height);
    }

    protected override Size MeasureOverride(Size available)
    {
        if (double.IsFinite(available.Width)) Child?.Measure(PlaceIn(available.Width).Size);
        return new Size();
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (size.Width > 0) Child?.Arrange(PlaceIn(size.Width));
        return size;
    }
}
