using System.Windows;
using System.Windows.Controls;
using BypassTray.Application.Navigation;
using BypassTray.App.Views;
using Screen = BypassTray.Application.Navigation.Screen;

namespace BypassTray.App;

/// <summary>
/// Карта представлений экранов (этап 2б): все 18 ScreenId отображаются на UserControls
/// в src\App\Views\; legacy-шаблон удалён. Покрытие проверяется тестами (ViewTypeFor).
/// </summary>
public sealed class ScreenTemplateSelector : DataTemplateSelector
{
    // Отображение ScreenId → тип View хранится отдельно от DataTemplate: DataTemplate
    // имеет привязку к потоку-создателю (FrameworkTemplate.VisualTree — VerifyAccess),
    // а тесты вызывают ViewTypeFor из MTA-потока. Шаблоны строятся лениво и только
    // в UI-потоке (первый вызов SelectTemplate при применении шаблона).
    private static readonly Dictionary<ScreenId, Type> ViewTypes = new()
    {
        [ScreenId.Dashboard] = typeof(DashboardView),
        [ScreenId.Session] = typeof(SessionView),
        [ScreenId.VpnNodes] = typeof(VpnNodesView),
        [ScreenId.Profiles] = typeof(ProfilesView),
        [ScreenId.Automation] = typeof(AutomationView),
        [ScreenId.Catalog] = typeof(CatalogView),
        [ScreenId.Tests] = typeof(TestsView),
        [ScreenId.Events] = typeof(EventsView),
        [ScreenId.Markers] = typeof(MarkersView),
        [ScreenId.Settings] = typeof(SettingsView),
        [ScreenId.Components] = typeof(ComponentsView),
        [ScreenId.About] = typeof(AboutView),
        [ScreenId.Modules] = typeof(ModulesView),
        [ScreenId.Checks] = typeof(ChecksView),
        [ScreenId.Network] = typeof(NetworkView),
        [ScreenId.Transfer] = typeof(TransferView),
        [ScreenId.Updates] = typeof(UpdatesView),
        [ScreenId.Contract] = typeof(ContractView),
    };

    private static readonly Dictionary<ScreenId, DataTemplate> TemplateCache = new();

    /// <summary>Чистое отображение ScreenId → тип View. Для тестов (без WPF-объектов).</summary>
    public static Type? ViewTypeFor(ScreenId id) => ViewTypes.TryGetValue(id, out var type) ? type : null;

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is not Screen { Id: var id } || !ViewTypes.ContainsKey(id))
            return null;
        if (!TemplateCache.TryGetValue(id, out var template))
        {
            template = new DataTemplate();
            template.VisualTree = new FrameworkElementFactory(ViewTypes[id]);
            TemplateCache[id] = template;
        }
        return template;
    }
}