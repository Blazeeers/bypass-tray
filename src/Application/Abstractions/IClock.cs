namespace BypassTray.Application.Abstractions;

/// <summary>Источник времени; внедряется для тестируемости.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}