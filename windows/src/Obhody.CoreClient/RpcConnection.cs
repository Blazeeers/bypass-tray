using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Obhody.CoreClient;

/// <summary>
/// JSON-RPC 2.0 соединение с ядром: кадры — LF-terminated JSON, UTF-8.
/// Ограничения базового реестра: 1 МиБ на сообщение, глубина 32,
/// до 16 незавершённых запросов на соединение. Клиент ограничивает
/// параллелизм ниже максимума и оставляет резерв для аварийной команды.
/// </summary>
public sealed class RpcConnection : IDisposable
{
    public const int MaxMessageBytes = 1_048_576;
    public const int MaxDepth = 32;
    public const int MaxPendingRequests = 16;

    /// <summary>Параллелизм клиента ниже серверного максимума; резерв — для panic.disable_all.</summary>
    public const int ClientMaxPendingRequests = 12;

    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = MaxDepth };

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private readonly Task _readLoop;
    private int _pending;

    private long _nextId;
    private readonly object _pendingGate = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pendingCalls = new();

    /// <summary>Входящие уведомления (события профиля). Не должен бросать исключения.</summary>
    public event Action<JsonElement>? Notification;

    /// <summary>Соединение закрыто (штатно или обрыв). Аргумент — причина или null при штатном закрытии.</summary>
    public event Action<Exception?>? Closed;

    private RpcConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _readLoop = Task.Run(() => ReadLoopAsync(_readCts.Token));
    }

    public static async Task<RpcConnection> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
        tcp.NoDelay = true;
        return new RpcConnection(tcp);
    }

    public async Task<JsonElement> CallAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _pending) > ClientMaxPendingRequests)
        {
            Interlocked.Decrement(ref _pending);
            throw new InvalidOperationException(
                $"Превышен клиентский лимит незавершённых запросов ({ClientMaxPendingRequests}).");
        }

        try
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pendingGate)
            {
                _pendingCalls[id] = tcs;
            }

            var request = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
            };
            if (parameters is { } p)
            {
                request["params"] = p;
            }

            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n");
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(payload, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _readCts.Token);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
            if (completed != tcs.Task)
            {
                lock (_pendingGate)
                {
                    _pendingCalls.Remove(id);
                }

                throw new OperationCanceledException(linked.Token);
            }

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        var accumulator = new MemoryStream();
        Exception? closeReason = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await _stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                accumulator.Write(buffer, 0, read);
                if (accumulator.Length > MaxMessageBytes)
                {
                    throw new InvalidOperationException("Сообщение превышает лимит 1 МиБ.");
                }

                var raw = accumulator.GetBuffer().AsSpan(0, (int)accumulator.Length);
                int start = 0;
                for (int i = 0; i < raw.Length; i++)
                {
                    if (raw[i] != (byte)'\n')
                    {
                        continue;
                    }

                    var frame = raw.Slice(start, i - start);
                    start = i + 1;
                    if (frame.Length == 0)
                    {
                        continue;
                    }

                    HandleFrame(frame);
                }

                if (start > 0)
                {
                    var tail = raw.Slice(start);
                    accumulator.Seek(0, SeekOrigin.Begin);
                    accumulator.Write(tail);
                    accumulator.SetLength(tail.Length);
                }
            }
        }
        catch (Exception ex)
        {
            closeReason = ex is OperationCanceledException ? null : ex;
        }
        finally
        {
            FailAllPending(new IOException("Соединение с ядром закрыто."));
            Closed?.Invoke(closeReason);
            accumulator.Dispose();
        }
    }

    private void HandleFrame(ReadOnlySpan<byte> frame)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame.ToArray(), ParseOptions);
        }
        catch (JsonException)
        {
            // Неверный кадр не рвёт соединение и не завершает клиент.
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.Number)
            {
                var id = idEl.GetInt64();
                TaskCompletionSource<JsonElement>? tcs = null;
                lock (_pendingGate)
                {
                    if (_pendingCalls.TryGetValue(id, out var found))
                    {
                        tcs = found;
                        _pendingCalls.Remove(id);
                    }
                }

                if (tcs is not null)
                {
                    if (root.TryGetProperty("error", out var error))
                    {
                        var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -32603;
                        var kind = error.TryGetProperty("data", out var d) && d.TryGetProperty("kind", out var k)
                            ? k.GetString()
                            : null;
                        var detail = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                        tcs.TrySetException(new CoreRpcException(code, kind, detail));
                    }
                    else if (root.TryGetProperty("result", out var result))
                    {
                        tcs.TrySetResult(result.Clone());
                    }
                    else
                    {
                        tcs.TrySetException(new CoreRpcException(-32603, null, "Ответ без result и error."));
                    }
                }

                return;
            }

            // Уведомление (например, событие профиля method=event).
            if (root.TryGetProperty("method", out _))
            {
                try
                {
                    Notification?.Invoke(root.Clone());
                }
                catch
                {
                    // Подписчик не должен рвать соединение.
                }
            }
        }
    }

    private void FailAllPending(Exception reason)
    {
        List<TaskCompletionSource<JsonElement>> targets;
        lock (_pendingGate)
        {
            targets = [.. _pendingCalls.Values];
            _pendingCalls.Clear();
        }

        foreach (var tcs in targets)
        {
            tcs.TrySetException(reason);
        }
    }

    public void Dispose()
    {
        _readCts.Cancel();
        _stream.Dispose();
        _tcp.Dispose();
        _readCts.Dispose();
        _writeLock.Dispose();
    }
}