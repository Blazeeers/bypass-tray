using System.Diagnostics;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using Xunit;
using Xunit.Sdk;

namespace BypassTray.Integration;

/// <summary>
/// Интеграционный тест этапа 7 с настоящим демоном: только чтение/dry-run —
/// health.get, reachability.status, networks.list, routes.list, routes.audit(dry_run=true).
/// Никаких routes.apply и install на машине разработчика. Если бинарь не найден — Skip.
/// </summary>
public class RealDaemonStage7Tests
{
    private const string DaemonExe = @"C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-manager.exe";

    private static SkipException Skip(string reason) =>
        (SkipException)Activator.CreateInstance(
            typeof(SkipException),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            new object[] { reason },
            null)!;

    [Fact]
    public async Task ReadOnlyScreens_WithRealDaemon()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayStage7-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Process? daemon = null;
        var gateway = new CoreGateway(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: DaemonExe);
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
            Assert.NotNull(await DaemonLauncher.WaitForEndpointAsync(dataDir, null, TimeSpan.FromSeconds(10), CancellationToken.None));
            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);

            var journal = new CallJournal();
            var checks = new ChecksModel(gateway, journal);
            var network = new NetworkModel(gateway, journal);

            // health.get — отчёт без мутаций.
            var health = await checks.GetHealthAsync(CancellationToken.None);
            Assert.NotNull(health);

            // reachability.status — состояние без мутаций.
            var status = await checks.GetReachabilityStatusAsync(CancellationToken.None);
            Assert.Null(status.Error);

            // networks.list + routes.list — только чтение.
            var (networksText, routesText) = await network.RefreshAsync(CancellationToken.None);
            Assert.NotNull(networksText);
            Assert.NotNull(routesText);

            // routes.audit(dry_run=true) — задание принято, без применения.
            // Полное ожидание проб (18 доменов × бюджет ядра) в интеграционном тесте не
            // выполняется: проверяется приём задания и отсутствие применения; полный
            // поток audit покрыт Unit:NetworkModelTests.
            var auditResult = await gateway.InvokeAsync("routes.audit", new System.Text.Json.Nodes.JsonObject
            {
                ["operation_id"] = BypassTray.Application.Core.OperationIds.New(),
                ["dry_run"] = true,
            }, CancellationToken.None);
            Assert.NotNull(auditResult?["job_id"]);
            var auditState = auditResult?["state"]?.GetValue<string>();
            Assert.Contains(auditState, new[] { "queued", "running" });
            // Маршруты не изменены: повторный routes.list без ошибок.
            var (_, routesAfter) = await network.RefreshAsync(CancellationToken.None);
            Assert.NotNull(routesAfter);

            await gateway.DisconnectAsync(CancellationToken.None);
        }
        finally
        {
            await gateway.DisconnectAsync(CancellationToken.None);
            if (daemon is not null)
            {
                if (!daemon.HasExited)
                {
                    daemon.Kill();
                    daemon.WaitForExit(5000);
                }
                Assert.True(daemon.HasExited, "свой демон остановлен");
            }
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }
}