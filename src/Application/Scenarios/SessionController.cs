using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;

namespace BypassTray.Application.Scenarios;

/// <summary>Итог команды управления сеансом для UI.</summary>
public enum SessionCommandOutcome
{
    /// <summary>Ядро не подключено / состояние не позволяет / операция уже идёт.</summary>
    Rejected,

    /// <summary>Ядро ответило BUSY (конфликт, переходное состояние).</summary>
    Busy,

    /// <summary>Конечное состояние сеанса достигнуто.</summary>
    Completed,

    /// <summary>Команда принята, но конечное состояние не подтверждено за отведённое время.</summary>
    NotConfirmed,

    /// <summary>BUSY с detail.missing: профиль не готов.</summary>
    MissingConfig,

    /// <summary>STALE_REVISION: черновик сохранён, требуется явное «Повторить».</summary>
    StaleRevision,

    /// <summary>OUTCOME_UNKNOWN: результат неизвестен, требуется сверка.</summary>
    OutcomeUnknown,

    Error,
}

/// <summary>Результат команды: сообщение для UI, Недостающие элементы, экран-предложение.</summary>
public sealed record SessionCommandResult(
    SessionCommandOutcome Outcome,
    string Message,
    IReadOnlyList<string>? Missing = null,
    string? ReasonCode = null,
    ScreenId? SuggestedScreen = null,
    string? SessionState = null)
{
    public static SessionCommandResult Rejected(string message) => new(SessionCommandOutcome.Rejected, message);
    public static SessionCommandResult Completed(string message, string? state = null) =>
        new(SessionCommandOutcome.Completed, message, SessionState: state);
    public static SessionCommandResult NotConfirmed(string message, string? state = null) =>
        new(SessionCommandOutcome.NotConfirmed, message, SessionState: state);
}

/// <summary>
/// Сценарий управления сеансом: Start/Stop/Restart/DisableAll/Resume поверх ICoreGateway.
/// Одновременно идёт не более одной мутации соединения; operation_id создаётся до отправки;
/// после start/stop/restart UI не меняется по факту ответа RPC — ждём конечное состояние
/// опросом state.get (15 с, раз в 300 мс).
/// </summary>
public sealed class SessionController
{
    private static readonly string[] TerminalStates = ["running", "stopped", "degraded"];

    private readonly ICoreGateway _gateway;
    private readonly IClock _clock;
    private readonly TimeSpan _terminalTimeout;
    private readonly TimeSpan _pollInterval;
    private int _inFlight;

    public SessionController(
        ICoreGateway gateway,
        IClock clock,
        TimeSpan? terminalTimeout = null,
        TimeSpan? pollInterval = null)
    {
        _gateway = gateway;
        _clock = clock;
        _terminalTimeout = terminalTimeout ?? TimeSpan.FromSeconds(15);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(300);
    }

    /// <summary>Идёт ли мутация соединения (защита от двойного клика).</summary>
    public bool IsOperationInFlight => Volatile.Read(ref _inFlight) != 0;

    public Task<SessionCommandResult> StartAsync(CancellationToken cancellationToken) =>
        RunSessionActionAsync(SessionAction.Start, "connection.start", cancellationToken);

    public Task<SessionCommandResult> StopAsync(CancellationToken cancellationToken) =>
        RunSessionActionAsync(SessionAction.Stop, "connection.stop", cancellationToken);

    public Task<SessionCommandResult> RestartAsync(CancellationToken cancellationToken) =>
        RunSessionActionAsync(SessionAction.Restart, "connection.restart", cancellationToken);

