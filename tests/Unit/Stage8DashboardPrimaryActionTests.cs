using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P2-11: кнопка в шапке главной скрыта, когда основное действие — «Настроить»
/// (кнопка верхней панели остаётся единственной); при других действиях видна как раньше.
/// </summary>
public class Stage8DashboardPrimaryActionTests
{
    private static MainViewModel NewVm(FakeGateway gateway) => new(gateway, @"C:\data", @"C:\data");

    private static Task<JsonNode?> Health(bool configReady) => Task.FromResult<JsonNode?>(new JsonObject
    {
        ["status"] = "ok",
        ["readiness"] = new JsonObject { ["config"] = configReady },
        ["session"] = new JsonObject { ["state"] = "stopped" },
        ["platform"] = new JsonObject { ["resources"] = new JsonArray() },
    });

    [Fact]
    public async Task Configure_HidesDashboardButton_OtherAction_ShowsIt()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "core.health"
                ? Health(false)
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var vm = NewVm(gateway);
        await vm.RefreshDataAsync();
        vm.ApplySnapshot(gateway.Snapshot);

        Assert.Equal("Настроить", vm.ConnectButtonText);
        Assert.True(vm.DashboardPrimaryActionHidden);

        // Конфигурация готова, сеанс остановлен: основное действие «Запустить сеанс» — кнопка видна.
        gateway.InvokeHandler = (method, _) => method == "core.health"
            ? Health(true)
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        gateway.Snapshot = gateway.Snapshot with { SessionState = "stopped" };
        await vm.RefreshDataAsync();
        vm.ApplySnapshot(gateway.Snapshot);

        Assert.Equal("Запустить сеанс", vm.ConnectButtonText);
        Assert.False(vm.DashboardPrimaryActionHidden);
    }
}