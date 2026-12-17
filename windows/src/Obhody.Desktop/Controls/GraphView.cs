using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Obhody.Domain;
using WpfApplication = System.Windows.Application;

namespace Obhody.Desktop.Controls;

/// <summary>
/// Граф маршрутов: слой линий (DrawingContext, исключён из hit testing)
/// и настоящие кнопки у узлов. Колонки слева направо: компьютер, способы
/// подключения, сервисы. Геометрия пересчитывается только при изменении
/// размера, состава и DPI.
/// </summary>
public sealed class GraphView : Panel
{
    public static readonly DependencyProperty GraphProperty = DependencyProperty.Register(
        nameof(Graph), typeof(GraphModel), typeof(GraphView),
        new PropertyMetadata(GraphModel.Empty, OnGraphChanged));

    public static readonly DependencyProperty SelectedNodeProperty = DependencyProperty.Register(
        nameof(SelectedNodeId), typeof(string), typeof(GraphView),
        new PropertyMetadata(null));

    public GraphView()
    {
        ClipToBounds = true;
        IsHitTestVisible = true;
    }

    public GraphModel Graph
    {
        get => (GraphModel)GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    /// <summary>Идентификатор выбранного узла; подсвечивает зависимые участки.</summary>
    public string? SelectedNodeId
    {
        get => (string?)GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    /// <summary>Выбор узла. Линии действий не несут — только узлы.</summary>
    public event Action<string>? NodeActivated;

    private readonly Dictionary<string, Point> _anchors = new(StringComparer.Ordinal);
    private GraphModel? _builtModel;
    private Size _renderedSize;
    private double _renderedDpi;

    private static void OnGraphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Кнопки узлов добавляются в Measure: одного InvalidateVisual мало —
        // повторный Measure без изменения размера не запрашивается.
        var view = (GraphView)d;
        view.InvalidateMeasure();
        view.InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        RebuildNodesIfNeeded();
        foreach (UIElement child in Children)
        {
            child.Measure(availableSize);
        }

        return new Size(
            double.IsInfinity(availableSize.Width) ? 680 : Math.Min(availableSize.Width, 1180),
            double.IsInfinity(availableSize.Height) ? 420 : Math.Min(availableSize.Height, 560));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutNodes(finalSize);
        foreach (UIElement child in Children)
        {
            var element = (FrameworkElement)child;
            var desired = element.DesiredSize;
            if (_anchors.TryGetValue(element.Tag as string ?? "", out var anchor))
            {
                element.Arrange(new Rect(anchor.X - desired.Width / 2, anchor.Y - desired.Height / 2,
                    desired.Width, desired.Height));
            }
        }

        InvalidateVisual();
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_anchors.Count == 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX * 96;
        var size = new Size(ActualWidth, ActualHeight);
        if (_builtModel == Graph && _renderedSize == size && Math.Abs(_renderedDpi - dpi) < 0.01)
        {
            return;
        }

        _renderedSize = size;
        _renderedDpi = dpi;

        foreach (var edge in Graph.Edges)
        {
            if (!_anchors.TryGetValue(edge.FromId, out var from) || !_anchors.TryGetValue(edge.ToId, out var to))
            {
                continue;
            }

            var isSelected = SelectedNodeId == edge.FromId || SelectedNodeId == edge.ToId;
            dc.DrawGeometry(null, MakePen(edge.Status, isSelected), MakeCurve(from, to));
        }
    }

    private void RebuildNodesIfNeeded()
    {
        if (_builtModel == Graph)
        {
            return;
        }

        _builtModel = Graph;
        Children.Clear();
        _anchors.Clear();
        foreach (var node in Graph.Nodes)
        {
            var button = new Button
            {
                Content = node.Label,
                Tag = node.Id,
                Focusable = true,
            };
            AutomationProperties.SetName(button, node.Label);
            if (TryFindResource("GraphNodeButton") is Style style)
            {
                button.Style = style;
            }

            button.Click += (_, _) => NodeActivated?.Invoke(node.Id);
            Children.Add(button);
        }
    }

    private void LayoutNodes(Size finalSize)
    {
        var columns = Graph.Nodes
            .GroupBy(n => n.Kind)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (kind, nodes) in columns)
        {
            var x = kind switch
            {
                GraphNodeKind.Computer => finalSize.Width * 0.14,
                GraphNodeKind.Method => finalSize.Width * 0.5,
                _ => finalSize.Width * 0.86,
            };
            var spacing = Math.Min(72, finalSize.Height / Math.Max(nodes.Count + 1, 2));
            for (int i = 0; i < nodes.Count; i++)
            {
                var y = finalSize.Height / 2 + (i - (nodes.Count - 1) / 2.0) * spacing;
                _anchors[nodes[i].Id] = new Point(x, y);
            }
        }
    }

    private static StreamGeometry MakeCurve(Point from, Point to)
    {
        // Кубическая кривая с горизонтальными касательными у обоих концов.
        var dx = Math.Max((to.X - from.X) * 0.5, 24);
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(from, false, false);
        ctx.BezierTo(
            new Point(from.X + dx, from.Y),
            new Point(to.X - dx, to.Y),
            to, true, false);
        return geometry;
    }

    private static Pen MakePen(PathStatus status, bool isSelected)
    {
        var brush = status switch
        {
            PathStatus.Confirmed => WpfApplication.Current?.TryFindResource("AccentBrush") as Brush ?? Brushes.SeaGreen,
            PathStatus.Deferred => WpfApplication.Current?.TryFindResource("WarningBrush") as Brush ?? Brushes.Goldenrod,
            PathStatus.Error => WpfApplication.Current?.TryFindResource("ErrorBrush") as Brush ?? Brushes.OrangeRed,
            _ => Brushes.Gray,
        };

        var pen = new Pen(brush, status == PathStatus.Unconfirmed ? 1.0 : 2.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        if (status == PathStatus.Deferred)
        {
            pen.DashStyle = DashStyles.Dash;
        }
        else if (status == PathStatus.Error)
        {
            pen.DashStyle = DashStyles.DashDot;
        }

        if (isSelected)
        {
            pen.Thickness += 1;
        }

        return pen;
    }
}