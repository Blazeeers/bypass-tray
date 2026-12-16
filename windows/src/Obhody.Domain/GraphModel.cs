namespace Obhody.Domain;

/// <summary>Тип узла графа маршрутов.</summary>
public enum GraphNodeKind
{
    /// <summary>Компьютер (локальная машина).</summary>
    Computer,

    /// <summary>Способ подключения (прокси, VPN, zapret…).</summary>
    Method,

    /// <summary>Сервис.</summary>
    Service,

    /// <summary>Строка с неизвестным маршрутом.</summary>
    UnknownRoute,
}

/// <summary>Узел графа. Идентификатор стабилен и не зависит от отображаемого имени.</summary>
public sealed record GraphNode(string Id, GraphNodeKind Kind, string Label, PathStatus Status, string? Detail);

/// <summary>Ребро графа. Линия служит индикацией, по клику на линию действие не запускается.</summary>
public sealed record GraphEdge(string FromId, string ToId, PathStatus Status, string? Caption);

/// <summary>
/// Полная модель графа из одного снимка: колонки «компьютер → способы → сервисы».
/// Порядок закреплён; при смене статуса координаты не перестраиваются.
/// </summary>
public sealed record GraphModel(
    IReadOnlyList<GraphNode> Nodes,
    IReadOnlyList<GraphEdge> Edges,
    string? DeferredCaption)
{
    public static GraphModel Empty { get; } = new([], [], null);
}

/// <summary>Строит граф из снимка ядра. Чистая функция.</summary>
public static class GraphBuilder
{
    private const int MaxFeaturedServices = 6;

    public static GraphModel Build(CoreSnapshot snapshot)
    {
        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();

        nodes.Add(new GraphNode("computer", GraphNodeKind.Computer, "Этот компьютер",
            StatusOf(snapshot), null));

        if (snapshot.Nodes.Count == 0)
        {
            return new GraphModel(nodes, edges, null);
        }

        var featured = snapshot.Nodes.Take(MaxFeaturedServices).ToList();
        var overflow = snapshot.Nodes.Count - featured.Count;

        foreach (var node in featured)
        {
            var status = PathStatusFor(snapshot, node.Id);
            nodes.Add(new GraphNode(node.Id, GraphNodeKind.Method, node.Name, status, null));
            edges.Add(new GraphEdge("computer", node.Id, status, null));
        }

        var serviceStatus = StatusOf(snapshot);
        nodes.Add(new GraphNode("services", GraphNodeKind.Service,
            overflow > 0 ? $"Сервисы + ещё {overflow}" : "Сервисы", serviceStatus, null));
        foreach (var node in featured)
        {
            edges.Add(new GraphEdge(node.Id, "services", serviceStatus, null));
        }

        string? deferredCaption = null;
        if (snapshot.HasPendingNode &&
            snapshot.PendingNode is string pending &&
            snapshot.Nodes.Any(n => n.Id == pending))
        {
            var pendingName = snapshot.Nodes.First(n => n.Id == pending).Name;
            deferredCaption = $"После перезапуска → {pendingName}";
        }

        return new GraphModel(nodes, edges, deferredCaption);
    }

    private static PathStatus StatusOf(CoreSnapshot s) => s.Session switch
    {
        SessionState.Running => PathStatus.Confirmed,
        SessionState.Degraded => PathStatus.Error,
        SessionState.Starting or SessionState.Stopping or SessionState.Recovery => PathStatus.Deferred,
        _ => PathStatus.Unconfirmed,
    };

    private static PathStatus PathStatusFor(CoreSnapshot s, string nodeId)
    {
        if (s.HasPendingNode && s.PendingNode == nodeId)
        {
            return PathStatus.Deferred;
        }

        if (s.AppliedNode == nodeId && s.Session is SessionState.Running)
        {
            return PathStatus.Confirmed;
        }

        return PathStatus.Unconfirmed;
    }
}