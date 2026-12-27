using BypassTray.App.GraphView;
using BypassTray.Application.Graph;
using Xunit;
using Rect = System.Windows.Rect;

namespace BypassTray.Unit;

/// <summary>
/// P2-11: раскладка графа без наложений — позиции пересчитываются из текущей модели
/// (не зависят от порядка появления вершин), колонки помещаются в ширину viewport.
/// </summary>
public class Stage8GraphLayoutTests
{
    private static GraphVertex Vertex(string id, int level) =>
        new(id, VertexKind.Unknown, "Заголовок " + id, "Подпись", "src", false, Level: level);

    private static GraphModel Model(params GraphVertex[] vertices) =>
        new(vertices, [], [], [], "inst", DateTimeOffset.UtcNow);

    /// <summary>Прямоугольник вершины в координатах viewport (позиция × масштаб).</summary>
    private static Rect ViewportRect(GraphLayoutResult layout, GraphVertex vertex)
    {
        var p = layout.Positions[vertex.Id];
        var s = layout.Scale;
        return new Rect(p.X * s, p.Y * s, layout.ColumnWidth * s, GraphLayoutMetrics.Default.VertexHeight * s);
    }

    [Fact]
    public void SameLevel_DifferentArrivalOrder_SamePositions_NoOverlap()
    {
        // Вершины одного уровня пришли в разном порядке: позиции совпадают, прямоугольники не пересекаются.
        var a = GraphLayout.Compute(Model(Vertex("v1", 1), Vertex("v2", 1), Vertex("v3", 1)), 800, 400);
        var b = GraphLayout.Compute(Model(Vertex("v3", 1), Vertex("v1", 1), Vertex("v2", 1)), 800, 400);
        Assert.Equal(a.Positions, b.Positions);

        var model = Model(Vertex("v1", 1), Vertex("v2", 1), Vertex("v3", 1));
        var rects = model.Vertices.Select(v => ViewportRect(a, v)).ToList();
        for (var i = 0; i < rects.Count; i++)
            for (var j = i + 1; j < rects.Count; j++)
                Assert.False(rects[i].IntersectsWith(rects[j]), $"прямоугольники {i} и {j} пересекаются");
    }

    [Theory]
    [InlineData(289)]
    [InlineData(400)]
    [InlineData(700)]
    public void FiveLevels_AllRectsInsideViewport(double width)
    {
        const double height = 300;
        var model = Model(Enumerable.Range(0, 5).Select(i => Vertex("v" + i, i)).ToArray());
        var layout = GraphLayout.Compute(model, width, height);

        foreach (var vertex in model.Vertices)
        {
            var rect = ViewportRect(layout, vertex);
            Assert.True(rect.Left >= 0 && rect.Top >= 0, $"{vertex.Id}: выход за левую/верхнюю границу");
            Assert.True(rect.Right <= width + 1e-6, $"{vertex.Id}: правая граница {rect.Right:F1} > {width:F1}");
            Assert.True(rect.Bottom <= height + 1e-6, $"{vertex.Id}: нижняя граница {rect.Bottom:F1} > {height:F1}");
        }

        // Колонки не налезают друг на друга: x следующего уровня ≥ x предыдущего + ширина колонки.
        var xs = model.Vertices.OrderBy(v => v.Level).Select(v => layout.Positions[v.Id].X).ToList();
        for (var i = 1; i < xs.Count; i++)
            Assert.True(xs[i] >= xs[i - 1] + layout.ColumnWidth - 1e-6, $"колонки {i - 1} и {i} налезают");
    }

    [Fact]
    public void SingleVertex_CenteredInItsLevel()
    {
        var m = GraphLayoutMetrics.Default;
        var layout = GraphLayout.Compute(Model(Vertex("v", 2)), 800, 400);
        var p = layout.Positions["v"];
        var columnWidth = GraphLayout.ColumnWidth(800, m);
        Assert.Equal(m.Padding + 2 * (columnWidth + m.ColumnGap), p.X, 6);
        // Центр вершины — центр полосы уровня [Padding, height - Padding].
        Assert.Equal(400 / 2, p.Y + m.VertexHeight / 2, 6);
    }

    [Fact]
    public void NarrowWidth_ScaleAllowsColumnsToFit()
    {
        // Узкая плитка дашборда: масштаб опускается ниже MinScale, правая граница внутри viewport.
        var model = Model(Enumerable.Range(0, 5).Select(i => Vertex("v" + i, i)).ToArray());
        var layout = GraphLayout.Compute(model, 289, 300);
        Assert.True(layout.Scale < GraphLayoutMetrics.Default.MinScale);
        Assert.True(layout.NaturalSize.Width * layout.Scale <= 289 + 1e-6);
    }

    [Fact]
    public void DashboardView_GraphAndTraffic_HiddenWhenEmptyText()
    {
        // Чистой точки видимости нет (триггер XAML): проверка, что условие DashboardGraphEmptyText
        // присутствует в стилях GraphCanvas и TrafficChart (глазами: Collapsed по умолчанию,
        // Visible только при Graph+Paths/Traffic и пустом тексте).
        var source = File.ReadAllText(FindRepoFile(@"src\App\Views\DashboardView.xaml"));
        var graph = Between(source, "<gv:GraphCanvas ", "</gv:GraphCanvas>");
        Assert.Contains("DashboardGraphEmptyText", graph);
        var traffic = Between(source, "<gv:TrafficChart ", "</gv:TrafficChart>");
        Assert.Contains("DashboardGraphEmptyText", traffic);
    }

    private static string Between(string source, string open, string close)
    {
        var start = source.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, $"в DashboardView.xaml нет «{open}»");
        var end = source.IndexOf(close, start, StringComparison.Ordinal);
        Assert.True(end >= 0, $"в DashboardView.xaml нет «{close}» после «{open}»");
        return source[start..end];
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BypassTray.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, relative);
        Assert.True(File.Exists(path), $"нет файла {path}");
        return path;
    }
}