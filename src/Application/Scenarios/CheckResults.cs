namespace BypassTray.Application.Scenarios;

/// <summary>
/// Четыре состояния результата проверки (этап 5): «Не проверено», «Не поддерживается»,
/// «Ошибка», «Успешно». Каждое состояние — свой текст и свой цвет (высокий контраст);
/// текст не сводится к цвету.
/// </summary>
public enum CheckState
{
    /// <summary>Проверка не выполнялась (нет результата).</summary>
    NotTested,

    /// <summary>Проверка недоступна для этой цели (метод/цель не поддерживается).</summary>
    NotSupported,

    /// <summary>Проверка завершилась ошибкой.</summary>
    Error,

    /// <summary>Проверка прошла успешно.</summary>
    Ok,

    /// <summary>Компонент выключен (настройкой или по отчёту ядра «off») — не сбой (пакет 6).</summary>
    Disabled,
}

/// <summary>Подписи состояний: разные слова, не только цвет.</summary>
public static class CheckStateText
{
    public static string Of(CheckState state) => state switch
    {
        CheckState.NotTested => "Не проверено",
        CheckState.NotSupported => "Не поддерживается",
        CheckState.Error => "Ошибка",
        CheckState.Ok => "Успешно",
        CheckState.Disabled => "Отключено",
        _ => state.ToString(),
    };

    /// <summary>Ключ кисти темы для состояния (цвет сопровождает текст, не заменяет его).</summary>
    public static string BrushKeyOf(CheckState state) => state switch
    {
        CheckState.NotTested => "Text.Tertiary",
        CheckState.NotSupported => "Text.Secondary",
        CheckState.Error => "Error",
        CheckState.Ok => "Success",
        CheckState.Disabled => "Text.Secondary",
        _ => "Text.Primary",
    };
}

/// <summary>
/// Строка результата проверки: цель, время, результат, причина, доступное действие.
/// Технические поля (RPC, коды) — в подробностях, не в основной строке.
/// </summary>
public sealed record CheckResultRow(
    string Target,
    string Time,
    CheckState State,
    string Reason,
    string Action)
{
    public string StateText => CheckStateText.Of(State);
    public string BrushKey => CheckStateText.BrushKeyOf(State);

    /// <summary>Основная строка: цель · результат · время.</summary>
    public string Display => $"{Target} — {StateText}"
        + (Time.Length > 0 ? $" ({Time})" : string.Empty);

    /// <summary>Полная строка с причиной и действием.</summary>
    public string FullDisplay => Display
        + (Reason.Length > 0 ? $"; причина: {Reason}" : string.Empty)
        + (Action.Length > 0 ? $"; действие: {Action}" : string.Empty);
}

/// <summary>Классификация результатов проверок в строки с четырьмя состояниями (чистая логика).</summary>
public static class CheckStateClassifier
{
    /// <summary>
    /// Состояние из статуса health-элемента (строка ядра свободной формы):
    /// ok/готово/успешно → Успешно; ошибка/bad/warn/attention → Ошибка;
    /// нет данных/off/unknown/пусто → Не проверено.
    /// </summary>
    public static CheckState FromHealthStatus(string status)
    {
        var s = (status ?? string.Empty).Trim().ToLowerInvariant();
        return s switch
        {
            "ok" or "готово" or "успешно" or "success" => CheckState.Ok,
            "ошибка" or "error" or "bad" or "failed" or "warn" or "warning" or "attention" => CheckState.Error,
            _ => CheckState.NotTested,
        };
    }

    /// <summary>
    /// Состояние из ячейки матрицы: проверено успешно → Успешно; ошибка → Ошибка;
    /// «Не поддерживается» → NotSupported; остальное → Не проверено.
    /// </summary>
    public static CheckState FromMatrixState(MatrixCellState state) => state switch
    {
        MatrixCellState.Ok => CheckState.Ok,
        MatrixCellState.Failed => CheckState.Error,
        MatrixCellState.NotSupported => CheckState.NotSupported,
        _ => CheckState.NotTested,
    };

    /// <summary>
    /// Строка результата из данных health-элемента: время — LastRunAt, причина — Detail,
    /// действие — подсказка по состоянию.
    /// </summary>
    public static CheckResultRow FromHealth(string component, string status, string detail, string? lastRunAt)
    {
        var state = FromHealthStatus(status);
        var action = state switch
        {
            CheckState.NotTested => "Запустить проверку доступности",
            CheckState.Error => "Повторить проверку; см. подробности",
            CheckState.NotSupported => "Настроить проверку",
            _ => string.Empty,
        };
        return new CheckResultRow(
            component,
            lastRunAt ?? "—",
            state,
            detail,
            action);
    }

    /// <summary>Строка результата из ячейки матрицы: цель — сценарий, действие — проба.</summary>
    public static CheckResultRow FromMatrix(MatrixCellState state, string scenario, string? detail, string? lastRunAt) =>
        new(
            scenario,
            lastRunAt ?? "—",
            FromMatrixState(state),
            detail ?? string.Empty,
            state == MatrixCellState.NotTested || state == MatrixCellState.Failed
                ? "Запустить пробу"
                : string.Empty);
}