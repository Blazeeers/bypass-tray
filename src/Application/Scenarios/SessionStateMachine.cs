namespace BypassTray.Application.Scenarios;

/// <summary>Состояния сеанса ядра (contracts/behavior/session.json).</summary>
public enum SessionState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Degraded,
    Recovery,
}

/// <summary>Действия над сеансом.</summary>
public enum SessionAction
{
    Start,
    Stop,
    Restart,
    DisableAll,
}

/// <summary>Реакция ядра на пару state×action.</summary>
public enum SessionTransitionKind
{
    /// <summary>Действие разрешено; ExpectedOutcomes — исходы.</summary>
    Allowed,

    /// <summary>Ядро ответит BUSY (запуск/остановка уже идёт).</summary>
    Busy,

    /// <summary>Ядро ответит OUTCOME_UNKNOWN (остановка уже идёт).</summary>
    UnknownOutcome,
}

/// <summary>Строка таблицы переходов.</summary>
public sealed record SessionTransition(
    SessionState State,
    SessionAction Action,
    SessionTransitionKind Kind,
    string Reason,
    IReadOnlyList<string> ExpectedOutcomes,
    bool MayReturnUnknownOutcome)
{
    public string ActionName => Action switch
    {
        SessionAction.Start => "connection.start",
        SessionAction.Stop => "connection.stop",
        SessionAction.Restart => "connection.restart",
        _ => "panic.disable_all",
    };
}

/// <summary>
/// Таблица переходов сеанса как данные: 24 пары state×action из
/// contracts/behavior/session.json ядра (466daef). panic.disable_all доступен
/// в любом состоянии; без operation_id ядро ответит INVALID_PARAMS (проверка вызова).
/// </summary>
public static class SessionStateMachine
{
    public static IReadOnlyList<SessionTransition> Table { get; } = Build();

    public static SessionTransition Get(SessionState state, SessionAction action) =>
        Table.First(t => t.State == state && t.Action == action);

    public static SessionTransition? TryGet(string? stateName, SessionAction action) =>
        TryParseState(stateName, out var state) ? Get(state, action) : null;

    /// <summary>Действия, доступные в состоянии (Allowed), с причиной для Busy/UnknownOutcome.</summary>
    public static IReadOnlyList<SessionTransition> TransitionsFor(SessionState state) =>
        [.. Table.Where(t => t.State == state)];

    public static bool TryParseState(string? name, out SessionState state)
    {
        state = name switch
        {
            "stopped" => SessionState.Stopped,
            "starting" => SessionState.Starting,
            "running" => SessionState.Running,
            "stopping" => SessionState.Stopping,
            "degraded" => SessionState.Degraded,
            "recovery" => SessionState.Recovery,
            _ => SessionState.Stopped,
        };
        return name is "stopped" or "starting" or "running" or "stopping" or "degraded" or "recovery";
    }

    private static SessionTransition Allowed(SessionState s, SessionAction a, params string[] outcomes) =>
        new(s, a, SessionTransitionKind.Allowed, string.Empty, outcomes, false);

    private static SessionTransition Busy(SessionState s, SessionAction a, string reason) =>
        new(s, a, SessionTransitionKind.Busy, reason, [], false);

    private static IReadOnlyList<SessionTransition> Build() =>
    [
        // stopped
        Allowed(SessionState.Stopped, SessionAction.Start, "running", "degraded"),
        Allowed(SessionState.Stopped, SessionAction.Stop, "stopped", "already"),
        Allowed(SessionState.Stopped, SessionAction.Restart, "running", "degraded"),
        Allowed(SessionState.Stopped, SessionAction.DisableAll, "completed"),
        // starting: start/restart — BUSY (запуск уже идёт); stop — stopped|degraded|OUTCOME_UNKNOWN
        Busy(SessionState.Starting, SessionAction.Start, "Запуск уже идёт (состояние starting)."),
        new SessionTransition(SessionState.Starting, SessionAction.Stop, SessionTransitionKind.Allowed,
            string.Empty, ["stopped", "degraded"], true),
        Busy(SessionState.Starting, SessionAction.Restart, "Запуск уже идёт (состояние starting)."),
        Allowed(SessionState.Starting, SessionAction.DisableAll, "completed"),
        // running
        Allowed(SessionState.Running, SessionAction.Start, "running", "already"),
        Allowed(SessionState.Running, SessionAction.Stop, "stopped", "degraded"),
        Allowed(SessionState.Running, SessionAction.Restart, "running", "degraded"),
        Allowed(SessionState.Running, SessionAction.DisableAll, "completed"),
        // stopping: start/restart — BUSY; stop — OUTCOME_UNKNOWN (остановка уже идёт)
        Busy(SessionState.Stopping, SessionAction.Start, "Остановка уже идёт (состояние stopping)."),
        new SessionTransition(SessionState.Stopping, SessionAction.Stop, SessionTransitionKind.UnknownOutcome,
            "Остановка уже выполняется; повторный stop вернёт OUTCOME_UNKNOWN.", [], false),
        Busy(SessionState.Stopping, SessionAction.Restart, "Остановка уже идёт (состояние stopping)."),
        Allowed(SessionState.Stopping, SessionAction.DisableAll, "completed"),
        // degraded
        Allowed(SessionState.Degraded, SessionAction.Start, "running", "degraded"),
        Allowed(SessionState.Degraded, SessionAction.Stop, "stopped", "degraded"),
        Allowed(SessionState.Degraded, SessionAction.Restart, "running", "degraded"),
        Allowed(SessionState.Degraded, SessionAction.DisableAll, "completed"),
        // recovery
        Allowed(SessionState.Recovery, SessionAction.Start, "running", "degraded"),
        Allowed(SessionState.Recovery, SessionAction.Stop, "stopped", "degraded"),
        Allowed(SessionState.Recovery, SessionAction.Restart, "running", "degraded"),
        Allowed(SessionState.Recovery, SessionAction.DisableAll, "completed"),
    ];
}