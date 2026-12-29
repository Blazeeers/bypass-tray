using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.State;
using BypassTray.Ipc.Endpoint;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Реальная связь с ядром: два TCP-соединения (commands, events), core.hello на каждом,
/// снимок state.get, подписка events.subscribe, EventStore с дедупликацией и детектом пропуска,
/// переподключение 0,5–15 с с разбросом, отбрасывание ответов предыдущего поколения.
/// Handshake и токен не логируются.
/// </summary>
public sealed class CoreGateway : ICoreGateway
{
    private const string ClientVersion = "0.2.0";
    private const string DaemonLockFileName = "daemon.lock";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LaunchWaitTimeout = TimeSpan.FromSeconds(15);

    private readonly IClock _clock;
    private readonly ReconnectPolicy _reconnectPolicy;
    private readonly BypassTray.Diagnostics.Logging.ClientFileLog? _log;
    private string? _coreExePath;

    private string _coreDirectory = string.Empty;
    private string _testDirectory = string.Empty;
    private string _componentsDirectory = string.Empty;
    private int _generation;
    private EndpointInfo? _endpoint;
    private HelloResult? _hello;
    private RpcConnection? _commands;
    private RpcConnection? _events;
    private readonly EventStore _eventStore = new();
    private CancellationTokenSource? _reconnectCts;
    private Task? _reconnectTask;
    private bool _userDisconnect;
    private CoreConnectionState _state = CoreConnectionState.Disconnected;
    private AppSnapshot _snapshot;
    private StaleDraft? _draft;
    private DaemonLaunchProposal? _proposal;
    private long _revision;
    private string? _lastError;

    public CoreGateway(IClock clock, ReconnectPolicy? reconnectPolicy = null, string? coreExePath = null,
        BypassTray.Diagnostics.Logging.ClientFileLog? log = null)
    {
        _clock = clock;
        _reconnectPolicy = reconnectPolicy ?? new ReconnectPolicy();
        _coreExePath = coreExePath;
        _log = log;
        _snapshot = BuildSnapshot(data: null, instanceId: null, eventSeq: null);
    }

    public string Source => "Реальное ядро";

    /// <summary>Обновить путь к EXE ядра (мастер первого запуска): предложение запуска
    /// демона пересоберётся из нового пути при следующем подключении.</summary>
    public void UpdateCoreExePath(string? path)
    {
        _coreExePath = path;
        _proposal = null;
    }

    public bool IsConnected => _state == CoreConnectionState.Connected;

    /// <summary>Ручное отключение в этой сессии (DisconnectAsync): автоподключение/автоповтор запрещены.</summary>
    public bool UserDisconnected => _userDisconnect;

    /// <summary>Endpoint без токена: ToString у EndpointInfo не включает токен.</summary>
    public string? EndpointText => _endpoint?.ToString();

    public string? CoreVersion => _hello?.CoreVersion;

    public CoreConnectionState State => _state;

    public AppSnapshot CurrentSnapshot => _snapshot;

    public event Action<AppSnapshot>? SnapshotChanged;

    public event Action<CoreEvent>? CoreEventReceived;

    public StaleDraft? Draft => _draft;

    public DaemonLaunchProposal? LaunchProposal => _proposal;

