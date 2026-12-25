namespace BypassTray.Application.State;

/// <summary>Вид статуса индикатора: подпись, значение и класс (символ+цвет+подпись).</summary>
public enum StatusKind
{
    Ok,
    Warn,
    Error,
    Unknown,
    Off,
}

public sealed record StatusView(string Name, string Value, StatusKind Kind)
{
    /// <summary>Символ дублирует цвет: ✓ / ! / ✕ / ? / —.</summary>
    public string Symbol => Kind switch
    {
        StatusKind.Ok => "✓",
        StatusKind.Warn => "!",
        StatusKind.Error => "✕",
        StatusKind.Unknown => "?",
        StatusKind.Off => "—",
        _ => "?",
    };

    public string Color => Kind switch
    {
        StatusKind.Ok => "#2E7D32",
        StatusKind.Warn => "#B26A00",
        StatusKind.Error => "#C62828",
        _ => "#616161",
    };

    public string Display => $"{Name}: {Symbol} {Value}";

    /// <summary>Промежуточное состояние (подключение/запуск/остановка/восстановление) — для пульса индикатора.</summary>
    public bool IsTransient => Kind == StatusKind.Warn;
}