using BypassTray.App;
using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 1: табличные тесты чистого представления состояния сеанса
/// (SessionStatusPresentation.Build — все строки таблицы docs/ui-plan.md, раздел 1)
/// и модели меню трея (TrayMenuModel.Build).
/// </summary>
public class SessionStatusPresentationTests
{
    private static SessionStatusInput Input(
        bool connected = true,
        bool stale = false,
        bool hasSnapshot = true,
        bool configReady = true,
        string? state = "stopped",
        bool? panicDisabled = null,
        SessionOperationKind operation = SessionOperationKind.Idle,
        string? reason = null,
        DateTimeOffset? lastDataAt = null) => new()
    {
        IsConnected = connected,
        IsStale = stale,
        HasSnapshot = hasSnapshot,
        ConfigReady = configReady,
        SessionState = state,
        PanicDisabled = panicDisabled,
        Operation = operation,
        Reason = reason,
        LastDataAt = lastDataAt,
    };

    // --- таблица из плана ---

    [Fact]
    public void NoConfig_RequiresSetup()
    {
        var p = SessionStatusPresentation.Build(Input(configReady: false, state: null, connected: false));
        Assert.Equal("Требуется настройка", p.StatusText);
        Assert.Equal(SessionPrimaryAction.Configure, p.Action);
        Assert.Equal("Настроить", p.ActionText);
        Assert.True(p.IsActionAvailable);
    }

    [Fact]
    public void NoIpc_ConnectToCore()
    {
        var p = SessionStatusPresentation.Build(Input(connected: false, hasSnapshot: false, state: null));
        Assert.Equal("Нет связи с ядром", p.StatusText);
        Assert.Equal(SessionPrimaryAction.ConnectCore, p.Action);
        Assert.Equal("Подключиться к ядру", p.ActionText);
        Assert.True(p.IsActionAvailable);
    }

    [Fact]
    public void IpcWithoutSnapshot_RequestStateWithoutStart()
    {
        var p = SessionStatusPresentation.Build(Input(hasSnapshot: false, state: null));
        Assert.Equal("Уточняем состояние", p.StatusText);
        Assert.Equal(SessionPrimaryAction.RequestState, p.Action);
        Assert.Equal("Запросить состояние без запуска", p.ActionText);
        Assert.True(p.IsActionAvailable);
    }

    [Theory]
    [InlineData("stopped", "Сеанс остановлен", SessionPrimaryAction.StartSession, "Запустить сеанс")]
    [InlineData("running", "Сеанс работает", SessionPrimaryAction.StopSession, "Остановить сеанс")]
    [InlineData("degraded", "Сеанс работает с ограничениями", SessionPrimaryAction.StopSession, "Остановить сеанс")]
    public void SessionStates(string state, string text, SessionPrimaryAction action, string actionText)
    {
        var p = SessionStatusPresentation.Build(Input(state: state));
        Assert.Equal(text, p.StatusText);
        Assert.Equal(action, p.Action);
        Assert.Equal(actionText, p.ActionText);
        Assert.True(p.IsActionAvailable); // таблица переходов: действие разрешено в состоянии
        Assert.False(p.IsRetryBlocked);
    }

    [Fact]
    public void Degraded_CarriesReason()
    {
        var p = SessionStatusPresentation.Build(Input(state: "degraded", reason: "узел недоступен"));
        Assert.Equal("узел недоступен", p.Reason);
    }

