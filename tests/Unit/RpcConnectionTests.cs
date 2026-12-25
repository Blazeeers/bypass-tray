using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Ipc.Frames;
using BypassTray.Ipc.Transport;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Мини-сервер для проверки rpc-соединения: режимы ответа настраиваются.</summary>
public sealed class MiniRpcServer : IDisposable
{
    public enum ResponseMode { Echo, NoResponse, ForeignId }

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    public ResponseMode Mode { get; set; } = ResponseMode.Echo;
    public int RequestsReceived;

    public MiniRpcServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var decoder = new FrameDecoder();
        var buffer = new byte[81920];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, _cts.Token);
                if (read == 0)
                    return;
                foreach (var frame in decoder.Feed(buffer.AsSpan(0, read)))
                {
                    Interlocked.Increment(ref RequestsReceived);
                    var id = frame.Body["id"]?.DeepClone();
                    if (Mode == ResponseMode.NoResponse)
                        continue;
                    var responseId = Mode == ResponseMode.ForeignId ? 999999 : id;
                    var response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = responseId,
                        ["result"] = new JsonObject { ["ok"] = true },
                    };
                    await stream.WriteAsync(JsonRpcFrame.Serialize(response), _cts.Token);
                }
            }
        }
        catch (Exception)
        {
            // тест: обрыв — конец обслуживания
        }
        finally
        {
            client.Dispose();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}

public class RpcConnectionTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task Echo_ReturnsResult()
    {
        using var server = new MiniRpcServer();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var connection = new RpcConnection(client);
        var outcome = await connection.CallAsync("core.health", null, ShortTimeout, CancellationToken.None);
        Assert.False(outcome.IsTimeout);
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Result);
    }

    [Fact]
    public async Task NoResponse_TimesOut()
    {
        using var server = new MiniRpcServer { Mode = MiniRpcServer.ResponseMode.NoResponse };
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var connection = new RpcConnection(client);
        var outcome = await connection.CallAsync("core.health", null, ShortTimeout, CancellationToken.None);
        Assert.True(outcome.IsTimeout);
    }

    [Fact]
    public async Task ForeignId_IsDiscarded()
    {
        using var server = new MiniRpcServer { Mode = MiniRpcServer.ResponseMode.ForeignId };
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var connection = new RpcConnection(client);
        // Ответ с чужим id не сопоставляется: вызов истекает по таймауту.
        var outcome = await connection.CallAsync("core.health", null, ShortTimeout, CancellationToken.None);
        Assert.True(outcome.IsTimeout);
    }

    [Fact]
    public async Task PendingLimit_17thCallThrows()
    {
        using var server = new MiniRpcServer { Mode = MiniRpcServer.ResponseMode.NoResponse };
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var connection = new RpcConnection(client);

        var pending = new List<Task<RpcCallOutcome>>();
        for (var i = 0; i < RpcConnection.MaxPendingRequests; i++)
            pending.Add(connection.CallAsync("core.health", null, TimeSpan.FromSeconds(1), CancellationToken.None));

        // 17-й ожидающий запрос — ошибка протокола (лимит 16 на соединение).
        await Assert.ThrowsAsync<ProtocolException>(async () =>
            await connection.CallAsync("core.health", null, ShortTimeout, CancellationToken.None));

        foreach (var task in pending)
            Assert.True((await task).IsTimeout); // сервер молчит: все 16 истекли по таймауту
    }

    [Fact]
    public async Task SequentialCalls_AbovePendingLimit_Succeed()
    {
        // Лимит 16 — про одновременные запросы: последовательные успешные вызовы
        // не должны накапливать очередь ожидания и падать на 17-м.
        using var server = new MiniRpcServer(); // Echo: отвечает на каждый запрос
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var connection = new RpcConnection(client);
        for (var i = 0; i < RpcConnection.MaxPendingRequests + 4; i++)
        {
            var outcome = await connection.CallAsync("core.health", null, ShortTimeout, CancellationToken.None);
            Assert.False(outcome.IsTimeout);
            Assert.Null(outcome.Error);
        }
    }

    [Fact]
    public async Task ServerError_PropagatesErrorInfo()
    {
        using var server = new ErrorServer();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var connection = new RpcConnection(client);
        var outcome = await connection.CallAsync("connection.start", null, ShortTimeout, CancellationToken.None);
        Assert.NotNull(outcome.Error);
        Assert.Equal(-32002, outcome.Error!.Code);
    }

    /// <summary>Сервер, отвечающий ошибкой BUSY на любой запрос.</summary>
    private sealed class ErrorServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public ErrorServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            var stream = client.GetStream();
            var decoder = new FrameDecoder();
            var buffer = new byte[81920];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, _cts.Token);
                    if (read == 0)
                        return;
                    foreach (var frame in decoder.Feed(buffer.AsSpan(0, read)))
                    {
                        var response = new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = frame.Body["id"]?.DeepClone(),
                            ["error"] = new JsonObject
                            {
                                ["code"] = -32002,
                                ["message"] = "занято",
                                ["data"] = new JsonObject { ["kind"] = "BUSY" },
                            },
                        };
                        await stream.WriteAsync(JsonRpcFrame.Serialize(response), _cts.Token);
                    }
                }
            }
            catch (Exception)
            {
                // тест: обрыв — конец обслуживания
            }
            finally
            {
                client.Dispose();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }
}
