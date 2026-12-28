using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Ipc.Endpoint;
using BypassTray.Ipc.Frames;
using BypassTray.Ipc.Transport;

namespace BypassTray.Unit;

/// <summary>
/// Мини-сервер ядра в памяти для тестов шлюза: TCP-loopback, кадры LF,
/// настраиваемые отказы (токен, API_INCOMPATIBLE, RESYNC_REQUIRED, обрыв на start).
/// </summary>
public sealed class FakeCoreServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly object _gate = new();
    private readonly List<string> _methods = [];
    private TcpClient? _activeConnection;

    public string Token { get; set; } = "test-token";
    public bool RejectToken { get; set; }
    public bool IncompatibleApi { get; set; }
    public bool ResyncFirstSubscribe { get; set; }
    public bool DropConnectionStart { get; set; }
    public string InstanceId { get; set; } = "inst-1";
    public long EventSeq { get; set; } = 5;

    /// <summary>Состояние сеанса в state.get (пакет 5: автоподключение при running/stopped).</summary>
    public string SessionState { get; set; } = "stopped";

    /// <summary>Задержка ответа на core.hello (пакет 5: проход «висит», пока идёт смена каталога).</summary>
    public TimeSpan HelloDelay { get; set; } = TimeSpan.Zero;
    public int StateGetCalls { get; private set; }
    public int SubscribeCalls { get; private set; }
    public int StartCalls { get; private set; }
    public List<string> StartOperationIds { get; } = [];
    public string DataDir { get; }

    public FakeCoreServer()
    {
        DataDir = Path.Combine(Path.GetTempPath(), "BypassTrayFake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDir);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        WriteEndpoint();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<string> Methods
    {
        get { lock (_gate) return [.. _methods]; }
    }

    public void WriteEndpoint(string? token = null)
    {
        var info = new JsonObject
        {
            ["transport"] = "tcp",
            ["host"] = "127.0.0.1",
            ["port"] = Port,
            ["token"] = token ?? Token,
        };
        File.WriteAllText(Path.Combine(DataDir, EndpointFile.FileName), info.ToJsonString());
    }

    /// <summary>Отправить событие на активное соединение.</summary>
    public void SendEvent(string instanceId, long seq, string topic = "test")
    {
        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "event",
            ["params"] = new JsonObject
            {
                ["instance_id"] = instanceId,
                ["seq"] = seq,
                ["topic"] = topic,
                ["data"] = new JsonObject(),
            },
        };
        var connection = _activeConnection;
        try
        {
            connection?.GetStream().Write(JsonRpcFrame.Serialize(frame));
        }
        catch (IOException)
        {
            // соединение закрылось — событие не доставлено
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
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
        lock (_gate) _activeConnection = client;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read == 0)
                    return;
                foreach (var frame in decoder.Feed(buffer.AsSpan(0, read)))
                {
                    if (!await HandleFrameAsync(frame, stream, client).ConfigureAwait(false))
                        return;
                }
            }
        }
        catch (Exception)
        {
            // тестовый сервер: любой обрыв — конец соединения
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>Обработать кадр; false — соединение закрыто.</summary>
    private async Task<bool> HandleFrameAsync(JsonRpcFrame frame, NetworkStream stream, TcpClient client)
    {
        var method = frame.Method;
        lock (_gate) _methods.Add(method);
        var id = frame.Body["id"]?.DeepClone();
        var parameters = frame.Body["params"] as JsonObject;

        if (method == "core.hello")
        {
            if (HelloDelay > TimeSpan.Zero)
                await Task.Delay(HelloDelay); // проход подключения «висит» (смена каталога во время ожидания)
            if (RejectToken)
                return await SendErrorAsync(stream, id, -32004, "PERMISSION_DENIED", "неверный токен локального сеанса", null);
            if (IncompatibleApi)
                return await SendErrorAsync(stream, id, -32001, "API_INCOMPATIBLE", "Нет общей версии протокола API.",
                    new JsonObject { ["supported_versions"] = new JsonArray(2) });
            var helloResult = new JsonObject
            {
                ["api_version"] = 1,
                ["core_version"] = "test",
                ["instance_id"] = InstanceId,
                ["capabilities"] = new JsonArray("state.read", "jobs", "events", "checks"),
                ["mode"] = "ready",
            };
            return await SendResultAsync(stream, id, helloResult);
        }

        if (method == "state.get")
        {
            lock (_gate) StateGetCalls++;
            var result = new JsonObject
            {
                ["revision"] = 1,
                ["instance_id"] = InstanceId,
                ["event_seq"] = EventSeq,
                ["data"] = new JsonObject { ["session"] = new JsonObject { ["state"] = SessionState } },
            };
            return await SendResultAsync(stream, id, result);
        }

        if (method == "events.subscribe")
        {
            bool resyncFirst;
            lock (_gate)
            {
                SubscribeCalls++;
                resyncFirst = ResyncFirstSubscribe && SubscribeCalls == 1;
            }
            if (resyncFirst)
                return await SendErrorAsync(stream, id, -32005, "RESYNC_REQUIRED", "требуется переподписка", null);
            return await SendResultAsync(stream, id, new JsonObject
            {
                ["instance_id"] = InstanceId,
                ["after_seq"] = EventSeq,
                ["accepted"] = true,
            });
        }

        if (method == "connection.start")
        {
            lock (_gate)
            {
                StartCalls++;
                StartOperationIds.Add(parameters?["operation_id"]?.GetValue<string>() ?? string.Empty);
            }
            if (DropConnectionStart)
            {
                // обрыв в момент start: соединение закрывается без ответа
                client.Dispose();
                return false;
            }
            return await SendResultAsync(stream, id, new JsonObject { ["accepted"] = true });
        }

        return await SendResultAsync(stream, id, new JsonObject { ["ok"] = true });
    }

    private static async Task<bool> SendResultAsync(NetworkStream stream, JsonNode? id, JsonObject result)
    {
        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        };
        return await WriteAsync(stream, frame);
    }

    private static async Task<bool> SendErrorAsync(
        NetworkStream stream, JsonNode? id, int code, string kind, string message, JsonObject? detail)
    {
        var data = new JsonObject { ["kind"] = kind };
        if (detail is not null)
            data["detail"] = detail;
        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["data"] = data },
        };
        return await WriteAsync(stream, frame);
    }

    private static async Task<bool> WriteAsync(NetworkStream stream, JsonObject frame)
    {
        try
        {
            await stream.WriteAsync(JsonRpcFrame.Serialize(frame));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            Directory.Delete(DataDir, recursive: true);
        }
        catch (IOException)
        {
            // каталог может быть занят — не блокируем тест
        }
    }
}