    [Fact]
    public void Recovery_ContractActionWithConfirmationNote()
    {
        var p = SessionStatusPresentation.Build(Input(state: "recovery"));
        Assert.Equal("Требуется восстановление", p.StatusText);
        Assert.Equal(SessionPrimaryAction.StartSession, p.Action);
        Assert.Equal("Запустить сеанс", p.ActionText);
        Assert.True(p.IsActionAvailable); // connection.start разрешён в recovery по таблице переходов
        Assert.NotNull(p.Reason);
        Assert.Contains("подтверждение", p.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("starting", "Запускаем…")]
    [InlineData("stopping", "Останавливаем…")]
    public void TransientStates_RetryBlocked(string state, string text)
    {
        var p = SessionStatusPresentation.Build(Input(state: state));
        Assert.Equal(text, p.StatusText);
        Assert.Equal(SessionPrimaryAction.None, p.Action);
        Assert.True(p.IsRetryBlocked);
    }

    [Fact]
    public void OperationStarting_RetryBlocked()
    {
        var p = SessionStatusPresentation.Build(Input(state: "stopped", operation: SessionOperationKind.Starting));
        Assert.Equal("Запускаем…", p.StatusText);
        Assert.True(p.IsRetryBlocked);
    }

    [Fact]
    public void OperationStopping_RetryBlocked()
    {
        var p = SessionStatusPresentation.Build(Input(state: "running", operation: SessionOperationKind.Stopping));
        Assert.Equal("Останавливаем…", p.StatusText);
        Assert.True(p.IsRetryBlocked);
    }

    [Fact]
    public void OtherTask_KeepsLastReliableStatus_RetryBlocked()
    {
        // Смена профиля (другая задача) при running: последний достоверный статус, не «Останавливаем…».
        var p = SessionStatusPresentation.Build(Input(state: "running", operation: SessionOperationKind.Other));
        Assert.Equal("Сеанс работает", p.StatusText);
        Assert.NotEqual("Останавливаем…", p.StatusText);
        Assert.Equal(SessionPrimaryAction.None, p.Action);
        Assert.True(p.IsRetryBlocked);
    }

    [Fact]
    public void ConnectionLost_UnknownState_WithLastDataTime()
    {
        var at = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var p = SessionStatusPresentation.Build(Input(stale: true, state: "running", lastDataAt: at));
        Assert.Equal("Состояние неизвестно", p.StatusText);
        Assert.Equal(SessionPrimaryAction.RefreshConnection, p.Action);
        Assert.Equal("Обновить связь", p.ActionText);
        Assert.True(p.IsStaleData);
        Assert.Equal(at, p.LastDataAt);
        Assert.NotNull(p.Reason);
    }

    // --- неизвестное значение состояния ---

    [Theory]
    [InlineData("weird")]
    [InlineData(null)]
    public void UnknownState_HonestText_NeverStopped(string? state)
    {
        var p = SessionStatusPresentation.Build(Input(hasSnapshot: state is not null, state: state));
        Assert.NotEqual("Сеанс остановлен", p.StatusText);
        Assert.Equal(SessionPrimaryAction.RequestState, p.Action); // безопасное действие: запрос состояния
        if (state is not null)
            Assert.Contains(state, p.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void PanicDisabled_ResumeAction()
    {
        var p = SessionStatusPresentation.Build(Input(state: "stopped", panicDisabled: true));
        Assert.Equal("Требуется восстановление", p.StatusText);
        Assert.Equal(SessionPrimaryAction.Resume, p.Action);
        Assert.Equal("Возобновить (panic.resume)", p.ActionText);
        Assert.True(p.IsActionAvailable);
    }

    // --- меню трея: явные намерения ---

    [Theory]
    [InlineData("running")]
    [InlineData("degraded")]
    public void TrayMenu_Running_StopsOnlyExplicitStop(string state)
    {
        var model = TrayMenuModel.Build(SessionStatusPresentation.Build(Input(state: state)));
        Assert.False(model.ConnectEnabled); // «Подключиться» не может остановить сеанс
        Assert.False(model.StartEnabled);
        Assert.True(model.StopEnabled);
    }

    [Fact]
    public void TrayMenu_Disconnected_ConnectsOnly()
    {
        var model = TrayMenuModel.Build(SessionStatusPresentation.Build(Input(connected: false, hasSnapshot: false, state: null)));
        Assert.True(model.ConnectEnabled);
        Assert.False(model.StartEnabled);
        Assert.False(model.StopEnabled);
    }

    [Fact]
    public void TrayMenu_Stale_RefreshConnection()
    {
        var model = TrayMenuModel.Build(SessionStatusPresentation.Build(Input(stale: true, state: "running")));
        Assert.True(model.ConnectEnabled);
        Assert.False(model.StopEnabled);
    }

    [Fact]
    public void TrayMenu_Stopped_StartsOnly()
    {
        var model = TrayMenuModel.Build(SessionStatusPresentation.Build(Input(state: "stopped")));
        Assert.False(model.ConnectEnabled);
        Assert.True(model.StartEnabled);
        Assert.False(model.StopEnabled);
    }
}