using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BypassTray.Application.Graph;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace BypassTray.App.GraphView;

/// <summary>
/// Временной график трафика через DrawingVisual. Скорость — разность накопительных
/// счётчиков (rx_bytes/tx_bytes) за монотонный интервал; значения помечены «вычислено».
/// Пока данных нет — «нет данных» с подсказкой следующего действия (демо-данные не рисуются).
/// </summary>
public sealed class TrafficChart : FrameworkElement
{
    public TrafficChart()
    {
        // При первом layout ActualWidth может быть NaN — перерисовка по факту изменения размера.
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<TrafficPoint>), typeof(TrafficChart),
        new PropertyMetadata(null, OnPointsChanged));

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((TrafficChart)d).InvalidateVisual();

    public IReadOnlyList<TrafficPoint>? Points
    {
        get => (IReadOnlyList<TrafficPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var points = Points;
        // При первом layout размеры могут быть 0/NaN: фиксированный запас.
        var width = double.IsFinite(ActualWidth) ? Math.Max(ActualWidth, 300) : 300;
        var height = double.IsFinite(ActualHeight) ? Math.Max(ActualHeight, 200) : 200;
        var dpi = VisualTreeHelper.GetDpi(this);

        // Рамка и подписи осей.
        var frame = new Pen(new SolidColorBrush(GraphTheme.Color("Graph.Border", Color.FromRgb(0xBD, 0xBD, 0xBD))), 1);
        frame.Freeze();
        drawingContext.DrawRectangle(null, frame, new Rect(36, 8, width - 48, height - 40));

        if (points is null || points.Count == 0)
        {
            var y = 24.0;
            foreach (var text in new[] { EmptyStateText.Line1, EmptyStateText.Line2 })
                foreach (var (line, size) in EmptyStateText.Layout(text, width - 64, dpi.PixelsPerDip))
                {
                    drawingContext.DrawText(EmptyStateText.Formatted(line, size, dpi.PixelsPerDip), new Point(36 + 8, y));
                    y += size + 6;
                }
            return;
        }

        var maxRate = Math.Max(1.0, points.Max(p => Math.Max(p.RxRate, p.TxRate)));
        var plot = new Rect(36, 8, width - 48, height - 40);

        // Линии rx/tx (вычисленные значения).
        DrawSeries(drawingContext, points, p => p.RxRate, maxRate, plot, Color.FromRgb(0x15, 0x65, 0xC0), 2);
        DrawSeries(drawingContext, points, p => p.TxRate, maxRate, plot, Color.FromRgb(0xEF, 0x6C, 0x00), 2);

        var axisColor = GraphTheme.Color("Graph.Text.Secondary", Color.FromRgb(0x61, 0x61, 0x61));
        DrawText(drawingContext, $"макс: {FormatRate(maxRate)} Б/с", plot.Right - 130, plot.Top + 2,
            axisColor, dpi.PixelsPerDip, 126);
        DrawText(drawingContext, "0", 20, plot.Bottom - 8, axisColor, dpi.PixelsPerDip, 24);
        DrawText(drawingContext, "rx — синий, tx — оранжевый (вычислено из счётчиков)", 40, plot.Bottom + 4,
            axisColor, dpi.PixelsPerDip, width - 60);
    }

    private static void DrawSeries(
        DrawingContext drawingContext, IReadOnlyList<TrafficPoint> points,
        Func<TrafficPoint, double> selector, double maxRate, Rect plot, Color color, double thickness)
    {
        if (points.Count < 2)
            return;
        var stream = new StreamGeometry();
        using (var ctx = stream.Open())
        {
            for (var i = 0; i < points.Count; i++)
            {
                var x = plot.Left + plot.Width * i / (points.Count - 1);
                var y = plot.Bottom - plot.Height * Math.Min(selector(points[i]) / maxRate, 1.0);
                if (i == 0)
                    ctx.BeginFigure(new Point(x, y), false, false);
                else
                    ctx.LineTo(new Point(x, y), true, false);
            }
        }
        stream.Freeze();
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        drawingContext.DrawGeometry(null, pen, stream);
    }

    private static string FormatRate(double rate) =>
        rate >= 1_000_000 ? rate / 1_000_000 + " МиБ/с"
        : rate >= 1000 ? (rate / 1000).ToString("0.#") + " КиБ/с"
        : rate.ToString("0.#") + " Б/с";

    private static void DrawText(DrawingContext drawingContext, string text, double x, double y,
        Color color, double pixelsPerDip, double maxWidth)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            11,
            new SolidColorBrush(color),
            pixelsPerDip)
        {
            MaxTextWidth = Math.Max(maxWidth, 10),
            MaxLineCount = 2,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        drawingContext.DrawText(formatted, new Point(x, y));
    }

    // График растягивается по холсту; при бесконечной доступной ширине (внутри прокрутки) — запас 600.
    protected override Size MeasureOverride(Size availableSize) =>
        double.IsFinite(availableSize.Width)
            ? availableSize
            : new Size(600, double.IsFinite(availableSize.Height) ? availableSize.Height : 400);
}