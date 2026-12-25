using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Application.State;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 15a: подпись кнопки подключения (никогда «Занят…»), сброс IsBusy после подключения,
/// пилюли из реальных данных ядра (state.get + core.health + settings.get).
/// </summary>
public class Stage15aTests
{
    // --- Дефект 1: кнопка подключения ---

    [Theory]
    [InlineData(false, false, null, "Подключить")]
    [InlineData(false, false, "stopped", "Подключить")]
    // Этап 15b: во время операции кнопка показывает действие («Подключение…/Запуск…/Остановка…»).
    [InlineData(false, true, null, "Подключение…")]
    [InlineData(true, true, "stopped", "Запуск…")]
    [InlineData(true, true, "running", "Остановка…")]
    [InlineData(true, false, "running", "Остановить сеанс")]
    [InlineData(true, false, "degraded", "Остановить сеанс")]
    [InlineData(true, false, "stopped", "Запустить сеанс")]
    [InlineData(true, false, "recovery", "Запустить сеанс")]
    [InlineData(true, false, null, "Запустить сеанс")] // нет данных — не «Занят…»
    [InlineData(true, false, "starting", "Запустить сеанс")] // переходное — обработает ToggleConnect
    public void ConnectButtonLabel_NeverShowsBusy(bool connected, bool busy, string? state, string expected)
    {
        Assert.Equal(expected, MainViewModel.ConnectButtonLabel(connected, busy, state));
        Assert.NotEqual("Занят…", MainViewModel.ConnectButtonLabel(connected, busy, state));
    }

    [Fact]
    public void ToggleConnect_WhenCoreAbsent_ResetsIsBusy()
    {
        // Демон не запущен: ConnectAsync фейка завершается штатно — IsBusy обязан вернуться к false.
        var gateway = new FakeGateway { IsConnected = false, State = CoreConnectionState.Disconnected };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        Assert.False(vm.IsBusy);
        Assert.True(vm.ToggleConnectCommand.CanExecute(null));
        vm.ToggleConnectCommand.Execute(null);
        Assert.False(vm.IsBusy);
        Assert.Equal("Подключить", vm.ConnectButtonText);
    }

    // --- Дефект 8: пилюли из реальных данных ---

    [Theory]
    [InlineData("running", "запущен", StatusKind.Ok)]
    [InlineData("stopped", "остановлен", StatusKind.Off)]
    [InlineData("starting", "запускается", StatusKind.Warn)]
    [InlineData("degraded", "деградация", StatusKind.Error)]
    [InlineData(null, "нет данных", StatusKind.Unknown)]
    public void SessionBadge_MapsRawState(string? raw, string value, StatusKind kind)
    {
        var badge = StatusBadges.Session(raw);
        Assert.Equal("Сеанс", badge.Name);
        Assert.Equal(value, badge.Value);
        Assert.Equal(kind, badge.Kind);
    }

    [Fact]
    public void CaptureBadge_SelectedModeOrNotSet()
    {
        Assert.Equal("не задан", StatusBadges.Capture(null).Value);
        Assert.Equal(StatusKind.Off, StatusBadges.Capture("").Kind);
        var badge = StatusBadges.Capture("tun_split");
        Assert.Equal("выбран: tun_split", badge.Value);
    }

    [Fact]
    public void ModeBadge_ModeFirstThenPreset()
    {
        Assert.Equal("tun_full", StatusBadges.Mode("tun_full", "automatic").Value);
        Assert.Equal("automatic", StatusBadges.Mode(null, "automatic").Value);
        Assert.Equal("—", StatusBadges.Mode(null, null).Value);
        Assert.Equal(StatusKind.Unknown, StatusBadges.Mode(null, null).Kind);
    }

    // --- Дефект 8: monitor берёт состояние сеанса из core.health, пресет — из settings ---

    [Fact]
    public async Task Monitor_SessionStateFallsBackToHealth_PresetFromSettings()
    {
        var gateway = new FakeGateway { InvokeHandler = MonitorHandler };
        // Свежий профиль: state.get не даёт состояние сеанса (data={}).
        gateway.Snapshot = gateway.Snapshot with { SessionState = null };
        var monitor = new CoreMonitor(gateway, new SystemClock());
        await monitor.RefreshAsync(CancellationToken.None);
        Assert.Equal("stopped", monitor.Current.SessionState);
        Assert.Equal("automatic", monitor.Current.AutomationPreset);
        Assert.Equal("tun_split", monitor.Current.Capture?.SelectedMode);
    }

    [Fact]
    public async Task Monitor_StateGetSessionStateWins()
    {
        var gateway = new FakeGateway { InvokeHandler = MonitorHandler };
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        var monitor = new CoreMonitor(gateway, new SystemClock());
        await monitor.RefreshAsync(CancellationToken.None);
        Assert.Equal("running", monitor.Current.SessionState);
    }

    private static Task<JsonNode?> MonitorHandler(string method, JsonObject? parameters)
    {
        JsonNode? result = method switch
        {
            "core.health" => new JsonObject
            {
                ["status"] = "ok",
                ["session"] = new JsonObject { ["state"] = "stopped" },
                // Контракт core.health: platform.resources присутствует (даже пустой).
                ["platform"] = new JsonObject { ["resources"] = new JsonArray() },
            },
            "settings.get" => parameters?["keys"] is not null
                ? new JsonObject()
                : new JsonObject
                {
                    ["settings"] = new JsonObject
                    {
                        ["capture_mode"] = "tun_split",
                        ["automation"] = new JsonObject { ["preset"] = "automatic" },
                    },
                },
            _ => new JsonObject(),
        };
        return Task.FromResult<JsonNode?>(result);
    }
}