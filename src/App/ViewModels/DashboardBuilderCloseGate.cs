namespace BypassTray.App.ViewModels;

/// <summary>Ответ на вопрос «Есть несохранённые изменения» при закрытии конструктора.</summary>
public enum BuilderCloseAnswer
{
    Yes,
    No,
    Cancel,
}

/// <summary>Действие после выхода из OnClosing: ничего / сохранить (Done) / отбросить (Cancel).</summary>
public enum BuilderCloseAction
{
    None,
    Done,
    Cancel,
}

/// <summary>
/// Решение для одного запроса закрытия: отменить текущее закрытие, что сделать после выхода
/// из обработчика и закрывать ли окно после. «Готово» закрывает окно только при успехе записи
/// (ClosingConfirmed после Done) — это проверяет окно; gate лишь помечает «закрывать после».
/// </summary>
public readonly record struct BuilderCloseDecision(bool CancelCurrentClose, BuilderCloseAction PendingAction, bool CloseWindowAfter)
{
    /// <summary>Обычное закрытие: без перехвата, без вопросов, без действий.</summary>
    public static BuilderCloseDecision NormalClose { get; } = new(false, BuilderCloseAction.None, false);
}

/// <summary>
/// P2-7: ворота закрытия конструктора при правках. OnClosing только спрашивает MessageBox и
/// применяет решение: текущее закрытие отменяется всегда (e.Cancel = true), Done/Cancel и
/// последующий Close выполняются асинхронно (Dispatcher.BeginInvoke) — вложенного закрытия
/// внутри OnClosing нет. Пока действие запланировано (pending), повторный запрос закрытия
/// не задаёт второй вопрос и не запускает второе действие.
/// </summary>
public sealed class DashboardBuilderCloseGate
{
    private bool _pending;

    /// <summary>Действие запланировано и ещё не выполнено.</summary>
    public bool IsPending => _pending;

    /// <summary>Спрашивать ли несохранённые правки: только если копия грязная, закрытие не подтверждено и нет ожидающего действия.</summary>
    public bool ShouldPrompt(bool isDirty, bool closingConfirmed) => isDirty && !closingConfirmed && !_pending;

    /// <summary>
    /// Решение для текущего запроса закрытия. answer == null — вопрос не задавался (чисто /
    /// подтверждено / действие ожидает): в случае ожидания окно просто остаётся открытым.
    /// </summary>
    public BuilderCloseDecision Decide(bool isDirty, bool closingConfirmed, BuilderCloseAnswer? answer)
    {
        if (!isDirty || closingConfirmed)
            return BuilderCloseDecision.NormalClose; // закрытие обычное, вопрос не задаётся
        if (_pending || answer is null)
            return new BuilderCloseDecision(true, BuilderCloseAction.None, false); // повтор в ожидании: без второго вопроса и действия
        _pending = answer != BuilderCloseAnswer.Cancel; // «Отмена» оставляет ворота свободными — следующий запрос снова спросит
        return answer switch
        {
            BuilderCloseAnswer.Yes => new(true, BuilderCloseAction.Done, true),
            BuilderCloseAnswer.No => new(true, BuilderCloseAction.Cancel, true),
            _ => new(true, BuilderCloseAction.None, false),
        };
    }

    /// <summary>Запланированное действие выполнено (или решения о действии не было): сбросить флаг ожидания.</summary>
    public void Reset() => _pending = false;
}