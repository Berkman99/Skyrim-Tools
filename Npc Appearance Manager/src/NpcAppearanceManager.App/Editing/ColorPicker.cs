#if DEBUG
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Editing;

/// <summary>NAM's own colors, any other color, a box for its code, and "No color". The text being edited stays the one you type in.</summary>
internal sealed class ColorPicker : StackPanel
{
    /// <summary>A color was picked (null: no color).</summary>
    public event Action<string?>? Picked;

    private const double Wide = 262, High = 110;
    private double _hue = 168, _strength = 0.9, _light = 0.79;
    private readonly GradientStop _full = new(Colors.Teal, 1);
    private readonly Ellipse _dot = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly Border _hueMark = new() { Width = 5, Height = 18, BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5), IsHitTestVisible = false };
    private readonly TextBox _code = new() { Width = 84, MaxLength = 7 };
    private bool _showing;

    public ColorPicker()
    {
        Width = Wide;
        HorizontalAlignment = HorizontalAlignment.Left;
        var own = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var name in TextEditor.Names)
        {
            var color = TextEditor.ColorOf(name);
            var box = new Border
            {
                Width = 24, Height = 24, Margin = new Thickness(0, 0, 8, 0), CornerRadius = new CornerRadius(4), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(color), BorderBrush = Look("BorderBrush"), BorderThickness = new Thickness(1),
            };
            box.MouseLeftButtonDown += (_, e) => { Show(color); Picked?.Invoke(name); e.Handled = true; };
            own.Children.Add(box);
        }
        Children.Add(own);

        var square = new Canvas { Width = Wide, Height = High, ClipToBounds = true, Cursor = Cursors.Cross };
        square.Children.Add(new Rectangle { Width = Wide, Height = High, Fill = new LinearGradientBrush([new GradientStop(Colors.White, 0), _full], new Point(0, 0), new Point(1, 0)) });
        square.Children.Add(new Rectangle { Width = Wide, Height = High, Fill = new LinearGradientBrush(Colors.Transparent, Colors.Black, 90) });
        square.Children.Add(_dot);
        Drag(square, p => { _strength = p.X / Wide; _light = 1 - p.Y / High; });
        Children.Add(square);

        var hues = new Canvas { Width = Wide, Height = 14, Margin = new Thickness(0, 8, 0, 10), Cursor = Cursors.Hand };
        hues.Children.Add(new Rectangle
        {
            Width = Wide, Height = 14,
            Fill = new LinearGradientBrush([.. Enumerable.Range(0, 7).Select(i => new GradientStop(FromHue(i * 60 % 360, 1, 1), i / 6.0))], new Point(0, 0), new Point(1, 0)),
        });
        Canvas.SetTop(_hueMark, -2);
        hues.Children.Add(_hueMark);
        Drag(hues, p => _hue = Math.Min(359.9, p.X / Wide * 360));
        Children.Add(hues);

        var last = new DockPanel();
        var none = new Button { Margin = new Thickness(0), Focusable = false };
        LiveText.Set(this, "none", () => none.Content = NamText.Get("Edit texts / No color"));
        none.Click += (_, _) => Picked?.Invoke(null);
        DockPanel.SetDock(none, Dock.Right);
        last.Children.Add(none);
        _code.HorizontalAlignment = HorizontalAlignment.Left;
        _code.TextChanged += (_, _) =>
        {
            var code = _code.Text.Trim().TrimStart('#');
            if (_showing || code.Length != 6 || !code.All(char.IsAsciiHexDigit)) return;
            Show(TextEditor.ColorOf("#" + code), writeCode: false);
            Picked?.Invoke("#" + code.ToUpperInvariant());
        };
        last.Children.Add(_code);
        Children.Add(last);
        Show(TextEditor.ColorOf("teal"));
    }

    private static Brush Look(string name) => Application.Current?.TryFindResource(name) as Brush ?? Brushes.Gray;

    private void Drag(Canvas area, Action<Point> use)
    {
        void To(Point p)
        {
            use(new Point(Math.Clamp(p.X, 0, area.Width), Math.Clamp(p.Y, 0, area.Height)));
            var color = FromHue(_hue, _strength, _light);
            Mark(color, writeCode: true);
            Picked?.Invoke($"#{color.R:X2}{color.G:X2}{color.B:X2}");
        }
        area.MouseLeftButtonDown += (_, e) => { area.CaptureMouse(); To(e.GetPosition(area)); e.Handled = true; };
        area.MouseMove += (_, e) => { if (area.IsMouseCaptured) To(e.GetPosition(area)); };
        area.MouseLeftButtonUp += (_, _) => area.ReleaseMouseCapture();
    }

    private void Show(Color color, bool writeCode = true)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0, max = Math.Max(r, Math.Max(g, b)), range = max - Math.Min(r, Math.Min(g, b));
        if (range > 0) _hue = ((max == r ? (g - b) / range : max == g ? (b - r) / range + 2 : (r - g) / range + 4) * 60 + 360) % 360;
        _strength = max == 0 ? 0 : range / max;
        _light = max;
        Mark(color, writeCode);
    }

    private void Mark(Color color, bool writeCode)
    {
        _full.Color = FromHue(_hue, 1, 1);
        Canvas.SetLeft(_dot, _strength * Wide - 6);
        Canvas.SetTop(_dot, (1 - _light) * High - 6);
        Canvas.SetLeft(_hueMark, _hue / 360 * Wide - 2.5);
        if (!writeCode) return;
        _showing = true;
        try { _code.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}"; }
        finally { _showing = false; }
    }

    private static Color FromHue(double hue, double strength, double light)
    {
        byte Part(double n)
        {
            var k = (n + hue / 60) % 6;
            return (byte)Math.Round(255 * light * (1 - strength * Math.Max(0, Math.Min(1, Math.Min(k, 4 - k)))));
        }
        return Color.FromRgb(Part(5), Part(3), Part(1));
    }
}
#endif
