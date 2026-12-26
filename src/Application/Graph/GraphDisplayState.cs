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

    /// <summary>Сеанс работает, активных соединений пока нет.</summary>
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

    public static string EmptyText(GraphDisplayState state, bool isStale, DateTimeOffset? lastSuccessAt) => state switch
    {
        GraphDisplayState.Paused =>
            "Отображение приостановлено. Подписка на события работает; при возврате — свежий снимок.",
        GraphDisplayState.Unavailable =>
            "Данные недоступны: нет связи с ядром." + StaleSuffix(isStale, lastSuccessAt),
        GraphDisplayState.StartSessionFirst =>
            "Сначала запустите сеанс — граф покажет соединения, которые передаёт ядро."
            + StaleSuffix(isStale, lastSuccessAt),
        GraphDisplayState.NoConnections =>
            "Активных соединений пока нет." + StaleSuffix(isStale, lastSuccessAt),
        _ => string.Empty,
    };

    /// <summary>
    /// Метка устаревшего последнего успешного снимка (при ошибке/потере связи).
    /// Только когда снимок действительно был: «устарел» без единого успешного опроса — ложь.
    /// </summary>
    private static string StaleSuffix(bool isStale, DateTimeOffset? lastSuccessAt) =>
        isStale && lastSuccessAt is not null
            ? " Последний успешный снимок устарел (" + lastSuccessAt.Value.ToLocalTime().ToString("HH:mm:ss") + ")."
            : string.Empty;
}