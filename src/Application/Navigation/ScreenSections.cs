namespace BypassTray.Application.Navigation;

/// <summary>Разделы первого уровня навигации (порядок независим от ScreenId).</summary>
public enum NavSectionId
{
    Home,
    Routes,
    Connections,
    Diagnostics,
    Settings,
}

/// <summary>Пункт раздела: экран и подпись пункта (у вкладок подпись может отличаться от заголовка экрана).</summary>
public sealed record NavItem(ScreenId Screen, string Title);

/// <summary>Раздел навигации; первый пункт — основной экран раздела.</summary>
public sealed record NavSection(NavSectionId Id, string Title, IReadOnlyList<NavItem> Items);

/// <summary>
/// Модель навигации: 5 разделов первого уровня поверх 18 ScreenId. Вкладки группы —
/// пункты раздела. Покрытие: каждый ScreenId встречается ровно один раз (проверяется
/// <see cref="CoversAllScreens"/> и тестами). Горячие клавиши и идентификаторы не меняются.
/// </summary>
public static class ScreenSections
{
    public static IReadOnlyList<NavSection> All { get; } =
    [
        new(NavSectionId.Home, "Главная",
        [
            new(ScreenId.Dashboard, "Главная"),
            new(ScreenId.Session, "Подробнее о сеансе"),
        ]),
        new(NavSectionId.Routes, "Маршруты",
        [
            new(ScreenId.Profiles, "Профили"),
            new(ScreenId.Automation, "Автоматика"),
            new(ScreenId.Catalog, "Сервисы"),
        ]),
        new(NavSectionId.Connections, "Подключения",
        [
            new(ScreenId.VpnNodes, "Серверы VPN"),
            new(ScreenId.Modules, "Модули"),
            new(ScreenId.Components, "Установка"),
        ]),
        new(NavSectionId.Diagnostics, "Диагностика",
        [
            new(ScreenId.Checks, "Проверки"),
            new(ScreenId.Events, "События"),
            new(ScreenId.Markers, "Маркеры"),
            new(ScreenId.Tests, "Испытания"),
            new(ScreenId.Contract, "Контракт"),
        ]),
        new(NavSectionId.Settings, "Настройки",
        [
            new(ScreenId.Settings, "Настройки"),
            new(ScreenId.Network, "Сеть"),
            new(ScreenId.Updates, "Обновления"),
            new(ScreenId.Transfer, "Перенос"),
            new(ScreenId.About, "О программе"),
        ]),
    ];

    /// <summary>Все пункты всех разделов (порядок разделов).</summary>
    public static IReadOnlyList<NavItem> Items => [.. All.SelectMany(s => s.Items)];

    /// <summary>Покрытие: каждый из 18 ScreenId встречается в разделах ровно один раз.</summary>
    public static bool CoversAllScreens =>
        Enum.GetValues<ScreenId>().All(id => Items.Count(i => i.Screen == id) == 1);

    public static NavSection SectionById(NavSectionId id) => All.First(s => s.Id == id);

    public static NavSection? SectionOf(ScreenId id) =>
        All.FirstOrDefault(s => s.Items.Any(i => i.Screen == id));

    public static NavItem? ItemOf(ScreenId id) =>
        Items.FirstOrDefault(i => i.Screen == id);

    /// <summary>Основной экран раздела (первый пункт).</summary>
    public static ScreenId MainScreen(NavSectionId id) => SectionById(id).Items[0].Screen;

    /// <summary>
    /// Экран раздела для возврата: последний выбранный в разделе (если есть), иначе основной.
    /// </summary>
    public static ScreenId ResolveSectionScreen(NavSectionId id, ScreenId? lastInSection) =>
        lastInSection is { } last && SectionOf(last)?.Id == id ? last : MainScreen(id);
}