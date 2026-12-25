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
/// Интеграционный тест с настоящим демоном: запуск bypass-manager.exe serve
/// в отдельном temp-каталоге, подключение через CoreGateway (hello на commands+events,
/// core.health, state.get, events.subscribe), отключение и остановка своего процесса.
/// Если бинарь не найден — тест помечается Skip (не «молча зелёный»).
/// </summary>
public class RealDaemonTests
{
    private const string DaemonExe = @"C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-manager.exe";

    /// <summary>Аналог Assert.Skip для xunit 2.9.2 (SkipException(string) — non-public).</summary>
    private static SkipException Skip(string reason) =>
        (SkipException)Activator.CreateInstance(
            typeof(SkipException),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            new object[] { reason },
            null)!;

    [Fact]
    public async Task Connect_RoundTrip_WithRealDaemon()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        // Temp-каталог без пробелов не гарантирован (путь пользователя содержит пробел),
        // поэтому запуск только через ProcessStartInfo.ArgumentList.
        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayReal-" + Guid.NewGuid().ToString("N"));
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
            Assert.True(EndpointFile.IsLocalHost(endpoint!.Host));

            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);
            Assert.True(gateway.IsConnected);

            // Снимок: instance_id, event_seq, revision.
            var snapshot = await gateway.GetSnapshotAsync(CancellationToken.None);
            Assert.False(string.IsNullOrEmpty(snapshot.InstanceId));
            Assert.NotNull(snapshot.EventSeq);
            Assert.NotNull(snapshot.Revision);
            Assert.NotEmpty(snapshot.Capabilities);

            // core.health → status.
            var health = await gateway.InvokeAsync("core.health", null, CancellationToken.None);
            Assert.NotNull(health);
            Assert.NotNull(health!["status"]);

            // core.hello доступен всегда (семейство core не требует capability).
            Assert.True(gateway.CanCall("core.hello").Allowed);

            await gateway.DisconnectAsync(CancellationToken.None);
            Assert.False(gateway.IsConnected);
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

    [Fact]
    public async Task StaleRevision_DraftSaved_AndReappliesWithFreshRevision()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayStale-" + Guid.NewGuid().ToString("N"));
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

            // Ревизия «из будущего»: settings.patch обязан вернуть STALE_REVISION.
            var parameters = new JsonObject
            {
                ["operation_id"] = OperationIds.New(),
                ["patch"] = new JsonObject { ["mode"] = "all" },
                ["expected_config_rev"] = 999999,
            };
            var ex = await Assert.ThrowsAsync<CoreCallException>(
                () => gateway.InvokeAsync("settings.patch", parameters, CancellationToken.None));
            Assert.Equal(CoreErrorCategory.StaleRevision, ex.Error.Category);

            // Черновик сохранён в слое Application (не UI) и может быть применён повторно
            // с актуальной ревизией.
            Assert.NotNull(gateway.Draft);
            Assert.Equal("settings.patch", gateway.Draft!.Method);
            var reapplied = await gateway.ReapplyDraftAsync(CancellationToken.None);
            Assert.NotNull(reapplied);
            Assert.Null(gateway.Draft);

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
            }
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }
}