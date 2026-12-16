namespace Obhody.Domain;

/// <summary>Узел каталога подключений. Ключ — только <see cref="Id"/>.</summary>
public sealed record CatalogNode(string Id, string Name, bool EndpointVisible)
{
    public static CatalogNode Placeholder(string id) => new(id, id, false);
}

/// <summary>
/// Неизменяемый снимок состояния ядра. Один снимок питает граф, список и трей.
/// Отображаемое имя никогда не используется как ключ.
/// </summary>
public sealed record CoreSnapshot
{
    public required string InstanceId { get; init; }
    public required long EventSeq { get; init; }
    public required int ConfigRev { get; init; }
    public required int CatalogRev { get; init; }

    public required SessionState Session { get; init; }
    public required long Generation { get; init; }
    public required SessionObservation Observation { get; init; }
    public string? Reason { get; init; }

    /// <summary>Выбор клиента (активный узел по выбору).</summary>
    public string? ActiveNode { get; init; }

    /// <summary>Узел, применённый текущим поколением сеанса.</summary>
    public string? AppliedNode { get; init; }

    /// <summary>Отложенный выбор при активном сеансе.</summary>
    public string? PendingNode { get; init; }

    public string? ActiveProfile { get; init; }
    public string? EffectiveProfile { get; init; }
    public string? PendingProfile { get; init; }

    public required IReadOnlyList<CatalogNode> Nodes { get; init; }

    public bool HasPendingNode => !string.IsNullOrEmpty(PendingNode);

    /// <summary>Узел, фактически работающий сейчас: применённый, иначе активный при остановленном сеансе.</summary>
    public string? EffectiveWorkingNode =>
        Session is SessionState.Stopped or SessionState.Recovery ? ActiveNode : AppliedNode;
}

/// <summary>Снимок связи с ядром: состояние канала и время последнего снимка.</summary>
public sealed record SnapshotLink(LinkState State, DateTimeOffset? LastSeenAt, CoreSnapshot? Snapshot);