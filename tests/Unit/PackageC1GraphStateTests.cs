using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Graph;
using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C1 ТЗ (bypass-stand/logs/tz-c1-graph-state.md):
/// 1. честное пустое состояние графа — причина вместо «Активных соединений пока нет»
///    (режим reachability != all_captured — ограничение ядра issue #21; ошибка connections.list
///    отличается от «пусто»);
/// 2. пилюля «Захват»: перечитывание факта системного прокси при смене generation/состояния сеанса;
/// 4. остановка при degraded/stopped/failed — без вопроса «не готово».
/// </summary>
public class PackageC1GraphStateTests
{
    private static MainViewModel NewVm(FakeGateway gateway) => new(gateway, @"C:\data", @"C:\data");

    // ================= 1. Граф: честное пустое состояние =================

    /// <summary>Пустой текст для сценария: FakeGateway с заданными connections.list/reachability.status.</summary>
    private static async Task<string> EmptyTextForAsync(JsonNode? connections, string? reachabilityMode, bool throwOnFlows = false)
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) =>
        {
            if (method == "connections.list")
            {
                if (throwOnFlows)
                    throw new InvalidOperationException("метод недоступен в этой сборке");
                return Task.FromResult(connections);
            }
            if (method == "reachability.status")
                return Task.FromResult<JsonNode?>(reachabilityMode is null
                    ? new JsonObject()
                    : new JsonObject { ["effective_mode"] = reachabilityMode });
            return Task.FromResult<JsonNode?>(new JsonObject());
        };
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        return GraphDisplayStateModel.EmptyText(
            GraphDisplayState.NoConnections, false, null, provider.FlowsError, provider.ReachabilityMode);
    }

    private static JsonObject EmptyConnections() =>
        new() { ["connections"] = new JsonArray(), ["next_cursor"] = "" };

    [Fact]
    public async Task Graph_EmptyFlows_ModeOff_ReasonWithIssue21()
    {
        var text = await EmptyTextForAsync(EmptyConnections(), "off");
        Assert.Contains("issue #21", text, StringComparison.Ordinal);
        Assert.Contains("all_captured", text, StringComparison.Ordinal);
        Assert.Contains("сейчас: off", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Активных соединений пока нет", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_EmptyFlows_AllCaptured_RelayText()
    {
        var text = await EmptyTextForAsync(EmptyConnections(), "all_captured");
        Assert.Equal("Активных потоков relay сейчас нет.", text);
        Assert.DoesNotContain("issue #21", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_FlowsError_DistinctFromEmpty()
    {
        var text = await EmptyTextForAsync(null, "all_captured", throwOnFlows: true);
        Assert.StartsWith("connections.list недоступен — причина: метод недоступен", text, StringComparison.Ordinal);

        // Пустой список без ошибки — не «недоступен».
        var empty = await EmptyTextForAsync(EmptyConnections(), "all_captured");
        Assert.DoesNotContain("недоступен", empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provider_FlowsErrorAndReachabilityMode_Exposed()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "connections.list" => throw new CoreCallException(new CoreErrorInfo(
                -32601, "METHOD_NOT_FOUND", "метод не найден", CoreErrorCategory.Unknown, null, null, null)),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["effective_mode"] = "off", ["mode"] = "off" }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);

        Assert.Empty(provider.CurrentFlows);
        Assert.Equal("метод не найден", provider.FlowsError); // ошибка — не «пусто»
        Assert.Equal("off", provider.ReachabilityMode);
    }

    [Fact]
    public async Task Provider_FlowsOk_NoError_StaleCleared()
    {
        var gateway = new FakeGateway();
        var throwFirst = true;
        gateway.InvokeHandler = (method, _) =>
        {
            if (method == "connections.list" && throwFirst)
                throw new InvalidOperationException("сбой первого опроса");
            return Task.FromResult<JsonNode?>(method == "connections.list"
                ? new JsonObject { ["connections"] = new JsonArray(), ["next_cursor"] = "" }
                : new JsonObject());
        };
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        Assert.NotNull(provider.FlowsError);

        throwFirst = false;
        await provider.RefreshAsync(CancellationToken.None);
        Assert.Null(provider.FlowsError); // успех — ошибка сброшена
    }

    // ================= 2. Пилюля «Захват»: перечитывание факта прокси =================

    [Fact]
    public async Task ProxyFact_GenerationChange_SnapshotUnchanged_Reread_PillHasPort()
    {
        var reads = 0;
        Func<string?> readFact = () => { reads++; return "системный прокси включён (ProxyServer=127.0.0.1:8080)"; };
        var generation = 5L;
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "core.health"
                ? Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["session"] = new JsonObject { ["state"] = "running", ["generation"] = generation },
                    })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data", systemProxyFactReader: readFact);

        await vm.RefreshDataAsync(); // опрос 1: generation=5
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(1, reads);

        generation = 6; // смена generation при том же снимке (SessionState не менялся)
        await vm.RefreshDataAsync();
        vm.ApplySnapshot(gateway.Snapshot); // снимок тот же — перечитывание по generation
        Assert.Equal(2, reads);
        Assert.Contains("127.0.0.1:8080", vm.Badges[2].Value, StringComparison.Ordinal); // пилюля «Захват»
    }

    [Fact]
    public async Task ProxyFact_SessionStateChange_Reread()
    {
        var reads = 0;
        Func<string?> readFact = () => { reads++; return "системный прокси включён (ProxyServer=127.0.0.1:9090)"; };
        var gateway = new FakeGateway(); // generation не отдаётся — перечитывание по состоянию сеанса
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data", systemProxyFactReader: readFact);

        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(1, reads);
        vm.ApplySnapshot(gateway.Snapshot); // то же состояние — кэш держится
        Assert.Equal(1, reads);

        gateway.Snapshot = gateway.Snapshot with { SessionState = "degraded" }; // авторестарт xray: состояние сменилось
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(2, reads);
        Assert.Contains("127.0.0.1:9090", vm.Badges[2].Value, StringComparison.Ordinal);
    }

    // ================= 4. Остановка при degraded/stopped/failed — без вопроса =================

    [Fact]
    public async Task Stop_Degraded_NoQuestion_StopExecuted()
    {
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "degraded" };
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);

        var asked = 0;
        vm.NotReadyConfirmOverride = (_, _) => { asked++; return false; }; // вопрос не должен задаться

        vm.ToggleConnectCommand.Execute(null); // F2: «Остановить сеанс» при degraded

        Assert.Equal(0, asked); // сеанс не работает — «не готово» не спрашиваем
        await WaitUntilAsync(() => gateway.InvokeCount("connection.stop") > 0);
        Assert.Equal(1, gateway.InvokeCount("connection.stop"));
    }

    [Fact]
    public async Task Stop_Stopped_NoQuestion()
    {
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "stopped" };
        gateway.SnapshotSequence.Enqueue(gateway.Snapshot with { SessionState = "stopped" });
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);

        var asked = 0;
        vm.NotReadyConfirmOverride = (_, _) => { asked++; return false; };

        vm.StopSessionCommand.Execute(null); // явная команда остановки при stopped
        await WaitUntilAsync(() => gateway.InvokeCount("connection.stop") > 0);
        Assert.Equal(0, asked);
        Assert.Equal(1, gateway.InvokeCount("connection.stop"));
    }

    [Fact]
    public async Task Stop_Running_ConfigNotReady_Question()
    {
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot); // Readiness нет — конфигурация не готова

        (string Action, string? State)? asked = null;
        vm.NotReadyConfirmOverride = (action, state) => { asked = (action, state); return false; }; // «Нет» — не останавливаем

        vm.ToggleConnectCommand.Execute(null);

        Assert.Equal(("остановить сеанс", "running"), asked); // сеанс работает — вопрос задан
        Assert.Equal(0, gateway.InvokeCount("connection.stop"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(condition(), "Условие не выполнено за отведённое время.");
    }
}