using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.App;
using BypassTray.App.ViewModels;
using BypassTray.Ipc.Endpoint;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Мёртвый endpoint.json (порт листенера закрыт): подключение к ядру и апдейтеру —
/// штатное «демон не отвечает» с предложением запуска, без исключения наружу.
/// Глобальный обработчик ошибок и RelayCommand не бросают из исключения.
/// </summary>
public class DeadEndpointTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayDead-" + Guid.NewGuid().ToString("N"));

    public DeadEndpointTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Порт TCP-листенера, закрытого до подключения: соединение будет отвергнуто.</summary>
    private static int DeadPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private string WriteEndpoint(string dataDir, int port)
    {
        Directory.CreateDirectory(dataDir);
        var info = new JsonObject
        {
            ["transport"] = "tcp",
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["token"] = "dead-endpoint-token",
        };
        var path = Path.Combine(dataDir, EndpointFile.FileName);
        File.WriteAllText(path, info.ToJsonString());
        return path;
    }

    [Fact]
    public async Task ConnectAsync_DeadPort_DaemonNotRunning_NoStackNoCrash()
    {
        WriteEndpoint(_dir, DeadPort());
        var gateway = new CoreGateway(new SystemClock());

        var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
            () => gateway.ConnectAsync(_dir, _dir, CancellationToken.None));

        Assert.Contains("не отвечает", ex.Message);
        Assert.DoesNotContain("CoreGateway", ex.Message); // причина без стека
        Assert.DoesNotContain("dead-endpoint-token", ex.Message); // токен не утекает
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State);
        Assert.False(gateway.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_DeadPort_LaunchProposalAvailable()
    {
        // Логика ConnectWithLaunchProposal: отклонённое соединение → предложение запуска EXE.
        var exe = Path.Combine(_dir, DaemonLauncher.ExeFileName);
        File.WriteAllText(exe, "stub");
        WriteEndpoint(_dir, DeadPort());
        var gateway = new CoreGateway(new SystemClock(), coreExePath: exe);

        var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
            () => gateway.ConnectAsync(_dir, _dir, CancellationToken.None));

        Assert.NotNull(ex.Proposal);
        Assert.Equal(exe, ex.Proposal!.ExePath);
        Assert.Contains("serve", ex.Proposal.DisplayArguments);
        Assert.Contains(_dir, ex.Proposal.DisplayArguments);
    }

    [Fact]
    public async Task ConnectAsync_MissingEndpoint_DaemonNotRunning()
    {
        var gateway = new CoreGateway(new SystemClock());
        var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
            () => gateway.ConnectAsync(_dir, _dir, CancellationToken.None));
        Assert.Contains("не запущен", ex.Message);
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State);
    }

    [Fact]
    public async Task ConnectAsync_DeadDaemon_StaleFilesRemoved_LaunchProposed()
    {
        // Пакет C1: демон мёртв (порт отвергнут) — endpoint.json и daemon.lock — мусор
        // мёртвого процесса: удаляются, предложение запуска остаётся (путь запуска демона,
        // а не тупиковое «Переподключение не удалось»).
        var exe = Path.Combine(_dir, DaemonLauncher.ExeFileName);
        File.WriteAllText(exe, "stub");
        var endpointPath = WriteEndpoint(_dir, DeadPort());
        var lockPath = Path.Combine(_dir, "daemon.lock");
        File.WriteAllText(lockPath, "stale-lock");
        var gateway = new CoreGateway(new SystemClock(), coreExePath: exe);

        var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
            () => gateway.ConnectAsync(_dir, _dir, CancellationToken.None));

        Assert.NotNull(ex.Proposal); // путь запуска: диалог «Запустить: … serve -data-dir …?»
        Assert.Contains("serve", ex.Proposal.DisplayArguments);
        Assert.False(File.Exists(endpointPath)); // устаревший endpoint.json удалён
        Assert.False(File.Exists(lockPath)); // устаревший daemon.lock удалён
    }

    [Fact]
    public async Task ConnectAsync_LiveDaemon_FilesNotTouched()
    {
        // Живой демон: соединение проходит — файлы каталога данных не трогаются.
        using var server = new FakeCoreServer();
        var lockPath = Path.Combine(server.DataDir, "daemon.lock");
        File.WriteAllText(lockPath, "live-lock");
        var gateway = new CoreGateway(new SystemClock());

        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);

        Assert.True(gateway.IsConnected);
        Assert.True(File.Exists(Path.Combine(server.DataDir, EndpointFile.FileName)));
        Assert.True(File.Exists(lockPath));
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task UpdaterClient_DeadPort_Unavailable_NoThrow()
    {
        WriteEndpoint(Path.Combine(_dir, "updater"), DeadPort());
        using var client = new UpdaterClient(_dir, null);

        var state = await client.EnsureConnectedAsync(CancellationToken.None);

        Assert.False(state.Connected);
        Assert.Contains("не отвечает", state.Error);
        Assert.DoesNotContain("dead-endpoint-token", state.Error);
    }

    [Fact]
    public void UnhandledErrorGuard_Report_MasksAndNeverThrows()
    {
        string? received = null;
        UnhandledErrorGuard.ErrorReported = message => received = message;
        try
        {
            UnhandledErrorGuard.Report(new InvalidOperationException("сбой token=supersecretvalue123456789"));
            Assert.NotNull(received);
            Assert.DoesNotContain("supersecretvalue123456789", received);
            Assert.DoesNotContain("InvalidOperationException", received);

            // Получатель ошибки падает — обработчик не должен бросать наружу.
            UnhandledErrorGuard.ErrorReported = _ => throw new InvalidOperationException("получатель упал");
            UnhandledErrorGuard.Report(new InvalidOperationException("ещё сбой"));
        }
        finally
        {
            UnhandledErrorGuard.ErrorReported = null;
        }
    }

    [Fact]
    public void RelayCommand_ThrowingCommand_DoesNotThrow()
    {
        string? received = null;
        UnhandledErrorGuard.ErrorReported = message => received = message;
        try
        {
            var command = new RelayCommand(() => throw new InvalidOperationException("команда упала"));
            command.Execute(null); // не бросает — уходит в «Последняя ошибка»
            Assert.Contains("команда упала", received);

            received = null;
            var param = new RelayCommandParam<string>(_ => throw new InvalidOperationException("параметр упал"));
            param.Execute("x");
            Assert.Contains("параметр упал", received);
        }
        finally
        {
            UnhandledErrorGuard.ErrorReported = null;
        }
    }
}