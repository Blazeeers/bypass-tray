using System.Windows;
using BypassTray.App.GraphView;
using BypassTray.Application.Graph;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 15d: регресс busy-loop после подключения. Причина — DesiredSize.Width канваса
/// (естественная ширина × clamp 0.85) превышала ширину viewport дашборда, и ScrollViewer
/// без прокрутки зацикливал measure/arrange/render (~100 кадров/с, ~1.5 ядра CPU).
/// Гарантия: DesiredSize не шире доступной области — переполнения нет, цикл не запускается.
/// </summary>
public class Stage15dTests
{
    [Fact]
    public void MeasureOverride_DesiredWidth_NotWiderThanViewport()
    {
        RunOnSta(() =>
        {
            var canvas = new GraphCanvas();
            var vertices = Enumerable.Range(0, 5)
                .Select(i => new GraphVertex($"v{i}", VertexKind.Unknown, "Заголовок", "Подпись", "src", false))
                .ToList();
            canvas.Model = new GraphModel(vertices, [], [], [], "inst", DateTimeOffset.UtcNow);

            // Узкий viewport дашборда (2 колонки). Без cap DesiredSize.Width ≈ 824 × 0.85 ≈ 700 > 289.
            var desired = canvas.MeasureForTest(new Size(289, 300));
            Assert.True(desired.Width <= 289, $"DesiredSize.Width={desired.Width:F1} шире viewport 289");

            // Широкий viewport: масштаб «вписать» ≤ 1, переполнения тоже нет.
            var wide = canvas.MeasureForTest(new Size(1200, 300));
            Assert.True(wide.Width <= 1200, $"DesiredSize.Width={wide.Width:F1} шире viewport 1200");
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); } catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));
        if (error is not null)
            Assert.Fail("STA-поток: " + error);
        Assert.False(thread.IsAlive);
    }
}