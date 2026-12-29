using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.State;
using BypassTray.Ipc.Transport;

namespace BypassTray.Unit;

/// <summary>
/// Фейковый ICoreGateway для Unit-тестов сценариев: скриптованные ответы InvokeAsync,
/// управляемый снимок state.get, учёт вызовов. Сокетов и файлов не касается.
/// </summary>
public sealed class FakeGateway : ICoreGateway
{
    public Func<string, JsonObject?, Task<JsonNode?>>? InvokeHandler { get; set; }

    public AppSnapshot Snapshot { get; set; } = new()
    {
        Core = new StatusView("Ядро", "подключено", StatusKind.Ok),
        Session = new StatusView("Сеанс", "остановлен", StatusKind.Off),
        Capture = new StatusView("Захват", "нет данных", StatusKind.Unknown),
        Profile = new StatusView("Профиль подключения", "—", StatusKind.Unknown),
        Mode = new StatusView("Режим", "—", StatusKind.Unknown),
        UpdatedAt = DateTimeOffset.UtcNow,
        SessionState = "stopped",
        Revision = 1,
    };

    /// <summary>Последовательность снимков для GetSnapshotAsync (опрос конечного состояния).</summary>
    public Queue<AppSnapshot> SnapshotSequence { get; } = new();

    public List<(string Method, JsonObject? Parameters)> Calls { get; } = [];

    public int InvokeCount(string method) => Calls.Count(c => c.Method == method);

    public string Source => "Тест";
    public string? EndpointText => "tcp://127.0.0.1:1";
    public string? CoreVersion => "test";
    public bool IsConnected { get; set; } = true;

    /// <summary>Ручное отключение в сессии (пакет 5): автоподключение должно его уважать.</summary>
    public bool UserDisconnected { get; set; }
    public CoreConnectionState State { get; set; } = CoreConnectionState.Connected;
    public AppSnapshot CurrentSnapshot => Snapshot;
    public event Action<AppSnapshot>? SnapshotChanged { add { } remove { } }
    public StaleDraft? Draft { get; set; }
    public DaemonLaunchProposal? LaunchProposal => null;

    /// <summary>Симуляция: путь к EXE ядра не нужен (процессов не запускаем).</summary>
    public void UpdateCoreExePath(string? path) { }

    public Task<AppSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        if (SnapshotSequence.Count > 0)
            Snapshot = SnapshotSequence.Dequeue();
        return Task.FromResult(Snapshot);
    }

    /// <summary>Счётчики подписок на события ядра (этап 6: подписки не должны расти при циклах видимости).</summary>
    public int CoreEventReceivedAdds { get; private set; }
    public int CoreEventReceivedRemoves { get; private set; }
    private Action<CoreEvent>? _coreEventReceived;

    public event Action<CoreEvent>? CoreEventReceived
    {
        add { CoreEventReceivedAdds++; _coreEventReceived += value; }
        remove { CoreEventReceivedRemoves++; _coreEventReceived -= value; }
    }

    /// <summary>Поднять событие ядра в журнал VM (тесты подписки/журнала).</summary>
    public void RaiseCoreEvent(CoreEvent evt) => _coreEventReceived?.Invoke(evt);

    /// <summary>Число вызовов ConnectAsync (пакет 9: цепочный тест).</summary>
    public int ConnectAsyncCalls { get; private set; }

    /// <summary>Пакет 9 (VM-цепочка): ConnectAsync помечает соединение установленным — шов
    /// цепочки без реального сокета; реальный проход подключения покрыт Stage16AutoConnectTests.</summary>
    public bool ConnectAsyncMarksConnected { get; set; }

    /// <summary>Пакет C2 (п.2): исключение для ConnectAsync (демон не запущен) — мастер
    /// должен выполнить штатный запуск демона вместо пассивного «можно запустить».</summary>
    public Exception? ConnectThrow { get; set; }

    public Task ConnectAsync(string coreDirectory, string testDirectory, CancellationToken cancellationToken, string? componentsDirectory = null)
    {
        ConnectAsyncCalls++;
        if (ConnectThrow is not null)
            throw ConnectThrow;
        if (ConnectAsyncMarksConnected)
            IsConnected = true;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Число вызовов gateway.StopAsync (connection.stop): счётчик для сценариев «ноль остановок».</summary>
    public int StopAsyncCalls { get; private set; }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopAsyncCalls++;
        return Task.CompletedTask;
    }

    /// <summary>Пакет C2 (п.2): счётчик и обработчик RelaunchDaemonAsync — запуск демона
    /// в мастере/после мастера проверяется без реальных процессов.</summary>
    public int RelaunchDaemonCalls { get; private set; }
    public Func<CancellationToken, Task>? RelaunchHandler { get; set; }

    public Task RelaunchDaemonAsync(CancellationToken cancellationToken)
    {
        RelaunchDaemonCalls++;
        return RelaunchHandler?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }

    public Task<JsonNode?> InvokeAsync(string method, JsonObject? parameters, CancellationToken cancellationToken = default)
    {
        Calls.Add((method, parameters));
        return InvokeHandler is null
            ? Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true })
            : InvokeHandler(method, parameters);
    }

    public CoreCallBlock CanCall(string method) => new(true, null);

    public Task<JsonNode?> ListJobsAsync(string? state, int? limit, CancellationToken cancellationToken = default) =>
        InvokeAsync("jobs.list", null, cancellationToken);

    public Task<JsonNode?> GetJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        InvokeAsync("jobs.get", null, cancellationToken);

    public Task<JsonNode?> CancelJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        InvokeAsync("jobs.cancel", null, cancellationToken);

    public Task<JsonNode?> ReapplyDraftAsync(CancellationToken cancellationToken = default)
    {
        if (Draft is not { } draft)
            throw new InvalidOperationException("Черновик отсутствует.");
        var method = draft.Method;
        var parameters = draft.Parameters;
        Draft = null;
        return InvokeAsync(method, parameters, cancellationToken);
    }

    public static CoreCallException BusyWithMissing(params string[] missing)
    {
        var data = new JsonObject { ["kind"] = "BUSY" };
        var detail = new JsonObject();
        if (missing.Length > 0)
            detail["missing"] = new JsonArray([.. missing.Select(m => (JsonNode)m)]);
        data["detail"] = detail;
        var error = new RpcErrorInfo(-32002, "ядро занято", data);
        return new CoreCallException(CoreErrorClassifier.Classify(error));
    }

    public static CoreCallException StaleRevisionError()
    {
        var error = new RpcErrorInfo(-32003, "ревизия устарела",
            new JsonObject { ["kind"] = "STALE_REVISION" });
        return new CoreCallException(CoreErrorClassifier.Classify(error));
    }

    public static CoreCallException OutcomeUnknownError()
    {
        var error = new RpcErrorInfo(-32007, "итог неизвестен",
            new JsonObject { ["kind"] = "OUTCOME_UNKNOWN" });
        return new CoreCallException(CoreErrorClassifier.Classify(error));
    }
}