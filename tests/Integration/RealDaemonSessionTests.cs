using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Ipc.Endpoint;
using Xunit;
using Xunit.Sdk;

namespace BypassTray.Integration;

/// <summary>
/// Интеграционный тест этапа 3 на настоящем демоне: readiness-данные,
/// connection.start на неполном профиле → BUSY с missing,
/// panic.disable_all → completed → panic_disabled=true → panic.resume;
/// проверяется, нужен ли connection.start после resume.
/// Демон останавливается в finally; чужие PID не затрагиваются.
/// Если бинарь не найден — Skip (не «молча зелёный»).
/// </summary>
public class RealDaemonSessionTests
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
    public async Task SessionAndPanic_WithRealDaemon()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayStage3-" + Guid.NewGuid().ToString("N"));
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

            var endpoint = await DaemonLauncher.WaitForEndpointAsync(dataDir, null, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.NotNull(endpoint);
            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);
            Assert.True(gateway.IsConnected);

            // --- readiness-данные ---
            var health = await gateway.InvokeAsync("core.health", null, CancellationToken.None);
            Assert.NotNull(health);
            Assert.NotNull(health!["status"]);
            Assert.NotNull(health["readiness"]);

            var settings = await gateway.InvokeAsync("settings.get", null, CancellationToken.None);
            Assert.NotNull(settings);

            var routing = await gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            Assert.NotNull(routing);

            var nodes = await gateway.InvokeAsync("connection.nodes", null, CancellationToken.None);
            Assert.NotNull(nodes);

            // --- connection.start на неполном профиле → BUSY с missing ---
            var snapshot = await gateway.GetSnapshotAsync(CancellationToken.None);
            var startParameters = new JsonObject
            {
                ["operation_id"] = OperationIds.New(),
                ["expected_config_rev"] = snapshot.Revision ?? 0,
            };
            var busy = await Assert.ThrowsAsync<CoreCallException>(
                () => gateway.InvokeAsync("connection.start", startParameters, CancellationToken.None));
            Assert.Equal(CoreErrorCategory.Busy, busy.Error.Category);
            Assert.NotEmpty(busy.Error.MissingItems); // mode, active_profile, catalog (профиль пуст)

            // --- panic.disable_all → completed → panic_disabled=true ---
            var panicResult = await gateway.InvokeAsync("panic.disable_all",
                new JsonObject { ["operation_id"] = OperationIds.New() }, CancellationToken.None);
            Assert.NotNull(panicResult);

            var afterPanic = await gateway.GetSnapshotAsync(CancellationToken.None);
            Assert.Equal("stopped", afterPanic.SessionState);
            Assert.True(afterPanic.PanicDisabled == true,
                $"panic_disabled должен быть true; snapshot.PanicDisabled={afterPanic.PanicDisabled?.ToString() ?? "null"}");

            // --- panic.resume → нужен ли отдельный connection.start ---
            var resumeResult = await gateway.InvokeAsync("panic.resume",
                new JsonObject { ["operation_id"] = OperationIds.New() }, CancellationToken.None);
            Assert.NotNull(resumeResult);

            var afterResume = await gateway.GetSnapshotAsync(CancellationToken.None);
            // Проверено на реальном демоне (466daef): panic останавливает сеанс (observation=panic),
            // resume снимает panic_disabled и возобновляет надзор, но сеанс остаётся stopped —
            // после resume нужен отдельный connection.start.
            Assert.Equal("stopped", afterResume.SessionState);
            Assert.False(afterResume.PanicDisabled == true);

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