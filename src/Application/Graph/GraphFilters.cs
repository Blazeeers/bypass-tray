namespace BypassTray.Application.Graph;

/// <summary>
/// Фильтры графа. Применяются К МОДЕЛИ (GraphFilter.Apply), а не к отрисовке «на глаз».
/// Фильтр «приложение» (процесс) не показывается как рабочий: ядро не отдаёт имя процесса
/// (connections.list маскирует target, путь программ не отдаётся) — Process не включается.
/// </summary>
public sealed record GraphFilter(
    string? Protocol = null,      // tcp/udp
    string? Path = null,          // direct/vpn/proxy/block
    string? Service = null,       // сервис routing_catalog (ядро не привязывает потоки к сервисам)
    int? TimeWindowMinutes = null, // последние N минут (по age_ms потока)
    bool ErrorsOnly = false)
{
    public static GraphFilter None { get; } = new();

    /// <summary>Есть ли активные фильтры (отличие от «всё»).</summary>
    public bool IsActive =>
        Protocol is not null || Path is not null || Service is not null
        || TimeWindowMinutes is not null || ErrorsOnly;
}

public static class GraphFilterApply
{
    /// <summary>
    /// Применить фильтр к модели: отбрасываются вершины потоков и путей, не прошедшие фильтр;
    /// структурные вершины (захват, решение, zapret2, «неизвестно») сохраняются,
    /// рёбра с отброшенными концами — тоже.
    /// </summary>
    public static GraphModel Apply(GraphModel model, GraphFilter filter, DateTimeOffset now)
    {
        if (!filter.IsActive)
            return model;

        var keep = new HashSet<string>();
        foreach (var vertex in model.Vertices)
        {
            if (IsStructural(vertex.Kind))
            {
                keep.Add(vertex.Id);
                continue;
            }

            if (filter.Protocol is not null && !string.Equals(vertex.Protocol, filter.Protocol, StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter.Path is not null && !string.Equals(vertex.Path, filter.Path, StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter.Service is not null && !string.Equals(vertex.Service, filter.Service, StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter.TimeWindowMinutes is { } minutes && vertex.AgeMs is { } age &&
                age > TimeSpan.FromMinutes(minutes).TotalMilliseconds)
                continue;
            if (filter.ErrorsOnly && !vertex.HasError)
                continue;
            keep.Add(vertex.Id);
        }

        var vertices = model.Vertices.Where(v => keep.Contains(v.Id)).ToList();
        var edges = model.Edges.Where(e => keep.Contains(e.From) && keep.Contains(e.To)).ToList();
        return model with { Vertices = vertices, Edges = edges };
    }

    private static bool IsStructural(VertexKind kind) =>
        kind is VertexKind.Capture or VertexKind.CoreDecision or VertexKind.Zapret or VertexKind.Unknown;
}