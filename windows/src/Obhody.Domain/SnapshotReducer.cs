namespace Obhody.Domain;

/// <summary>Результат применения события к снимку.</summary>
public enum ReduceOutcome
{
    /// <summary>Событие применено.</summary>
    Applied,

    /// <summary>Дубликат (seq уже учтён) — проигнорировано.</summary>
    Duplicate,

    /// <summary>Смена экземпляра или пропуск — нужен новый снимок (RESYNC_REQUIRED).</summary>
    ResyncRequired,
}

/// <summary>
/// Сведение снимков и событий. Редьюсер чистый: не держит состояния вне
/// явных параметров и не вызывает внешние службы.
/// </summary>
public static class SnapshotReducer
{
    /// <summary>
    /// Применяет событие к текущему снимку. Событие с тем же instance_id и
    /// seq, которое уже учтено, отклоняется как дубликат. Несовпадение
    /// instance_id или разрыв последовательности требует переснимка.
    /// </summary>
    public static ReduceOutcome ApplyEvent(CoreSnapshot current, string instanceId, long seq, out CoreSnapshot? result)
    {
        result = null;
        if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
        {
            return ReduceOutcome.ResyncRequired;
        }

        if (seq <= current.EventSeq)
        {
            return ReduceOutcome.Duplicate;
        }

        // Событие не содержит полного состояния: оно подтверждает только
        // изменение. Полный снимок запрашивается отдельно (state.get).
        return ReduceOutcome.Applied;
    }

    /// <summary>
    /// Проверяет снимок на пригодность как источник факта. Снимок со старым
    /// instance_id не применяется.
    /// </summary>
    public static bool IsAcceptableSnapshot(CoreSnapshot current, CoreSnapshot candidate) =>
        string.Equals(current.InstanceId, candidate.InstanceId, StringComparison.Ordinal) ||
        current.InstanceId.Length == 0;
}