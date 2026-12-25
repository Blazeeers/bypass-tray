using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;
using BypassTray.Application.Scenarios;
using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Сценарии SessionController на фейковом шлюзе: сериализация, конечное состояние, BUSY/STALE/OUTCOME_UNKNOWN.</summary>
public class SessionControllerTests
{
    private static SessionController Create(FakeGateway gateway, int timeoutMs = 300, int pollMs = 10) =>
        new(gateway, new SystemClock(), TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(pollMs));

    private static AppSnapshot SnapshotWith(string sessionState) => new()
    {
        Core = new StatusView("Ядро", "подключено", StatusKind.Ok),
        Session = new StatusView("Сеанс", sessionState, StatusKind.Ok),
        Capture = new StatusView("Захват", "—", StatusKind.Unknown),
        Profile = new StatusView("Профиль", "—", StatusKind.Unknown),
        Mode = new StatusView("Режим", "—", StatusKind.Unknown),
        UpdatedAt = DateTimeOffset.UtcNow,
        SessionState = sessionState,
        Revision = 1,
    };

    [Fact]
    public async Task DoubleClick_SecondCallRejected_SingleOperationId()
    {
        using var gate = new SemaphoreSlim(0, 1);
        var gateway = new FakeGateway
        {
            InvokeHandler = async (method, parameters) =>
            {
                if (method == "connection.start")
                {
                    await gate.WaitAsync(); // держим вызов открытым до второго клика
                    return new JsonObject { ["accepted"] = true };
                }
                return new JsonObject { ["ok"] = true };
            },
        };
        var controller = Create(gateway);

        var first = controller.StartAsync(CancellationToken.None);
        await WaitForAsync(() => gateway.InvokeCount("connection.start") == 1);

        var second = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Rejected, second.Outcome);
        Assert.Contains("Операция уже выполняется", second.Message);

        gate.Release();
        await first; // первая операция завершится NotConfirmed (снимок не меняется) — это не проверяется здесь

