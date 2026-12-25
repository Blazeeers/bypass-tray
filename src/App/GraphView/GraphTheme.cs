using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace BypassTray.App.GraphView;

/// <summary>
/// Цвета графа из темы (DrawingVisual не видит DynamicResource):
/// ключ палитры через Application.Resources, при отсутствии — запасной цвет.
/// </summary>
internal static class GraphTheme
{
    public static Color Color(string key, Color fallback)
    {
        var resources = System.Windows.Application.Current?.Resources;
        if (resources is not null && resources.Contains(key)
            && resources[key] is SolidColorBrush { } brush)
            return brush.Color;
        return fallback;
    }
}