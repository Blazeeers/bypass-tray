namespace BypassTray.Application.Components;

/// <summary>
/// Компонент обхода: идентификатор, отображаемое имя, имена файлов (glob: «*», «?»)
/// и признаки. Пути на конкретной машине в каталоге не фиксируются — только имена файлов.
/// </summary>
public sealed record ComponentSpec(
    string Id,
    string DisplayName,
    IReadOnlyList<string> FileNames,
    bool IsServiceModule,
    bool IsAuxiliary,
    string Description)
{
    /// <summary>
    /// Проба версии — только у движков (xray, sing-box, bypass-manager). Сервисные модули
    /// (zapret2, tg-ws-proxy) и сопутствующие (wintun, geo-базы, апдейтер) не пробуем:
    /// чужие EXE не запускаются (инцидент: TgWsProxy_windows.exe открывал окно на «--version»).
    /// </summary>
    public bool ProbeVersion => !IsServiceModule && !IsAuxiliary;
}

/// <summary>Каталог компонентов: основные (xray, sing-box, zapret2, tg-ws-proxy) и сопутствующие.</summary>
public static class ComponentCatalog
{
    public const string Xray = "xray";
    public const string SingBox = "sing-box";
    public const string Zapret2 = "zapret2";
    public const string TgWsProxy = "tg-ws-proxy";
    public const string Wintun = "wintun";
    public const string GeoIp = "geoip";
    public const string GeoSite = "geosite";
    public const string BypassUpdater = "bypass-updater";
    public const string BypassManager = "bypass-manager";

    public static IReadOnlyList<ComponentSpec> All { get; } =
    [
        new(Xray, "xray", ["xray.exe"], IsServiceModule: false, IsAuxiliary: false,
            "VPN-движок xray (нужен для VPN-профилей)."),
        new(SingBox, "sing-box", ["sing-box.exe"], IsServiceModule: false, IsAuxiliary: false,
            "VPN-движок sing-box (нужен для VPN-профилей)."),
        new(Zapret2, "zapret2", ["winws.exe", "zapret2.exe", "winws2.exe"], IsServiceModule: true, IsAuxiliary: false,
            "Обход DPI zapret2 (сервисный модуль ядра)."),
        new(TgWsProxy, "tg-ws-proxy", ["tg-ws-proxy.exe", "tgws.exe", "TgWsProxy*.exe"], IsServiceModule: true, IsAuxiliary: false,
            "WebSocket-прокси для Telegram (сервисный модуль ядра)."),
        new(Wintun, "wintun.dll", ["wintun.dll"], IsServiceModule: false, IsAuxiliary: true,
            "Драйвер TUN-интерфейса (sing-box/xray TUN)."),
        new(GeoIp, "geoip.dat", ["geoip.dat"], IsServiceModule: false, IsAuxiliary: true,
            "GeoIP-база маршрутизации."),
        new(GeoSite, "geosite.dat", ["geosite.dat"], IsServiceModule: false, IsAuxiliary: true,
            "GeoSite-база доменов."),
        new(BypassUpdater, "bypass-updater", ["bypass-updater.exe"], IsServiceModule: false, IsAuxiliary: true,
            "Обновлятор ядра (bypass-updater serve)."),
        new(BypassManager, "bypass-manager", ["bypass-manager.exe"], IsServiceModule: false, IsAuxiliary: false,
            "Ядро маршрутизации (демон serve)."),
    ];

    /// <summary>Основные компоненты (таблица мастера и экрана «Компоненты»).</summary>
    public static IReadOnlyList<ComponentSpec> Primary =>
        [.. All.Where(s => !s.IsAuxiliary && s.Id != BypassManager)];

    /// <summary>Сопутствующие (wintun, geo-базы, апдейтер).</summary>
    public static IReadOnlyList<ComponentSpec> Auxiliary =>
        [.. All.Where(s => s.IsAuxiliary)];

    public static ComponentSpec? ById(string id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Совпадает ли имя файла с одним из паттернов компонента (glob «*», «?»).</summary>
    public static bool MatchesFileName(ComponentSpec spec, string fileName) =>
        spec.FileNames.Any(pattern => GlobMatch(pattern, fileName));

    /// <summary>Glob-сопоставление имени файла («*» — любые символы, «?» — один).</summary>
    public static bool GlobMatch(string pattern, string value)
    {
        if (pattern.IndexOf('*') < 0 && pattern.IndexOf('?') < 0)
            return string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase);
        var regex = "^" + string.Concat(pattern.Select(c => c switch
        {
            '*' => ".*",
            '?' => ".",
            _ => System.Text.RegularExpressions.Regex.Escape(c.ToString()),
        })) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(value, regex,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}