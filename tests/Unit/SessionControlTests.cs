using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 1: управление сеансом — явные намерения, устаревшие нажатия, двойное нажатие,
/// гонка с обновлением снимка. Критерии приёмки docs/ui-plan.md, раздел 1.
/// </summary>
public class SessionControlTests
{
    private static MainViewModel NewVm(FakeGateway gateway) => new(gateway, @"C:\data", @"C:\data");

    [Fact]
    public void StaleConnect_WhenRunning_ZeroStops()
    {
        // Вид отрисован без ядра («Подключиться к ядру»); затем состояние сменилось на running,
        // меню не обновлялось. Устаревшее нажатие отменяется — ноль вызовов остановки.
        var gateway = new FakeGateway { IsConnected = false, State = CoreConnectionState.Disconnected };
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal("Подключиться к ядру", vm.ConnectButtonText);

        gateway.IsConnected = true;
        gateway.State = CoreConnectionState.Connected;
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };

        vm.ToggleConnectCommand.Execute(null);

        Assert.Equal(0, gateway.InvokeCount("connection.stop"));
        Assert.Equal(0, gateway.StopAsyncCalls);
        Assert.Equal(0, gateway.InvokeCount("connection.start"));
    }

    [Fact]
    public void ConnectCore_WhenRunning_ZeroStops()
    {
        // Трей при running: пункт «Подключиться к ядру» не вызывает остановку сеанса.
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        var vm = NewVm(gateway);

        vm.ConnectCoreCommand.Execute(null);

        Assert.Equal(0, gateway.StopAsyncCalls);
        Assert.Equal(0, gateway.InvokeCount("connection.stop"));
        Assert.Contains("уже подключено", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoublePress_StartSession_SingleCall()
    {
        // Двойное нажатие: идущая операция блокирует повтор, второй connection.start не уходит.
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "stopped" };
        gateway.SnapshotSequence.Enqueue(gateway.Snapshot with { SessionState = "running" });
        var tcs = new TaskCompletionSource<JsonNode?>();
        gateway.InvokeHandler = (method, _) => method == "connection.start"
            ? (Task<JsonNode?>)tcs.Task
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        var vm = NewVm(gateway);

        vm.StartSessionCommand.Execute(null);
        Assert.True(vm.IsBusy);
        vm.StartSessionCommand.Execute(null);
        Assert.Equal(1, gateway.InvokeCount("connection.start"));

        tcs.SetResult(new JsonObject { ["ok"] = true });
        await WaitUntilAsync(() => !vm.IsBusy);
        Assert.Equal(1, gateway.InvokeCount("connection.start"));
    }

    [Fact]
    public async Task SnapshotUpdate_OperationInProgress_DoesNotBypassBusy()
    {
        // Гонка: операция идёт, снимок обновился до running — повтор основного действия блокируется,
        // подпись показывает идущую операцию («Запускаем…»), connection.stop не уходит.
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "stopped" };
        gateway.SnapshotSequence.Enqueue(gateway.Snapshot with { SessionState = "running" });
        var tcs = new TaskCompletionSource<JsonNode?>();
        gateway.InvokeHandler = (method, _) => method == "connection.start"
            ? (Task<JsonNode?>)tcs.Task
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        var vm = NewVm(gateway);

        vm.StartSessionCommand.Execute(null);
        Assert.True(vm.IsBusy);

        vm.ApplySnapshot(gateway.Snapshot with { SessionState = "running" });
        Assert.Equal("Запускаем…", vm.ConnectButtonText);

        vm.ToggleConnectCommand.Execute(null); // IsBusy → no-op
        Assert.Equal(0, gateway.InvokeCount("connection.stop"));
        Assert.Equal(0, gateway.StopAsyncCalls);

        tcs.SetResult(new JsonObject { ["ok"] = true });
        await WaitUntilAsync(() => !vm.IsBusy);
    }

    [Fact]
    public void StopSession_WhenStopped_NoStartAndNoOpposite()
    {
        // «Остановить сеанс» при stopped: команда не переключается на запуск.
        var gateway = new FakeGateway { IsConnected = true };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "stopped" };
        gateway.SnapshotSequence.Enqueue(gateway.Snapshot); // stop → stopped (терминальное)
        var vm = NewVm(gateway);

        vm.StopSessionCommand.Execute(null);

        Assert.Equal(1, gateway.InvokeCount("connection.stop"));
        Assert.Equal(0, gateway.InvokeCount("connection.start"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(condition(), "Условие не выполнено за отведённое время.");
    }
}