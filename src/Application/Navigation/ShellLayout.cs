namespace BypassTray.Application.Navigation;

/// <summary>Режим навигации по фактической ширине окна (DIP).</summary>
public enum NavMode
{
    /// <summary>≥1150: полная навигация с текстом + боковая карточка деталей.</summary>
    Full,

    /// <summary>900–1149: подписи навигации остаются, карточка деталей — оверлей.</summary>
    Overlay,

    /// <summary>&lt;900: навигация сворачивается в кнопку «Разделы», раскрывается поверх.</summary>
    Collapsed,
}

/// <summary>Действие по Esc: сначала закрывается открытое, только потом — выбор.</summary>
public enum EscOutcome
{
    CloseNav,
    CloseCard,

    /// <summary>Закрыть панель подробностей выбранной линии графа (этап 3).</summary>
    CloseGraphDetails,

    Deselect,
}

/// <summary>Чистые пороги и приоритеты оболочки (тестируются без WPF).</summary>
public static class ShellLayout
{
    public const double FullNavMinWidth = 1150;
    public const double OverlayMinWidth = 900;
    public const double MinWindowWidth = 760;
    public const double MinWindowHeight = 480;

    /// <summary>Порог узкого содержимого экрана (этап 2б): фиксированные колонки складываются в одну.</summary>
    public const double NarrowContentMaxWidth = 900;

    /// <summary>Выход из узкого режима с гистерезисом (запас 20 DIP — без осцилляции на границе).</summary>
    public const double NarrowContentExitWidth = 920;

    /// <summary>Режим навигации по ширине окна в DIP.</summary>
    public static NavMode ModeForWidth(double width) =>
        width >= FullNavMinWidth ? NavMode.Full
        : width >= OverlayMinWidth ? NavMode.Overlay
        : NavMode.Collapsed;

    /// <summary>
    /// Признак узкого содержимого с гистерезисом: узко при ширине &lt; 900,
    /// обратно — только при ширине &gt; 920 (запас на осцилляцию переноса текста).
    /// </summary>
    public static bool IsNarrowForWidth(bool currentlyNarrow, double width) =>
        currentlyNarrow ? width <= NarrowContentExitWidth : width < NarrowContentMaxWidth;

    /// <summary>Ограничивает размер окна рабочей областью (не больше области).</summary>
    public static (double Width, double Height) ClampToWorkArea(
        double width, double height, double areaWidth, double areaHeight) =>
        (Math.Min(width, areaWidth), Math.Min(height, areaHeight));

    /// <summary>
    /// Приоритет Esc: раскрытая навигация → карточка деталей → выбор; закрывать нечего — null.
    /// </summary>
    public static EscOutcome? ResolveEsc(bool navExpanded, bool cardExpanded, bool hasSelection) =>
        ResolveEsc(navExpanded, cardExpanded, false, hasSelection);

    /// <summary>
    /// Приоритет Esc: раскрытая навигация → карточка деталей → панель подробностей графа → выбор.
    /// </summary>
    public static EscOutcome? ResolveEsc(bool navExpanded, bool cardExpanded, bool graphDetailsOpen, bool hasSelection)
    {
        if (navExpanded)
            return EscOutcome.CloseNav;
        if (cardExpanded)
            return EscOutcome.CloseCard;
        if (graphDetailsOpen)
            return EscOutcome.CloseGraphDetails;
        if (hasSelection)
            return EscOutcome.Deselect;
        return null;
    }
}