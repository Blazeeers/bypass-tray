using Obhody.Domain;

namespace Obhody.Application;

/// <summary>
/// Контроллер сеанса: связывает ядро, граф и команды. Один интент — один
/// operation_id; повторный щелчок не отправляет две команды.
/// </summary>
public sealed class SessionController(ICoreGateway gateway) : IDisposable
{
    private readonly ICoreGateway _gateway = gateway;

    /// <summary>Шлюз для сервисов страниц (профили, настройки, проверки).</summary>
    public ICoreGateway Gateway => _gateway;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly Dictionary<string, string> _intentOperationIds = new(StringComparer.Ordinal);

    public SnapshotLink Link { get; private set; } = new(LinkState.Connecting, null, null);

    /// <summary>Снимок обновлён (первичный снимок, событие, переподключение).</summary>
    public event Action<SnapshotLink>? LinkChanged;

    /// <summary>Ошибка команды для отображения. Остаток до разрешения пользователем.</summary>
    public event Action<string>? CommandFailed;

    public void OnConnected() =>
        Publish(new SnapshotLink(LinkState.Connected, DateTimeOffset.UtcNow, Link.Snapshot));

    public void OnDisconnected()
    {
        // Потеря связи не выглядит отключением: последний снимок и время
        // остаются видимыми, команды отключаются.
        Publish(new SnapshotLink(LinkState.Disconnected, DateTimeOffset.UtcNow, Link.Snapshot));
    }

    public async Task RefreshSnapshotAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = await _gateway.GetSnapshotAsync(ct).ConfigureAwait(false);
            Publish(new SnapshotLink(LinkState.Connected, DateTimeOffset.UtcNow, snapshot));
        }
        catch (OperationCanceledException)
        {
            // Остановка контроллера — не ошибка.
        }
        catch (Exception ex)
        {
            CommandFailed?.Invoke($"Не удалось получить состояние ядра: {ex.Message}");
        }
    }

    /// <summary>
    /// Выбор узла. При работающем сеансе ядро отвечает deferred=true:
    /// действующим остаётся applied-узел, новый показывается как отложенный.
    /// </summary>
    public async Task SelectNodeAsync(string nodeId, CancellationToken ct)
    {
        if (Link.Snapshot is not { } snapshot || Link.State != LinkState.Connected)
        {
            CommandFailed?.Invoke("Нет связи с ядром — выбор недоступен.");
            return;
        }

        await RunExclusiveAsync("select:" + nodeId, async operationId =>
        {
            await _gateway.SelectNodeAsync(operationId, nodeId, snapshot.ConfigRev, snapshot.CatalogRev, ct).ConfigureAwait(false);
            await RefreshSnapshotAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Подтверждённый перезапуск: новое поколение применяет отложенный узел.</summary>
    public async Task RestartAsync(CancellationToken ct)
    {
        if (Link.Snapshot is not { } snapshot || Link.State != LinkState.Connected)
        {
            CommandFailed?.Invoke("Нет связи с ядром — перезапуск недоступен.");
            return;
        }

        await RunExclusiveAsync("restart", async operationId =>
        {
            await _gateway.RestartAsync(operationId, snapshot.ConfigRev, ct).ConfigureAwait(false);
            await RefreshSnapshotAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (Link.Snapshot is not { } snapshot || Link.State != LinkState.Connected)
        {
            CommandFailed?.Invoke("Нет связи с ядром — запуск недоступен.");
            return;
        }

        await RunExclusiveAsync("start", async operationId =>
        {
            await _gateway.StartAsync(operationId, snapshot.ConfigRev, ct).ConfigureAwait(false);
            await RefreshSnapshotAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (Link.Snapshot is not { } snapshot || Link.State != LinkState.Connected)
        {
            CommandFailed?.Invoke("Нет связи с ядром — остановка недоступна.");
            return;
        }

        await RunExclusiveAsync("stop", async operationId =>
        {
            await _gateway.StopAsync(operationId, snapshot.ConfigRev, ct).ConfigureAwait(false);
            await RefreshSnapshotAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Аварийное отключение доступно в любом состоянии сеанса.</summary>
    public async Task PanicDisableAsync(CancellationToken ct)
    {
        if (Link.State != LinkState.Connected)
        {
            CommandFailed?.Invoke("Нет связи с ядром — аварийное отключение недоступно.");
            return;
        }

        await RunExclusiveAsync("panic", async operationId =>
        {
            await _gateway.PanicDisableAsync(operationId, ct).ConfigureAwait(false);
            await RefreshSnapshotAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Обработка события профиля. Дубликаты не применяются дважды.</summary>
    public ReduceOutcome HandleEvent(string instanceId, long seq)
    {
        if (Link.Snapshot is not { } current)
        {
            return ReduceOutcome.ResyncRequired;
        }

        var outcome = SnapshotReducer.ApplyEvent(current, instanceId, seq, out _);
        if (outcome == ReduceOutcome.ResyncRequired)
        {
            _ = RefreshSnapshotAsync(CancellationToken.None);
        }

        return outcome;
    }

    private async Task RunExclusiveAsync(string intent, Func<string, Task> action, CancellationToken ct)
    {
        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_intentOperationIds.TryGetValue(intent, out var operationId))
            {
                operationId = Guid.NewGuid().ToString("D");
                _intentOperationIds[intent] = operationId;
            }

            try
            {
                await action(operationId).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CommandFailed?.Invoke(ex.Message);
            }
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private void Publish(SnapshotLink link)
    {
        Link = link;
        LinkChanged?.Invoke(link);
    }

    public void Dispose() => _commandGate.Dispose();
}