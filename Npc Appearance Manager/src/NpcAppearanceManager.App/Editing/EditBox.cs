#if DEBUG
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NpcAppearanceManager.App.Views;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Editing;

/// <summary>The small box next to a text you Alt+clicked. A click anywhere else, or Escape, closes it.</summary>
internal sealed class EditBox : Window
{
    private readonly Rect _next;
    private bool _closing;

    /// <param name="next">Where the text is, in pixels.</param>
    public EditBox(IReadOnlyList<string> keys, Rect next)
    {
        _next = next;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.Height;
        Width = 440;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(StyleProperty, typeof(Window));
        var panel = new EditPanel(keys);
        var all = new Button { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Focusable = false };
        LiveText.Set(this, "all", () => all.Content = NamText.Get("Edit texts / All texts"));
        all.Click += (_, _) => AllTextsWindow.Open(keys[0]);
        Content = new Border
        {
            Background = (Brush)FindResource("PanelBrush"), BorderBrush = (Brush)FindResource("AccentBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(12),
            Child = new Grid { Children = { panel, all } },
        };
        Loaded += (_, _) =>
        {
            panel.First?.Focus();
            if (panel.First is { } first) first.CaretPosition = first.Document.ContentEnd;
        };
        SizeChanged += (_, _) => PutNext();
        // Closed once the window you clicked is the one in use: closing during the switch puts another program in front of NAM.
        Deactivated += (_, _) => Dispatcher.BeginInvoke(() => { if (!_closing) Close(); });
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closing += (_, _) =>
        {
            _closing = true;
            if (IsActive) Owner?.Activate(); // back to NAM, not to another program
        };
        Closed += (_, _) => Task.Run(NamText.WriteEdits);
    }

    /// <summary>Under the text, or over it when there's no room under it; always whole on its screen.</summary>
    private void PutNext()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource { CompositionTarget: { } target } source) return;
        var size = target.TransformToDevice.Transform(new Vector(ActualWidth, ActualHeight));
        var screen = ScreenAt(_next);
        var y = _next.Bottom + 8 + size.Y <= screen.Bottom ? _next.Bottom + 8 : _next.Top - 8 - size.Y >= screen.Top ? _next.Top - 8 - size.Y : screen.Bottom - size.Y;
        var x = Math.Max(screen.Left, Math.Min(_next.Left, screen.Right - size.X));
        SetWindowPos(source.Handle, IntPtr.Zero, (int)x, (int)Math.Max(screen.Top, y), 0, 0, 0x0001 | 0x0004 | 0x0010); // same size, order and focus
    }

    private static Rect ScreenAt(Rect at)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromPoint(new Pixel { X = (int)at.X, Y = (int)at.Y }, 2), ref info);
        return new Rect(new Point(info.Left, info.Top), new Point(info.Right, info.Bottom));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Pixel { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size, FullLeft, FullTop, FullRight, FullBottom, Left, Top, Right, Bottom, Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Pixel point, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
#endif
