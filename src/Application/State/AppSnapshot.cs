using BypassTray.Application.Navigation;

namespace BypassTray.Application.State;

/// <summary>Неизменяемый снимок состояния для UI. UI получает только его.</summary>
public sealed record AppSnapshot
{
    public required StatusView Core { get; init; }
    public required StatusView Session { get; init; }
    public required StatusView Capture { get; init; }
    public required StatusView Profile { get; init; }
    public required StatusView Mode { get; init; }

    /// <summary>Последняя ошибка (сырой текст; в UI показывается маскированный).</summary>
    public string? LastError { get; init; }

    /// <summary>Экран, к которому относится ошибка (для кнопки «Открыть объект»).</summary>
    public ScreenId? LastErrorScreen { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Данные устарели (обрыв связи) — изменения запрещены.</summary>
    public bool IsStale { get; init; }

    /// <summary>Источник данных: «Реальное ядро» или явно помеченная «Симуляция».</summary>
    public string Source { get; init; } = "Реальное ядро";

    /// <summary>Идентификатор экземпляра ядра (instance_id из снимка).</summary>
    public string? InstanceId { get; init; }

    /// <summary>Курсор событий: event_seq последнего обработанного события.</summary>
    public long? EventSeq { get; init; }

    /// <summary>Ревизия состояния (revision из state.get).</summary>
    public long? Revision { get; init; }

    /// <summary>Сырое состояние сеанса из state.get (stopped/starting/running/stopping/degraded/recovery).</summary>
    public string? SessionState { get; init; }

    /// <summary>Аварийный режим panic_disabled из state.get (переживает перезапуск демона).</summary>
    public bool? PanicDisabled { get; init; }

    /// <summary>Capabilities из core.hello.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}