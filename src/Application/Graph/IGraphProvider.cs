namespace BypassTray.Application.Graph;

/// <summary>Разница снимков «до/после» действия (Сравнить до/после).</summary>
public sealed record GraphDiff(
    IReadOnlyList<GraphVertex> AddedVertices,
    IReadOnlyList<GraphVertex> RemovedVertices,
    IReadOnlyList<(GraphVertex Before, GraphVertex After)> ChangedVertices,
    IReadOnlyList<GraphEdge> AddedEdges,
    IReadOnlyList<GraphEdge> RemovedEdges,
    IReadOnlyList<GraphObservation> ChangedObservations)
{
    public static GraphDiff Empty { get; } = new([], [], [], [], [], []);
}

/// <summary>
/// Поставщик графа (этап 5). Опрос только когда граф открыт и окно не свёрнуто
/// (флаги IsGraphVisible/IsWindowVisible ставит UI), период от 2 с,
/// один запрос в полёте. Подписка на события продолжается и при скрытом окне
/// (данные копятся в EventStore); при паузе вида опрос останавливается,
/// при возврате — свежий снимок.
/// </summary>
public interface IGraphProvider
{
    /// <summary>Текущая модель графа (null — ещё не строилась).</summary>
    GraphModel? Current { get; }

    /// <summary>Текущий ряд трафика.</summary>
    IReadOnlyList<TrafficPoint> Traffic { get; }

    event Action<GraphModel>? ModelUpdated;

    /// <summary>Один цикл опроса (без пересечения запросов).</summary>
    Task RefreshAsync(CancellationToken cancellationToken);

    /// <summary>Видимость графа: false — опрос останавливается.</summary>
    void SetVisible(bool visible);

    /// <summary>Пауза вида: остановка визуализации; при возврате — свежий снимок.</summary>
    void SetPaused(bool paused);

    bool IsPaused { get; }

    /// <summary>Снимок «до» для сравнения.</summary>
    GraphModel? CaptureForCompare();

    /// <summary>Снимок «после» и разница.</summary>
    GraphDiff BuildDiff(GraphModel? before);
}