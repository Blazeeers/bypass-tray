using System.Globalization;
using System.Windows;
using System.Windows.Data;
using BypassTray.Application.Navigation;
using Screen = BypassTray.Application.Navigation.Screen;

namespace BypassTray.App;

/// <summary>Подложка выбранного пункта рейла: акцентная подложка темы либо прозрачная.</summary>
public sealed class SelectedToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not true)
            return System.Windows.Media.Brushes.Transparent;
        var resources = System.Windows.Application.Current?.Resources;
        return resources is not null && resources.Contains("Nav.Selected") && resources["Nav.Selected"] is System.Windows.Media.Brush brush
            ? brush
            : System.Windows.Media.Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool → Visibility (для акцентной полосы выбранного пункта рейла).</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Hidden;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool → Collapsed/Visible (скрытие заголовка плитки: true — заголовок скрыт).</summary>
public sealed class BoolToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool → Visible/Collapsed (показывать при true: кнопка повтора черновика, состав группы).</summary>
public sealed class BoolToVisibleCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Колонки виджетов главной: на окне от ~950 px — 2, иначе 1.</summary>
public sealed class DashboardColumnsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width && width >= 950 ? 2 : 1;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Прокрутка графа: пока вершин нет — Disabled (холст равен.viewport, пустое состояние
/// центрируется по видимой области); с вершинами — Auto (при нехватке ширины прокрутка
/// вместо микро-масштаба).
/// </summary>
public sealed class GraphScrollConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is BypassTray.Application.Graph.GraphModel { Vertices.Count: > 0 }
            ? System.Windows.Controls.ScrollBarVisibility.Auto
            : System.Windows.Controls.ScrollBarVisibility.Disabled;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Ширина правой карточки: развёрнута — 264 px, свёрнута — узкая полоса 40 px.</summary>
public sealed class BoolToCardWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? 264.0 : 40.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Колонка панели подробностей главной (этап 3): при достаточной ширине (NavMode Full)
/// и открытом выборе — 300 DIP, иначе 0 (панель — оверлей поверх содержимого).
/// </summary>
public sealed class GraphDetailsColumnConverter : System.Windows.Data.IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0] is NavMode.Full && values[1] is true ? 300.0 : 0.0;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Высота графа главной по остатку окна: высота окна минус шапка/баннер/каркас/подпись (~380 DIP),
/// минимум 240 DIP (читаемые вершины). 330/360 не хватало с баннером проблемы: подпись под
/// графом уходила под статус-строку окна (живая проверка 13-stage3-dashboard.png).
/// </summary>
public sealed class DashboardGraphHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double windowHeight ? Math.Max(windowHeight - 380, 240) : 320.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Кисть индикатора шагов мастера: активный шаг — акцент, остальное — приглушённый текст.</summary>
public sealed class StepActiveBrushConverter : System.Windows.Data.IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        var active = values.Length == 2 && Equals(values[0], values[1]);
        var resources = System.Windows.Application.Current?.Resources;
        var key = active ? "Accent" : "Text.Tertiary";
        return resources is not null && resources.Contains(key) && resources[key] is System.Windows.Media.Brush brush
            ? brush
            : System.Windows.Media.Brushes.Gray;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Глиф Segoe Fluent Icons для экрана рейла (иконка по Id).</summary>
public sealed class ScreenIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Screen screen ? Icons.For(screen.Id) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Глифы экранов (Segoe Fluent Icons); покрытие проверено logs\glyph-sheet.png.</summary>
internal static class Icons
{
    public static string For(ScreenId id) => id switch
    {
        ScreenId.Dashboard => "\uE80F",  // дом
        ScreenId.Session => "\uE703",    // связь (подключение)
        ScreenId.VpnNodes => "\uE704",   // вещание/узлы
        ScreenId.Profiles => "\uE8FD",   // список правил
        ScreenId.Automation => "\uE9D5", // автоматика (шестерёнка со стрелкой)
        ScreenId.Catalog => "\uE8F1",    // каталог (список сервисов)
        ScreenId.Modules => "\uE8F5",    // короб с шестерёнкой
        ScreenId.Checks => "\uE930",     // круг с галочкой
        ScreenId.Tests => "\uE9D2",      // испытания (щит с галочкой)
        ScreenId.Events => "\uEC92",     // история (часы со стрелкой)
        ScreenId.Markers => "\uE7B6",    // маркеры (булавка)
        ScreenId.Contract => "\uE8A5",   // документ
        ScreenId.Network => "\uE701",    // wifi
        ScreenId.Transfer => "\uE8A0",   // перенос (стрелки)
        ScreenId.Updates => "\uE895",    // синхронизация
        ScreenId.Components => "\uEC7A", // инструменты (компоненты)
        ScreenId.Settings => "\uE713",   // шестерёнка
        ScreenId.About => "\uE946",      // о программе (информация)
        _ => "\uE700",
    };
}