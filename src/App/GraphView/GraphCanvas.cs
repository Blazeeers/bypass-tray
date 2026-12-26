using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BypassTray.Application.Graph;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using FlowDirection = System.Windows.FlowDirection;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace BypassTray.App.GraphView;

/// <summary>Аргумент клика по вершине (маршрутизируется до окна).</summary>
public sealed class GraphVertexClickedEventArgs(string vertexId) : RoutedEventArgs
{
    public string VertexId { get; } = vertexId;
}

/// <summary>Аргумент клика по связи.</summary>
public sealed class GraphEdgeClickedEventArgs(GraphEdge edge) : RoutedEventArgs
{
    public GraphEdge Edge { get; } = edge;
}

/// <summary>
/// Схематический граф потоков (DrawingVisual): вершины — уровни (цель → захват → решение → исходы),
/// подписи «куда идёт трафик» и «через что» с причиной, стиль связи по наблюдаемости.
/// Вершины читаемого размера (150–190 px по ширине, шрифт заголовка 13.5 полужирный, строк 11.5):
/// масштаб «вписать» не опускается ниже 0.85 — при нехватке ширины холст прокручивается
/// (ScrollViewer вокруг канваса), вершины не сжимаются в микроскоп. Позиции вершин сохраняются
/// при обновлении (словарь id→позиция); новые вершины не двигают старые.
/// </summary>
public sealed class GraphCanvas : FrameworkElement
{
    public static readonly RoutedEvent VertexClickedEvent = EventManager.RegisterRoutedEvent(
        "VertexClicked", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(GraphCanvas));

    public static readonly RoutedEvent EdgeClickedEvent = EventManager.RegisterRoutedEvent(
        "EdgeClicked", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(GraphCanvas));

    public event RoutedEventHandler VertexClicked
    {
        add => AddHandler(VertexClickedEvent, value);
        remove => RemoveHandler(VertexClickedEvent, value);
    }

    public event RoutedEventHandler EdgeClicked
    {
        add => AddHandler(EdgeClickedEvent, value);
        remove => RemoveHandler(EdgeClickedEvent, value);
    }

    private const int VertexHeight = 62;
    private const double ColumnGap = 26;
    private const double RowGap = 14;
    private const double EdgeGap = 10;
    private const double Padding = 10;
    private const double MinScale = 0.85;
    private const double MinColumnWidth = 140;
    private const double MaxColumnWidth = 190;

    /// <summary>
    /// Анимации appearances включены (SystemParameters.ClientAreaAnimation). При выключенной
    /// системной настройке анимации не запускаются (этап 2а).
    /// </summary>
    public static bool AnimationsEnabled = true;

    private static readonly Typeface TitleTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface RegularTypeface =
        new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly Dictionary<string, Point> _positions = [];
    private readonly GraphAnimationState _anim;
    private double _scale = 1;
    private bool _renderLoop;

    public GraphCanvas() : this(null)
    {
    }

    /// <summary>Для Unit-тестов: внедрённые часы анимаций (детерминированный тайминг).</summary>
    internal GraphCanvas(Func<DateTime>? clock)
    {
        _anim = new GraphAnimationState(clock);
        // Подписки на CompositionTarget.Rendering НЕТ в покое: рендер-цикл включается
        // только пока есть активные анимации (EnsureRenderLoop) и выключается по завершении.
        Unloaded += (_, _) => StopRenderLoop();
    }

    /// <summary>Для Unit-тестов: состояние анимаций и признак работающего рендер-цикла.</summary>
    internal GraphAnimationState Animations => _anim;
    internal bool IsRenderLoopRunning => _renderLoop;
    internal void EnsureRenderLoopForTest() => EnsureRenderLoop();
    /// <summary>Для Unit-тестов: MeasureOverride без участия раскладки (регресс busy-loop этапа 15d).</summary>
    internal Size MeasureForTest(Size availableSize) => MeasureOverride(availableSize);

