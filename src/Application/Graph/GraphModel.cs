using System.Text.Json.Nodes;

namespace BypassTray.Application.Graph;

/// <summary>
/// Вид вершины. «Неизвестно» — отдельный вид: отсутствие данных не путается
/// с «ошибок нет» и с подтверждённым узлом.
/// </summary>
public enum VertexKind
{
    ProgramOrTarget,
    Capture,
    CoreDecision,
    DirectPath,
    VpnNode,
    LocalProxy,
    Block,
    Zapret,
    Unknown,
}

/// <summary>
/// Стиль связи (ТЗ): пунктир — правило (routing.state/profile_rules),
/// тонкая — решение ядра (reachability.explain/routing.state effective),
/// сплошная выделенная — наблюдаемый поток (connections.list).
/// </summary>
public enum EdgeStyle
{
    RuleDashed,
    DecisionThin,
    FlowSolid,
}

/// <summary>Вершина графа. Ключ потока — flow_id ядра в пределах instance_id.</summary>
public sealed record GraphVertex(
    string Id,
    VertexKind Kind,
    string Title,
    string Subtitle,
    string Source,
    bool Observed,
    string? ErrorCode = null,
    int Level = 0,
    string? Protocol = null,
    string? Path = null,
    long? AgeMs = null,
    string? Service = null)
{
    /// <summary>Успешная проба — галочка; ошибка — место отказа и ErrorCode.</summary>
    public bool HasError => ErrorCode is not null;
}

/// <summary>Связь между вершинами.</summary>
public sealed record GraphEdge(string From, string To, EdgeStyle Style, bool Observed);

/// <summary>Наблюдение: имя, значение, источник (метод ядра), давность.</summary>
public sealed record GraphObservation(string Name, string Value, string Source, TimeSpan Age);

/// <summary>Неизменяемая модель графа для отрисовки и фильтров.</summary>
public sealed record GraphModel(
    IReadOnlyList<GraphVertex> Vertices,
    IReadOnlyList<GraphEdge> Edges,
    IReadOnlyList<GraphObservation> Observations,
    IReadOnlyList<string> Sources,
    string? InstanceId,
    DateTimeOffset BuiltAt)
{
    /// <summary>
    /// Снимок устарел: последний опрос завершился без свежих данных (нет связи с ядром, ошибка).
    /// Последний успешный снимок при ошибке помечается устаревшим (текст/метка в UI).
    /// </summary>
    public bool IsStale { get; init; }
}

/// <summary>
/// Поток из connections.list. Контракт (docs/api.md, пассивная аналитика):
/// список — только активные потоки relay, НЕ все сокеты процесса; target маскируется ядром;
/// upstream — свободный тег relay (контракт не фиксирует перечень значений).
/// </summary>
public sealed record FlowInfo(
    string FlowId,
    string Target,
    int Port,
    string Protocol,
    string Upstream,
    long RxBytes,
    long TxBytes,
    long RxRate,
    long TxRate,
    bool Pinned,
    long AgeMs,
    long UdpRx,
    long UdpTx,
    bool FirstReply)
{
    /// <summary>Ключ потока в пределах экземпляра ядра.</summary>
    public string Key(string instanceId) => instanceId + "/" + FlowId;

    public static FlowInfo? TryParse(JsonNode? node)
    {
        if (node is not System.Text.Json.Nodes.JsonObject obj)
            return null;
        var flowId = Ipc.Transport.JsonNodeHelpers.GetString(obj["flow_id"]);
        if (flowId is null)
            return null;
        return new FlowInfo(
            flowId,
            Ipc.Transport.JsonNodeHelpers.GetString(obj["target"]) ?? string.Empty,
            Ipc.Transport.JsonNodeHelpers.TryGetInt32(obj["port"], out var port) ? port : 0,
            Ipc.Transport.JsonNodeHelpers.GetString(obj["protocol"]) ?? "tcp",
            Ipc.Transport.JsonNodeHelpers.GetString(obj["upstream"]) ?? string.Empty,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["rx_bytes"], out var rx) ? rx : 0,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["tx_bytes"], out var tx) ? tx : 0,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["rx_rate"], out var rxr) ? rxr : 0,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["tx_rate"], out var txr) ? txr : 0,
            obj["pinned"] is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue(out bool pinned) && pinned,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["age_ms"], out var age) ? age : 0,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["udp_rx"], out var urx) ? urx : 0,
            Ipc.Transport.JsonNodeHelpers.TryGetInt64(obj["udp_tx"], out var utx) ? utx : 0,
            obj["first_reply"] is System.Text.Json.Nodes.JsonValue fr && fr.TryGetValue(out bool first) && first);
    }
}