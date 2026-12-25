namespace BypassTray.Application.Navigation;

public enum ScreenId
{
    Dashboard = 0,
    Session = 1,
    VpnNodes = 2,
    Profiles = 3,
    Automation = 4,
    Catalog = 5,
    Modules = 6,
    Checks = 7,
    Tests = 8,
    Events = 9,
    Markers = 10,
    Contract = 11,
    Network = 12,
    Transfer = 13,
    Updates = 14,
    Components = 15,
    Settings = 16,
    About = 17,
}

public sealed record Screen(ScreenId Id, string Title, string Group, string NextAction);

/// <summary>
/// Карта разделов: группы рейла и экраны внутри. Клавиши: Alt/Ctrl+1..9 — экраны 1..9,
/// Alt/Ctrl+0 — экран 10, Alt/Ctrl+- — 11, Alt/Ctrl+= — 12; переключение по порядку —
/// Alt/Ctrl+стрелка вправо/влево (Cycle). Esc — снять выбор.
/// </summary>
public static class ScreenCatalog
{
    public static IReadOnlyList<Screen> All { get; } =
    [
        new(ScreenId.Dashboard, "Главная", "Главная", "Смотрите виджеты главной; настройте состав кнопкой «Настроить главную»."),
        new(ScreenId.Session, "Сеанс", "Соединение", "Подключитесь к ядру и запустите сеанс (F2)."),
        new(ScreenId.VpnNodes, "Узлы VPN", "Соединение", "Выберите узел каталога или запустите тест скорости."),
        new(ScreenId.Profiles, "Профили", "Маршруты", "Создайте профиль маршрутизации или примените существующий."),
        new(ScreenId.Automation, "Автоматика", "Маршруты", "Выберите пресет автоматики и сохраните режим."),
        new(ScreenId.Catalog, "Каталог", "Маршруты", "Проверьте каталог сервисов или импортируйте пакет."),
        new(ScreenId.Modules, "Модули", "Модули", "Установите и запустите модули после подключения к ядру."),
        new(ScreenId.Checks, "Проверки", "Диагностика", "Запустите проверку доступности после подключения."),
        new(ScreenId.Tests, "Испытания", "Диагностика", "Сверьте сценарии T01..T19 с фактическим покрытием."),
        new(ScreenId.Events, "События", "Диагностика", "События появятся после подключения к ядру."),
        new(ScreenId.Markers, "Маркеры", "Диагностика", "Инспектор маркеров заполняется после подключения."),
        new(ScreenId.Contract, "Контракт", "Диагностика", "Все методы контракта: доступность и последние вызовы."),
        new(ScreenId.Network, "Сеть", "Система", "Сети и маршруты: предпросмотр изменений и применение."),
        new(ScreenId.Transfer, "Перенос", "Система", "Сформируйте план переноса или проанализируйте файл переноса."),
        new(ScreenId.Updates, "Обновления", "Система", "Проверьте политику обновлений и состояние модулей."),
        new(ScreenId.Components, "Компоненты", "Система", "Найдите компоненты обходов (xray, sing-box, zapret2, tg-ws-proxy) и установите недостающие."),
        new(ScreenId.Settings, "Настройки", "Система", "Укажите каталоги и пути, выберите тему и состав экрана."),
        new(ScreenId.About, "О программе", "Система", "Проверьте состояние системы и компоненты ядра."),
    ];

    /// <summary>Порядок групп рейла.</summary>
    public static IReadOnlyList<string> Groups { get; } =
    [
        "Главная",
        "Соединение",
        "Маршруты",
        "Модули",
        "Диагностика",
        "Система",
    ];

    /// <summary>Экраны, которые нельзя скрыть (всегда видны в рейле).</summary>
    public static IReadOnlyList<ScreenId> AlwaysVisible { get; } = [ScreenId.Dashboard, ScreenId.Settings];

    /// <summary>Экран по номеру клавиши 1..12 (10 — «0», 11 — «-», 12 — «=»); иначе null.</summary>
    public static Screen? ByKey(int digit) => digit >= 1 && digit <= 12 ? All[digit - 1] : null;

    public static Screen ById(ScreenId id) => All[(int)id];

    /// <summary>Группы рейла с экранами (порядок каталога).</summary>
    public static IReadOnlyList<(string Group, IReadOnlyList<Screen> Screens)> Grouped =>
        [.. Groups.Select(g => (g, All.Where(s => s.Group == g).ToList()))];

    /// <summary>Переключение экранов по порядку внутри списка (forward — вперёд).</summary>
    public static Screen Cycle(IReadOnlyList<Screen> visible, Screen current, bool forward)
    {
        if (visible.Count == 0)
            return current;
        var index = visible.ToList().FindIndex(s => s.Id == current.Id);
        if (index < 0)
            return visible[0];
        var next = forward ? index + 1 : index - 1;
        return visible[(next % visible.Count + visible.Count) % visible.Count];
    }
}