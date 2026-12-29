using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Graph;

/// <summary>
/// Построение модели графа из ответов ядра.
///
/// Контрактные места (docs/api.md ядра, пассивная аналитика и маршрутизация):
/// - connections.list: только активные потоки relay — НЕ все сокеты процесса;
///   target маскируется ядром; cursor — позиция (кодированный flow_id, сортировка по flow_id),
///   next_cursor пуст на последней странице; limit 1..500 (по умолчанию 100).
/// - upstream: свободный тег relay; контракт не фиксирует перечень значений,
///   поэтому известные теги отображаются в колонки, неизвестный — «путь неизвестен».
/// - События потока в контракте НЕ документированы (задокументированы stats.updated,
///   node.changed, routing.action_required, update.*), поэтому обновление графа — опросом.
/// - Поток ключуется flow_id в пределах instance_id; смена instance_id — новая модель.
/// - Похожие потоки без общего ID не объединяются; группировка «Сводка» — только
///   при подтверждении принадлежности от ядра (groupConfirmation != null), иначе отдельные вершины.
/// - zapret2 рисуется пунктиром от прямого пути только когда zapret подтверждён данными
///   (наблюдаемый поток с тегом zapret или упоминание zapret в routing-данных).
/// - TGWS не приписываются вымышленные узлы: путь не наблюдаем — вершина «неизвестно».
/// - Нет данных — вершина «неизвестно» с подписью «нет данных», не «ошибок нет».
/// </summary>
public static class GraphBuilder
{
    public const string SourcesConnections = "connections.list";
    public const string SourcesRouting = "routing.state";
    public const string SourcesReachability = "reachability.status";
    public const string SourcesState = "state.get";
    public const string SourcesQuality = "quality.nodes";

    /// <summary>Подтверждение принадлежности потока (для группировки «Сводка»).</summary>
    /// <param name="flow">Поток из connections.list.</param>
    /// <returns>Ключ группы, если ядро подтвердил принадлежность; иначе null — вершина отдельная.</returns>
    public delegate string? GroupConfirmation(FlowInfo flow);

