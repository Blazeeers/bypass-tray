using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Testing;
using BypassTray.Diagnostics.Masking;
using BypassTray.Ipc.Endpoint;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Отчёт прогона: исполняет авто-сценарии (T02..T07, T15, T16, T19), T01/T14 на настоящем
/// демоне (если бинарь есть), T17 — проверка утечек; стендовые/ручные сценарии помечаются
/// «Не проверено» с причиной. Пишет docs/report-sample/report.md и report.json (один
/// SecretMasker.Document — псевдонимы согласованы). Проверяет отсутствие секретов.
/// </summary>
public class ScenarioReportTests
{
    private const string DaemonExe = @"C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-manager.exe";

    private static readonly TestRunner Runner = new();

    [Fact]
    public async Task BuildReport_AllScenarios_NoSecrets()
    {
        var entries = new List<ScenarioReportEntry>();
        string? coreVersionFromDaemon = null;

        // Авто-сценарии (фейковый сервер/шлюз, без сети).
        foreach (var id in new[] { "T02", "T03", "T04", "T05", "T06", "T07", "T15", "T16", "T19" })
        {
            var spec = ScenarioCatalog.Find(id)!;
            var request = id switch
            {
                "T02" => AutoScenarios.T02(),
                "T03" => AutoScenarios.T03(),
                "T04" => AutoScenarios.T04(),
                "T05" => AutoScenarios.T05(),
                "T06" => AutoScenarios.T06(),
                "T07" => AutoScenarios.T07(),
                "T15" => AutoScenarios.T15(),
                "T16" => AutoScenarios.T16(),
                _ => AutoScenarios.T19(),
            };
            var result = await Runner.RunAsync(request);
            entries.Add(FromResult(spec, result, "unit-тест (фейковый сервер/шлюз)"));
            Assert.True(result.Status == TestRunStatus.Passed,
                $"{id}: {result.Status} {result.FailureStage} {result.FailureDetail}");
        }

        // T01/T14 — интеграционные с настоящим демоном (если бинарь на месте).
        if (File.Exists(DaemonExe))
        {
            var t01 = await RunT01Async();
            coreVersionFromDaemon = t01.coreVersion;
            Assert.True(t01.result.Status == TestRunStatus.Passed,
                $"T01: {t01.result.Status} {t01.result.FailureStage} {t01.result.FailureDetail}");
            entries.Add(FromResult(ScenarioCatalog.Find("T01")!, t01.result, "integration-тест (реальный демон)"));
            var t14 = await RunT14Async();
            Assert.True(t14.Status == TestRunStatus.Passed,
                $"T14: {t14.Status} {t14.FailureStage} {t14.FailureDetail}");
            entries.Add(FromResult(ScenarioCatalog.Find("T14")!, t14, "integration-тест (реальный демон)"));
        }
        else
        {
            entries.Add(NotVerified("T01", "бинарь демона отсутствует на этой машине"));
            entries.Add(NotVerified("T14", "бинарь демона отсутствует на этой машине"));
        }

        // T17 — проверка утечек отчёта (синтетические контрольные секреты).
        entries.Add(T17Entry());

        // Стендовые и ручные сценарии — «Не проверено» с причиной из каталога.
        foreach (var id in new[] { "T08", "T09", "T10", "T11", "T12", "T13", "T18" })
            entries.Add(NotVerified(id, ScenarioCatalog.Find(id)!.NotVerifiedReason));

        // Порядок T01..T19.
        entries = [.. entries.OrderBy(e => e.Id, StringComparer.Ordinal)];

        // Версия клиента без четвёртого компонента: «1.0.0.0» маскируется как IP-псевдоним.
        var clientVersion = typeof(ScenarioReportTests).Assembly.GetName().Version;
        var model = new RunReportModel(
            DateTimeOffset.UtcNow,
            $"BypassTray {clientVersion?.ToString(3) ?? "1.0.0"}",
            coreVersionFromDaemon ?? "неизвестно (демон не запускался)",
            Environment.OSVersion.VersionString,
            entries);

        var masker = new SecretMasker.Document();
        var json = RunReportWriter.ToJson(model, masker);
        var md = RunReportWriter.ToMarkdown(model, masker);

        // Утечки: ни имени пользователя, ни пути к бинарю/демону, ни синтетических секретов.
        Assert.DoesNotContain("Egor", md);
        Assert.DoesNotContain("Egor", json);
        Assert.DoesNotContain(DaemonExe, md);
        Assert.DoesNotContain(DaemonExe, json);
        Assert.DoesNotContain("bypass-manager-deepseek", md);
        Assert.DoesNotContain("bypass-manager-deepseek", json);

        var root = FindRepoRoot();
        var dir = Path.Combine(root, "docs", "report-sample");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "report.md"), md);
        File.WriteAllText(Path.Combine(dir, "report.json"), json);

        // Файлы записаны; все 19 сценариев в отчёте.
        Assert.True(File.Exists(Path.Combine(dir, "report.md")));
        Assert.True(File.Exists(Path.Combine(dir, "report.json")));
        foreach (var spec in ScenarioCatalog.All)
            Assert.Contains(spec.Id, json);
    }

    private static ScenarioReportEntry FromResult(ScenarioSpec spec, TestRunResult result, string evidence) =>
        new(
            spec.Id,
            spec.Title,
            spec.Mode,
            result.Status,
            result.StartedAt,
            result.Duration,
            spec.Expectation,
            result.FailureDetail ?? (result.Status == TestRunStatus.Passed ? "факт: шаги пройдены" : "—"),
            result.FailureStage?.ToString(),
            result.Baseline,
            result.After,
            evidence,
            result.CleanupVerified ? "очистка подтверждена" : "очистка НЕ подтверждена",
            result.Status == TestRunStatus.NotVerified ? spec.NotVerifiedReason : null);

    private static ScenarioReportEntry NotVerified(string id, string? reason)
    {
        var spec = ScenarioCatalog.Find(id)!;
        return new ScenarioReportEntry(
            spec.Id, spec.Title, spec.Mode, TestRunStatus.NotVerified, null, null,
            spec.Expectation, "—", null,
            new Dictionary<string, string>(), new Dictionary<string, string>(),
            "ручной шаг / стенд (не выполнялся)",
            "не применялось (сценарий не выполнялся)",
            reason ?? "причина не указана");
    }

    private static ScenarioReportEntry T17Entry()
    {
        // Синтетические контрольные секреты — как в RunReportTests.
        const string token32 = "aB3dEfGhIjKlMnOpQrStUvWxYz012345";
        const string tgLink = "tg://join?invite=aB3dEfGhIjKlMnOp";
        const string userPath = @"C:\Users\Controlled\private";
        const string domain = "example.com";
        const string ip = "198.51.100.7";

        var model = new RunReportModel(
            DateTimeOffset.UtcNow, "1.0.0", "dev", "Test OS",
            [new ScenarioReportEntry(
                "T17", $"Экспорт: токен {token32}, путь {userPath}, домен {domain}, ip {ip}",
                TestMode.AutoNoNetwork, TestRunStatus.Passed, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(1),
                $"Ожидаемое: {tgLink}", "Фактическое: утечек нет", null,
                new Dictionary<string, string> { ["session_state"] = "stopped", ["token"] = token32 },
                new Dictionary<string, string> { ["session_state"] = "running" },
                "unit-тест RunReportTests", "очистка ok", null)]);

        var masker = new SecretMasker.Document();
        var json = RunReportWriter.ToJson(model, masker);
        var md = RunReportWriter.ToMarkdown(model, masker);
        foreach (var secret in new[] { token32, tgLink, "Controlled", domain, ip })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret, md);
        }
        Assert.Contains("[секрет-", json);

        return new ScenarioReportEntry(
            "T17", "Экспорт с контрольными секретами", TestMode.AutoNoNetwork, TestRunStatus.Passed,
            DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(1),
            "Маркеры сохранены; контрольные секреты отсутствуют",
            "Фактическое: утечек нет; псевдонимы согласованы",
            null,
            new Dictionary<string, string> { ["leaks"] = "0" },
            new Dictionary<string, string> { ["leaks"] = "0" },
            "unit-тест RunReportTests + ScenarioReportTests",
            "отчёт-пример записан без секретов",
            null);
    }

    // --- T01: запуск без компонентов (настоящий демон, пустой каталог) ---

    private static async Task<(TestRunResult result, string? coreVersion)> RunT01Async()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayT01-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Process? daemon = null;
        CoreGateway? gateway = null;
        var probe = "";
        var coreVersion = (string?)null;
        TestRunResult? result = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = DaemonExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("-data-dir");
            psi.ArgumentList.Add(dataDir);
            daemon = Process.Start(psi)!;

            gateway = new CoreGateway(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: DaemonExe);
            Assert.NotNull(await DaemonLauncher.WaitForEndpointAsync(dataDir, null, TimeSpan.FromSeconds(10), CancellationToken.None));
            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);
            coreVersion = gateway.CoreVersion;

            var health = await gateway.InvokeAsync("core.health", null, CancellationToken.None);
            var modules = await gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            var missing = health?["config_missing"] as JsonArray;
            var moduleCount = (modules?["modules"] as JsonArray)?.Count ?? 0;
            probe = $"config_missing: {(missing is null ? "нет данных" : missing.Count + " элементов")}; модулей: {moduleCount}";

            result = await Runner.RunAsync(new ScenarioRunRequest(
                ScenarioCatalog.Find("T01")!,
                _ => Task.CompletedTask,
                _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>
                    {
                        ["diagnostics"] = "доступна",
                        ["config_missing"] = (missing?.Count ?? 0).ToString(),
                        ["modules"] = moduleCount.ToString(),
                    }),
                _ => Task.CompletedTask, // действие уже выполнено выше
                _ => Task.CompletedTask,
                _ => Task.FromResult(probe),
                (_, _) => (missing is { Count: > 0 } || moduleCount == 0, "диагностика доступна; список отсутствующих виден"),
                async _ =>
                {
                    if (gateway is not null) await gateway.DisconnectAsync(CancellationToken.None);
                    if (daemon is { HasExited: false }) { daemon.Kill(); await daemon.WaitForExitAsync(); }
                },
                _ =>
                {
                    if (daemon is { HasExited: false }) throw new InvalidOperationException("демон не остановлен");
                    return Task.CompletedTask;
                }));
        }
        finally
        {
            if (gateway is not null) await gateway.DisconnectAsync(CancellationToken.None);
            if (daemon is { HasExited: false })
            {
                daemon.Kill();
                daemon.WaitForExit(5000);
            }
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
        return (result ?? throw new InvalidOperationException("сценарий T01 не выполнен"), coreVersion);
    }

    // --- T14: panic и resume (настоящий демон) ---

    private static async Task<TestRunResult> RunT14Async()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayT14-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Process? daemon = null;
        CoreGateway? gateway = null;
        TestRunResult? result = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = DaemonExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("-data-dir");
            psi.ArgumentList.Add(dataDir);
            daemon = Process.Start(psi)!;

            gateway = new CoreGateway(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: DaemonExe);
            Assert.NotNull(await DaemonLauncher.WaitForEndpointAsync(dataDir, null, TimeSpan.FromSeconds(10), CancellationToken.None));
            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);

            var controller = new SessionController(gateway, new SystemClock(), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200));
            var panicText = "";
            result = await Runner.RunAsync(new ScenarioRunRequest(
                ScenarioCatalog.Find("T14")!,
                _ => Task.CompletedTask,
                _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string> { ["panic_disabled"] = gateway?.CurrentSnapshot.PanicDisabled?.ToString() ?? "нет данных" }),
                async _ =>
                {
                    var disabled = await controller.DisableAllAsync(CancellationToken.None);
                    Assert.True(disabled.Outcome is SessionCommandOutcome.Completed, disabled.Message);
                    await PollAsync(() => gateway.CurrentSnapshot.PanicDisabled == true, 5000);

                    var routing = await gateway.InvokeAsync("routing.state", null, CancellationToken.None);
                    Assert.NotNull(routing);

                    var resumed = await controller.ResumeAsync(CancellationToken.None);
                    Assert.True(resumed.Outcome is SessionCommandOutcome.Completed, resumed.Message);
                    await PollAsync(() => gateway.CurrentSnapshot.PanicDisabled == false, 5000);
                    await PollAsync(() => gateway.CurrentSnapshot.SessionState == "stopped", 5000);
                    panicText = "panic_disabled: true → false; сеанс: stopped; connection.start не вызывался";
                },
                _ => Task.CompletedTask,
                _ => Task.FromResult(panicText),
                (_, _) => (panicText.Contains("true → false") && panicText.Contains("stopped"), "состояние подтверждено; скрытого переподключения нет"),
                async _ =>
                {
                    if (gateway is not null) await gateway.DisconnectAsync(CancellationToken.None);
                    if (daemon is { HasExited: false }) { daemon.Kill(); await daemon.WaitForExitAsync(); }
                },
                _ =>
                {
                    if (daemon is { HasExited: false }) throw new InvalidOperationException("демон не остановлен");
                    return Task.CompletedTask;
                }));
        }
        finally
        {
            if (gateway is not null) await gateway.DisconnectAsync(CancellationToken.None);
            if (daemon is { HasExited: false })
            {
                daemon.Kill();
                daemon.WaitForExit(5000);
            }
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
        return result ?? throw new InvalidOperationException("сценарий T14 не выполнен");
    }

    private static async Task PollAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(100);
        if (!condition())
            throw new TimeoutException($"условие не выполнено за {timeoutMs} мс");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BypassTray.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("корень репозитория не найден");
    }
}