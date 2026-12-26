using System.Text.Json.Nodes;
using BypassTray.Application.Components;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Testing;
using BypassTray.App.ViewModels;
using BypassTray.Diagnostics.Masking;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 5 «Серверы, модули и диагностика»: три РАЗДЕЛЬНЫХ факта компонента
/// (файлы/процесс/доступность) с «нет данных», различение четырёх состояний проверок
/// (Не проверено/Не поддерживается/Ошибка/Успешно), фильтр событий по времени и важности,
/// инструкция при отсутствии метода записи узлов, маскирование секретов в экспортируемом тексте.
/// UI-независимые части — в VM/чистых функциях.
/// </summary>
public class Stage5Tests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    // ================= Три факта компонента: файлы / процесс / доступность =================

    [Fact]
    public void ComponentFacts_Files_NoDataWhenSearchNotPerformed()
    {
        var fact = ComponentFactsBuilder.BuildFiles(found: false, searchPerformed: false, path: null, sourceText: null);
        Assert.Equal(FactState.NoData, fact.State);
        Assert.Equal("нет данных", fact.Text);
        Assert.NotNull(fact.Reason);
    }

    [Fact]
    public void ComponentFacts_Files_YesWhenFound_NoWhenSearchedAndMissing()
    {
        var found = ComponentFactsBuilder.BuildFiles(true, true, @"C:\app\xray.exe", "PATH");
        Assert.Equal(FactState.Yes, found.State);
        Assert.Contains(@"C:\app\xray.exe", found.Text);

        var missing = ComponentFactsBuilder.BuildFiles(false, true, null, null);
        Assert.Equal(FactState.No, missing.State);
    }

    [Fact]
    public void ComponentFacts_Process_NoDataWhenRuntimeUnavailable()
    {
        // Файловый компонент (xray): контракт состояния процесса не даёт → «нет данных», не «нет».
        var fact = ComponentFactsBuilder.BuildProcess(observed: null, moduleRuntimeAvailable: false);
        Assert.Equal(FactState.NoData, fact.State);
    }

    [Fact]
    public void ComponentFacts_Process_RunningStoppedFromRuntime()
    {
        Assert.Equal(FactState.Yes, ComponentFactsBuilder.BuildProcess("running", true).State);
        Assert.Equal(FactState.Yes, ComponentFactsBuilder.BuildProcess("degraded", true).State);
        Assert.Equal(FactState.No, ComponentFactsBuilder.BuildProcess("stopped", true).State);
        Assert.Equal(FactState.NoData, ComponentFactsBuilder.BuildProcess(null, true).State);
    }

    [Fact]
    public void ComponentFacts_Availability_NoDataWhenNotChecked()
    {
        // Сценарий приёмки «модуль запущен, проверка не проводилась»: доступность — «нет данных».
        var fact = ComponentFactsBuilder.BuildAvailability(checkOk: null, checkReason: "проверка не выполнялась");
        Assert.Equal(FactState.NoData, fact.State);
        Assert.Equal(FactState.Yes, ComponentFactsBuilder.BuildAvailability(true, null).State);
        Assert.Equal(FactState.No, ComponentFactsBuilder.BuildAvailability(false, "отказ").State);
    }

    [Fact]
    public void ComponentFacts_Summary_HasAllThreeFacts()
    {
        var facts = ComponentFactsBuilder.Build(
            found: true, searchPerformed: true, path: @"C:\app\winws.exe", sourceText: "PATH",
            observed: "running", moduleRuntimeAvailable: true,
            checkOk: null, checkReason: "проверка не выполнялась");
        Assert.Equal(FactState.Yes, facts.Files.State);
        Assert.Equal(FactState.Yes, facts.Process.State);
        Assert.Equal(FactState.NoData, facts.Availability.State);
        Assert.Contains("файлы:", facts.Summary);
        Assert.Contains("процесс:", facts.Summary);
        Assert.Contains("доступность:", facts.Summary);
    }

    [Fact]
    public async Task Vm_ComponentCards_ThreeFacts_ServiceModuleProcessFromRuntime()
    {
        // После RefreshModules карточки сервисных модулей получают факт «процесс» из runtime;
        // файловые компоненты — «нет данных» (контракт не даёт состояние процесса).
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "modules.list" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["modules"] = new JsonArray(
                        new JsonObject { ["id"] = "zapret2", ["version"] = "1", ["enabled"] = true },
                        new JsonObject { ["id"] = "tg-ws-proxy", ["version"] = "1", ["enabled"] = true }),
                }),
                "modules.runtime.status" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["modules"] = new JsonArray(
                        new JsonObject { ["module_id"] = "zapret2", ["observed"] = "running" }),
                }),
                "modules.settings.get" => Task.FromResult<JsonNode?>(new JsonObject()),
                "modules.get" => Task.FromResult<JsonNode?>(new JsonObject { ["id"] = "zapret2" }),
                "modules.profiles.list" => Task.FromResult<JsonNode?>(new JsonObject { ["profiles"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            },
        };
        var vm = NewVm(gateway);
        vm.RefreshModulesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ComponentCards.Count > 0);

        var zapret = vm.ComponentCards.Single(c => c.Id == ComponentCatalog.Zapret2);
        Assert.Equal(FactState.Yes, zapret.Facts.Process.State); // zapret2: observed=running
        Assert.Contains("запущен", zapret.Facts.Process.Text);

        var tgws = vm.ComponentCards.Single(c => c.Id == ComponentCatalog.TgWsProxy);
        Assert.Equal(FactState.NoData, tgws.Facts.Process.State); // runtime не вернул tg-ws-proxy

        var xray = vm.ComponentCards.Single(c => c.Id == ComponentCatalog.Xray);
        Assert.Equal(FactState.NoData, xray.Facts.Process.State); // файловый компонент: нет данных
        Assert.Equal(FactState.NoData, xray.Facts.Availability.State); // проверка не выполнялась
    }

    // ================= Четыре состояния проверок =================

    [Fact]
    public void CheckStates_FourDistinctTexts()
    {
        var texts = new[] { CheckState.NotTested, CheckState.NotSupported, CheckState.Error, CheckState.Ok }
            .Select(CheckStateText.Of).ToList();
        Assert.Equal(4, texts.Distinct().Count());
        Assert.Equal("Не проверено", CheckStateText.Of(CheckState.NotTested));
        Assert.Equal("Не поддерживается", CheckStateText.Of(CheckState.NotSupported));
        Assert.Equal("Ошибка", CheckStateText.Of(CheckState.Error));
        Assert.Equal("Успешно", CheckStateText.Of(CheckState.Ok));
    }

    [Fact]
    public void CheckStates_ClassifierFromHealth()
    {
        Assert.Equal(CheckState.Ok, CheckStateClassifier.FromHealthStatus("ok"));
        Assert.Equal(CheckState.Error, CheckStateClassifier.FromHealthStatus("ошибка"));
        Assert.Equal(CheckState.Error, CheckStateClassifier.FromHealthStatus("warn"));
        Assert.Equal(CheckState.NotTested, CheckStateClassifier.FromHealthStatus("нет данных"));
    }

    [Fact]
    public void CheckStates_ClassifierFromMatrix()
    {
        Assert.Equal(CheckState.Ok, CheckStateClassifier.FromMatrixState(MatrixCellState.Ok));
        Assert.Equal(CheckState.Error, CheckStateClassifier.FromMatrixState(MatrixCellState.Failed));
        Assert.Equal(CheckState.NotSupported, CheckStateClassifier.FromMatrixState(MatrixCellState.NotSupported));
        Assert.Equal(CheckState.NotTested, CheckStateClassifier.FromMatrixState(MatrixCellState.NotTested));
    }

    [Fact]
    public void CheckResultRow_Display_HasTargetStateReasonAction()
    {
        var row = CheckStateClassifier.FromHealth("tun", "ошибка", "нет прав", null);
        Assert.Equal(CheckState.Error, row.State);
        Assert.Contains("tun", row.Display);
        Assert.Contains("Ошибка", row.Display);
        Assert.Contains("нет прав", row.FullDisplay);
        Assert.Contains("действие", row.FullDisplay);
    }

    // ================= Фильтр событий по времени и важности =================

    [Fact]
    public void EventSeverity_ClassifierByTopic()
    {
        Assert.Equal(EventSeverity.Error, EventSeverityClassifier.FromTopic("routing.action_required"));
        Assert.Equal(EventSeverity.Error, EventSeverityClassifier.FromTopic("update.aborted"));
        Assert.Equal(EventSeverity.Warning, EventSeverityClassifier.FromTopic("node.changed"));
        Assert.Equal(EventSeverity.Info, EventSeverityClassifier.FromTopic("stats.updated"));
    }

    [Fact]
    public void EventFilter_ByTimeAndSeverity()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = new[]
        {
            new EventRow("routing.action_required", EventSeverity.Error, now.AddMinutes(-1), "seq 1"),   // свежая ошибка
            new EventRow("node.changed", EventSeverity.Warning, now.AddMinutes(-10), "seq 2"),           // предупреждение 10 мин
            new EventRow("stats.updated", EventSeverity.Info, now.AddHours(-2), "seq 3"),                // старое инфо
        };

        var last15 = EventFilterModel.Filter(rows, EventTimeRange.Last15Minutes, null, now);
        Assert.Equal(2, last15.Count); // 1 мин и 10 мин попали, 2 часа — нет

        var errors = EventFilterModel.Filter(rows, EventTimeRange.All, EventSeverity.Error, now);
        Assert.Single(errors);
        Assert.Equal("routing.action_required", errors[0].Topic);

        var all = EventFilterModel.Filter(rows, EventTimeRange.All, null, now);
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task Vm_Events_FilterAppliedToJournal()
    {
        // VM: журнал событий + фильтр по важности (метка времени получения ставится при приёме).
        var gateway = new FakeGateway();
        var vm = NewVm(gateway);
        vm.EventSeverityLabel = "ошибки";
        // Журнал пуст — фильтр не падает, строк нет.
        Assert.Empty(vm.EventRows);
        vm.EventSeverityLabel = "все";
        Assert.Empty(vm.EventRows);
    }

    // ================= Инструкция при отсутствии метода записи узлов =================

    [Fact]
    public void VpnNodesGuide_NoWriteMethod_InstructionsPresent()
    {
        Assert.False(VpnNodesGuide.HasNodeWriteMethod);
        var guide = VpnNodesGuide.CatalogInstructions(@"C:\data");
        Assert.Contains("nodes.json", guide);
        Assert.Contains(@"C:\data", guide);
        Assert.Contains("catalog.update", guide);
        Assert.Contains("Перечитать", guide);
    }

    [Fact]
    public void VpnNodesGuide_EmptyState_ExplainsNoServers()
    {
        var empty = VpnNodesGuide.EmptyStateText(connected: true, dataDir: @"C:\data");
        Assert.Contains("Серверов нет", empty);
        Assert.Contains("nodes.json", empty);

        var disconnected = VpnNodesGuide.EmptyStateText(connected: false, dataDir: null);
        Assert.Contains("ядро не подключено", disconnected);
    }

    [Fact]
    public void Vm_NodesGuideText_UsesCoreDir()
    {
        var vm = NewVm(new FakeGateway());
        Assert.Contains("nodes.json", vm.NodesGuideText);
        Assert.Contains("Серверов нет", vm.NodesEmptyText);
    }

    // ================= Маскирование секретов в экспортируемом тексте =================

    [Fact]
    public void ErrorMasker_ClipboardText_MasksSecretsPathsDomains()
    {
        // Буфер обмена (копирование ошибки): токен, путь, домен — маскируются.
        var masked = ErrorMasker.Mask("token=abc123secret путь C:\\Users\\Egor site domain.example.com");
        Assert.DoesNotContain("abc123secret", masked);
        Assert.DoesNotContain(@"C:\Users\Egor", masked);
        Assert.DoesNotContain("domain.example.com", masked);
        Assert.Contains("[секрет]", masked);
        Assert.Contains("[путь]", masked);
        Assert.Contains("[домен]", masked);
    }

    [Fact]
    public void SecretMaskerDocument_Report_MasksWithStablePseudonyms()
    {
        var doc = new SecretMasker.Document();
        var text = "password=hunter2 url https://api.example.com/key ip 10.0.0.1 path C:\\Users\\Egor\\x";
        var masked = doc.Mask(text);
        Assert.DoesNotContain("hunter2", masked);
        Assert.DoesNotContain("api.example.com", masked);
        Assert.DoesNotContain("10.0.0.1", masked);
        Assert.DoesNotContain(@"C:\Users\Egor", masked);
        Assert.Contains("[секрет-1]", masked);
        // Стабильные псевдонимы: повтор того же значения — тот же псевдоним.
        Assert.Equal(masked, doc.Mask(text));
    }

    [Fact]
    public void RunReport_ExportedText_HasNoRawSecrets()
    {
        var model = new RunReportModel(
            GeneratedAt: DateTimeOffset.UtcNow,
            ClientVersion: "1.0",
            CoreVersion: "dev",
            OsVersion: "Windows",
            Entries:
            [
                new ScenarioReportEntry(
                    Id: "T01", Title: "Сценарий с секретом password=topsecret", Mode: TestMode.AutoNoNetwork,
                    Status: TestRunStatus.Passed, StartedAt: DateTimeOffset.UtcNow, Duration: TimeSpan.FromSeconds(1),
                    Expected: "ок", Actual: "token=topsecret значение", FailureStage: null,
                    MarkersBefore: new Dictionary<string, string>(), MarkersAfter: new Dictionary<string, string>(),
                    Evidence: "путь C:\\Users\\Egor\\secret", CleanupResult: "ок", NotVerifiedReason: null),
            ]);
        var doc = new SecretMasker.Document();
        var json = RunReportWriter.ToJson(model, doc);
        var md = RunReportWriter.ToMarkdown(model, doc);
        Assert.DoesNotContain("topsecret", json);
        Assert.DoesNotContain("topsecret", md);
        Assert.DoesNotContain(@"C:\Users\Egor", json);
        Assert.DoesNotContain(@"C:\Users\Egor", md);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > limit)
                Assert.Fail("условие не достигнуто за " + limit);
            await Task.Delay(50);
        }
    }
}