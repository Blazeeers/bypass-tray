namespace Obhody.Domain;

/// <summary>Доступность команды в текущем состоянии. Причина — для отображения пользователю.</summary>
public sealed record ActionAvailability(bool Enabled, string? DisabledReason);

/// <summary>
/// Вычисляет доступность действий по снимку и состоянию связи.
/// Команды без транспорта недоступны; при потере связи состояние честно
/// показывается как неизвестное.
/// </summary>
public static class ActionAvailabilityRules
{
    public static ActionAvailability Start(SnapshotLink link) =>
        link.State == LinkState.Connected && link.Snapshot is { Session: SessionState.Stopped }
            ? On()
            : Off(link);

    public static ActionAvailability Stop(SnapshotLink link) =>
        link.State == LinkState.Connected && link.Snapshot is { Session: SessionState.Running }
            ? On()
            : Off(link);

    public static ActionAvailability Restart(SnapshotLink link) =>
        link.State == LinkState.Connected &&
        link.Snapshot is { Session: SessionState.Running or SessionState.Degraded }
            ? On()
            : Off(link);

    /// <summary>Выбор узла B при работающем A — отложенное подтверждение.</summary>
    public static ActionAvailability SelectNode(SnapshotLink link, string nodeId)
    {
        if (link.State != LinkState.Connected || link.Snapshot is not { } s)
        {
            return Off(link);
        }

        if (!s.Nodes.Any(n => n.Id == nodeId))
        {
            return new ActionAvailability(false, "Узел отсутствует в каталоге");
        }

        return On();
    }

    public static ActionAvailability PanicDisable(SnapshotLink link) =>
        link.State == LinkState.Connected ? On() : Off(link);

    private static ActionAvailability On() => new(true, null);

    private static ActionAvailability Off(SnapshotLink link) => new(false, link.State switch
    {
        LinkState.Disconnected => "Нет связи с ядром",
        LinkState.Connecting => "Соединение с ядром устанавливается",
        _ => "Недоступно в текущем состоянии",
    });
}