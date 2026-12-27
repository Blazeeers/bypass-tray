using BypassTray.Application.Graph;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace BypassTray.App.GraphView;

/// <summary>Метрики раскладки графа: значения по умолчанию — прежние константы GraphCanvas.</summary>
public sealed record GraphLayoutMetrics(
    int Columns = 5,
    int Levels = 5,
    double VertexHeight = 62,
    double ColumnGap = 26,
    double RowGap = 14,
    double Padding = 10,
    double MinColumnWidth = 140,
    double MaxColumnWidth = 190,
    double MinScale = 0.85)
{
    public static GraphLayoutMetrics Default { get; } = new();
}

/// <summary>Результат раскладки: позиции вершин, ширина колонки, масштаб, естественный размер.</summary>
public sealed record GraphLayoutResult(
    IReadOnlyDictionary<string, Point> Positions,
    double ColumnWidth,
    double Scale,
    Size NaturalSize);

/// <summary>
/// Раскладка графа (P2-11): чистая функция без DrawingContext — позиции зависят только от
/// текущей модели, а не от порядка появления вершин. Вершины одного уровня упорядочены
/// по Id и распределяются по высоте без пересечения прямоугольников; при узкой ширине
/// масштаб опускается ниже MinScale настолько, чтобы правая граница последней колонки
/// была внутри viewport (вершины не обрезаются).
/// </summary>
public static class GraphLayout
{
    public static GraphLayoutResult Compute(GraphModel model, double viewportWidth, double viewportHeight) =>
        Compute(model, viewportWidth, viewportHeight, GraphLayoutMetrics.Default);

    public static GraphLayoutResult Compute(GraphModel model, double viewportWidth, double viewportHeight, GraphLayoutMetrics m)
    {
        var width = double.IsFinite(viewportWidth) ? viewportWidth : 800;
        var height = double.IsFinite(viewportHeight) ? viewportHeight : 400;
        var columnWidth = ColumnWidth(width, m);
        var naturalWidth = m.Padding * 2 + m.Columns * columnWidth + (m.Columns - 1) * m.ColumnGap;
        var naturalHeight = Math.Max(Math.Max(height, 240), m.Levels * (m.VertexHeight + m.RowGap) + m.Padding * 2);
        var natural = new Size(naturalWidth, naturalHeight);

        var fit = Math.Min(1.0, Math.Min(width / naturalWidth, height / naturalHeight));
        // P2-11: при нехватке ширины масштаб опускается ниже MinScale — колонки внутри viewport.
        var scale = Math.Min(Math.Max(fit, m.MinScale), width / naturalWidth);

        var positions = new Dictionary<string, Point>();
        var usable = Math.Max(height - m.Padding * 2 - m.VertexHeight, 0);
        foreach (var level in Enumerable.Range(0, m.Levels))
        {
            // Порядок по Id — позиции не зависят от того, в каком порядке вершины пришли в модель.
            var peers = model.Vertices
                .Where(v => Math.Clamp(v.Level, 0, m.Levels - 1) == level)
                .OrderBy(v => v.Id, StringComparer.Ordinal)
                .ToList();
            for (var i = 0; i < peers.Count; i++)
            {
                // Равномерно по высоте; если высоты не хватает на всех — стопкой без наложения.
                var y = usable / peers.Count >= m.VertexHeight
                    ? m.Padding + usable * (i + 0.5) / peers.Count
                    : m.Padding + m.VertexHeight * i;
                var x = m.Padding + level * (columnWidth + m.ColumnGap);
                positions[peers[i].Id] = new Point(x, y);
            }
        }
        return new GraphLayoutResult(positions, columnWidth, scale, natural);
    }

    /// <summary>Ширина колонки: сжимается по ширине до MinColumnWidth, не выше MaxColumnWidth.</summary>
    public static double ColumnWidth(double viewportWidth, GraphLayoutMetrics m)
    {
        var fit = (viewportWidth - m.Padding * 2 - (m.Columns - 1) * m.ColumnGap) / m.Columns;
        return Math.Clamp(fit, m.MinColumnWidth, m.MaxColumnWidth);
    }
}