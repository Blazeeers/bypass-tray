using System.Globalization;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;

namespace BypassTray.App.GraphView;

/// <summary>
/// Текст пустого состояния графа: перенос по словам в пределах ширины холста;
/// если одно слово не помещается — шрифт уменьшается. Текст не обрезается многоточием:
/// пустое состояние должно читаться целиком.
/// </summary>
internal static class EmptyStateText
{
    public const string Line1 = "Нет активных потоков…";
    public const string Line2 = "Данные появятся после подключения…";

    public static IReadOnlyList<(string Text, double Size)> Layout(string text, double maxWidth, double pixelsPerDip)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var size = 12.0;
        var longest = 0.0;
        foreach (var word in words)
            longest = Math.Max(longest, Measure(word, size, pixelsPerDip));
        if (longest > 0 && longest > maxWidth)
            size = Math.Clamp(12 * maxWidth / longest, 6, 12);

        var lines = new List<string>();
        var current = string.Empty;
        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (current.Length == 0 || Measure(candidate, size, pixelsPerDip) <= maxWidth)
                current = candidate;
            else
            {
                lines.Add(current);
                current = word;
            }
        }
        if (current.Length > 0)
            lines.Add(current);
        return lines.Select(line => (line, size)).ToList();
    }

    public static FormattedText Formatted(string text, double size, double pixelsPerDip) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size,
            new SolidColorBrush(GraphTheme.Color("Graph.Text.Secondary", Color.FromRgb(0x61, 0x61, 0x61))), pixelsPerDip);

    private static double Measure(string text, double size, double pixelsPerDip) =>
        new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, Brushes.Black, pixelsPerDip).Width;
}