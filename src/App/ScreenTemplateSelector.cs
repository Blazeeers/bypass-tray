using System.Windows;
using System.Windows.Controls;
using BypassTray.Application.Navigation;
using BypassTray.App.Views;
using Screen = BypassTray.Application.Navigation.Screen;

namespace BypassTray.App;

/// <summary>
/// Карта представлений экранов (этап 2а): Dashboard и Session — вынесенные Views,
/// остальные 16 ScreenId — инлайн-шаблон LegacyScreenTemplate. Покрытие всех 18 ID
/// проверяется тестами (ViewTypeFor + LegacyTemplate fallback).
/// </summary>
public sealed class ScreenTemplateSelector : DataTemplateSelector
{
    /// <summary>Инлайн-шаблон для экранов, ещё не вынесенных в Views (этап 2б).</summary>
    public DataTemplate? LegacyTemplate { get; set; }

    // Ложная инициализация: UserControl создаётся в UI-потоке при первом применении шаблона,
    // а не при загрузке типа (тесты вызывают ViewTypeFor вне STA).
    private static DataTemplate? _dashboardTemplate;
    private static DataTemplate? _sessionTemplate;

    private static DataTemplate MakeTemplate(Type viewType)
    {
        var template = new DataTemplate();
        template.VisualTree = new FrameworkElementFactory(viewType);
        return template;
    }

    private static DataTemplate DashboardTemplate => _dashboardTemplate ??= MakeTemplate(typeof(DashboardView));
    private static DataTemplate SessionTemplate => _sessionTemplate ??= MakeTemplate(typeof(SessionView));

    /// <summary>Чистое отображение ScreenId → тип View (null — инлайн-шаблон). Для тестов.</summary>
    public static Type? ViewTypeFor(ScreenId id) => id switch
    {
        ScreenId.Dashboard => typeof(DashboardView),
        ScreenId.Session => typeof(SessionView),
        _ => null,
    };

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        Screen { Id: ScreenId.Dashboard } => DashboardTemplate,
        Screen { Id: ScreenId.Session } => SessionTemplate,
        _ => LegacyTemplate,
    };
}