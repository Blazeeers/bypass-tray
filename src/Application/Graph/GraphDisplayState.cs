namespace BypassTray.Application.Graph;

/// <summary>
/// Состояние отображения графа главной. Случаи различимы явно (этап 3 ТЗ):
/// пауза, нет данных (нет связи), сеанс не запущен, активных соединений нет, данные есть.
/// </summary>
public enum GraphDisplayState
{
    /// <summary>Есть наблюдаемые соединения — граф показывает их.</summary>
    Live,

    /// <summary>Отображение приостановлено (пауза вида).</summary>
    Paused,

    /// <summary>Данные недоступны: нет связи с ядром.</summary>
    Unavailable,

    /// <summary>Сеанс не запущен: «Сначала запустите сеанс».</summary>
    StartSessionFirst,

    /// <summary>Сеанс работает, потоков нет; конкретная причина — в EmptyText
    /// (ошибка connections.list, режим reachability != all_captured или all_captured без потоков).</summary>
    NoConnections,
}

/// <summary>Чистое разрешение состояния и текст пустого состояния (без WPF и без шлюза).</summary>
public static class GraphDisplayStateModel
{
    /// <summary>Подпись под графом: ядро показывает только свои потоки.</summary>
    public const string Caption = "Показаны только соединения, которые передаёт ядро";

    public static GraphDisplayState Resolve(bool isConnected, bool sessionRunning, int flowCount, bool paused)
    {
        if (paused)
            return GraphDisplayState.Paused;
        if (!isConnected)
            return GraphDisplayState.Unavailable;
        if (flowCount > 0)
            return GraphDisplayState.Live;
        return sessionRunning ? GraphDisplayState.NoConnections : GraphDisplayState.StartSessionFirst;
    }

    public static string EmptyText(GraphDisplayState state, bool isStale, DateTimeOffset? lastSuccessAt,
        string? flowsError = null, string? reachabilityMode = null) => state switch
    {
        GraphDisplayState.Paused =>
            "Отображение приостановлено. Подписка на события работает; при возврате — свежий снимок.",
        GraphDisplayState.Unavailable =>
            "Данные недоступны: нет связи с ядром." + StaleSuffix(isStale, lastSuccessAt),
        GraphDisplayState.StartSessionFirst =>
            "Сначала запустите сеанс — граф покажет соединения, которые передаёт ядро."
            + StaleSuffix(isStale, lastSuccessAt),
        GraphDisplayState.NoConnections =>
            NoConnectionsText(isStale, lastSuccessAt, flowsError, reachabilityMode),
        _ => string.Empty,
    };

    /// <summary>
    /// Пустой список connections.list — конкретная причина, а не «соединений нет»:
    /// ошибка метода, режим reachability != all_captured (ограничение ядра: relay
    /// flowproxy монтируется только в all_captured — трафик идёт мимо relay),
    /// all_captured без потоков, либо режим неизвестен (честный запасной текст).
    /// </summary>
    private static string NoConnectionsText(bool isStale, DateTimeOffset? lastSuccessAt,
        string? flowsError, string? reachabilityMode)
    {
        string text;
        if (flowsError is { Length: > 0 } error)
            text = $"connections.list недоступен — причина: {error}.";
        else if (reachabilityMode is null)
            text = "Активных соединений пока нет.";
        else if (string.Equals(reachabilityMode, "all_captured", StringComparison.Ordinal))
            text = "Активных потоков relay сейчас нет.";
        else
            text = "Потоков нет: ядро отдаёт connections.list только в режиме reachability all_captured "
                + $"(сейчас: {reachabilityMode}) — трафик идёт мимо relay ядра. "
                + "Это ограничение ядра (issue #21), граф покажет потоки в режиме all_captured.";
        return text + StaleSuffix(isStale, lastSuccessAt);
    }

    /// <summary>
    /// Метка устаревшего последнего успешного снимка (при ошибке/потере связи).
    /// Только когда снимок действительно был: «устарел» без единого успешного опроса — ложь.
    /// </summary>
    private static string StaleSuffix(bool isStale, DateTimeOffset? lastSuccessAt) =>
        isStale && lastSuccessAt is not null
            ? " Последний успешный снимок устарел (" + lastSuccessAt.Value.ToLocalTime().ToString("HH:mm:ss") + ")."
            : string.Empty;
}