    /// <summary>Повторное применение черновика после STALE_REVISION (явное действие пользователя).</summary>
    public async Task<SessionCommandResult> RetryStaleAsync(CancellationToken cancellationToken)
    {
        if (_gateway.Draft is not { } draft)
            return SessionCommandResult.Rejected("Черновик для повторного применения отсутствует.");
        if (!Enter())
            return SessionCommandResult.Rejected("Операция уже выполняется.");
        try
        {
            var result = await _gateway.ReapplyDraftAsync(cancellationToken).ConfigureAwait(false);
            var method = draft.Method;
            return method is "connection.start" or "connection.stop" or "connection.restart"
                ? await WaitForTerminalAsync(ActionForMethod(method), cancellationToken).ConfigureAwait(false)
                : SessionCommandResult.Completed("Черновик применён с актуальной ревизией.", result?["state"]?.GetValue<string>());
        }
        catch (CoreCallException ex)
        {
            return await ClassifyFailureAsync(ex, draft.Parameters["operation_id"]?.GetValue<string>(), draft.Method, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Аварийная остановка всех собственных объектов ядра (panic.disable_all).</summary>
    public async Task<SessionCommandResult> DisableAllAsync(CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return SessionCommandResult.Rejected("Ядро не подключено.");
        if (!Enter())
            return SessionCommandResult.Rejected("Операция уже выполняется.");
        try
        {
            // panic.disable_all: обязателен только operation_id; без него ядро ответит INVALID_PARAMS.
            var operationId = OperationIds.New();
            await _gateway.InvokeAsync("panic.disable_all",
                new JsonObject { ["operation_id"] = operationId }, cancellationToken).ConfigureAwait(false);

            var verification = await VerifyPanicAsync(cancellationToken).ConfigureAwait(false);
            return SessionCommandResult.Completed(
                "Аварийная остановка выполнена: сеанс остановлен, активные задания отменены, "
                + "TUN/системный прокси освобождены (только собственные объекты ядра). "
                + "panic_disabled=true переживает перезапуск демона; до panic.resume "
                + "connection.start/restart отвечают BUSY (PANIC_DISABLED)." + verification,
                _gateway.CurrentSnapshot.SessionState);
        }
        catch (CoreCallException ex)
        {
            return await ClassifyFailureAsync(ex, null, "panic.disable_all", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>panic.resume: снимает panic_disabled. Сеанс после паники не запущен — нужен явный start.</summary>
    public async Task<SessionCommandResult> ResumeAsync(CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return SessionCommandResult.Rejected("Ядро не подключено.");
        if (!Enter())
            return SessionCommandResult.Rejected("Операция уже выполняется.");
        try
        {
            await _gateway.InvokeAsync("panic.resume",
                new JsonObject { ["operation_id"] = OperationIds.New() }, cancellationToken).ConfigureAwait(false);

            var snapshot = await _gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var state = snapshot.SessionState;
            return state == "running"
                ? SessionCommandResult.Completed("Аварийный режим снят; сеанс работает.", state)
                : new SessionCommandResult(SessionCommandOutcome.Completed,
                    "Аварийный режим (panic_disabled) снят. Сеанс не запущен — нажмите «Подключить» (connection.start).",
                    SuggestedScreen: ScreenId.Session, SessionState: state);
        }
        catch (CoreCallException ex)
        {
            return await ClassifyFailureAsync(ex, null, "panic.resume", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    // --- внутреннее ---

    private async Task<SessionCommandResult> RunSessionActionAsync(
        SessionAction action, string method, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return SessionCommandResult.Rejected("Ядро не подключено.");

        // Таблица переходов: переходное состояние блокирует вызов до отправки.
        if (SessionStateMachine.TryGet(_gateway.CurrentSnapshot.SessionState, action) is { } transition)
        {
            if (transition.Kind == SessionTransitionKind.Busy)
                return new SessionCommandResult(SessionCommandOutcome.Busy, transition.Reason,
                    SessionState: _gateway.CurrentSnapshot.SessionState);
            if (transition.Kind == SessionTransitionKind.UnknownOutcome)
                return new SessionCommandResult(SessionCommandOutcome.OutcomeUnknown,
                    transition.Reason + " Дождитесь состояния stopped.",
                    SessionState: _gateway.CurrentSnapshot.SessionState);
        }

        // operation_id создаётся ДО отправки; двойной клик не порождает второй запрос.
        var operationId = OperationIds.New();
        if (!Enter())
            return SessionCommandResult.Rejected("Операция уже выполняется.");
        try
        {
            var parameters = new JsonObject { ["operation_id"] = operationId };
            if (_gateway.CurrentSnapshot.Revision is { } revision)
                parameters["expected_config_rev"] = revision;

            await _gateway.InvokeAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            return await WaitForTerminalAsync(action, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return await ClassifyFailureAsync(ex, operationId, method, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Ожидание конечного состояния по state.get; принятие команды ≠ running.</summary>
    private async Task<SessionCommandResult> WaitForTerminalAsync(SessionAction action, CancellationToken cancellationToken)
    {
        var expected = action == SessionAction.Stop
            ? new[] { "stopped", "degraded" }
            : new[] { "running", "degraded" };
        var deadline = _clock.UtcNow + _terminalTimeout;
        var last = _gateway.CurrentSnapshot.SessionState;

        while (true)
        {
            var snapshot = await _gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            last = snapshot.SessionState ?? last;
            if (last is not null && TerminalStates.Contains(last))
            {
                return expected.Contains(last)
                    ? SessionCommandResult.Completed($"Сеанс: {last}.", last)
                    : SessionCommandResult.NotConfirmed(
                        $"Команда принята, конечное состояние не подтверждено (текущее: {last}).", last);
            }

            if (_clock.UtcNow >= deadline)
                break;
            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }

        return SessionCommandResult.NotConfirmed(
            $"Команда принята, конечное состояние не подтверждено (текущее: {last ?? "нет данных"}).", last);
    }

    private async Task<SessionCommandResult> ClassifyFailureAsync(
        CoreCallException exception, string? operationId, string method, CancellationToken cancellationToken)
    {
        var info = exception.Error;
        switch (info.Category)
        {
            case CoreErrorCategory.Busy:
                if (info.ReasonCode == "PANIC_DISABLED")
                    return new SessionCommandResult(SessionCommandOutcome.Busy,
                        "Аварийный режим активен (panic_disabled=true): сначала «Возобновить» (panic.resume).",
                        ReasonCode: "PANIC_DISABLED", SuggestedScreen: ScreenId.VpnNodes);
                if (info.MissingItems.Count > 0)
                    return new SessionCommandResult(SessionCommandOutcome.MissingConfig,
                        $"Для запуска не хватает: {string.Join(", ", info.MissingItems.Select(MissingLabel))}. "
                        + "Настройте профиль и повторите.",
                        info.MissingItems, info.ReasonCode, ScreenId.Profiles);
                return new SessionCommandResult(SessionCommandOutcome.Busy, info.Message,
                    ReasonCode: info.ReasonCode);

            case CoreErrorCategory.StaleRevision:
                return new SessionCommandResult(SessionCommandOutcome.StaleRevision,
                    "Ревизия устарела. Черновик сохранён: обновите снимок и нажмите «Повторить» "
                    + "(автоматически с новым ID не отправляется).");

            case CoreErrorCategory.OutcomeUnknown:
                return await ResolveUnknownAsync(operationId, method, cancellationToken).ConfigureAwait(false);

            default:
                return new SessionCommandResult(SessionCommandOutcome.Error, WithNodeConfigHint(info));
        }
    }

    /// <summary>
    /// Пакет C2 (п.5): connection.start упал с EXECUTOR_START_FAILED / stage node_config_invalid —
    /// ядро не смогло запустить исполнителя из-за конфигурации узлов. Текст ошибки дополняем
    /// подсказкой: nodes.json в каталоге данных + перескладка компонентов при переподключении.
    /// </summary>
    private static string WithNodeConfigHint(CoreErrorInfo info)
    {
        var text = info.Message;
        var marker = string.Join(' ', info.Kind, info.ReasonCode, info.Reason, info.Detail);
        if (marker.Contains("node_config_invalid", StringComparison.OrdinalIgnoreCase)
            || marker.Contains("EXECUTOR_START_FAILED", StringComparison.OrdinalIgnoreCase))
        {
            text += " Проверьте, что nodes.json лежит в каталоге данных; компоненты перескладываются "
                + "при переподключении к ядру (перезапуск демона — кнопка «Подключиться к ядру»).";
        }
        return text;
    }

    /// <summary>OUTCOME_UNKNOWN: сверяем operations.get и state.get; повтор с новым ID запрещён.</summary>
    private async Task<SessionCommandResult> ResolveUnknownAsync(
        string? operationId, string method, CancellationToken cancellationToken)
    {
        var details = new List<string>();
        if (operationId is not null)
        {
            try
            {
                var check = await _gateway.InvokeAsync("operations.get",
                    new JsonObject { ["operation_id"] = operationId }, cancellationToken).ConfigureAwait(false);
                var status = check?["status"]?.GetValue<string>() ?? check?["state"]?.GetValue<string>();
                details.Add($"operations.get: {status ?? "нет данных"}");
            }
            catch (CoreCallException ex)
            {
                details.Add("operations.get: " + ex.Error.Message);
            }
        }

        try
        {
            var snapshot = await _gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            details.Add($"state.get: сеанс {snapshot.SessionState ?? "нет данных"}");
            var draftNote = _gateway.Draft is null ? string.Empty : "Черновик сохранён. ";
            return new SessionCommandResult(SessionCommandOutcome.OutcomeUnknown,
                $"Результат неизвестен ({method}). {draftNote}"
                + string.Join("; ", details)
                + ". Повтор с новым operation_id автоматически не выполняется — обновите состояние.",
                SessionState: snapshot.SessionState);
        }
        catch (CoreCallException ex)
        {
            return new SessionCommandResult(SessionCommandOutcome.OutcomeUnknown,
                $"Результат неизвестен ({method}). {string.Join("; ", details)}; state.get: {ex.Error.Message}.",
                SessionState: null);
        }
    }

    /// <summary>Проверка после panic.disable_all: panic_disabled в state.get и состояние маршрутов.</summary>
    private async Task<string> VerifyPanicAsync(CancellationToken cancellationToken)
    {
        var parts = new List<string>();
        try
        {
            var snapshot = await _gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            parts.Add(snapshot.PanicDisabled == true
                ? "panic_disabled=true (подтверждено state.get)."
                : "panic_disabled в state.get не подтверждён — обновите состояние.");
        }
        catch (CoreCallException ex)
        {
            parts.Add("state.get: " + ex.Error.Message);
        }

        try
        {
            var routing = await _gateway.InvokeAsync("routing.state", null, cancellationToken).ConfigureAwait(false);
            var mode = routing?["mode"]?.GetValue<string>();
            parts.Add(mode is null ? "routing.state: нет данных." : $"routing.state: mode={mode}.");
        }
        catch (CoreCallException ex)
        {
            parts.Add("routing.state: " + ex.Error.Message);
        }

        return " " + string.Join(" ", parts);
    }

    private static string MissingLabel(string item) => item switch
    {
        "mode" => "режим (mode)",
        "active_profile" => "активный профиль (active_profile)",
        "catalog" => "каталог узлов (catalog)",
        "active_node" => "выбранный узел (active_node)",
        _ => item,
    };

    private static SessionAction ActionForMethod(string method) => method switch
    {
        "connection.start" => SessionAction.Start,
        "connection.stop" => SessionAction.Stop,
        _ => SessionAction.Restart,
    };

    private bool Enter() => Interlocked.CompareExchange(ref _inFlight, 1, 0) == 0;

    private void Exit() => Volatile.Write(ref _inFlight, 0);
}