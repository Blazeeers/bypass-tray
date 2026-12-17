using System.Windows;

namespace Obhody.Desktop;

/// <summary>Переключение темы: тёмная и светлая палитры с одинаковыми ключами.</summary>
public static class ThemeService
{
    private const string DarkTheme = "Themes/Colors.xaml";
    private const string LightTheme = "Themes/Light.xaml";
    private static bool _isLight;

    public static void Apply(bool light)
    {
        if (light == _isLight || System.Windows.Application.Current is not { } app)
        {
            return;
        }

        _isLight = light;
        var merged = app.Resources.MergedDictionaries;
        var palette = merged.FirstOrDefault(d => d.Source is not null &&
            (d.Source.OriginalString == DarkTheme || d.Source.OriginalString == LightTheme));
        if (palette is null)
        {
            return;
        }

        var index = merged.IndexOf(palette);
        var uri = new Uri(light ? LightTheme : DarkTheme, UriKind.Relative);
        merged[index] = new ResourceDictionary { Source = uri };
    }
}