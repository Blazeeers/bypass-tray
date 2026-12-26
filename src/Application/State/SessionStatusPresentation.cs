using BypassTray.Application.Scenarios;

namespace BypassTray.Application.State;

/// <summary>Текущая операция над сеансом/связью для представления состояния.</summary>
public enum SessionOperationKind
{
    /// <summary>Нет активной операции.</summary>
    Idle,

    /// <summary>Идёт запуск сеанса.</summary>
    Starting,

    /// <summary>Идёт остановка сеанса.</summary>
    Stopping,

    /// <summary>Другая задача (подключение к ядру, сохранение профиля и т.п.).</summary>
    Other,
}

/// <summary>Основное действие UI для текущего состояния сеанса.</summary>
public enum SessionPrimaryAction
{
    /// <summary>Действия нет (повтор заблокирован или прогресс у инициатора).</summary>
    None,

    /// <summary>Открыть настройку (нет конфигурации).</summary>
    Configure,

    /// <summary>Подключить клиента к ядру (без запуска сеанса).</summary>
    ConnectCore,

    /// <summary>Запросить состояние без запуска (state.get).</summary>
    RequestState,

    /// <summary>Запустить сеанс (connection.start).</summary>
    StartSession,

    /// <summary>Остановить сеанс (connection.stop).</summary>
    StopSession,

    /// <summary>Возобновить после аварийной остановки (panic.resume).</summary>
    Resume,

    /// <summary>Обновить связь после потери (снимок устарел).</summary>
    RefreshConnection,
}

/// <summary>Входы чистого представления состояния сеанса: без WPF и без обращений к шлюзу.</summary>
public sealed record SessionStatusInput
{
    /// <summary>Подключение к ядру есть (IPC).</summary>
    public required bool IsConnected { get; init; }

    /// <summary>Связь потеряна: снимок устарел, изменяющие действия запрещены.</summary>
    public required bool IsStale { get; init; }

    /// <summary>Снимок состояния получен хотя бы раз.</summary>
    public required bool HasSnapshot { get; init; }

    /// <summary>Конфигурация готова (иначе — «Требуется настройка»).</summary>
    public required bool ConfigReady { get; init; }

    /// <summary>Сырое состояние сеанса из state.get (stopped/running/degraded/recovery/…).</summary>
    public string? SessionState { get; init; }

    /// <summary>Аварийный режим panic_disabled из state.get.</summary>
    public bool? PanicDisabled { get; init; }

    /// <summary>Текущая операция.</summary>
    public SessionOperationKind Operation { get; init; }

    /// <summary>Причина ограничения (последняя ошибка; для degraded — ссылка на причину).</summary>
    public string? Reason { get; init; }

    /// <summary>Время последних достоверных данных (UpdatedAt снимка).</summary>
    public DateTimeOffset? LastDataAt { get; init; }
}

/// <summary>
/// Чистое представление состояния сеанса (таблица из docs/ui-plan.md, раздел 1):
/// входы → выходы, без WPF и без шлюза. Доступность запуска/остановки опирается
/// на таблицу переходов SessionStateMachine, логика маршрутизации не дублируется.
/// </summary>
public sealed record SessionStatusPresentation
{
    public required string StatusText { get; init; }
    public string? Reason { get; init; }
    public required SessionPrimaryAction Action { get; init; }
    public required string ActionText { get; init; }
    public bool IsActionAvailable { get; init; }

    /// <summary>Повтор заблокирован (идущая операция или конфликт).</summary>
    public bool IsRetryBlocked { get; init; }

    public DateTimeOffset? LastDataAt { get; init; }
    public bool IsStaleData { get; init; }

