namespace BypassTray.Ipc.Transport;

/// <summary>Итог проверки события по порядку.</summary>
public enum EventStoreOutcome
{
    /// <summary>Событие принято (seq = предыдущий + 1).</summary>
    Accepted,

    /// <summary>Дубль (seq уже обработан) — эффект не повторяется.</summary>
    Duplicate,

    /// <summary>Пропуск номера — требуется переснимок и переподписка.</summary>
    GapDetected,

    /// <summary>Сменился instance_id — требуется переснимок и переподписка.</summary>
    InstanceChanged,
}

/// <summary>
/// Последовательное хранилище событий: один экземпляр на соединение,
/// дедупликация по seq, детект пропуска и смены instance_id.
/// </summary>
public sealed class EventStore
{
    private long _lastSeq;
    private string? _instanceId;
    private int _count;

    public long LastSeq => _lastSeq;
    public string? InstanceId => _instanceId;
    public int Count => _count;

    public EventStoreOutcome Append(string instanceId, long seq)
    {
        if (_instanceId is not null && !string.Equals(_instanceId, instanceId, StringComparison.Ordinal))
            return EventStoreOutcome.InstanceChanged;
        if (_instanceId is null)
        {
            _instanceId = instanceId;
            _lastSeq = seq;
            _count++;
            return EventStoreOutcome.Accepted;
        }
        if (seq <= _lastSeq)
            return EventStoreOutcome.Duplicate;
        if (seq > _lastSeq + 1)
            return EventStoreOutcome.GapDetected;
        _lastSeq = seq;
        _count++;
        return EventStoreOutcome.Accepted;
    }

    /// <summary>Сброс курсоров (переснимок после RESYNC_REQUIRED или смены instance_id).</summary>
    public void Reset(string? instanceId, long seq)
    {
        _instanceId = instanceId;
        _lastSeq = seq;
    }
}