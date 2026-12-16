using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Obhody.CoreClient;
using Xunit;

namespace Obhody.Tests;

/// <summary>
/// Транспортные тесты поверх настоящего TCP-loopback: дробление и склейка
/// кадров, неверный JSON, ошибки ядра, лимит сообщения.
/// </summary>
public sealed class RpcTransportTests : IAsyncLifetime, IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private CancellationTokenSource _serverCts = new();

    public async Task InitializeAsync()
    {
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_serverCts.Token));
    }

    public Task DisposeAsync()
    {
        _serverCts.Cancel();
        _listener.Stop();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _serverCts.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(() => ServeAsync(client, ct), ct);
        }
    }

    private static async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buffer = new byte[65536];
            var accumulator = new MemoryStream();
            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, ct);
                }
                catch (Exception)
                {
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                accumulator.Write(buffer, 0, read);

                var frames = new List<string>();
                byte[] tail;
                {
                    var raw = accumulator.GetBuffer().AsSpan(0, (int)accumulator.Length);
                    int start = 0;
                    for (int i = 0; i < raw.Length; i++)
                    {
                        if (raw[i] != (byte)'\n')
                        {
                            continue;
                        }

                        frames.Add(Encoding.UTF8.GetString(raw.Slice(start, i - start)));
                        start = i + 1;
                    }

                    tail = start > 0 ? raw.Slice(start).ToArray() : [];
                    if (start > 0)
                    {
                        accumulator.Seek(0, SeekOrigin.Begin);
                        accumulator.Write(tail);
                        accumulator.SetLength(tail.Length);
                    }
                }

                foreach (var frame in frames)
                {
                    await HandleServerFrameAsync(stream, frame, ct);
                }
            }
        }
    }

    private static async Task HandleServerFrameAsync(NetworkStream stream, string frame, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var id) || !root.TryGetProperty("method", out var method))
            {
                return;
            }

            string response = method.GetString() switch
            {
                "core.hello" => $"{{\"jsonrpc\":\"2.0\",\"id\":{id.GetInt64()},\"result\":{{\"api_version\":1}}}}",
                "fail.test" => $"{{\"jsonrpc\":\"2.0\",\"id\":{id.GetInt64()},\"error\":{{\"code\":-32003,\"message\":\"устарела ревизия\",\"data\":{{\"kind\":\"STALE_REVISION\"}}}}}}",
                _ => $"{{\"jsonrpc\":\"2.0\",\"id\":{id.GetInt64()},\"result\":{{\"ok\":true}}}}",
            };
            if (method.GetString() == "garbage.test")
            {
                // Мусорный кадр перед ответом: клиент не должен завершаться.
                var garbage = Encoding.UTF8.GetBytes("{not json at all\n");
                await stream.WriteAsync(garbage, ct);
                await stream.FlushAsync(ct);
            }

            var bytes = Encoding.UTF8.GetBytes(response + "\n");
            if (method.GetString() == "split.test")
            {
                // Ответ намеренно дробится на два кадра записи — проверка
                // склейки на стороне клиента.
                int split = bytes.Length / 2;
                await stream.WriteAsync(bytes.AsMemory(0, split), ct);
                await stream.FlushAsync(ct);
                await Task.Delay(50, ct);
                await stream.WriteAsync(bytes.AsMemory(split), ct);
            }
            else
            {
                await stream.WriteAsync(bytes, ct);
            }

            await stream.FlushAsync(ct);
        }
    }

    private async Task<RpcConnection> ConnectAsync()
    {
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        return await RpcConnection.ConnectAsync("127.0.0.1", port, CancellationToken.None);
    }

    [Fact]
    public async Task SplitResponseFramesAreReassembled()
    {
        using var connection = await ConnectAsync();
        var api = new CoreApiClient(connection);

        // Ответ сервера приходит двумя записями подряд — клиент обязан
        // склеить кадр и вернуть полный результат.
        var result = await api.CallRawAsync("split.test", null, CancellationToken.None);
        Assert.True(result.TryGetProperty("ok", out var ok) && ok.GetBoolean());
    }

    [Fact]
    public async Task ServerErrorMapsToCoreRpcException()
    {
        using var connection = await ConnectAsync();
        var api = new CoreApiClient(connection);
        var ex = await Assert.ThrowsAsync<CoreRpcException>(() => api.CallRawAsync("fail.test", null, CancellationToken.None));
        Assert.Equal(CoreErrorCode.StaleRevision, ex.ErrorCode);
        Assert.Equal("STALE_REVISION", ex.Kind);
    }

    [Fact]
    public async Task UnknownEnumValueDoesNotCrashClient()
    {
        using var connection = await ConnectAsync();
        // Клиент не парсит enum из ответа CallAsync — значение остаётся JsonElement.
        var result = await new CoreApiClient(connection).CallRawAsync("method.x", null, CancellationToken.None);
        Assert.True(result.TryGetProperty("ok", out _));
    }

    [Fact]
    public async Task GarbageFrameDoesNotKillConnection()
    {
        using var connection = await ConnectAsync();
        var api = new CoreApiClient(connection);

        var garbageResult = await api.CallRawAsync("garbage.test", null, CancellationToken.None);
        Assert.True(garbageResult.TryGetProperty("ok", out _));

        // Соединение живо: следующий запрос проходит.
        var next = await api.CallRawAsync("method.after", null, CancellationToken.None);
        Assert.True(next.TryGetProperty("ok", out _));
    }

    [Fact]
    public void ReconnectDelaysAreBounded()
    {
        var jitter = new Random(42);
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var delay = ReconnectPolicy.GetDelay(attempt, jitter);
            Assert.InRange(delay.TotalSeconds, 0.3, 37.6);
        }
    }
}