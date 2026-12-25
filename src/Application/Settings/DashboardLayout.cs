using BypassTray.Application.Navigation;

namespace BypassTray.Application.Settings;

/// <summary>Виджет модульной главной: идентификатор (хранится в настройках) и заголовок.</summary>
public sealed record DashboardWidget(string Id, string Title);

/// <summary>
/// Каталог виджетов главной и разбор настроек: неизвестные идентификаторы в настройках
/// игнорируются; новые виджеты (нет в настройках) включены по умолчанию и идут в конце
/// в порядке каталога; порядок задаёт список Order (устойчивая сортировка).
/// </summary>
public static class DashboardLayout
{
    // «Статус и подключение» — первая крупная карточка (большая кнопка), граф — рядом/ниже.
    public static IReadOnlyList<DashboardWidget> Catalog { get; } =
    [
        new("status", "Статус и подключение"),
        new("graph", "Граф сети"),
        new("readiness", "Готовность"),
        new("capture", "Что идёт через ядро"),
        new("nodes", "Узлы и качество"),
        new("events", "Последние события"),
        new("panic", "Паника / аварийное отключение"),
        new("automation", "Автоматика сейчас"),
    ];

    /// <summary>Показываемые виджеты в итоговом порядке.</summary>
    public static IReadOnlyList<DashboardWidget> Resolve(DashboardSection? section)
    {
        var known = Catalog;
        var enabled = section?.Enabled ?? [];
        var order = section?.Order ?? [];

        // Неизвестные идентификаторы игнорируются; если валидных включённых нет — видны все
        // (новые виджеты по умолчанию включены).
        var validEnabled = enabled.Where(id => known.Any(w => w.Id == id)).ToList();
        var visible = known.Where(w => validEnabled.Count == 0 || validEnabled.Contains(w.Id)).ToList();
        return visible
            .Select((w, i) => (Widget: w, OrderIndex: order.IndexOf(w.Id), CatalogIndex: i))
            .OrderBy(x => x.OrderIndex < 0 ? int.MaxValue : x.OrderIndex)
            .ThenBy(x => x.CatalogIndex)
            .Select(x => x.Widget)
            .ToList();
    }

    /// <summary>Идентификаторы виджетов в итоговом порядке (для сериализации обратно).</summary>
    public static List<string> ResolveIds(DashboardSection? section) =>
        [.. Resolve(section).Select(w => w.Id)];

    /// <summary>Признак видимости виджета (та же семантика, что у Resolve: пусто — все видны).</summary>
    public static bool IsWidgetEnabled(DashboardSection? section, string id)
    {
        var enabled = section?.Enabled ?? [];
        var validEnabled = enabled.Where(e => Catalog.Any(w => w.Id == e)).ToList();
        return validEnabled.Count == 0 || validEnabled.Contains(id);
    }
}

/// <summary>Видимость разделов рейла: скрытые из настроек, кроме всегда видимых.</summary>
public static class NavigationVisibility
{
    public static bool IsVisible(ScreenId id, NavigationSection? section)
    {
        if (ScreenCatalog.AlwaysVisible.Contains(id))
            return true;
        return !(section?.Hidden ?? []).Contains(id.ToString());
    }

    /// <summary>Видимые экраны рейла в порядке каталога.</summary>
    public static IReadOnlyList<Screen> VisibleScreens(NavigationSection? section) =>
        [.. ScreenCatalog.All.Where(s => IsVisible(s.Id, section))];
}