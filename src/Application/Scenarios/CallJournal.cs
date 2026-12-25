namespace BypassTray.Application.Scenarios;

/// <summary>Запись журнала вызовов: метод, время, успех/код ошибки. Параметры не сохраняются.</summary>
public sealed record CallJournalEntry(string Method, DateTimeOffset At, bool Ok, string? ErrorCode);

/// <summary>
/// Лёгкий журнал вызовов RPC для экрана «Контракт»: метод, время, ok/код ошибки.
/// Параметры вызова (включая секреты и пути) не логируются. Потолок записей — 200.
/// </summary>
public sealed class CallJournal
{
    public const int MaxEntries = 200;

    private readonly List<CallJournalEntry> _entries = [];
    private readonly object _gate = new();

    public void Record(string method, bool ok, string? errorCode = null)
    {
        lock (_gate)
        {
            _entries.Add(new CallJournalEntry(method, DateTimeOffset.UtcNow, ok, errorCode));
            if (_entries.Count > MaxEntries)
                _entries.RemoveAt(0);
        }
    }

    public IReadOnlyList<CallJournalEntry> Entries
    {
        get
        {
            lock (_gate)
                return [.. _entries];
        }
    }

    /// <summary>Последняя запись по методу (null — метод ещё не вызывался).</summary>
    public CallJournalEntry? LastFor(string method)
    {
        lock (_gate)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
                if (_entries[i].Method == method)
                    return _entries[i];
            return null;
        }
    }
}