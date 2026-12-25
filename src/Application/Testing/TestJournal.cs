namespace BypassTray.Application.Testing;

/// <summary>Статус шага испытания: ok / fail / skip.</summary>
public enum TestStepStatus
{
    Ok,
    Fail,
    Skip,
}

/// <summary>Запись журнала испытания: шаг, имя, время, статус, безопасная деталь.</summary>
public sealed record TestStepEntry(
    string ScenarioId,
    int Index,
    string Name,
    DateTimeOffset At,
    TestStepStatus Status,
    string? Detail);

/// <summary>
/// Кольцевой буфер журнала выполняемых операций для отчёта: ограниченный размер
/// (500 записей), старые записи вытесняются. Потокобезопасен.
/// </summary>
public sealed class OperationRingBuffer
{
    public const int Capacity = 500;

    private readonly Queue<TestStepEntry> _entries = new();
    private readonly object _gate = new();

    public void Add(TestStepEntry entry)
    {
        lock (_gate)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > Capacity)
                _entries.Dequeue();
        }
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public IReadOnlyList<TestStepEntry> Entries
    {
        get { lock (_gate) return [.. _entries]; }
    }
}