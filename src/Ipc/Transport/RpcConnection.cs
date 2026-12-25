using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Ipc.Frames;

namespace BypassTray.Ipc.Transport;

/// <summary>Ошибка JSON-RPC из ответа ядра (code, message, data).</summary>
public sealed record RpcErrorInfo(int Code, string Message, JsonObject? Data);

/// <summary>
/// Одно TCP-соединение с демоном: запрос/ответ по id, уведомления (события).
/// Лимит 16 ожидающих запросов; кадр > 1 МиБ или глубина > 32 — ошибка протокола и разрыв.
/// Токен и рукопожатие не логируются.
/// </summary>
public sealed class RpcConnection : IDisposable
{
    public const int MaxPendingRequests = 16;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly FrameDecoder _decoder = new();
    private readonly Dictionary<long, TaskCompletionSource<RpcCallOutcome>> _pending = [];
    private readonly object _gate = new();
    private long _nextId;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private int _disposed;

    /// <summary>Уведомления (кадры с method без id): события ядра.</summary>
    public event Action<JsonRpcFrame>? NotificationReceived;

    /// <summary>Соединение закрыто; exception — причина (null — чистое закрытие).</summary>
    public event Action<Exception?>? Closed;

    public RpcConnection(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public async Task<RpcCallOutcome> CallAsync(
        string method, JsonObject? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        long id;
        var tcs = new TaskCompletionSource<RpcCallOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_pending.Count >= MaxPendingRequests)
                throw new ProtocolException($"Превышен лимит {MaxPendingRequests} ожидающих запросов на соединение.");
            id = ++_nextId;
            _pending[id] = tcs;
        }

        var request = new JsonObject
        {
            ["jsonrpc"] = JsonRpcFrame.JsonRpcVersion,
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters is not null)
            // Если объект уже привязан к предыдущему запросу — клонируем (JsonObject не терпит общего родителя).
            request["params"] = parameters.Parent is null ? parameters : parameters.DeepClone();

        try
        {
            await _stream.WriteAsync(JsonRpcFrame.Serialize(request), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate) _pending.Remove(id);
            throw new ProtocolException("Не удалось отправить запрос: " + ex.Message, ex);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var delay = Task.Delay(timeout, timeoutCts.Token);
        var completed = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);
        if (completed == delay)
        {
            lock (_gate) _pending.Remove(id);
            return RpcCallOutcome.TimedOut();
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[81920];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var read = await _stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    CompleteClosed(null);
                    return;
                }
                IReadOnlyList<JsonRpcFrame> frames;
                try
                {
                    frames = _decoder.Feed(buffer.AsSpan(0, read));
                }
                catch (FormatException ex)
                {
                    // Протокольное нарушение (лимит 1 МиБ, глубина, мусор) — разрыв соединения.
                    CompleteClosed(new ProtocolException(ex.Message, ex));
                    return;
                }
                foreach (var frame in frames)
                    HandleFrame(frame);
            }
        }
        catch (OperationCanceledException)
        {
            CompleteClosed(null);
        }
        catch (Exception ex)
        {
            CompleteClosed(ex);
        }
    }

    private void HandleFrame(JsonRpcFrame frame)
    {
        var body = frame.Body;
        var idNode = body["id"];
        if (idNode is not null && TryGetLong(idNode, out var id)
            && (body.ContainsKey("result") || body.ContainsKey("error")))
        {
            TaskCompletionSource<RpcCallOutcome>? tcs;
            lock (_gate)
            {
                _pending.TryGetValue(id, out tcs);
                // Завершённый запрос покидает очередь ожидания: лимит 16 — про одновременные вызовы,
                // а не про все вызовы соединения (иначе 17-й последовательный вызов падает).
                _pending.Remove(id);
            }
            if (tcs is null)
                return; // чужой/устаревший id — отбрасывается
            tcs.TrySetResult(ParseOutcome(body));
            return;
        }
        if (body["method"] is not null && !body.ContainsKey("id"))
            NotificationReceived?.Invoke(frame);
    }

    private static RpcCallOutcome ParseOutcome(JsonObject body)
    {
        if (body["error"] is JsonObject error)
        {
            var code = JsonNodeHelpers.TryGetInt32(error["code"], out var ci) ? ci : 0;
            var message = JsonNodeHelpers.GetString(error["message"]) ?? string.Empty;
            JsonObject? data = error["data"] as JsonObject;
            return RpcCallOutcome.FromError(new RpcErrorInfo(code, message, data));
        }
        return RpcCallOutcome.FromResult(body["result"] as JsonObject);
    }

    private static bool TryGetLong(JsonNode node, out long value)
    {
        value = 0;
        if (node is not JsonValue v)
            return false;
        if (v.TryGetValue(out value))
            return true;
        return v.TryGetValue(out string? s) && long.TryParse(s, out value);
    }

    private void CompleteClosed(Exception? exception)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_gate)
        {
            foreach (var tcs in _pending.Values)
                tcs.TrySetResult(RpcCallOutcome.FromError(
                    new RpcErrorInfo(0, "Соединение закрыто", null)));
            _pending.Clear();
        }
        _cts.Cancel();
        Closed?.Invoke(exception);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _cts.Cancel();
            _client.Dispose();
        }
    }
}

/// <summary>Результат вызова: результат, ошибка ядра или таймаут.</summary>
public readonly record struct RpcCallOutcome(JsonObject? Result, RpcErrorInfo? Error, bool IsTimeout)
{
    public static RpcCallOutcome FromResult(JsonObject? result) => new(result, null, false);
    public static RpcCallOutcome FromError(RpcErrorInfo error) => new(null, error, false);
    public static RpcCallOutcome TimedOut() => new(null, null, true);
}

/// <summary>Нарушение протокола IPC (лимиты, формат кадра).</summary>
public sealed class ProtocolException(string message, Exception? inner = null)
    : Exception(message, inner);