    private void EnsureRenderLoop()
    {
        if (_renderLoop)
            return;
        _renderLoop = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopRenderLoop()
    {
        if (!_renderLoop)
            return;
        _renderLoop = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e) => StepAnimations();

    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(GraphModel), typeof(GraphCanvas), new PropertyMetadata(null, OnModelChanged));

    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(GraphCanvas), new PropertyMetadata(null, OnEmptyTextChanged));

    public GraphModel? Model
    {
        get => (GraphModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    public string? EmptyText
    {
        get => (string?)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((GraphCanvas)d).InvalidateVisual();

    private static void OnEmptyTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((GraphCanvas)d).InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : 400;
        // Пустое состояние: ширина 0 — ScrollViewer растягивает канвас на viewport,
        // и текст центрируется по видимой области (не по полной ширине раскладки).
        if (Model is null || Model.Vertices.Count == 0)
            return new Size(0, height);
        // Холст занимает всю доступную высоту; ширина — естественная (при нехватке
        // ScrollViewer вокруг канваса даёт горизонтальную прокрутку вместо микро-масштаба).
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 800;
        var natural = NaturalSize(width, height);
        var scaledWidth = natural.Width * ScaleFor(width, height, natural);
        // DesiredSize не шире viewport: иначе ScrollViewer без прокрутки зацикливает
        // measure/arrange/render (DesiredSize > viewport → перерасчёт по кругу).
        return new Size(Math.Min(scaledWidth, width), height);
    }

    private static Size NaturalSize(double viewportWidth, double viewportHeight)
    {
        var columns = 5;
        var columnWidth = ColumnWidth(viewportWidth, columns);
        var naturalWidth = Padding * 2 + columns * columnWidth + (columns - 1) * ColumnGap;
        var levels = 5;
        var naturalHeight = Math.Max(ViewportMinimumHeight(viewportHeight), levels * (VertexHeight + RowGap) + Padding * 2);
        return new Size(naturalWidth, naturalHeight);
    }

    private static double ViewportMinimumHeight(double viewportHeight) =>
        double.IsFinite(viewportHeight) ? Math.Max(viewportHeight, 240) : 240;

    private static double ColumnWidth(double viewportWidth, int columns)
    {
        // Колонки сжимаются по ширине (до MinColumnWidth), но не уже: текст переносится
        // и обрезается многоточием, а не масштабом.
        var fit = (viewportWidth - Padding * 2 - (columns - 1) * ColumnGap) / columns;
        return Math.Clamp(fit, MinColumnWidth, MaxColumnWidth);
    }

    private double ScaleFor(double viewportWidth, double viewportHeight, Size natural)
    {
        var scale = Math.Min(1.0, Math.Min(viewportWidth / natural.Width, viewportHeight / natural.Height));
        return Math.Max(scale, MinScale);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var model = Model;
        var width = double.IsFinite(ActualWidth) ? ActualWidth : 800;
        var height = double.IsFinite(ActualHeight) ? ActualHeight : 400;
        var dpi = VisualTreeHelper.GetDpi(this);

        if (model is null || model.Vertices.Count == 0)
        {
            DrawEmptyState(drawingContext, width, height, dpi);
            return;
        }

        var columnWidth = ColumnWidth(width, 5);
        var natural = NaturalSize(width, height);
        _scale = ScaleFor(width, height, natural);
        var transform = new ScaleTransform(_scale, _scale);
        drawingContext.PushTransform(transform);

        // Позиции: кэш id→позиция сохраняется между обновлениями; раскладка — по колонкам
        // (уровни), вершины одного уровня равномерно распределены по высоте холста.
        foreach (var vertex in model.Vertices)
        {
            if (!_positions.ContainsKey(vertex.Id))
                _positions[vertex.Id] = AssignPosition(vertex, columnWidth, height);
            if (AnimationsEnabled && _anim.MarkAppeared(vertex.Id))
                EnsureRenderLoop();
        }
        // Вершины, покинувшие модель: забыть (анимация исчезновения не рисуется —
        // DrawVertex обходит только вершины модели; рендер-цикл их не держит).
        foreach (var id in _positions.Keys.Where(id => model.Vertices.All(v => v.Id != id)).ToList())
        {
            _positions.Remove(id);
            _anim.Forget(id);
        }

        var byId = model.Vertices.ToDictionary(v => v.Id);
        foreach (var edge in model.Edges)
            DrawEdge(drawingContext, byId, edge, dpi);

        foreach (var vertex in model.Vertices)
            DrawVertex(drawingContext, vertex, _positions[vertex.Id], columnWidth, dpi);

        drawingContext.Pop();
    }

    /// <summary>Позиция новой вершины: уровень — колонка, вершины уровня — по высоте холста.</summary>
    private Point AssignPosition(GraphVertex vertex, double columnWidth, double height)
    {
        var level = Math.Clamp(vertex.Level, 0, 4);
        var x = Padding + level * (columnWidth + ColumnGap);
        var peers = Model?.Vertices.Where(v => v.Level == level).ToList() ?? [vertex];
        var index = Math.Max(peers.FindIndex(v => v.Id == vertex.Id), 0);
        var sameLevel = Math.Max(peers.Count, 1);
        var usable = Math.Max(height - Padding * 2 - VertexHeight, 0);
        var y = Padding + usable * (index + 0.5) / sameLevel;
        return new Point(x, y);
    }

    private void DrawVertex(DrawingContext dc, GraphVertex vertex, Point position, double columnWidth, DpiScale dpi)
    {
        var alpha = AnimationAlpha(vertex.Id, out var scale);
        var rect = new Rect(position, new Size(columnWidth, VertexHeight));
        var geometry = new RectangleGeometry(rect, 8, 8);

        // Анимация появления: вершина проявляется за 300 мс (прозрачность + лёгкий рост).
        var animating = alpha < 1 || Math.Abs(scale - 1) > 0.001;
        if (animating)
        {
            dc.PushOpacity(alpha);
            dc.PushTransform(new ScaleTransform(scale, scale, rect.X + rect.Width / 2, rect.Y + rect.Height / 2));
        }

        var border = new SolidColorBrush(GraphTheme.Color("Graph.Border", Color.FromRgb(0x61, 0x61, 0x61)));
        border.Freeze();
        var fill = new SolidColorBrush(GraphTheme.Color("Surface.2", Color.FromRgb(0xF5, 0xF5, 0xF5)));
        fill.Freeze();
        var pen = new Pen(border, 1);
        pen.Freeze();
        dc.DrawGeometry(fill, pen, geometry);

        var title = new SolidColorBrush(GraphTheme.Color("Graph.Text.Primary", Color.FromRgb(0x1A, 0x1A, 0x1A)));
        title.Freeze();
        var secondary = new SolidColorBrush(GraphTheme.Color("Graph.Text.Secondary", Color.FromRgb(0x61, 0x61, 0x61)));
        secondary.Freeze();

        // Заголовок вершины: 13.5 полужирный, перенос по словам и обрезка многоточием.
        var titleText = Formatted(vertex.Title, 13.5, TitleTypeface, title, columnWidth - 16, dpi.PixelsPerDip, 2);
        dc.DrawText(titleText, new Point(position.X + 8, position.Y + 6));
        var subtitle = Formatted(vertex.Subtitle, 11.5, RegularTypeface, secondary, columnWidth - 16, dpi.PixelsPerDip, 2);
        dc.DrawText(subtitle, new Point(position.X + 8, position.Y + 6 + titleText.Height + 2));

        if (animating)
        {
            dc.Pop();
            dc.Pop();
        }
    }

    private static FormattedText Formatted(string text, double size, Typeface typeface, System.Windows.Media.Brush brush,
        double maxWidth, double pixelsPerDip, int maxLines) => new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            brush,
            pixelsPerDip)
    {
        MaxTextWidth = Math.Max(maxWidth, 20),
        MaxLineCount = maxLines,
        Trimming = TextTrimming.CharacterEllipsis,
    };

    private void DrawEdge(DrawingContext dc, IReadOnlyDictionary<string, GraphVertex> byId, GraphEdge edge, DpiScale dpi)
    {
        if (!_positions.TryGetValue(edge.From, out var from) || !_positions.TryGetValue(edge.To, out var to))
            return;
        var color = GraphTheme.Color(
            edge.Observed ? "Graph.Edge.Observed" : "Graph.Edge.Thin",
            edge.Observed ? Color.FromRgb(0x1E, 0x88, 0xE5) : Color.FromRgb(0xBD, 0xBD, 0xBD));
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, edge.Observed ? 2 : 1);
        // DashStyle задаём до Freeze: замороженный Pen — только чтение (иначе InvalidOperationException).
        if (!edge.Observed)
            pen.DashStyle = DashStyles.Dash;
        pen.Freeze();

        var columnWidth = ColumnWidth(ActualWidth, 5);
        var start = new Point(from.X + columnWidth, from.Y + VertexHeight / 2);
        var end = new Point(to.X, to.Y + VertexHeight / 2);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.BezierTo(new Point(start.X + 40, start.Y), new Point(end.X - 40, end.Y), end, true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private void DrawEmptyState(DrawingContext dc, double width, double height, DpiScale dpi)
    {
        var brush = new SolidColorBrush(GraphTheme.Color("Graph.Text.Secondary", Color.FromRgb(0x61, 0x61, 0x61)));
        brush.Freeze();
        var text = EmptyText ?? EmptyStateText.Line1;
        var formatted = Formatted(text, 14, RegularTypeface, brush, Math.Max(width - 48, 120), dpi.PixelsPerDip, 3);
        // Пустое состояние — по центру холста читаемым шрифтом (14 px).
        dc.DrawText(formatted, new Point(
            Math.Max((width - formatted.Width) / 2, 12),
            Math.Max((height - formatted.Height) / 2, 12)));
    }

    private double AnimationAlpha(string id, out double scale)
    {
        scale = 1;
        if (!AnimationsEnabled || !_anim.TryGetAppearance(id, out var alpha, out var vertexScale))
            return 1;
        scale = vertexScale;
        return alpha;
    }

    /// <summary>Шаг анимаций: снять завершившиеся; перерисовывать только пока есть активные.</summary>
    internal void StepAnimations(Action? invalidate = null)
    {
        var hadActive = _anim.HasActive;
        _anim.CleanCompleted();
        if (_anim.HasActive)
        {
            (invalidate ?? InvalidateVisual)();
            return;
        }
        // Анимации только что завершились — один финальный кадр полного состояния, затем стоп.
        if (hadActive)
            (invalidate ?? InvalidateVisual)();
        StopRenderLoop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var model = Model;
        if (model is null)
            return;
        var p = e.GetPosition(this);
        // Координаты клика переводятся обратно масштаб.
        var columnWidth = ColumnWidth(ActualWidth, 5);
        var natural = NaturalSize(ActualWidth, ActualHeight);
        _scale = ScaleFor(ActualWidth, ActualHeight, natural);
        var local = new Point(p.X / _scale, p.Y / _scale);
        foreach (var vertex in model.Vertices)
        {
            if (!_positions.TryGetValue(vertex.Id, out var position))
                continue;
            var rect = new Rect(position, new Size(columnWidth, VertexHeight));
            if (rect.Contains(local))
            {
                RaiseEvent(new GraphVertexClickedEventArgs(vertex.Id) { RoutedEvent = VertexClickedEvent });
                return;
            }
        }
        var byId = model.Vertices.ToDictionary(v => v.Id);
        foreach (var edge in model.Edges)
        {
            if (!_positions.TryGetValue(edge.From, out var from) || !_positions.TryGetValue(edge.To, out var to))
                continue;
            var start = new Point(from.X + columnWidth, from.Y + VertexHeight / 2);
            var end = new Point(to.X, to.Y + VertexHeight / 2);
            var mid = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);
            if ((mid - local).Length < 24)
            {
                RaiseEvent(new GraphEdgeClickedEventArgs(edge) { RoutedEvent = EdgeClickedEvent });
                return;
            }
        }
    }

    public void SetVisible(bool visible)
    {
        IsEnabled = visible;
        if (!visible)
            StopRenderLoop();
    }
}