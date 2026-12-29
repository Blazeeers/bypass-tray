using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Application.State;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C2 (п.5): core-components перескладываются перед connection.start
/// (PrepareResult — шов ComponentsPrepareOverride; не Ready — start не отправляется);
/// ошибка EXECUTOR_START_FAILED / node_config_invalid — текст с подсказкой про nodes.json.
/// </summary>
public class PackageC2SessionPrepareTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(20);
        Assert.True(condition(), $"условие не выполнено за {timeoutMs} мс");
    }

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
    public async Task StartSession_PrepareResult_BeforeConnectionStart()
    {
        var log = new List<string>();
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) =>
            {
                log.Add(method);
                return Task.FromResult<JsonNode?>(new JsonObject { ["accepted"] = true });
            },
        };
        gateway.SnapshotSequence.Enqueue(SnapshotWith("running")); // конечное состояние для start
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        vm.ComponentsPrepareOverride = (dataDir, _) =>
        {
            log.Add("prepare:" + dataDir);
            return new PreparedResult(@"C:\data\core-components", true, null);
        };

        vm.StartSessionCommand.Execute(null); // async void — ждём отправки connection.start

        await WaitUntilAsync(() => gateway.InvokeCount("connection.start") == 1);
        Assert.Equal("prepare:C:\\data", log[0]); // перескладка ДО connection.start
        Assert.Equal("connection.start", log[1]);
    }

    [Fact]
    public async Task StartSession_PrepareNotReady_ConnectionStartNotSent()
    {
        var gateway = new FakeGateway();
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        vm.ComponentsPrepareOverride = (_, _) =>
            new PreparedResult(null, false, "нет доступа к каталогу компонентов");

        vm.StartSessionCommand.Execute(null);

        await WaitUntilAsync(() => vm.StatusMessage?.Contains("не подготовлены") == true);
        Assert.Equal(0, gateway.InvokeCount("connection.start")); // start не отправлен
        Assert.Contains("connection.start не отправлен", vm.StatusMessage);
        Assert.Contains("нет доступа к каталогу компонентов", vm.StatusMessage); // причина видна
    }

    [Fact]
    public async Task StartSession_ExecutorStartFailed_NodeConfigInvalid_HintInMessage()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (_, _) => Task.FromException<JsonNode?>(new CoreCallException(new CoreErrorInfo(
                -32002, "EXECUTOR_START_FAILED", "исполнитель не подтвердил запуск",
                CoreErrorCategory.Unknown, "node_config_invalid", null, null))),
        };
        var controller = new SessionController(gateway, new SystemClock());

        var result = await controller.StartAsync(CancellationToken.None);

        Assert.Equal(SessionCommandOutcome.Error, result.Outcome);
        Assert.Contains("nodes.json лежит в каталоге данных", result.Message);
        Assert.Contains("компоненты перескладываются", result.Message);
    }
}