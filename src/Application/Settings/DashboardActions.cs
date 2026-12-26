namespace BypassTray.Application.Settings;

/// <summary>
/// Источник действия для каталога главной: существующая команда клиента (навигация, проверка,
/// применение профиля, аварийное отключение) с проверкой CanExecute. Произвольные команды ОС
/// и методы RPC в каталог не попадают по построению: источник — делегат существующей команды.
/// </summary>
/// <param name="Id">Идентификатор действия (хранится в параметрах плитки action/actions).</param>
/// <param name="Title">Явная подпись; для опасного действия подпись описывает последствие.</param>
/// <param name="Category">Категория для поиска в галерее.</param>
/// <param name="IsDangerous">Опасное действие: подтверждение независимо от визуальных настроек.</param>
/// <param name="ConfirmText">Текст подтверждения (обязателен для опасного действия).</param>
/// <param name="CanExecute">Доступность команды в текущем состоянии.</param>
/// <param name="Execute">Выполнение команды.</param>
public sealed record DashboardActionSource(
    string Id,
    string Title,
    string Category,
    bool IsDangerous,
    string? ConfirmText,
    Func<bool> CanExecute,
    Action Execute);

/// <summary>Действие главной: кнопка плитки, построенная из существующей команды.</summary>
public sealed record DashboardAction(
    string Id,
    string Title,
    string Category,
    bool IsDangerous,
    string? ConfirmText);

/// <summary>Каталог действий главной: только доступные команды; опасные — с явной подписью и подтверждением.</summary>
public static class DashboardActionCatalog
{
    /// <summary>
    /// Собрать каталог из источников: отфильтровать по CanExecute, опасные проверить
    /// (подпись и текст подтверждения обязательны), отсортировать (обычные первыми).
    /// </summary>
    public static IReadOnlyList<DashboardAction> Build(IEnumerable<DashboardActionSource> sources)
    {
        var result = new List<DashboardAction>();
        foreach (var source in sources)
        {
            if (!source.CanExecute())
                continue;
            if (source.IsDangerous && string.IsNullOrWhiteSpace(source.ConfirmText))
                throw new InvalidOperationException(
                    $"Опасное действие «{source.Id}» должно иметь текст подтверждения.");
            result.Add(new DashboardAction(source.Id, source.Title, source.Category, source.IsDangerous, source.ConfirmText));
        }
        return [.. result
            .OrderBy(a => a.IsDangerous ? 1 : 0)
            .ThenBy(a => a.Category, StringComparer.Ordinal)
            .ThenBy(a => a.Title, StringComparer.Ordinal)];
    }

    /// <summary>Опасное действие выполняется только после явного подтверждения.</summary>
    public static bool RequiresConfirmation(DashboardAction action) => action.IsDangerous;
}

/// <summary>Итог запуска действия с главной.</summary>
public enum DashboardActionResult
{
    Executed,
    ConfirmationRequired,
    NotAvailable,
    Unknown,
}