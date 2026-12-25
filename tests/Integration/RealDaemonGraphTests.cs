using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Graph;
using BypassTray.Application.Scenarios;
using BypassTray.Ipc.Endpoint;
using Xunit;
using Xunit.Sdk;

namespace BypassTray.Integration;

/// <summary>
/// Интеграционный тест этапа 5 с настоящим демоном (Skip при отсутствии бинаря):
/// снимок графа строится без исключений из реальных state.get/routing.state/
/// reachability.status/connections.list/quality.nodes; инспектор маркеров заполняется
/// из реальных ответов; неизвестные поля не ломают разбор. Свой демон останавливается.
/// </summary>
public class RealDaemonGraphTests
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
    public async Task GraphAndMarkers_FromRealDaemon()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayGraph-" + Guid.NewGuid().ToString("N"));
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

            // Снимок графа из реальных ответов — без исключений.
            var provider = new GraphProvider(gateway, new SystemClock());
            await provider.RefreshAsync(CancellationToken.None);
            var model = provider.Current;
            Assert.NotNull(model);
            Assert.Equal(gateway.CurrentSnapshot.InstanceId, model!.InstanceId);
            Assert.NotEmpty(model.Sources);
            // На свежем профиле потоков нет — «неизвестно», не «ошибок нет».
            Assert.Contains(model.Vertices, v => v.Kind == VertexKind.Unknown);

            // Инспектор маркеров из реальных ответов.
            var inspector = new MarkerInspector();
            var health = await gateway.InvokeAsync("core.health", null, CancellationToken.None);
            inspector.Update("core.health", health);
            var state = await gateway.InvokeAsync("state.get", null, CancellationToken.None);
            inspector.Update("state.get", state?["data"] as JsonNode);
            var routing = await gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            inspector.Update("routing.state", routing);
            var reach = await gateway.InvokeAsync("reachability.status", null, CancellationToken.None);
            inspector.Update("reachability.status", reach);
            var quality = await gateway.InvokeAsync("quality.nodes", null, CancellationToken.None);
            inspector.Update("quality.nodes", quality);

            var entries = inspector.Entries();
            Assert.NotEmpty(entries);
            // Реальные ответы содержат поля вне реестра — они зарегистрированы как неизвестные.
            Assert.Contains(entries, e => e.Def.DescriptionRu == "неизвестное поле");
            // Ключевые поля готовности заполнены из реального ответа.
            var storage = entries.First(e => e.Def.Path == "core.health.readiness.storage");
            Assert.True(storage.Current.Present);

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