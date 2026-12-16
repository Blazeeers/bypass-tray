namespace Obhody.Domain;

/// <summary>Состояние сеанса соединения по контракту ядра v1 (docs/api.md).</summary>
public enum SessionState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Degraded,
    Recovery,
}

/// <summary>Источник факта о состоянии сеанса (observation из state.get).</summary>
public enum SessionObservation
{
    Unknown,
    SupervisorWorker,
    Pending,
    WorkerUnavailable,
    ClientStop,
    Panic,
    StartupReconcile,
    State,
}

/// <summary>Статус узла в графе: линия-индикация, не действие.</summary>
public enum PathStatus
{
    /// <summary>Сплошная линия с галочкой — подтверждённое применение.</summary>
    Confirmed,

    /// <summary>Пунктир с часами — запланированное изменение (отложенный выбор).</summary>
    Deferred,

    /// <summary>Обрыв со знаком предупреждения — ошибка.</summary>
    Error,

    /// <summary>Тонкая серая линия с вопросом — нет подтверждения.</summary>
    Unconfirmed,
}

/// <summary>Связь клиента с ядром. Отдельна от состояния сеанса.</summary>
public enum LinkState
{
    /// <summary>Канал установлен, снимок актуален.</summary>
    Connected,

    /// <summary>Соединение потеряно; последний снимок — на время <see cref="SnapshotLink.LastSeenAt"/>.</summary>
    Disconnected,

    /// <summary>Соединение ещё не установлено.</summary>
    Connecting,
}