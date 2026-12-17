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

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var endpoint = EndpointLocator.TryLocate(_dataDir);
                if (endpoint is null)
                {
                    _onDisconnected();
                    await Task.Delay(ReconnectPolicy.GetDelay(attempt++, _jitter), ct).ConfigureAwait(false);
                    continue;
                }

                var connection = await RpcConnection.ConnectAsync(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
                var api = new CoreApiClient(connection);
                await api.HelloAsync(endpoint.Token, ct).ConfigureAwait(false);

                await _callGate.WaitAsync(ct).ConfigureAwait(false);
                _connection = connection;
                _api = api;
                _callGate.Release();

                _onConnected();
                attempt = 0;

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
            catch (Exception)
            {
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