    public async Task<AppSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_state == CoreConnectionState.Connected && _commands is not null)
            await FetchSnapshotAsync(_generation, cancellationToken).ConfigureAwait(false);
        return _snapshot;
    }

    public async Task ConnectAsync(string coreDirectory, string testDirectory, CancellationToken cancellationToken, string? componentsDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(coreDirectory);
        _coreDirectory = coreDirectory;
        _testDirectory = testDirectory;
        _componentsDirectory = componentsDirectory ?? string.Empty;
        _userDisconnect = false;
        // Диалог запуска должен показывать настоящую команду: если набор компонентов
        // задан, в предложении — путь будущего набора (тот же каталог, который
        // собирает CoreComponentsStage.PrepareResult). Файлы при подключении не
        // трогаем: подготовка набора происходит только непосредственно перед
        // реальным запуском демона (RelaunchDaemonAsync).
        var proposalComponents = string.IsNullOrEmpty(_componentsDirectory)
            ? null
            : Path.Combine(coreDirectory, "core-components"); // имя каталога совпадает с CoreComponentsStage
        _proposal = DaemonLauncher.BuildProposal(_coreExePath, coreDirectory, proposalComponents);
        SetState(CoreConnectionState.Connecting);

        var endpoint = EndpointFile.TryRead(coreDirectory, out var endpointError);
        if (endpoint is null)
        {
            SetState(CoreConnectionState.Disconnected);
            throw new CoreDaemonNotRunningException(
                $"Демон ядра не запущен: {endpointError}", _proposal);
        }

        try
        {
            await ConnectCoreAsync(endpoint, _proposal, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreDaemonNotRunningException ex)
        {
            // Демон не отвечает (порт отвергнут/таймаут): endpoint.json и daemon.lock —
            // мусор мёртвого процесса. Удаляем только их, чтобы следующий проход (предложение
            // запуска) не упирался в старый адрес; живой демон файлы не теряет (его листнер
            // соединение не отвергает).
            CleanupDeadDaemonFiles();
            _log?.Error("подключение к ядру не удалось: " + ex.Message);
            SetState(CoreConnectionState.Disconnected);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ошибка hello/протокола или таймаут — штатная ситуация: индикатор «отключено»
            // («подключение…» не виснет), причина без стека уходит вызывающему исключением
            // (предложение запуска — в исключении). Файлы не трогаем: демон отвечает,
            // протокол не прошёл.
            _log?.Error("подключение к ядру не удалось: "
                + BypassTray.Diagnostics.Logging.ClientFileLog.Truncate(ex.Message));
            SetState(CoreConnectionState.Disconnected);
            throw;
        }
        StartReconnectLoop();
    }

    /// <summary>
    /// Демон не отвечает: устаревшие endpoint.json и daemon.lock в каталоге данных —
    /// файлы мёртвого процесса. Удаляем только эти два файла (best effort): процесс,
    /// который держит блокировку, не отвечает по TCP, а живые экземпляры сюда не попадают.
    /// </summary>
    private void CleanupDeadDaemonFiles()
    {
        TryDeleteFile(Path.Combine(_coreDirectory, EndpointFile.FileName));
        TryDeleteFile(Path.Combine(_coreDirectory, DaemonLockFileName));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // файл занят или недоступен — best effort
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken)
    {
        _userDisconnect = true;
        _reconnectCts?.Cancel();
        CloseChannels();
        SetState(CoreConnectionState.Disconnected);
        _hello = null;
        _endpoint = null;
        PublishSnapshot();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_state != CoreConnectionState.Connected)
            return;
        var parameters = new JsonObject { ["operation_id"] = OperationIds.New() };
        if (_snapshot.Revision is { } revision)
            parameters["expected_config_rev"] = revision;
        try
        {
            await InvokeCoreAsync("connection.stop", parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException)
        {
            // Отказ stop не должен ронять выход; состояние покажет индикатор.
        }
    }

    public async Task<JsonNode?> InvokeAsync(string method, JsonObject? parameters, CancellationToken cancellationToken = default)
    {
        if (_state != CoreConnectionState.Connected || _commands is null)
            throw new CoreNotConnectedException(
                _state == CoreConnectionState.Stale
                    ? "Снимок устарел: до восстановления связи изменяющие действия запрещены."
                    : "Ядро не подключено.");
        return await InvokeCoreAsync(method, parameters, cancellationToken).ConfigureAwait(false);
    }

    public CoreCallBlock CanCall(string method)
    {
        if (_hello is null)
            return new CoreCallBlock(false, "Ядро не подключено: capabilities неизвестны.");
        var capability = CapabilityFor(method);
        if (capability is null)
            return new CoreCallBlock(true, null);
        if (_hello.Capabilities.Contains(capability))
            return new CoreCallBlock(true, null);
        return new CoreCallBlock(false, $"Нет возможности «{capability}» в текущей сборке/режиме.");
    }

    public Task<JsonNode?> ListJobsAsync(string? state, int? limit, CancellationToken cancellationToken = default)
    {
        var parameters = new JsonObject();
        if (state is not null) parameters["state"] = state;
        if (limit is { } l) parameters["limit"] = l;
        return InvokeAsync("jobs.list", parameters, cancellationToken);
    }

    public Task<JsonNode?> GetJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        InvokeAsync("jobs.get", new JsonObject { ["job_id"] = jobId }, cancellationToken);

    public Task<JsonNode?> CancelJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        InvokeAsync("jobs.cancel",
            new JsonObject { ["operation_id"] = OperationIds.New(), ["job_id"] = jobId },
            cancellationToken);

    public async Task<JsonNode?> ReapplyDraftAsync(CancellationToken cancellationToken = default)
    {
        if (_draft is null)
            throw new InvalidOperationException("Черновик для повторного применения отсутствует.");
        var draft = _draft;
        var parameters = draft.Parameters;
        if (_snapshot.Revision is { } revision)
            parameters["expected_config_rev"] = revision;
        var result = await InvokeAsync(draft.Method, parameters, cancellationToken).ConfigureAwait(false);
        _draft = null;
        return result;
    }

    public async Task RelaunchDaemonAsync(CancellationToken cancellationToken)
    {
        var proposal = DaemonLauncher.BuildProposal(_coreExePath, _coreDirectory, null);
        if (proposal is null)
            throw new CoreDaemonNotRunningException(
                "Путь к bypass-manager.exe неизвестен: укажите его в настройках клиента.", null);

        // Набор компонентов перепроверяется непосредственно перед запуском: заранее
        // построенное предложение могло опираться на устаревший набор. При ошибке
        // подготовки рабочий экземпляр не трогаем, -components не передаём и
        // сообщаем причину тем же путём, что прочие отказы запуска.
        if (!string.IsNullOrEmpty(_componentsDirectory))
        {
            var prepared = CoreComponentsStage.PrepareResult(_coreDirectory, _componentsDirectory);
            if (!prepared.Ready)
                throw new CoreDaemonNotRunningException(
                    "Не удалось подготовить компоненты для запуска: " + prepared.Error, null);
            var rebuilt = DaemonLauncher.BuildProposal(_coreExePath, _coreDirectory, prepared.StagePath);
            if (rebuilt is not null)
                proposal = rebuilt;
        }

        var previous = _endpoint;
        _log?.Info("запуск демона: " + proposal.ExePath + " " + proposal.DisplayArguments);
        var launch = DaemonLauncher.Launch(proposal); // блокировку профиля не трогаем
        var endpoint = await DaemonLauncher
            .WaitForEndpointAsync(_coreDirectory, previous, LaunchWaitTimeout, cancellationToken, launch.Process)
            .ConfigureAwait(false);
        if (endpoint is null)
        {
            var daemonText = ReadStdErr(launch.StdErr);
            var reason = launch.Process.HasExited
                ? daemonText.Contains("другой экземпляр демона", StringComparison.OrdinalIgnoreCase)
                    ? $"профиль занят другим экземпляром демона: {daemonText}"
                    : $"демон завершился при запуске: {daemonText}"
                : $"демон не дал новый endpoint.json за {LaunchWaitTimeout.TotalSeconds:0} с.";
            // Демон не запустился: старый endpoint.json — мусор мёртвого процесса.
            CleanupDeadDaemonFiles();
            _log?.Error("запуск демона не удался: " + reason
                + (daemonText.Length > 0
                    ? "; stderr: " + BypassTray.Diagnostics.Logging.ClientFileLog.Truncate(daemonText)
                    : string.Empty));
            throw new CoreDaemonNotRunningException("Демон ядра не запущен. " + reason, proposal);
        }
        _log?.Info("демон запущен (pid " + launch.Process.Id + ")");

        _userDisconnect = false;
        SetState(CoreConnectionState.Connecting);
        try
        {
            await ConnectCoreAsync(endpoint, proposal, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreDaemonNotRunningException)
        {
            SetState(CoreConnectionState.Disconnected);
            throw;
        }
        StartReconnectLoop();
    }

    private static string ReadStdErr(StringBuilder stdErr)
    {
        lock (stdErr)
            return stdErr.ToString().Trim();
    }

    // --- подключение каналов ---

    private async Task ConnectCoreAsync(EndpointInfo endpoint, DaemonLaunchProposal? proposal, CancellationToken cancellationToken)
    {
        var generation = ++_generation;
        try
        {
            _commands = await OpenChannelAsync(endpoint, "commands", generation, cancellationToken).ConfigureAwait(false);
            _events = await OpenChannelAsync(endpoint, "events", generation, cancellationToken).ConfigureAwait(false);
            _endpoint = endpoint;
            _eventStore.Reset(null, 0);
            await FetchSnapshotAsync(generation, cancellationToken).ConfigureAwait(false);
            await SubscribeEventsAsync(generation, cancellationToken).ConfigureAwait(false);
            SetState(CoreConnectionState.Connected);
            PublishSnapshot();
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            // Соединение отвергнуто/недоступно (устаревший endpoint.json) — демон не отвечает:
            // штатная причина без стека и предложение запуска. Соединение установлено, но
            // hello/протокол повреждён — остаётся ошибкой статуса (API_INCOMPATIBLE и т.п.).
            CloseChannels();
            throw new CoreDaemonNotRunningException(
                $"Демон ядра не отвечает: {DescribeConnectionFailure(ex)}.", proposal);
        }
        catch
        {
            CloseChannels();
            throw;
        }
    }

    private static bool IsConnectionFailure(Exception ex) =>
        ex is SocketException or IOException or ObjectDisposedException
        || ex is CoreCallException { Error: { Category: CoreErrorCategory.Transport } };

    private static string DescribeConnectionFailure(Exception ex) => ex switch
    {
        CoreCallException call => call.Error.Message, // русская причина из OpenChannelAsync, без стека
        _ => ex.Message,
    };

    private async Task<RpcConnection> OpenChannelAsync(
        EndpointInfo endpoint, string channel, int generation, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw new CoreCallException(CoreErrorClassifier.FromTransport(
                $"Не удалось соединиться с {endpoint}: {ex.Message}"));
        }

        var connection = new RpcConnection(client);
        var generationHolder = generation;
        connection.Closed += exception => OnChannelClosed(connection, generationHolder, exception);
        if (channel == "events")
            connection.NotificationReceived += frame => OnEventFrame(frame, generationHolder);

        var hello = await connection.CallAsync(
            "core.hello", HelloClient.BuildParams(ClientVersion, channel, endpoint.Token),
            RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (hello.IsTimeout)
        {
            connection.Dispose();
            throw new CoreCallException(CoreErrorClassifier.FromTimeout("core.hello"));
        }
        if (hello.Error is { } helloError)
        {
            connection.Dispose();
            throw new CoreCallException(CoreErrorClassifier.Classify(helloError));
        }
        _hello ??= HelloClient.ParseResult(hello.Result!);
        return connection;
    }

    private void OnChannelClosed(RpcConnection connection, int generation, Exception? exception)
    {
        if (generation != Volatile.Read(ref _generation) || _userDisconnect)
            return; // ответы/события предыдущего подключения отбрасываются
        _commands = null;
        _events = null;
        SetState(CoreConnectionState.Stale);
        _lastError = exception is null
            ? "Соединение с ядром закрыто."
            : "Обрыв связи с ядром: " + exception.Message;
        _log?.Error(_lastError);
        PublishSnapshot();
        StartReconnectLoop();
    }

    // --- переподключение ---

    private void StartReconnectLoop()
    {
        if (_userDisconnect || _reconnectTask is { IsCompleted: false })
            return;
        _reconnectCts = new CancellationTokenSource();
        var token = _reconnectCts.Token;
        _reconnectTask = Task.Run(() => ReconnectLoopAsync(token));
    }

    private async Task ReconnectLoopAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested && !_userDisconnect)
        {
            var delay = _reconnectPolicy.NextDelay(attempt);
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                // Смена процесса демона (другой pid/токен/endpoint) — перечитываем endpoint.json.
                var endpoint = EndpointFile.TryRead(_coreDirectory, out _);
                if (endpoint is null)
                {
                    attempt++;
                    continue;
                }
                _userDisconnect = false;
                await ConnectCoreAsync(endpoint, _proposal, cancellationToken).ConfigureAwait(false);
                _lastError = null;
                attempt = 0;
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (CoreDaemonNotRunningException ex)
            {
                // Демон не отвечает: повторять подключение к мёртвому адресу бессмысленно.
                // Устаревшие endpoint.json/daemon.lock удаляем; запуск демона — через
                // «Подключиться к ядру» (тот же диалог предложения запуска).
                CleanupDeadDaemonFiles();
                _log?.Error("переподключение: демон не отвечает: " + ex.Message);
                _lastError = "Демон ядра не отвечает: устаревшие endpoint.json и daemon.lock удалены. "
                    + "Нажмите «Подключиться к ядру», чтобы запустить демон заново.";
                PublishSnapshot();
                return;
            }
            catch (Exception ex)
            {
                _lastError = "Переподключение не удалось: " + ex.Message;
                PublishSnapshot();
                attempt++;
            }
        }
    }

    // --- снимок и события ---

    private async Task FetchSnapshotAsync(int generation, CancellationToken cancellationToken)
    {
        if (_commands is null || generation != Volatile.Read(ref _generation))
            return;
        var outcome = await _commands.CallAsync("state.get", null, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (generation != Volatile.Read(ref _generation))
            return; // ответ предыдущего подключения отбрасывается
        if (outcome.IsTimeout || outcome.Error is not null || outcome.Result is null)
            throw new CoreCallException(outcome.Error is { } error
                ? CoreErrorClassifier.Classify(error)
                : CoreErrorClassifier.FromTimeout("state.get"));

        var result = outcome.Result;
        _revision = JsonNodeHelpers.TryGetInt64(result["revision"], out var revValue) ? revValue : 0;
        var instanceId = JsonNodeHelpers.GetString(result["instance_id"]);
        var eventSeq = JsonNodeHelpers.TryGetInt64(result["event_seq"], out var seqValue) ? seqValue : 0;
        _eventStore.Reset(instanceId, eventSeq);
        var previousSessionState = _snapshot.SessionState;
        _snapshot = BuildSnapshot(result["data"] as JsonObject, instanceId, eventSeq);
        if (!Equals(previousSessionState, _snapshot.SessionState))
            _log?.Info($"сеанс: {previousSessionState ?? "нет данных"} → {_snapshot.SessionState ?? "нет данных"} "
                + $"(generation подключения {_generation})");
        SnapshotChanged?.Invoke(_snapshot);
    }

    private async Task SubscribeEventsAsync(int generation, CancellationToken cancellationToken)
    {
        if (_events is null || _snapshot.InstanceId is null)
            return;
        var parameters = new JsonObject
        {
            ["instance_id"] = _snapshot.InstanceId,
            ["after_seq"] = _eventStore.LastSeq,
            ["stats"] = false,
        };
        var outcome = await _events.CallAsync("events.subscribe", parameters, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (generation != Volatile.Read(ref _generation))
            return;
        if (outcome.Error is { Code: -32005 }) // RESYNC_REQUIRED — переснимок и переподписка
        {
            await FetchSnapshotAsync(generation, cancellationToken).ConfigureAwait(false);
            parameters["instance_id"] = _snapshot.InstanceId;
            parameters["after_seq"] = _eventStore.LastSeq;
            outcome = await _events.CallAsync("events.subscribe", parameters, RequestTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        if (outcome.Error is { } error)
            throw new CoreCallException(CoreErrorClassifier.Classify(error));
    }

    private void OnEventFrame(Ipc.Frames.JsonRpcFrame frame, int generation)
    {
        if (generation != Volatile.Read(ref _generation))
            return;
        if (frame.Method != "event" || frame.Body["params"] is not JsonObject parameters)
            return;
        var instanceId = JsonNodeHelpers.GetString(parameters["instance_id"]) ?? string.Empty;
        var seq = JsonNodeHelpers.TryGetInt64(parameters["seq"], out var s) ? s : 0;
        var topic = JsonNodeHelpers.GetString(parameters["topic"]) ?? string.Empty;

        var outcome = _eventStore.Append(instanceId, seq);
        switch (outcome)
        {
            case EventStoreOutcome.Duplicate:
                return; // дубль не повторяет эффект
            case EventStoreOutcome.GapDetected:
            case EventStoreOutcome.InstanceChanged:
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await FetchSnapshotAsync(generation, CancellationToken.None).ConfigureAwait(false);
                        await SubscribeEventsAsync(generation, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // ошибка пересинхронизации обработает переподключение
                    }
                });
                return;
        }

        _snapshot = _snapshot with { EventSeq = seq };
        PublishSnapshot();
        CoreEventReceived?.Invoke(new CoreEvent(instanceId, seq, topic, parameters["data"]));
    }

    // --- вызовы с operation_id и таймаутом ---

    private async Task<JsonNode?> InvokeCoreAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        parameters ??= new JsonObject();
        var mutating = RequiresOperationId(method);
        if (mutating && parameters["operation_id"] is null)
            parameters["operation_id"] = OperationIds.New();

        // modules.credentials.get требует токен локального сеанса; токен берётся из
        // endpoint.json и не передаётся в VM/журнал (секрет остаётся в Ipc-слое).
        if (method == "modules.credentials.get" && parameters["token"] is null && _endpoint?.Token is { } sessionToken)
            parameters["token"] = sessionToken;

        var outcome = await _commands!.CallAsync(method, parameters, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (outcome.IsTimeout)
        {
            _log?.Error($"RPC {method}: таймаут");
            if (mutating)
                return await ResolveUnknownOutcomeAsync(
                    parameters["operation_id"]?.GetValue<string>(), method, cancellationToken).ConfigureAwait(false);
            throw new CoreCallException(CoreErrorClassifier.FromTimeout(method));
        }

        if (outcome.Error is { } error)
        {
            var info = CoreErrorClassifier.Classify(error);
            _log?.Error($"RPC {method}: код {info.Code} — {info.Message}");
            if (info.Category == CoreErrorCategory.StaleRevision && RequiresExpectedRevision(method))
                SaveDraft(method, parameters);
            throw new CoreCallException(info);
        }

        return outcome.Result;
    }

    /// <summary>
    /// Таймаут изменяющего вызова: сверяем operations.get(operation_id) и состояние;
    /// pending/unknown — НЕ повторяем с новым ID («результат неизвестен»); failed — показываем причину.
    /// </summary>
    private async Task<JsonNode?> ResolveUnknownOutcomeAsync(
        string? operationId, string method, CancellationToken cancellationToken)
    {
        if (operationId is null || _commands is null)
            throw new CoreCallException(CoreErrorClassifier.FromTimeout(method));

        var check = await _commands.CallAsync(
            "operations.get", new JsonObject { ["operation_id"] = operationId },
            TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);

        if (check.IsTimeout || check.Error is not null)
            throw new CoreCallException(new CoreErrorInfo(
                -32007, "OUTCOME_UNKNOWN",
                $"Результат неизвестен: таймаут {method}, operations.get не подтвердил исход. Проверьте состояние ядра; повтор с новым ID запрещён.",
                CoreErrorCategory.OutcomeUnknown, null, null, null));

        var state = check.Result?["state"]?.GetValue<string>() ?? check.Result?["status"]?.GetValue<string>();
        if (string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase))
        {
            var data = check.Result?["data"] as JsonObject;
            throw new CoreCallException(new CoreErrorInfo(
                -32007, "OUTCOME_UNKNOWN",
                $"Операция {method} завершилась ошибкой: "
                + (data?["reason_code"]?.GetValue<string>() ?? data?["reason"]?.GetValue<string>() ?? "без причины"),
                CoreErrorCategory.OutcomeUnknown,
                data?["reason_code"]?.GetValue<string>(),
                data?["reason"]?.GetValue<string>(),
                data?["detail"]?.GetValue<string>()));
        }

        // Операция принята/выполнена — возвращаем её карточку, повтор не требуется.
        return check.Result;
    }

    private void SaveDraft(string method, JsonObject parameters)
    {
        var expected = JsonNodeHelpers.TryGetInt32(parameters["expected_config_rev"], out var r) ? r : 0;
        _draft = new StaleDraft(method, parameters, expected);
    }

    // --- capabilities ---

    private static string? CapabilityFor(string method)
    {
        var family = method.Split('.')[0];
        return family switch
        {
            "core" => null, // hello/health доступны всегда
            "connection" => "connection.control",
            "state" => "state.read",
            _ => family,
        };
    }

    private static bool RequiresOperationId(string method) =>
        MethodRequires(method, "operation_id");

    private static bool RequiresExpectedRevision(string method) =>
        MethodRequires(method, "expected_config_rev");

    private static bool MethodRequires(string method, string parameter)
    {
        var plan = Contract.ContractCatalog.Planned.FirstOrDefault(m => m.Name == method);
        return plan?.RequiredParams.Contains(parameter) ?? false;
    }

    // --- состояние и снимки ---

    private void SetState(CoreConnectionState state)
    {
        _state = state;
        PublishSnapshot();
    }

    private void CloseChannels()
    {
        _commands?.Dispose();
        _events?.Dispose();
        _commands = null;
        _events = null;
    }

    private void PublishSnapshot()
    {
        _snapshot = _snapshot with
        {
            Core = CoreBadge(),
            LastError = _lastError,
            IsStale = _state == CoreConnectionState.Stale,
            UpdatedAt = _clock.UtcNow,
        };
        SnapshotChanged?.Invoke(_snapshot);
    }

    private StatusView CoreBadge() => _state switch
    {
        CoreConnectionState.Connected => new StatusView("Ядро", "подключено", StatusKind.Ok),
        CoreConnectionState.Connecting => new StatusView("Ядро", "подключение…", StatusKind.Warn),
        CoreConnectionState.Stale => new StatusView("Ядро", "устарело (обрыв)", StatusKind.Error),
        CoreConnectionState.Error => new StatusView("Ядро", "ошибка", StatusKind.Error),
        _ => new StatusView("Ядро", "отключено", StatusKind.Off),
    };

    private AppSnapshot BuildSnapshot(JsonObject? data, string? instanceId, long? eventSeq)
    {
        // state.get: состояние сеанса в data.connection.status (проверено на реальном демоне);
        // data.session.state — запасной вариант.
        var sessionState = data?["connection"]?["status"]?.GetValue<string>()
            ?? data?["session"]?["state"]?.GetValue<string>();
        var profile = data?["active_profile"]?.GetValue<string>() ?? data?["profile"]?.GetValue<string>();
        var mode = data?["mode"]?.GetValue<string>();
        bool? panicDisabled = null;
        if (data?["panic_disabled"] is JsonValue pd && pd.TryGetValue(out bool pdBool))
            panicDisabled = pdBool;
        else if (data?["session"]?["panic_disabled"] is JsonValue sp && sp.TryGetValue(out bool spBool))
            panicDisabled = spBool;

        return new AppSnapshot
        {
            Core = CoreBadge(),
            Session = StatusBadges.Session(sessionState),
            // Пакет 6: публичный снимок state.get содержит ключи настроек — режим захвата
            // это capture_mode (ключа «capture» ядро в снимок не кладёт).
            Capture = StatusBadges.Capture(JsonNodeHelpers.GetString(data?["capture_mode"])),
            // Пилюля «Профиль подключения»: активный профиль сеанса (state.get active_profile).
            // Профили маршрутизации (routing_profiles) — отдельная сущность; плитки главной подписаны явно.
            Profile = new StatusView("Профиль подключения", profile ?? "—",
                profile is null ? StatusKind.Unknown : StatusKind.Ok),
            Mode = StatusBadges.Mode(mode, null),
            UpdatedAt = _clock.UtcNow,
            Source = Source,
            InstanceId = instanceId,
            EventSeq = eventSeq,
            Revision = _revision,
            SessionState = sessionState,
            PanicDisabled = panicDisabled,
            Capabilities = _hello?.Capabilities ?? [],
        };
    }
}
