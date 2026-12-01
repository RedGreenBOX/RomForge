using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace RomForge.App;

internal static class UiResources
{
    private static object? Find(string key)
    {
        try { return Application.Current.Resources.TryGetValue(key, out var value) ? value : null; }
        catch (Exception error) { StartupDiagnostics.Write("Optional resource " + key + ": " + error.Message); return null; }
    }

    internal static void ApplyStyle(Control target, string key)
    {
        if (Find(key) is Style style) target.Style = style;
    }

    internal static void ApplyBrush(DependencyObject target, string property, string key)
    {
        if (Find(key) is not Brush brush) return;
        switch (target, property)
        {
            case (Panel panel, "Background"): panel.Background = brush; break;
            case (Border border, "Background"): border.Background = brush; break;
            case (Border border, "BorderBrush"): border.BorderBrush = brush; break;
            case (TextBlock text, "Foreground"): text.Foreground = brush; break;
            case (Shape shape, "Fill"): shape.Fill = brush; break;
        }
    }
}
