namespace BypassTray.Application.State;

/// <summary>
/// Построение статусных пилюль из сырых значений ядра (state.get / core.health / settings.get).
/// Чистые функции: одно и то же состояние → одно и то же представление (символ+цвет+подпись).
/// </summary>
public static class StatusBadges
{
    /// <summary>Пилюля «Сеанс» по сырому состоянию сеанса; нет данных — «нет данных».</summary>
    public static StatusView Session(string? sessionState) => sessionState switch
    {
        "running" => new StatusView("Сеанс", "запущен", StatusKind.Ok),
        "stopped" => new StatusView("Сеанс", "остановлен", StatusKind.Off),
        "starting" => new StatusView("Сеанс", "запускается", StatusKind.Warn),
        "stopping" => new StatusView("Сеанс", "останавливается", StatusKind.Warn),
        "degraded" => new StatusView("Сеанс", "деградация", StatusKind.Error),
        "recovery" => new StatusView("Сеанс", "восстановление", StatusKind.Warn),
        _ => new StatusView("Сеанс", "нет данных", StatusKind.Unknown),
    };

    /// <summary>
    /// Пилюля «Захват» (пакет 6): три честных текста — режим выбран ядром (capture_mode);
    /// режим не заявлен, но системный прокси включён (факт чтения HKCU, не управление);
    /// ядро не отдаёт режим — «не задан» с пояснением (при подключении) или без него.
    /// Факт платформенных ресурсов (TUN/прокси) — в тексте экрана, не в пилюле.
    /// </summary>
    public static StatusView Capture(string? selectedMode, string? systemProxyFact = null, bool coreConnected = false)
    {
        if (!string.IsNullOrWhiteSpace(selectedMode))
            return new StatusView("Захват", "выбран: " + selectedMode, StatusKind.Unknown);
        if (!string.IsNullOrWhiteSpace(systemProxyFact))
            return new StatusView("Захват", systemProxyFact + "; режим захвата ядром не заявлен", StatusKind.Unknown);
        return coreConnected
            ? new StatusView("Захват", "не задан (ядро не отдаёт режим захвата)", StatusKind.Unknown)
            : new StatusView("Захват", "не задан", StatusKind.Off);
    }

    /// <summary>
    /// Пилюля «Режим»: режим из state.get, иначе пресет автоматики (settings automation.preset);
    /// ничего нет — «—».
    /// </summary>
    public static StatusView Mode(string? mode, string? automationPreset)
    {
        var value = !string.IsNullOrWhiteSpace(mode) ? mode
            : !string.IsNullOrWhiteSpace(automationPreset) ? automationPreset
            : "—";
        return new StatusView("Режим", value, value == "—" ? StatusKind.Unknown : StatusKind.Ok);
    }
}