        var startCalls = gateway.Calls.Where(c => c.Method == "connection.start").ToList();
        Assert.Single(startCalls);
        var operationId = startCalls[0].Parameters?["operation_id"]?.GetValue<string>();
        Assert.True(Guid.TryParse(operationId, out _), "operation_id — GUID, созданный до отправки");
    }

    [Fact]
    public async Task Start_WaitsForTerminalState_Running()
    {
        var gateway = new FakeGateway();
        gateway.SnapshotSequence.Enqueue(SnapshotWith("starting"));
        gateway.SnapshotSequence.Enqueue(SnapshotWith("running"));
        var controller = Create(gateway);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Completed, result.Outcome);
        Assert.Equal("running", result.SessionState);
        Assert.Contains("running", result.Message);
    }

    [Fact]
    public async Task Start_TerminalNotReached_NotConfirmed()
    {
        // До отправки состояние stopped (вызов разрешён); опрос видит starting — не конечное.
        var gateway = new FakeGateway { Snapshot = SnapshotWith("stopped") };
        for (var i = 0; i < 20; i++)
            gateway.SnapshotSequence.Enqueue(SnapshotWith("starting"));
        var controller = Create(gateway, timeoutMs: 60, pollMs: 10);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.NotConfirmed, result.Outcome);
        Assert.Contains("конечное состояние не подтверждено", result.Message);
    }

    [Fact]
    public async Task Busy_MissingItems_RussianText_SuggestedScreen()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (_, _) => Task.FromException<JsonNode?>(FakeGateway.BusyWithMissing("mode", "active_profile")),
        };
        var controller = Create(gateway);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.MissingConfig, result.Outcome);
        Assert.Contains("Для запуска не хватает: режим (mode), активный профиль (active_profile)", result.Message);
        Assert.Equal(ScreenId.Profiles, result.SuggestedScreen);
        Assert.Equal(["mode", "active_profile"], result.Missing);
    }

    [Fact]
    public async Task Busy_PanicDisabled_SuggestedScreenVpnNodes()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (_, _) => Task.FromException<JsonNode?>(new CoreCallException(new CoreErrorInfo(
                -32002, "BUSY", "аварийный режим", CoreErrorCategory.Busy, "PANIC_DISABLED", null, null))),
        };
        var controller = Create(gateway);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Busy, result.Outcome);
        Assert.Equal("PANIC_DISABLED", result.ReasonCode);
        Assert.Equal(ScreenId.VpnNodes, result.SuggestedScreen);
    }

    [Fact]
    public async Task StaleRevision_DraftSaved_NoAutoRetry_ExplicitRetry()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (_, _) => Task.FromException<JsonNode?>(FakeGateway.StaleRevisionError()),
        };
        var controller = Create(gateway);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.StaleRevision, result.Outcome);
        Assert.Contains("Ревизия устарела", result.Message);
        // Автоматически с новым ID не отправлено: ровно один вызов.
        Assert.Equal(1, gateway.InvokeCount("connection.start"));

        // Явное «Повторить»: черновик (как его сохраняет реальный шлюз) применяется с актуальной ревизией.
        gateway.Draft = new StaleDraft("connection.start",
            new JsonObject { ["operation_id"] = OperationIds.New() }, 1);
        gateway.InvokeHandler = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["accepted"] = true });
        gateway.SnapshotSequence.Enqueue(SnapshotWith("running"));

        var retry = await controller.RetryStaleAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Completed, retry.Outcome);
        Assert.Equal(2, gateway.InvokeCount("connection.start"));
    }

    [Fact]
    public async Task OutcomeUnknown_CrossChecks_OperationsGetAndStateGet_NoRepeat()
    {
        var gateway = new FakeGateway
        {
            Snapshot = SnapshotWith("stopped"), // до отправки состояние stopped — вызов разрешён
            InvokeHandler = (method, _) => method switch
            {
                "connection.start" => Task.FromException<JsonNode?>(FakeGateway.OutcomeUnknownError()),
                "operations.get" => Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "pending" }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        gateway.SnapshotSequence.Enqueue(SnapshotWith("starting")); // сверка state.get после ошибки
        var controller = Create(gateway);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.OutcomeUnknown, result.Outcome);
        Assert.Contains("Результат неизвестен", result.Message);
        Assert.Contains("operations.get: pending", result.Message);
        Assert.Contains("state.get: сеанс starting", result.Message);
        Assert.Equal(1, gateway.InvokeCount("connection.start")); // повтор с новым ID не отправлен
    }

    [Fact]
    public async Task StateMachinePreCheck_Starting_StartBusyWithoutCall()
    {
        var gateway = new FakeGateway { Snapshot = SnapshotWith("starting") };
        var controller = Create(gateway);

        var result = await controller.StartAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Busy, result.Outcome);
        Assert.Contains("Запуск уже идёт", result.Message);
        Assert.Equal(0, gateway.InvokeCount("connection.start"));
    }

    [Fact]
    public async Task StateMachinePreCheck_Stopping_StopUnknownWithoutCall()
    {
        var gateway = new FakeGateway { Snapshot = SnapshotWith("stopping") };
        var controller = Create(gateway);

        var result = await controller.StopAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.OutcomeUnknown, result.Outcome);
        Assert.Equal(0, gateway.InvokeCount("connection.stop"));
    }

    [Fact]
    public async Task DisableAll_OperationIdOnly_VerifiesPanic()
    {
        var gateway = new FakeGateway
        {
            Snapshot = SnapshotWith("stopped") with { PanicDisabled = true },
            InvokeHandler = (method, _) => method == "routing.state"
                ? Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "passive" })
                : Task.FromResult<JsonNode?>(new JsonObject { ["completed"] = true }),
        };
        var controller = Create(gateway);

        var result = await controller.DisableAllAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Completed, result.Outcome);
        Assert.Contains("Аварийная остановка выполнена", result.Message);
        Assert.Contains("panic_disabled=true (подтверждено state.get)", result.Message);
        Assert.Contains("routing.state: mode=passive", result.Message);

        var panic = Assert.Single(gateway.Calls, c => c.Method == "panic.disable_all");
        var operationId = panic.Parameters?["operation_id"]?.GetValue<string>();
        Assert.True(Guid.TryParse(operationId, out _));
        Assert.Null(panic.Parameters?["expected_config_rev"]); // panic: только operation_id
    }

    [Fact]
    public async Task Resume_AfterPanic_SessionStopped_SuggestsConnect()
    {
        var gateway = new FakeGateway
        {
            Snapshot = SnapshotWith("stopped"),
            InvokeHandler = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["resumed"] = true }),
        };
        var controller = Create(gateway);

        var result = await controller.ResumeAsync(CancellationToken.None);
        Assert.Equal(SessionCommandOutcome.Completed, result.Outcome);
        Assert.Contains("Сеанс не запущен", result.Message);
        Assert.Equal(ScreenId.Session, result.SuggestedScreen);
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
        Assert.True(condition(), $"условие не выполнено за {timeoutMs} мс");
    }
}