    public static GraphModel Build(
        string? instanceId,
        IReadOnlyList<FlowInfo> flows,
        JsonNode? routing,
        JsonNode? reachability,
        JsonNode? stateData,
        JsonNode? quality,
        IReadOnlyList<CoreEvent>? events,
        DateTimeOffset now,
        GroupConfirmation? groupConfirmation = null)
    {
        var vertices = new List<GraphVertex>();
        var edges = new List<GraphEdge>();
        var observations = new List<GraphObservation>();
        var sources = new List<string>();

        // --- захват (state.get / settings) ---
        var capture = JsonNodeHelpers.GetString(stateData?["capture"])
            ?? JsonNodeHelpers.GetString(stateData?["settings"]?["capture_mode"]);
        if (capture is not null)
        {
            vertices.Add(new GraphVertex("capture", VertexKind.Capture,
                "Захват", capture, SourcesState, Observed: true, Level: 1));
            sources.Add(SourcesState);
        }
        else
        {
            vertices.Add(new GraphVertex("capture", VertexKind.Unknown,
                "Захват: неизвестно", "нет данных", SourcesState, Observed: false, Level: 1));
            sources.Add(SourcesState);
        }

        // --- решение ядра (routing.state.effective / reachability.status.effective_mode) ---
        var effective = JsonNodeHelpers.GetString(routing?["effective"])
            ?? JsonNodeHelpers.GetString(reachability?["effective_mode"]);
        var decisionErrorCode = (string?)null;
        var decisionSubtitle = effective is not null ? "effective: " + effective : "нет данных";
        if (events is not null)
        {
            // routing.action_required: blocked_by — код ограничения (контракт: switch_node_off,
            // ask_before_switch, select_path_off, select_node_off, fallback_off, multi_node_off,
            // switch_budget_exhausted). Место отказа — решение ядра.
            var last = events.LastOrDefault(e => e.Topic == "routing.action_required");
            if (last?.Data?["blocked_by"] is JsonValue bv && bv.TryGetValue(out string? blockedBy))
            {
                decisionErrorCode = blockedBy;
                decisionSubtitle = "ограничено: " + blockedBy;
            }
        }
        if (effective is not null || decisionErrorCode is not null)
        {
            vertices.Add(new GraphVertex("decision", VertexKind.CoreDecision,
                "Решение ядра", decisionSubtitle, SourcesRouting + " / " + SourcesReachability,
                Observed: effective is not null, ErrorCode: decisionErrorCode, Level: 2));
            sources.Add(SourcesRouting);
            sources.Add(SourcesReachability);
        }
        else
        {
            vertices.Add(new GraphVertex("decision", VertexKind.Unknown,
                "Решение ядра: неизвестно", "нет данных", SourcesRouting, Observed: false, Level: 2));
            sources.Add(SourcesRouting);
        }

        // --- наблюдения (reachability.status: budget/reserve/reason; routing.state) ---
        var budget = reachability?["budget_bytes"];
        if (budget is not null)
            observations.Add(new GraphObservation("budget_bytes", budget.ToString(), SourcesReachability, TimeSpan.Zero));
        var reserve = reachability?["reserve"];
        if (reserve is not null)
            observations.Add(new GraphObservation("reserve", reserve.ToString(), SourcesReachability, TimeSpan.Zero));
        var reason = JsonNodeHelpers.GetString(reachability?["reason"]);
        if (reason is not null)
            observations.Add(new GraphObservation("reason", reason, SourcesReachability, TimeSpan.Zero));
        var routingActive = JsonNodeHelpers.GetString(routing?["routing_active"]);
        if (routingActive is not null)
            observations.Add(new GraphObservation("routing_active", routingActive, SourcesRouting, TimeSpan.Zero));

        // --- потоки (connections.list) ---
        var zapretConfirmed = false;
        var grouped = new Dictionary<string, List<FlowInfo>>();
        var ungrouped = new List<FlowInfo>();
        foreach (var flow in flows)
        {
            if (flow.Upstream == "zapret")
                zapretConfirmed = true;
            var key = groupConfirmation?.Invoke(flow);
            if (key is null)
                ungrouped.Add(flow);
            else
            {
                if (!grouped.TryGetValue(key, out var list))
                    grouped[key] = list = [];
                list.Add(flow);
            }
        }

        var pathVertexIds = new HashSet<string>();
        var edgeSet = new HashSet<GraphEdge>();
        void AddPathVertex(string id, VertexKind kind, string title, string subtitle,
            string path, string? protocol, long? ageMs, string? service, bool observed, string? errorCode)
        {
            if (pathVertexIds.Add(id))
                vertices.Add(new GraphVertex(id, kind, title, subtitle, SourcesConnections,
                    observed, errorCode, Level: 3, protocol, path, ageMs, service));
        }

        foreach (var (key, group) in grouped)
        {
            // Группировка «Сводка» только при подтверждении принадлежности ядром.
            var protocols = string.Join(",", group.Select(f => f.Protocol).Distinct());
            AddPathVertex("group/" + key, VertexKind.Unknown,
                $"Сводка: {group.Count} потоков", "подтверждение принадлежности от ядра: " + key,
                "summary", protocols, group.Max(f => f.AgeMs), null, true, null);
        }

        foreach (var flow in ungrouped)
        {
            var targetId = "target/" + flow.Key(instanceId ?? string.Empty);
            var targetSubtitle = $"{flow.Target}:{flow.Port} ({flow.Protocol})";
            vertices.Add(new GraphVertex(targetId, VertexKind.ProgramOrTarget,
                flow.Target.Length > 0 ? flow.Target : "цель неизвестна",
                targetSubtitle, SourcesConnections, Observed: true, Level: 0,
                Protocol: flow.Protocol, AgeMs: flow.AgeMs));
            sources.Add(SourcesConnections);

            // цель → захват: наблюдаемый поток (сплошная выделенная).
            edgeSet.Add(new GraphEdge(targetId, "capture", EdgeStyle.FlowSolid, Observed: true));

            // путь по тегу upstream; неизвестный тег — «путь неизвестен» (не выдумываем узлы).
            // TGWS не приписываем вымышленным узлам: путь не наблюдаем — «неизвестно».
            var (pathId, pathKind, pathTitle) = MapUpstream(flow.Upstream);
            var pathSubtitle = flow.Upstream.Length > 0 ? "тег relay: " + flow.Upstream : "нет данных";
            AddPathVertex(pathId, pathKind, pathTitle, pathSubtitle,
                MapUpstreamPath(flow.Upstream), flow.Protocol, flow.AgeMs, null, true, null);
            edgeSet.Add(new GraphEdge("capture", "decision", EdgeStyle.DecisionThin, Observed: true));
            edgeSet.Add(new GraphEdge("decision", pathId, EdgeStyle.DecisionThin, Observed: true));
            edgeSet.Add(new GraphEdge(pathId, targetId, EdgeStyle.FlowSolid, Observed: true));
        }

        // zapret2: обработка прямого трафика — пунктир от прямого пути, только при подтверждении.
        var zapretMentioned = zapretConfirmed || MentionsZapret(routing) || MentionsZapret(reachability);
        if (zapretMentioned)
        {
            if (!pathVertexIds.Contains("path/direct"))
            {
                // Честная подпись: если ядро вне all_captured, connections.list потоков не
                // отдаёт вовсе — «нет наблюдаемых потоков» вводило бы в заблуждение.
                var reachMode = JsonNodeHelpers.GetString(reachability?["effective_mode"])
                    ?? JsonNodeHelpers.GetString(reachability?["mode"]);
                var directSubtitle = reachMode is not null
                    && !string.Equals(reachMode, "all_captured", StringComparison.Ordinal)
                    ? "нет потоков: reachability " + reachMode
                    : "нет наблюдаемых потоков";
                AddPathVertex("path/direct", VertexKind.DirectPath, "Прямой путь", directSubtitle,
                    "direct", null, null, null, false, null);
            }
            vertices.Add(new GraphVertex("zapret2", VertexKind.Zapret, "zapret2",
                "обработка прямого трафика", SourcesRouting, Observed: zapretConfirmed, Level: 4));
            edgeSet.Add(new GraphEdge("path/direct", "zapret2", EdgeStyle.RuleDashed, Observed: zapretConfirmed));
            sources.Add(SourcesRouting);
        }

        edges.AddRange(edgeSet);

        // quality.nodes — наблюдение (пассивная сводка).
        var nodeCount = (quality?["nodes"] as JsonArray)?.Count ?? 0;
        observations.Add(new GraphObservation("quality.nodes", nodeCount > 0 ? $"{nodeCount} узлов" : "нет данных",
            SourcesQuality, TimeSpan.Zero));
        sources.Add(SourcesQuality);

        return new GraphModel(vertices, edges, observations, sources.Distinct().ToList(),
            instanceId, now);
    }

