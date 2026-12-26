namespace BypassTray.Application.Onboarding;

/// <summary>Результат проверки доступности каталога данных (папка/права).</summary>
/// <param name="Exists">Каталог существовал до проверки.</param>
/// <param name="Created">Каталог создан проверкой.</param>
/// <param name="Writable">Есть права на запись (пробный файл записан и удалён).</param>
/// <param name="Error">Причина отказа (null — доступ проверен).</param>
public sealed record DataDirProbeResult(bool Exists, bool Created, bool Writable, string? Error);

/// <summary>
/// Проверка доступности каталога данных для визарда: существует/создаётся, права на запись.
/// Секреты не затрагиваются; пробный файл — служебный, удаляется сразу.
/// </summary>
public static class DataDirProbe
{
    public static DataDirProbeResult Probe(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new DataDirProbeResult(false, false, false, "путь не задан");
        try
        {
            var existed = Directory.Exists(path);
            if (!existed)
                Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".bypasstray-write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return new DataDirProbeResult(existed, !existed, true, null);
        }
        catch (Exception ex)
        {
            return new DataDirProbeResult(Directory.Exists(path), false, false, ex.Message);
        }
    }

    /// <summary>Человекочитаемый результат проверки и следующий шаг.</summary>
    public static string Describe(DataDirProbeResult result) => result switch
    {
        { Error: not null } => "Каталог данных недоступен: " + result.Error
            + " Укажите другой каталог или выдайте права на запись.",
        { Created: true } => "Каталог данных создан и доступен для записи.",
        { Writable: true } => "Каталог данных доступен для записи.",
        _ => "Каталог данных недоступен.",
    };
}

/// <summary>
/// Пояснение при отказе UAC (этап 3 ТЗ): какая функция недоступна и что можно без неё.
/// Формулировки — из docs/DEVELOPERS.md и ReadinessModel (режимы захвата, системный прокси).
/// </summary>
public static class UacNotice
{
    /// <summary>TUN недоступен без прав администратора: что отключено и что работает.</summary>
    public const string TunUnavailable =
        "TUN требует прав администратора (права GUI не повышаются): режимы захвата tun_split/tun_full недоступны. "
        + "Без TUN доступна маршрутизация через существующий прокси; системный прокси — если он не занят другим владельцем.";
}