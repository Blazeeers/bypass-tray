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
    /// Пилюля «Захват»: выбранный режим, если ядро его отдаёт (capture_mode),
    /// иначе «не задан». Факт платформенных ресурсов (TUN/прокси) — в тексте экрана, не в пилюле.
    /// </summary>
    public static StatusView Capture(string? selectedMode) =>
        string.IsNullOrWhiteSpace(selectedMode)
            ? new StatusView("Захват", "не задан", StatusKind.Off)
            : new StatusView("Захват", "выбран: " + selectedMode, StatusKind.Unknown);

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