    public static SessionStatusPresentation Build(SessionStatusInput input)
    {
        // Нет конфигурации.
        if (!input.ConfigReady)
            return new SessionStatusPresentation
            {
                StatusText = "Требуется настройка",
                Action = SessionPrimaryAction.Configure,
                ActionText = "Настроить",
                IsActionAvailable = true,
                LastDataAt = input.LastDataAt,
            };

        // Связь потеряна: состояние неизвестно, время последних данных.
        if (input.IsStale)
            return new SessionStatusPresentation
            {
                StatusText = "Состояние неизвестно",
                Reason = input.LastDataAt is { } at
                    ? $"Последние достоверные данные: {at.ToLocalTime():HH:mm:ss}."
                    : "Достоверных данных нет.",
                Action = SessionPrimaryAction.RefreshConnection,
                ActionText = "Обновить связь",
                IsActionAvailable = true,
                IsStaleData = true,
                LastDataAt = input.LastDataAt,
            };

        // Нет IPC.
        if (!input.IsConnected)
            return new SessionStatusPresentation
            {
                StatusText = "Нет связи с ядром",
                Action = SessionPrimaryAction.ConnectCore,
                ActionText = "Подключиться к ядру",
                IsActionAvailable = true,
                LastDataAt = input.LastDataAt,
            };

        // IPC есть, снимка ещё нет.
        if (!input.HasSnapshot)
            return new SessionStatusPresentation
            {
                StatusText = "Уточняем состояние",
                Action = SessionPrimaryAction.RequestState,
                ActionText = "Запросить состояние без запуска",
                IsActionAvailable = true,
                LastDataAt = input.LastDataAt,
            };

        // Идёт запуск или остановка: повтор заблокирован.
        if (input.Operation == SessionOperationKind.Starting)
            return new SessionStatusPresentation
            {
                StatusText = "Запускаем…",
                Action = SessionPrimaryAction.None,
                ActionText = "Запускаем…",
                IsRetryBlocked = true,
                LastDataAt = input.LastDataAt,
            };
        if (input.Operation == SessionOperationKind.Stopping)
            return new SessionStatusPresentation
            {
                StatusText = "Останавливаем…",
                Action = SessionPrimaryAction.None,
                ActionText = "Останавливаем…",
                IsRetryBlocked = true,
                LastDataAt = input.LastDataAt,
            };

        // Другая задача: последний достоверный статус, прогресс у инициатора, блокировки конфликтов сохранены.
        if (input.Operation == SessionOperationKind.Other)
        {
            var last = StateRow(input);
            return new SessionStatusPresentation
            {
                StatusText = last.Text,
                Reason = last.Reason ?? input.Reason,
                Action = SessionPrimaryAction.None,
                ActionText = last.ActionText,
                IsRetryBlocked = true,
                LastDataAt = input.LastDataAt,
            };
        }

        // Аварийный режим: доступное по контракту действие — panic.resume, с подтверждением в UI.
        if (input.PanicDisabled == true)
            return new SessionStatusPresentation
            {
                StatusText = "Требуется восстановление",
                Reason = "panic_disabled=true переживает перезапуск демона; connection.start/restart "
                    + "отвечают BUSY (PANIC_DISABLED) до panic.resume.",
                Action = SessionPrimaryAction.Resume,
                ActionText = "Возобновить (panic.resume)",
                IsActionAvailable = true,
                LastDataAt = input.LastDataAt,
            };

        var state = StateRow(input);
        return new SessionStatusPresentation
        {
            StatusText = state.Text,
            Reason = state.Reason ?? input.Reason,
            Action = state.Action,
            ActionText = state.ActionText,
            IsActionAvailable = state.Available,
            IsRetryBlocked = state.Blocked,
            LastDataAt = input.LastDataAt,
            IsStaleData = false,
        };
    }

    private static StateRowState StateRow(SessionStatusInput input) => input.SessionState switch
    {
        "stopped" => new StateRowState("Сеанс остановлен", SessionPrimaryAction.StartSession,
            "Запустить сеанс", TableAllowed(input.SessionState, SessionAction.Start), false, null),
        "running" => new StateRowState("Сеанс работает", SessionPrimaryAction.StopSession,
            "Остановить сеанс", TableAllowed(input.SessionState, SessionAction.Stop), false, null),
        "degraded" => new StateRowState("Сеанс работает с ограничениями", SessionPrimaryAction.StopSession,
            "Остановить сеанс", TableAllowed(input.SessionState, SessionAction.Stop), false, input.Reason),
        "recovery" => new StateRowState("Требуется восстановление", SessionPrimaryAction.StartSession,
            "Запустить сеанс", TableAllowed(input.SessionState, SessionAction.Start), false,
            "Действие по контракту: connection.start разрешён в состоянии recovery; потребуется подтверждение."),
        "starting" => new StateRowState("Запускаем…", SessionPrimaryAction.None, "Запускаем…", false, true, null),
        "stopping" => new StateRowState("Останавливаем…", SessionPrimaryAction.None, "Останавливаем…", false, true, null),
        // Неизвестное значение: честный текст, безопасное действие (запрос состояния, не запуск).
        _ => new StateRowState(
            input.SessionState is null ? "Уточняем состояние" : $"Состояние сеанса неизвестно ({input.SessionState})",
            SessionPrimaryAction.RequestState, "Запросить состояние без запуска", true, false, null),
    };

    private static bool TableAllowed(string? stateName, SessionAction action) =>
        SessionStateMachine.TryGet(stateName, action) is { Kind: SessionTransitionKind.Allowed };

    private readonly record struct StateRowState(
        string Text, SessionPrimaryAction Action, string ActionText, bool Available, bool Blocked, string? Reason);
}

/// <summary>
/// Баннер проблемы главной: одна причина + одно действие (этап 3 ТЗ). Показывается
/// только при проблеме связи с ядром; остальные ошибки остаются в журнале.
/// </summary>
public sealed record ProblemBanner(string Text, string ActionText, SessionPrimaryAction Action);

/// <summary>Чистая сборка баннера проблемы из представления состояния (null — проблемы нет).</summary>
public static class ProblemBannerModel
{
    public static ProblemBanner? Build(SessionStatusPresentation presentation) => presentation.Action switch
    {
        SessionPrimaryAction.ConnectCore => new ProblemBanner(
            "Нет связи с ядром. Состояние сеанса неизвестно.",
            "Повторить подключение",
            SessionPrimaryAction.ConnectCore),
        SessionPrimaryAction.RefreshConnection => new ProblemBanner(
            "Связь потеряна. Состояние сеанса неизвестно."
            + (presentation.LastDataAt is { } at
                ? $" Последние достоверные данные: {at.ToLocalTime():HH:mm:ss}."
                : string.Empty),
            "Обновить связь",
            SessionPrimaryAction.RefreshConnection),
        _ => null,
    };
}