    private static (string Id, VertexKind Kind, string Title) MapUpstream(string upstream) => upstream switch
    {
        "direct" => ("path/direct", VertexKind.DirectPath, "Прямой путь"),
        "vpn" => ("path/vpn", VertexKind.VpnNode, "VPN + узел"),
        "proxy" => ("path/proxy", VertexKind.VpnNode, "Прокси (VPN)"),
        "block" => ("path/block", VertexKind.Block, "Блокировка"),
        "tgws" => ("path/tgws", VertexKind.LocalProxy, "Локальный прокси (TGWS)"),
        "zapret" => ("path/zapret", VertexKind.DirectPath, "Прямой путь (zapret)"),
        "" => ("path/unknown", VertexKind.Unknown, "Путь: неизвестно"),
        _ => ("path/unknown/" + upstream, VertexKind.Unknown, "Путь: неизвестно"),
    };

    private static string MapUpstreamPath(string upstream) => upstream switch
    {
        "direct" or "zapret" => "direct",
        "vpn" or "proxy" => "vpn",
        "block" => "block",
        "tgws" => "proxy",
        _ => "unknown",
    };

    private static bool MentionsZapret(JsonNode? node)
    {
        if (node is null)
            return false;
        var text = node.ToJsonString();
        return text.Contains("\"zapret\"", StringComparison.OrdinalIgnoreCase);
    }
}