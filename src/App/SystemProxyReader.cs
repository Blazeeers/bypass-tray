using Microsoft.Win32;

namespace BypassTray.App;

/// <summary>
/// Факт о системном прокси только чтением (пакет 6 ТЗ): HKCU Internet Settings —
/// ProxyEnable/ProxyServer. Прокси из WPF не управляется: чтение — наличие и адрес,
/// запись/включение — исключены. Шов тестов — <see cref="ReadFact"/>.
/// </summary>
public static class SystemProxyReader
{
    public const string SettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>Шов тестов: функция чтения факта (null — прокси не включён/нет данных).</summary>
    public static Func<string?>? ReadFact { get; set; }

    /// <summary>Факт «системный прокси включён (ProxyServer=…)» или null (выключен/нет доступа).</summary>
    public static string? Read() => ReadFact?.Invoke() ?? ReadRegistry();

    private static string? ReadRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath);
            if (key is null)
                return null;
            var enabled = key.GetValue("ProxyEnable") is int enableValue && enableValue != 0;
            if (!enabled)
                return null;
            var server = key.GetValue("ProxyServer") as string;
            return string.IsNullOrWhiteSpace(server)
                ? "системный прокси включён (ProxyServer не задан)"
                : $"системный прокси включён (ProxyServer={server})";
        }
        catch (Exception)
        {
            // Нет доступа к реестру — факта нет; выдумывать состояние прокси нельзя.
            return null;
        }
    }
}