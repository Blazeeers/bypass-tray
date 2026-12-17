using System.Text.Json;
using Obhody.Application;
using Obhody.CoreClient;
using Obhody.Domain;

namespace Obhody.Windows;

/// <summary>
/// Реализация ICoreGateway поверх RpcConnection. Сопоставляет JSON-ответы
/// ядра с доменной моделью; неизвестные значения enum не рвут клиент.
/// </summary>
public sealed class CoreGatewayAdapter(RpcConnection connection) : ICoreGateway
{
    private readonly CoreApiClient _api = new(connection);

    public async Task<CoreSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        var result = await _api.GetStateAsync(ct).ConfigureAwait(false);
        var snapshot = SnapshotMapper.MapStateGet(result);
        try
        {
            var health = await _api.GetHealthAsync(ct).ConfigureAwait(false);
            snapshot = SnapshotMapper.ApplyHealth(snapshot, health);
        }
        catch (CoreRpcException)
        {
            // Health недоступен — состояние сеанса остаётся неизвестным (Stopped).
        }

        return snapshot;
    }

    public async Task<MutationResult> SelectNodeAsync(string operationId, string nodeId, int expectedConfigRev, int catalogRev, CancellationToken ct)
    {
        var result = await _api.SelectNodeAsync(operationId, nodeId, expectedConfigRev, catalogRev, ct).ConfigureAwait(false);
        return MutationMapper.Map(result);
    }

    public async Task<MutationResult> RestartAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        var result = await _api.RestartAsync(operationId, expectedConfigRev, ct).ConfigureAwait(false);
        return MutationMapper.Map(result);
    }

    public async Task<MutationResult> StartAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        var result = await _api.StartAsync(operationId, expectedConfigRev, ct).ConfigureAwait(false);
        return MutationMapper.Map(result);
    }

    public async Task<MutationResult> StopAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        var result = await _api.StopAsync(operationId, expectedConfigRev, ct).ConfigureAwait(false);
        return MutationMapper.Map(result);
    }

    public async Task<MutationResult> PanicDisableAsync(string operationId, CancellationToken ct)
    {
        var result = await _api.PanicDisableAsync(operationId, ct).ConfigureAwait(false);
        return MutationMapper.Map(result);
    }

    public Task<JsonElement> RawCallAsync(string method, JsonElement? parameters, CancellationToken ct) =>
        _api.CallRawAsync(method, parameters, ct);
}

/// <summary>Сопоставление ответов state.get и мутаций с доменной моделью.</summary>
public static class SnapshotMapper
{
    public static CoreSnapshot MapStateGet(JsonElement root)
    {
        // Живой ответ state.get (демон 16de836): {data:{active_node, applied_node,
        // active_profile, catalog:{rev, nodes}}, event_seq, instance_id, revision}.
        // Минимальная схема snapshot.schema.json дополнительно допускает
        // connection{desired, actual, selected} — читаем оба источника.
        var data = root.TryGetProperty("data", out var d) ? d : root;

        var connection = data.TryGetProperty("connection", out var c) ? c : default;

        return new CoreSnapshot
        {
            InstanceId = ReadString(root, "instance_id") ?? ReadString(data, "instance_id") ?? "",
            EventSeq = ReadInt64(root, "event_seq") ?? ReadInt64(root, "seq") ?? 0,
            ConfigRev = ReadInt32(root, "revision") ?? ReadInt32(data, "config_rev") ?? 1,
            CatalogRev = ReadCatalogRev(data),
            Session = SessionState.Stopped,
            Generation = ReadInt64(data, "generation") ?? 0,
            Observation = SessionObservation.Unknown,
            Reason = ReadString(data, "reason"),
            ActiveNode = ReadNullableString(data, "active_node") ?? ReadNullableString(connection, "selected"),
            AppliedNode = ReadNullableString(data, "applied_node") ?? ReadNullableString(connection, "applied_node"),
            PendingNode = ReadNullableString(data, "pending_node") ?? ReadNullableString(connection, "pending_node"),
            ActiveProfile = ReadNullableString(data, "active_profile"),
            EffectiveProfile = ReadNullableString(data, "effective_profile"),
            PendingProfile = ReadNullableString(data, "pending_profile"),
            Nodes = ReadNodes(data),
        };
    }

    private static int ReadCatalogRev(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("catalog", out var catalog) &&
            catalog.ValueKind == JsonValueKind.Object &&
            catalog.TryGetProperty("rev", out var rev) &&
            rev.TryGetInt32(out var revValue))
        {
            return revValue;
        }

        return ReadInt32(data, "catalog_rev") ?? 1;
    }

    /// <summary>
    /// Состояние сеанса берётся из core.health (session.state), а не из
    /// state.get: health.status не доказывает рабочий сеанс.
    /// </summary>
    public static CoreSnapshot ApplyHealth(CoreSnapshot snapshot, JsonElement health)
    {
        if (!health.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.Object)
        {
            return snapshot;
        }

        return snapshot with
        {
            Session = ParseSessionState(ReadString(session, "state")),
            Generation = ReadInt64(session, "generation") ?? snapshot.Generation,
            Observation = ParseObservation(ReadString(session, "observation")),
            Reason = ReadString(session, "reason"),
        };
    }

    private static List<CatalogNode> ReadNodes(JsonElement data)
    {
        if (!data.TryGetProperty("catalog", out var catalog) || catalog.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!catalog.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<CatalogNode>();
        foreach (var node in nodes.EnumerateArray())
        {
            var id = node.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var name = node.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? id : id;
            list.Add(new CatalogNode(id, name, node.TryGetProperty("endpoint", out _)));
        }

        return list;
    }

    public static SessionState ParseSessionState(string? actual) => actual switch
    {
        "running" => SessionState.Running,
        "stopped" => SessionState.Stopped,
        "starting" => SessionState.Starting,
        "stopping" => SessionState.Stopping,
        "degraded" => SessionState.Degraded,
        "recovery" => SessionState.Recovery,
        _ => SessionState.Stopped,
    };

    public static SessionObservation ParseObservation(string? observation) => observation switch
    {
        "supervisor_worker" => SessionObservation.SupervisorWorker,
        "pending" => SessionObservation.Pending,
        "worker_unavailable" => SessionObservation.WorkerUnavailable,
        "client_stop" => SessionObservation.ClientStop,
        "panic" => SessionObservation.Panic,
        "startup_reconcile" => SessionObservation.StartupReconcile,
        "state" => SessionObservation.State,
        _ => SessionObservation.Unknown,
    };

    internal static string? ReadString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static string? ReadNullableString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Null
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : null
            : null;

    internal static long? ReadInt64(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x)
            ? x
            : null;

    internal static int? ReadInt32(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var x)
            ? x
            : null;
}

/// <summary>Сопоставление ответов мутаций: deferred, applied_node, pending_node.</summary>
public static class MutationMapper
{
    public static MutationResult Map(JsonElement result)
    {
        var deferred = result.ValueKind == JsonValueKind.Object &&
                       result.TryGetProperty("deferred", out var d) &&
                       d.ValueKind == JsonValueKind.True;
        return new MutationResult(deferred,
            SnapshotMapper.ReadNullableString(result, "applied_node"),
            SnapshotMapper.ReadNullableString(result, "pending_node"));
    }
}