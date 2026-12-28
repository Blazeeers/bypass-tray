using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.Application.State;
using BypassTray.App;
using BypassTray.App.ViewModels;
using BypassTray.Ipc.Transport;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет 6 ТЗ: диагностика health (свежесть/устаревание/«off» не сбой/время проверки),
/// плитка «Модули» (реальные данные из IPC, конкретная причина), пилюля «Захват» (три текста),
/// пустая плитка «Действие» (подпись, не пустая кнопка), счётчик вызовов health (без новых циклов).
/// Фейковый шлюз + управляемое время (Describe принимает now явно).
/// </summary>
public class Package6DiagnosticsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static HealthReportEntry Entry(string id, string state, string detail = "", long? atMs = 60_000, string? path = null) =>
        new(id, path, state, detail, atMs, null);

    // --- 1. Свежий ok → ok; свежий bad → bad + причина; устаревший → устарело, не bad ---

    [Fact]
    public void Describe_FreshOk_OkWithReason()
    {
        var d = HealthDiagnostics.Describe(Entry("youtube", "ok", "проба 128KiB", Now.ToUnixTimeMilliseconds()), Now, null, null);
        Assert.Equal(CheckState.Ok, d.State);
        Assert.Contains("проба успешна", d.Reason);
        Assert.Contains("проба 128KiB", d.Reason);
        Assert.Contains("проверено", d.TimeText);
    }

    [Fact]
    public void Describe_FreshBad_ConfirmedFailureWithReason()
    {
        var d = HealthDiagnostics.Describe(
            Entry("vpn", "bad", "данные VPN не подтверждены", Now.ToUnixTimeMilliseconds()), Now, null, null);
        Assert.Equal(CheckState.Error, d.State);
        Assert.Contains("подтверждённый сбой", d.Reason);
        Assert.Contains("данные VPN не подтверждены", d.Reason);
    }

    [Fact]
    public void Describe_StaleGeneration_NotBadButStale()
    {
        var d = HealthDiagnostics.Describe(
            Entry("vpn", "bad", "данные VPN не подтверждены", Now.ToUnixTimeMilliseconds()),
            Now, generationAtFetch: 3, currentGeneration: 4);
        Assert.NotEqual(CheckState.Error, d.State);
        Assert.Equal(CheckState.NotTested, d.State);
        Assert.Contains("устарел", d.Reason);
        Assert.Contains("сеанс сменился", d.Reason);
    }

    [Fact]
    public void Describe_OldOkGeneration_StaleNotOk()
    {
        var d = HealthDiagnostics.Describe(
            Entry("youtube", "ok", "", Now.ToUnixTimeMilliseconds()), Now, generationAtFetch: 3, currentGeneration: 5);
        Assert.NotEqual(CheckState.Ok, d.State);
        Assert.Contains("устарел", d.Reason);
    }

    // --- 2. Ответ прошлого сеанса отброшен; восстановление после успешной пробы ---

    [Fact]
    public void Describe_PreviousSessionResponse_Dropped()
    {
        // generationAtFetch=3 (отчёт взят при сеансе 3), текущий сеанс 4 — ответ не окрашивает текущий статус.
        var d = HealthDiagnostics.Describe(Entry("discord", "ok", "", Now.ToUnixTimeMilliseconds()), Now, 3, 4);
        Assert.Equal(CheckState.NotTested, d.State);
        Assert.Contains("устарел", d.Reason);
    }

    [Fact]
    public void Describe_RecoveryAfterOkProbe_UpdatesStatus()
    {
        var bad = HealthDiagnostics.Parse(Json("report", new JsonObject
        {
            ["items"] = new JsonArray(Json("id", "vpn", "state", "bad", "detail", "сбой", "at_ms", Now.ToUnixTimeMilliseconds())),
        }));
        var ok = HealthDiagnostics.Parse(Json("report", new JsonObject
        {
            ["items"] = new JsonArray(Json("id", "vpn", "state", "ok", "detail", "проба", "at_ms", Now.ToUnixTimeMilliseconds())),
        }));
        Assert.Equal(CheckState.Error, HealthDiagnostics.Describe(bad.Items[0], Now, null, null).State);
        Assert.Equal(CheckState.Ok, HealthDiagnostics.Describe(ok.Items[0], Now, null, null).State);
    }

    [Fact]
    public void Describe_ReportNotFresh_StaleByFlag()
    {
        var report = HealthDiagnostics.Parse(new JsonObject
        {
            ["report"] = new JsonObject { ["items"] = new JsonArray(Json("id", "vpn", "state", "ok", "at_ms", Now.ToUnixTimeMilliseconds())) },
            ["fresh"] = false,
        });
        Assert.Equal(CheckState.NotTested, HealthDiagnostics.Describe(report.Items[0], Now, null, null, reportFresh: false).State);
        Assert.Contains("устарел", HealthDiagnostics.Describe(report.Items[0], Now, null, null, reportFresh: false).Reason);
    }

    // --- 3. Отсутствие проверки; компонент запущен, но проба bad ---

    [Fact]
    public void Describe_NoCheckPerformed_NotTestedWithReason()
    {
        var warn = HealthDiagnostics.Describe(Entry("deepseek", "warn", "проба не реализована", Now.ToUnixTimeMilliseconds(), path: "none"), Now, null, null);
        Assert.Equal(CheckState.NotTested, warn.State);
        Assert.Contains("проверка не выполнялась", warn.Reason);
        Assert.Contains("проба не реализована", warn.Reason);
        Assert.True(HealthDiagnostics.Parse(null).Items.Count == 0);
        Assert.True(HealthDiagnostics.Parse(new JsonObject()).Items.Count == 0);
    }

    [Fact]
    public void Describe_ComponentRunningButProbeBad_NotClaimedHealthy()
    {
        // Сеанс running (xray запущен), но проба bad: не «VPN исправен», причина показана.
        var d = HealthDiagnostics.Describe(
            Entry("vpn", "bad", "данные VPN не подтверждены", Now.ToUnixTimeMilliseconds()), Now, null, null);
        Assert.NotEqual(CheckState.Ok, d.State);
        Assert.Contains("данные VPN не подтверждены", d.Reason);
    }

    // --- 4. «off»: отключён настройкой — не сбой; без подтверждения — честная формулировка ---

    [Fact]
    public void Describe_OffDisabledByConfig_NotFailure()
    {
        var d = HealthDiagnostics.Describe(Entry("zapret", "bad", "off", Now.ToUnixTimeMilliseconds()), Now, null, null, disabledByConfig: true);
        Assert.Equal(CheckState.Disabled, d.State);
        Assert.Contains("отключён настройкой", d.Reason);
        Assert.NotEqual(CheckState.Error, d.State);
    }

    [Fact]
    public void Describe_OffWithoutConfigEvidence_HonestReason()
    {
        var d = HealthDiagnostics.Describe(Entry("tgwsproxy", "bad", "off", Now.ToUnixTimeMilliseconds()), Now, null, null, disabledByConfig: false);
        Assert.Equal(CheckState.Disabled, d.State);
        Assert.Contains("ядро не различает", d.Reason);
    }

    [Fact]
    public void Describe_OffButObservedRunning_DiscrepancyNoted()
    {
        var d = HealthDiagnostics.Describe(Entry("zapret", "bad", "off", Now.ToUnixTimeMilliseconds()), Now, null, null, observedRunning: true);
        Assert.Contains("расхождение", d.Reason);
        Assert.Contains("running", d.Reason);
    }

    // --- 5. Время проверки: только из at_ms; своё время получения не подставляем ---

    [Fact]
    public void Describe_NoAtMs_UnknownTimeNotSubstituted()
    {
        var d = HealthDiagnostics.Describe(Entry("vpn", "ok", "", atMs: null), Now.AddHours(5), null, null);
        Assert.Equal(HealthDiagnostics.UnknownTime, d.TimeText);
        Assert.DoesNotContain("проверено", d.TimeText);
    }

    [Fact]
    public void AgeText_UsesCoreTime()
    {
        Assert.Contains("проверено", HealthDiagnostics.AgeText(Now.AddMinutes(-2).ToUnixTimeMilliseconds(), Now));
        Assert.Equal(HealthDiagnostics.UnknownTime, HealthDiagnostics.AgeText(null, Now));
        Assert.Equal(HealthDiagnostics.UnknownTime, HealthDiagnostics.AgeText(0, Now));
    }

    // --- 6. Разбор: фактический формат ядра (items[]) и старый формат ---

    [Fact]
    public void Parse_RealCoreFormat_ItemsWithTimeAndFresh()
    {
        var report = HealthDiagnostics.Parse(new JsonObject
        {
            ["report"] = new JsonObject
            {
                ["at_ms"] = Now.ToUnixTimeMilliseconds(),
                ["fresh_until_ms"] = Now.AddMinutes(10).ToUnixTimeMilliseconds(),
                ["items"] = new JsonArray(
                    Json("id", "vpn", "path", "proxy", "state", "bad", "detail", "данные VPN не подтверждены", "at_ms", Now.ToUnixTimeMilliseconds()),
                    Json("id", "youtube", "path", "direct", "state", "bad", "detail", "цель недоступна", "at_ms", Now.AddMinutes(-30).ToUnixTimeMilliseconds())),
            },
            ["fresh"] = true,
        });
        Assert.Equal(2, report.Items.Count);
        Assert.Equal("vpn", report.Items[0].Id);
        Assert.Equal("bad", report.Items[0].State);
        Assert.Equal("proxy", report.Items[0].Path);
        Assert.NotNull(report.Items[0].AtMs);
        Assert.Equal(true, report.Fresh);
        Assert.NotNull(report.ReportAtMs);
    }

    [Fact]
    public void Parse_LegacyFormat_StillWorks()
    {
        var report = HealthDiagnostics.Parse(new JsonObject
        {
            ["report"] = new JsonObject
            {
                ["dns"] = new JsonObject { ["status"] = "ok", ["detail"] = "42ms" },
                ["tun"] = new JsonObject { ["status"] = "bad", ["detail"] = "нет прав" },
            },
        });
        Assert.Equal(2, report.Items.Count);
        Assert.Equal("ok", report.Items.Single(i => i.Id == "dns").State);
        Assert.Null(report.Items.Single(i => i.Id == "tun").AtMs);
    }

    // --- 7. Счётчик вызовов health: без новых циклов (существующая частота) ---

    [Fact]
    public async Task Monitor_HealthCalls_NoMoreThanBeforeFix()
    {
        var gateway = new FakeGateway();
        var monitor = new CoreMonitor(gateway, new SystemClock());
        for (var i = 0; i < 3; i++)
            await monitor.RefreshAsync(CancellationToken.None);
        // Один core.health на цикл опроса — правки не добавили вызовов.
        Assert.Equal(3, gateway.InvokeCount("core.health"));
    }

    [Fact]
    public async Task RefreshHealth_SingleHealthGet_NoExtraCoreHealth()
    {
        var gateway = new FakeGateway { InvokeHandler = HealthHandler };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        vm.RefreshHealthCommand.Execute(null);
        Assert.Equal(1, gateway.InvokeCount("health.get"));
        Assert.Equal(0, gateway.InvokeCount("core.health"));
    }

    [Fact]
    public async Task ModulesTile_NoHealthCalls()
    {
        var gateway = new FakeGateway { InvokeHandler = ModulesHandler };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        await vm.RefreshModulesTileAsync();
        Assert.Equal(0, gateway.InvokeCount("core.health"));
        Assert.Equal(0, gateway.InvokeCount("health.get"));
    }

    // --- 8. Строки «Проверков» из health.get: состояние + причина + время (VM-связка) ---

    [Fact]
    public async Task CheckRows_FromHealthGet_StatesAndReasons()
    {
        var gateway = new FakeGateway { InvokeHandler = HealthHandler };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        vm.RefreshHealthCommand.Execute(null);

        var rows = vm.CheckResultRows;
        var vpn = rows.Single(r => r.Target == "vpn");
        Assert.Equal(CheckState.Error, vpn.State);
        Assert.Contains("подтверждённый сбой", vpn.Reason);
        Assert.Contains("проверено", vpn.Time);

        var zapret = rows.Single(r => r.Target == "zapret");
        Assert.Equal(CheckState.Disabled, zapret.State); // «off» — не сбой
        Assert.Contains("ядро не различает", zapret.Reason);

        var youtube = rows.Single(r => r.Target == "youtube");
        Assert.Equal(CheckState.Ok, youtube.State);
        Assert.Contains("проба успешна", youtube.Reason);
    }

    // --- 9. Плитка «Модули»: реальные данные из IPC; без данных — конкретная причина ---

    [Fact]
    public async Task ModulesTile_WithCoreData_RealLines()
    {
        var gateway = new FakeGateway { InvokeHandler = ModulesHandler };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        await vm.RefreshModulesTileAsync();

        Assert.Contains("zapret", vm.DashboardModulesText);
        Assert.Contains("готов", vm.DashboardModulesText);
        Assert.Contains("процесс: запущен", vm.DashboardModulesText);
        Assert.DoesNotContain("Нет данных.", vm.DashboardModulesText);
    }

    [Fact]
    public async Task ModulesTile_EmptyList_SpecificReason()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "modules.list"
                ? Task.FromResult<JsonNode?>(new JsonObject { ["modules"] = new JsonArray() })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        await vm.RefreshModulesTileAsync();
        Assert.Contains("модули не установлены", vm.DashboardModulesText);
    }

    [Fact]
    public async Task ModulesTile_CallError_SpecificReason()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "modules.list"
                ? Task.FromException<JsonNode?>(new CoreCallException(
                    CoreErrorClassifier.Classify(new RpcErrorInfo(-32000, "модули недоступны", null))))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        await vm.RefreshModulesTileAsync();
        Assert.Contains("ядро не отдаёт список модулей", vm.DashboardModulesText);
        Assert.Contains("модули недоступны", vm.DashboardModulesText);
    }

    [Fact]
    public async Task ModulesTile_Disconnected_SpecificReason()
    {
        var gateway = new FakeGateway { IsConnected = false };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        await vm.RefreshModulesTileAsync();
        Assert.Equal("ядро не подключено", vm.DashboardModulesText);
    }

    // --- 10. Пилюля «Захват»: три текста (заполнено / прокси включён / ядро не отдаёт) ---

    [Fact]
    public void CaptureBadge_ThreeHonestTexts()
    {
        Assert.Equal("выбран: existing_proxy", StatusBadges.Capture("existing_proxy").Value);
        var withProxy = StatusBadges.Capture(null, "системный прокси включён (ProxyServer=127.0.0.1:8080)", coreConnected: true);
        Assert.Contains("ProxyServer=127.0.0.1:8080", withProxy.Value);
        Assert.Contains("ядром не заявлен", withProxy.Value);
        Assert.Equal("не задан (ядро не отдаёт режим захвата)", StatusBadges.Capture(null, null, coreConnected: true).Value);
        Assert.Equal("не задан", StatusBadges.Capture(null).Value); // прежний вид без подключения
    }

    [Fact]
    public void SystemProxyReader_SeamReturnsFact()
    {
        SystemProxyReader.ReadFact = () => "системный прокси включён (ProxyServer=127.0.0.1:8080)";
        try
        {
            Assert.Contains("ProxyServer", SystemProxyReader.Read());
        }
        finally
        {
            SystemProxyReader.ReadFact = null;
        }
    }

    // --- 11. Пустая плитка «Действие» при активном профиле: подпись, не пустая кнопка ---

    [Fact]
    public void ActionTiles_EmptyLabeled_AvailableShown()
    {
        var gateway = new FakeGateway();
        var settings = new ClientSettings();
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef
            {
                Id = "p6",
                Name = "П6",
                Items =
                [
                    new DashboardItemDef { InstanceId = "a1", Kind = "action", Span = "compact", Options = { ["actionId"] = "open-servers" } },
                    new DashboardItemDef { InstanceId = "a2", Kind = "action", Span = "compact", Options = { ["actionId"] = "no-such-action" } },
                    new DashboardItemDef { InstanceId = "p1", Kind = "actions", Span = "full", Options = { ["actionIds"] = new JsonArray("open-events") } },
                    new DashboardItemDef { InstanceId = "p2", Kind = "actions", Span = "full", Options = { ["actionIds"] = new JsonArray("no-such-panel") } },
                ],
            },
        ];
        settings.Dashboard.ActiveLayoutId = "p6";
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data", clientSettings: settings);
        // Перестроение плиток через смену соединения (каталог действий строится из CanExecute).
        gateway.IsConnected = false;
        vm.ApplySnapshot(gateway.Snapshot);
        gateway.IsConnected = true;
        vm.ApplySnapshot(gateway.Snapshot);

        var tiles = vm.DashboardTiles;
        Assert.True(tiles.Single(t => t.InstanceId == "a1").HasAction); // доступное действие показано
        Assert.True(tiles.Single(t => t.InstanceId == "a2").IsActionEmpty); // пустая — подпись «нет действий»
        Assert.True(tiles.Single(t => t.InstanceId == "p1").HasActions);
        Assert.True(tiles.Single(t => t.InstanceId == "p2").IsActionsEmpty);
    }

    // --- Помощники ---

    /// <summary>Сборка JsonObject парами «ключ, значение» (ключ — string, значение — любой).</summary>
    private static JsonObject Json(params object[] keyValues)
    {
        var obj = new JsonObject();
        for (var i = 0; i + 1 < keyValues.Length; i += 2)
            obj[(string)keyValues[i]] = keyValues[i + 1] is JsonNode node ? node : JsonValue.Create(keyValues[i + 1]);
        return obj;
    }

    private static Task<JsonNode?> HealthHandler(string method, JsonObject? parameters) =>
        method == "health.get"
            ? Task.FromResult<JsonNode?>(new JsonObject
            {
                ["report"] = new JsonObject
                {
                    ["at_ms"] = Now.ToUnixTimeMilliseconds(),
                    ["items"] = new JsonArray(
                        Json("id", "vpn", "state", "bad", "detail", "данные VPN не подтверждены", "at_ms", Now.AddSeconds(-60).ToUnixTimeMilliseconds()),
                        Json("id", "zapret", "state", "bad", "detail", "off", "at_ms", Now.AddSeconds(-60).ToUnixTimeMilliseconds()),
                        Json("id", "youtube", "state", "ok", "detail", "проба", "at_ms", Now.AddSeconds(-30).ToUnixTimeMilliseconds())),
                },
                ["fresh"] = true,
            })
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

    private static Task<JsonNode?> ModulesHandler(string method, JsonObject? parameters) =>
        method switch
        {
            "modules.list" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["modules"] = new JsonArray(
                    Json("id", "zapret", "version", "1.0", "kind", "builtin", "status", "ready", "enabled", true),
                    Json("id", "tg-ws-proxy", "version", "0.9", "kind", "builtin", "status", "ready", "enabled", true)),
            }),
            "modules.runtime.status" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["modules"] = new JsonArray(Json("module_id", "zapret", "observed", "running")),
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
}