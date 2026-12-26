using System.Text.Json.Nodes;
using System.Windows.Input;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Settings;
using BypassTray.App;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 15b: дефолтные виджеты при пустых Enabled/Order, видимость всех опций в «Настроить главную»,
/// завершение мастера (флаг + колбэк), обратная связь команды «Запустить сеанс» при BUSY,
/// разбор горячих клавиш окна.
/// </summary>
public class Stage15bTests
{
    // --- Дефект 5: пустые Enabled/Order — все виджеты по умолчанию ---

    [Fact]
    public void EmptyDashboardLists_AllWidgetsVisibleAndOptionsEnabled()
    {
        var settings = new ClientSettings(); // Dashboard.Enabled/Order — пустые списки
        var gateway = new FakeGateway { IsConnected = false, State = CoreConnectionState.Disconnected };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data", clientSettings: settings);
        // Старый список виджетов (совместимость): пустые Enabled/Order — все восемь.
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), vm.DashboardWidgets.Select(w => w.Id));
        // Этап 3А: дефолтный вид — «Простой»; список виджетов — элементы активной раскладки.
        Assert.Equal(["graph"], vm.DashboardTiles.Select(t => t.Kind));
        Assert.All(vm.WidgetOptions, o => Assert.True(o.IsEnabled));
        Assert.Single(vm.WidgetOptions);
    }

    [Fact]
    public void Resolve_EmptyEnabledOrder_CatalogOrder()
    {
        var section = new DashboardSection();
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), DashboardLayout.Resolve(section).Select(w => w.Id));
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), DashboardLayout.ResolveIds(section));
    }

    // --- Дефект 11: завершение мастера помечает настройку и вызывает колбэк ---

    [Fact]
    public void WizardFinish_SetsCompletedAndRaisesFinished()
    {
        var settings = new ClientSettings();
        var gateway = new FakeGateway { IsConnected = false, State = CoreConnectionState.Disconnected };
        var vm = new WizardViewModel(gateway, @"C:\data", @"C:\data", settings);
        var finished = false;
        vm.Finished += () => finished = true;
        vm.FinishCommand.Execute(null);
        Assert.True(settings.OnboardingCompleted);
        Assert.True(finished);
    }

    // --- Дефект 13: «Запустить сеанс» при BUSY (профиль не настроен) даёт тост и строку ошибки ---

    [Fact]
    public async Task StartSession_BusyMissing_ShowsToastAndLastError()
    {
        var gateway = new FakeGateway
        {
            IsConnected = true,
            State = CoreConnectionState.Connected,
            InvokeHandler = (method, _) =>
                method == "connection.start"
                    ? throw FakeGateway.BusyWithMissing("active_profile")
                    : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        Assert.True(vm.StartSessionCommand.CanExecute(null));
        vm.StartSessionCommand.Execute(null);
        await WaitUntilAsync(() => vm.Toasts.Count > 0);
        Assert.Contains(vm.Toasts, t => t.Message.Contains("не хватает", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(vm.LastError);
        Assert.Equal(ScreenId.Profiles, vm.LastErrorScreen);
        Assert.False(vm.IsBusy);
    }

    // --- Дефект 12: горячие клавиши окна (парсер) ---

    [Theory]
    [InlineData(ModifierKeys.Control, Key.D1, 1)]
    [InlineData(ModifierKeys.Alt, Key.D9, 9)]
    [InlineData(ModifierKeys.Control, Key.D0, 10)]
    [InlineData(ModifierKeys.Control, Key.OemMinus, 11)]
    [InlineData(ModifierKeys.Control, Key.OemPlus, 12)]
    public void ParseScreenNumber_ModifiersMapScreens(ModifierKeys modifiers, Key key, int expected) =>
        Assert.Equal(expected, MainWindow.ParseScreenNumber(modifiers, key));

    [Theory]
    [InlineData(ModifierKeys.None, Key.D1)]
    [InlineData(ModifierKeys.Control, Key.F2)]
    [InlineData(ModifierKeys.Shift, Key.D1)]
    public void ParseScreenNumber_NoModifierOrOtherKey_Null(ModifierKeys modifiers, Key key) =>
        Assert.Null(MainWindow.ParseScreenNumber(modifiers, key));

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "условие не выполнено за отведённое время");
    }
}