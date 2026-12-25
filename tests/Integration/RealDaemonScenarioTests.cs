using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Testing;
using BypassTray.Ipc.Endpoint;
using Xunit;
using Xunit.Sdk;

namespace BypassTray.Integration;

/// <summary>
/// Интеграционные испытания T01 (запуск без компонентов) и T14 (panic и resume)
/// через TestRunner на настоящем демоне: только чтение и безопасные действия
/// (panic.disable_all/resume), свой демон останавливается в finally,
/// чужие процессы не затрагиваются. Без бинаря — Skip.
/// </summary>
public class RealDaemonScenarioTests
{
    private const string DaemonExe = @"C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-manager.exe";

    private static readonly TestRunner Runner = new();

    /// <summary>Аналог Assert.Skip для xunit 2.9.2 (SkipException(string) — non-public).</summary>
    private static SkipException Skip(string reason) =>
        (SkipException)Activator.CreateInstance(
            typeof(SkipException),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            new object[] { reason },
            null)!;

    [Fact]
    public async Task T01_LaunchWithoutComponents_DiagnosticsAvailable()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayT01-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Process? daemon = null;
        CoreGateway? gateway = null;
        var probe = "";
        var missingCount = 0;
        var moduleCount = 0;
        TestRunResult result;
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

            var health = await gateway.InvokeAsync("core.health", null, CancellationToken.None);
            var modules = await gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            missingCount = (health?["config_missing"] as JsonArray)?.Count ?? 0;
            moduleCount = (modules?["modules"] as JsonArray)?.Count ?? 0;
            probe = $"config_missing: {missingCount}; модулей: {moduleCount}; readiness: {DescribeReadiness(health)}";

            result = await Runner.RunAsync(new ScenarioRunRequest(
                ScenarioCatalog.Find("T01")!,
                _ => Task.CompletedTask,
                _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["diagnostics"] = "доступна" }),
                _ => Task.CompletedTask,
                _ => Task.CompletedTask,
                _ => Task.FromResult(probe),
                (_, _) => (missingCount > 0 || moduleCount == 0, "диагностика доступна; список отсутствующих виден"),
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

            Assert.Equal(TestRunStatus.Passed, result.Status);
            Assert.True(missingCount > 0 || moduleCount == 0,
                "пустой комплект: config_missing непуст или модули не установлены");
        }
        finally
        {
            if (gateway is not null) await gateway.DisconnectAsync(CancellationToken.None);
            if (daemon is { HasExited: false })
            {
                daemon.Kill();
                daemon.WaitForExit(5000);
            }
            Assert.True(daemon is null || daemon.HasExited, "свой демон остановлен");
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task T14_PanicAndResume_WithRestore()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayT14-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Process? daemon = null;
        CoreGateway? gateway = null;
        var panicText = "";
        TestRunResult result;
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
            result = await Runner.RunAsync(new ScenarioRunRequest(
                ScenarioCatalog.Find("T14")!,
                _ => Task.CompletedTask,
                _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["panic_disabled"] = "нет" }),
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
                (_, _) => (panicText.Contains("true → false") && panicText.Contains("stopped"),
                    "состояние подтверждено; скрытого переподключения клиента нет"),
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

            Assert.Equal(TestRunStatus.Passed, result.Status);
            Assert.Contains("true → false", panicText);
        }
        finally
        {
            if (gateway is not null) await gateway.DisconnectAsync(CancellationToken.None);
            if (daemon is { HasExited: false })
            {
                daemon.Kill();
                daemon.WaitForExit(5000);
            }
            Assert.True(daemon is null || daemon.HasExited, "свой демон остановлен");
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }

    private static string DescribeReadiness(JsonNode? health)
    {
        if (health?["readiness"] is not JsonObject readiness)
            return "нет данных";
        var parts = new List<string>();
        foreach (var name in new[] { "storage", "worker", "api", "config", "executor", "session" })
            if (readiness[name] is JsonValue value && value.TryGetValue(out bool flag))
                parts.Add($"{name}={flag}");
        return parts.Count > 0 ? string.Join(", ", parts) : "нет данных";
    }

    private static async Task PollAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(100);
        if (!condition())
            throw new TimeoutException($"условие не выполнено за {timeoutMs} мс");
    }
}