using System.Text.Json;
using Obhody.Application;
using Obhody.CoreClient;
using Obhody.Domain;

namespace Obhody.Windows;

/// <summary>
/// Долговременный шлюз к ядру: одно соединение с переподключением по
/// паузам 0,5/1/2/5/10/30 с и разбросом. Состояние связи сообщает
/// контроллеру сеанса через колбэки.
/// </summary>
public sealed class ReconnectingGateway : ICoreGateway, IDisposable
{
    private readonly string _dataDir;
    private readonly Action _onConnected;
    private readonly Action _onDisconnected;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _callGate = new(1, 1);
    private readonly Random _jitter = new();

    private RpcConnection? _connection;
    private CoreApiClient? _api;
    private int _started;

    /// <summary>События профиля с отдельного соединения канала events.</summary>
    public Action<string, long>? OnProfileEvent { get; set; }

    public ReconnectingGateway(string dataDir, Action onConnected, Action onDisconnected)
    {
        _dataDir = dataDir;
        _onConnected = onConnected;
        _onDisconnected = onDisconnected;
    }

    public void Start()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
        {
            _ = Task.Run(() => RunLoopAsync(_cts.Token));
        }
    }

    private static void Trace(string message)
    {
        if (Environment.GetEnvironmentVariable("OBHODY_LINK_TRACE") != "1")
        {
            return;
        }

        try
        {
            var path = Path.Combine(Path.GetTempPath(), "obhody-link.log");
            File.AppendAllText(path, $"{DateTimeOffset.UtcNow:HH:mm:ss.fff} {message}\n");
        }
        catch (IOException)
        {
            // Трассировка не рвёт работу.
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int attempt = 0;
        Trace("loop start");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var endpoint = EndpointLocator.TryLocate(_dataDir);
                Trace($"locate: {(endpoint is null ? "null" : endpoint.Host + ":" + endpoint.Port)}");
                if (endpoint is null)
                {
                    _onDisconnected();
                    await Task.Delay(ReconnectPolicy.GetDelay(attempt++, _jitter), ct).ConfigureAwait(false);
                    continue;
                }

                var connection = await RpcConnection.ConnectAsync(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
                var api = new CoreApiClient(connection);
                await api.HelloAsync(endpoint.Token, ct).ConfigureAwait(false);
                Trace("hello ok");

                await _callGate.WaitAsync(ct).ConfigureAwait(false);
                _connection = connection;
                _api = api;
                _callGate.Release();

                _onConnected();
                attempt = 0;

                // Отдельное соединение канала событий: RPC в канале events
                // не обслуживается, поэтому события читаются здесь.
                _ = Task.Run(() => RunEventsLoopAsync(endpoint, ct), CancellationToken.None);

                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.Closed += _ => closed.TrySetResult(true);
                await closed.Task.ConfigureAwait(false);
                _onDisconnected();

                await _callGate.WaitAsync(ct).ConfigureAwait(false);
                _connection?.Dispose();
                _connection = null;
                _api = null;
                _callGate.Release();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Trace("loop error: " + ex.GetType().Name + ": " + ex.Message);
                _onDisconnected();
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(ReconnectPolicy.GetDelay(attempt++, _jitter), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Цикл канала событий: рукопожатие events, подписка с instance_id из
    /// снимка, пересылка событий в OnProfileEvent. При обрыве — выход;
    /// новый цикл создаётся при следующем подключении командного канала.
    /// </summary>
    private async Task RunEventsLoopAsync(EndpointLocator.EndpointInfo endpoint, CancellationToken ct)
    {
        try
        {
            var api = await WaitForApiAsync(ct).ConfigureAwait(false);
            var snapshot = await GetSnapshotAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(snapshot.InstanceId))
            {
                return;
            }

            using var eventsConnection = await RpcConnection.ConnectAsync(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
            var eventsApi = new CoreApiClient(eventsConnection);
            await eventsApi.HelloEventsAsync(endpoint.Token, ct).ConfigureAwait(false);
            await eventsApi.SubscribeEventsAsync(snapshot.InstanceId, 0, ct).ConfigureAwait(false);

            eventsApi.ProfileEvent += notification =>
            {
                try
                {
                    if (notification.TryGetProperty("params", out var parameters) &&
                        parameters.ValueKind == JsonValueKind.Object &&
                        parameters.TryGetProperty("instance_id", out var instance) &&
                        parameters.TryGetProperty("seq", out var seq) &&
                        instance.GetString() is string instanceId &&
                        seq.TryGetInt64(out var seqValue))
                    {
                        OnProfileEvent?.Invoke(instanceId, seqValue);
                    }
                }
                catch (Exception)
                {
                    // Повреждённое событие не рвёт соединение.
                }
            };

            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            eventsConnection.Closed += _ => closed.TrySetResult(true);
            await closed.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // События — не критичный канал: сбой не рвёт командное соединение.
        }
    }

    public async Task<CoreSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        var result = await api.GetStateAsync(ct).ConfigureAwait(false);
        var snapshot = SnapshotMapper.MapStateGet(result);
        try
        {
            var health = await api.GetHealthAsync(ct).ConfigureAwait(false);
            snapshot = SnapshotMapper.ApplyHealth(snapshot, health);
        }
        catch (CoreRpcException)
        {
            // Health недоступен — состояние сеанса остаётся неизвестным (Stopped).
        }

        return snapshot;
    }

    public async Task<MutationResult> SelectNodeAsync(string operationId, string nodeId, int expectedConfigRev, int catalogRev, CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        return MutationMapper.Map(await api.SelectNodeAsync(operationId, nodeId, expectedConfigRev, catalogRev, ct).ConfigureAwait(false));
    }

    public async Task<MutationResult> RestartAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        return MutationMapper.Map(await api.RestartAsync(operationId, expectedConfigRev, ct).ConfigureAwait(false));
    }

    public async Task<MutationResult> StartAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        return MutationMapper.Map(await api.StartAsync(operationId, expectedConfigRev, ct).ConfigureAwait(false));
    }

    public async Task<MutationResult> StopAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        return MutationMapper.Map(await api.StopAsync(operationId, expectedConfigRev, ct).ConfigureAwait(false));
    }

    public async Task<MutationResult> PanicDisableAsync(string operationId, CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        return MutationMapper.Map(await api.PanicDisableAsync(operationId, ct).ConfigureAwait(false));
    }

    public async Task<System.Text.Json.JsonElement> RawCallAsync(string method, System.Text.Json.JsonElement? parameters, CancellationToken ct)
    {
        var api = await WaitForApiAsync(ct).ConfigureAwait(false);
        return await api.CallRawAsync(method, parameters, ct).ConfigureAwait(false);
    }

    private async Task<CoreApiClient> WaitForApiAsync(CancellationToken ct)
    {
        if (_api is { } ready)
        {
            return ready;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            while (_api is null)
            {
                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Ядро недоступно: соединение не установлено.");
        }

        return _api ?? throw new InvalidOperationException("Ядро недоступно.");
    }

    /// <summary>Синхронная остановка при выходе приложения.</summary>
    public void CancelAndDispose()
    {
        _cts.Cancel();
        _connection?.Dispose();
        _cts.Dispose();
        _callGate.Dispose();
    }

    public void Dispose() => CancelAndDispose();
}