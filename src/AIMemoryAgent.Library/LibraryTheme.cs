using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AIMemoryAgent.Library;

internal static class LibraryTheme
{
    public static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(29, 42, 53));
    public static readonly Brush Blue = new SolidColorBrush(Color.FromRgb(24, 88, 120));
    public static readonly Brush PaleBlue = new SolidColorBrush(Color.FromRgb(232, 243, 247));
    public static readonly Brush Paper = new SolidColorBrush(Color.FromRgb(248, 247, 242));
    public static readonly Brush Line = new SolidColorBrush(Color.FromRgb(214, 216, 209));
    public static readonly Brush Gold = new SolidColorBrush(Color.FromRgb(213, 159, 62));

    public static Button Button(string text, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(4),
            MinWidth = 76,
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = primary ? Blue : Brushes.White,
            Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Blue : Line,
            BorderThickness = new Thickness(1)
        };
        return button;
    }

    public static TextBlock Heading(string text, double size = 20) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Foreground = Ink,
        Margin = new Thickness(0, 0, 0, 10)
    };

    public static Border Card(UIElement child, Thickness? margin = null) => new()
    {
        Child = child,
        Background = Brushes.White,
        BorderBrush = Line,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(14),
        Margin = margin ?? new Thickness(0, 0, 0, 10)
    };
}