using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Components;
using BypassTray.Application.Core;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C2: мастер — запуск демона на шаге «Проверка» (п.2), честный источник
/// «Использовать» (п.3), подключение после «Открыть Bypass Tray» (п.4).
/// Фейковый шлюз: ConnectThrow/RelaunchHandler — без реальных процессов и сокетов.
/// </summary>
public class PackageC2WizardTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
            try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    /// <summary>Ядро health/routing/modules для проверки после запуска демона.</summary>
    private static FakeGateway HealthyGateway() => new()
    {
        InvokeHandler = (method, _) => method switch
        {
            "core.health" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["readiness"] = new JsonObject
                {
                    ["storage"] = true,
                    ["worker"] = true,
                    ["api"] = true,
                    ["executor"] = new JsonObject { ["state"] = "ready" },
                },
            }),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["tun"] = new JsonObject { ["observed"] = "up" },
            }),
            "modules.list" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["modules"] = new JsonArray(new JsonObject { ["id"] = "zapret2" }),
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        },
    };

    // ================= п.2: «Проверка» умеет запускать демон =================

    [Fact]
    public async Task CheckConnection_DaemonNotRunning_LaunchesDaemon_AndChecksForReal()
    {
        var gateway = HealthyGateway();
        gateway.IsConnected = false;
        gateway.ConnectThrow = new CoreDaemonNotRunningException(
            "Демон ядра не запущен: endpoint.json не найден в каталоге", null);
        gateway.RelaunchHandler = _ =>
        {
            gateway.IsConnected = true; // запуск демона дал подключение — проверка идёт по-настоящему
            return Task.CompletedTask;
        };
        var vm = new WizardViewModel(gateway, @"C:\data", @"C:\data", new ClientSettings());

        await vm.RunCheckConnectionAsync();

        Assert.Equal(1, gateway.RelaunchDaemonCalls); // запуск вызван, а не «можно запустить: …»
        Assert.Contains(vm.CheckRows, r => r.Name == "хранилище" && r.Severity == WizardCheckSeverity.Ok);
        Assert.Contains(vm.CheckRows, r => r.Name == "исполнитель");
        Assert.Contains("Проверка завершена", vm.StatusText);
        Assert.DoesNotContain(vm.CheckRows, r => r.Name == "демон"); // проверка прошла — строки отказа нет
    }

    [Fact]
    public async Task CheckConnection_LaunchFails_StdErrTextInDaemonRow_DoesNotBlockNext()
    {
        var gateway = HealthyGateway();
        gateway.IsConnected = false;
        gateway.ConnectThrow = new CoreDaemonNotRunningException("endpoint.json не найден", null);
        gateway.RelaunchHandler = _ => Task.FromException(
            new InvalidOperationException("демон завершился при запуске: другой экземпляр демона уже работает"));
        var vm = new WizardViewModel(gateway, @"C:\data", @"C:\data", new ClientSettings());

        await vm.RunCheckConnectionAsync();

        Assert.Equal(1, gateway.RelaunchDaemonCalls);
        var daemonRow = Assert.Single(vm.CheckRows, r => r.Name == "демон");
        Assert.Equal(WizardCheckSeverity.Error, daemonRow.Severity);
        Assert.Contains("другой экземпляр демона", daemonRow.Detail); // stderr демона — честный текст
        Assert.Contains("можно продолжить", vm.StatusText); // «Далее» не блокируется
    }

    // ================= п.3: Source «Использовать» честный =================

    [Fact]
    public void ComponentRows_FromHit_KeepsFoundSource()
    {
        var hit = new ComponentHit(ComponentCatalog.Xray, true, @"C:\xray.exe",
            ComponentSource.TypicalDirectory, null, null, null);

        var row = WizardComponentRows.FromHit(ComponentCatalog.ById(ComponentCatalog.Xray)!, hit, new ClientSettings());

        Assert.Equal(ComponentSource.TypicalDirectory, row.Source);
        Assert.Equal("типовые каталоги установки", row.SourceText);
    }

    [Fact]
    public async Task WizardAdopt_FoundComponent_NotManualSource()
    {
        var dataDir = TempDir("BypassTrayC2Data-");
        var componentsDir = TempDir("BypassTrayC2Comp-");
        var exe = Path.Combine(dataDir, "xray.exe");
        File.WriteAllText(exe, "fake-xray");

        var locator = new FakeLocator(
            new ComponentHit(ComponentCatalog.Xray, true, exe, ComponentSource.TypicalDirectory, null, null, null));
        var settings = new ClientSettings();
        var vm = new WizardViewModel(new FakeGateway(), dataDir, dataDir, settings,
            locator, new ComponentInstaller(componentsDir));

        await vm.ScanComponentsAsync();
        await vm.RunAdoptAsync(ComponentCatalog.Xray);

        var record = Assert.Single(settings.Components.Installed, r => r.Id == ComponentCatalog.Xray);
        Assert.NotEqual("ручной выбор", record.Source); // «Использовать» не приписывает ручной выбор
        Assert.Equal("типовые каталоги установки", record.Source); // источник поиска сохранён
    }

    [Fact]
    public async Task WizardAdopt_ManualPick_StillManualSource()
    {
        // «Указать файл…» — по-прежнему ручной выбор (честно: файл выбран руками).
        var dataDir = TempDir("BypassTrayC2Data-");
        var componentsDir = TempDir("BypassTrayC2Comp-");
        var exe = Path.Combine(dataDir, "xray.exe");
        File.WriteAllText(exe, "fake-xray");
        var settings = new ClientSettings();
        var vm = new WizardViewModel(new FakeGateway(), dataDir, dataDir, settings,
            new FakeLocator(), new ComponentInstaller(componentsDir));

        await vm.ComponentFilePickedAsync(ComponentCatalog.Xray, exe);

        var record = Assert.Single(settings.Components.Installed, r => r.Id == ComponentCatalog.Xray);
        Assert.Equal("ручной выбор", record.Source);
    }

    // ================= п.4: подключение после мастера =================

    [Fact]
    public async Task ConnectAfterWizard_InitiatesConnectPass_Once()
    {
        var gateway = new FakeGateway { IsConnected = false, ConnectAsyncMarksConnected = true };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");

        await vm.ConnectAfterWizardAsync();
        Assert.Equal(1, gateway.ConnectAsyncCalls); // попытка подключения после мастера

        await vm.ConnectAfterWizardAsync();
        Assert.Equal(1, gateway.ConnectAsyncCalls); // одна попытка за сессию
    }

    [Fact]
    public void ConnectAfterWizard_UserDisconnected_NoPass()
    {
        // Офлайн-режим: пользователь отключился — подключение не навязывается (прежнее поведение).
        var gateway = new FakeGateway { UserDisconnected = true };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");

        vm.ConnectAfterWizardAsync();

        Assert.Equal(0, gateway.ConnectAsyncCalls);
    }

    [Fact]
    public void Wizard_Finish_SetsCompletedViaFinish_Skip_DoesNot()
    {
        var finishSettings = new ClientSettings();
        var finishVm = new WizardViewModel(new FakeGateway(), @"C:\data", @"C:\data", finishSettings);
        finishVm.FinishCommand.Execute(null);
        Assert.True(finishSettings.OnboardingCompleted);
        Assert.True(finishVm.CompletedViaFinish); // «Открыть Bypass Tray» — App инициирует подключение

        var skipSettings = new ClientSettings();
        var skipVm = new WizardViewModel(new FakeGateway(), @"C:\data", @"C:\data", skipSettings);
        skipVm.NextCommand.Execute(null); // Core
        skipVm.NextCommand.Execute(null); // Components
        skipVm.SkipCommand.Execute(null); // «Пропустить»
        Assert.True(skipSettings.OnboardingCompleted);
        Assert.False(skipVm.CompletedViaFinish); // после пропуска — прежнее поведение
    }

    /// <summary>Фейковый поиск компонентов: один заданный хит, остальные — не найдены.</summary>
    private sealed class FakeLocator(params ComponentHit[] hits) : IComponentLocator
    {
        public Task<IReadOnlyList<ComponentHit>> SearchAsync(
            ComponentSearchOptions options, IProgress<ComponentSearchProgress>? progress,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ComponentHit>>(
                [.. ComponentCatalog.All.Select(spec =>
                    hits.FirstOrDefault(h => h.ComponentId == spec.Id) ?? ComponentHit.NotFound(spec.Id))]);

        public Task<ComponentHit> SearchOneAsync(
            string componentId, ComponentSearchOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(hits.FirstOrDefault(h => h.ComponentId == componentId)
                ?? ComponentHit.NotFound(componentId));
    }
}