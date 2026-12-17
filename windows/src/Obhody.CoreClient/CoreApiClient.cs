using System.Text.Json;

namespace Obhody.CoreClient;

/// <summary>Пары строк «ключ → значение» для параметров запросов.</summary>
internal static class RpcParams
{
    public static Dictionary<string, object?> Of(params (string Key, object? Value)[] pairs)
    {
        var dict = new Dictionary<string, object?>(pairs.Length, StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            dict[key] = value;
        }

        return dict;
    }

    public static JsonElement ToElement(Dictionary<string, object?> dict) =>
        JsonSerializer.SerializeToElement(dict);
}

/// <summary>
/// Тонкий клиент публичного API ядра v1. Не знает об UI: только запросы,
/// рукопожатие, подписка на события и типизированные ошибки.
/// </summary>
public sealed class CoreApiClient(RpcConnection connection)
{
    public const int ApiVersion = 1;
    public const string ClientName = "obhody-windows";

    /// <summary>События профиля (method=event). Подписчик не должен бросать исключения.</summary>
    public event Action<JsonElement>? ProfileEvent
    {
        add => connection.Notification += value;
        remove => connection.Notification -= value;
    }

    public event Action<Exception?>? ConnectionClosed
    {
        add => connection.Closed += value;
        remove => connection.Closed -= value;
    }

    /// <summary>
    /// core.hello для канала команд: первое сообщение соединения обязательно
    /// (рукопожатие), канал команд обслуживает RPC-методы. Токен берётся из
    /// endpoint.json профиля и не логируется. required — массив, не булево:
    /// живой демон 16de836 отклоняет булево значение INVALID_PARAMS.
    /// </summary>
    public async Task<JsonElement> HelloAsync(string token, CancellationToken ct) =>
        await HelloInternalAsync(token, "commands", ct).ConfigureAwait(false);

    /// <summary>
    /// Отдельное рукопожатие канала событий: соединение с каналом events
    /// обслуживает только подписку, RPC-вызовы в нём отклоняются.
    /// </summary>
    public async Task<JsonElement> HelloEventsAsync(string token, CancellationToken ct) =>
        await HelloInternalAsync(token, "events", ct).ConfigureAwait(false);

    private async Task<JsonElement> HelloInternalAsync(string token, string channel, CancellationToken ct)
    {
        var parameters = RpcParams.ToElement(RpcParams.Of(
            ("client", ClientName),
            ("client_version", "0.1.0"),
            ("api_versions", new[] { ApiVersion }),
            ("required", Array.Empty<string>()),
            ("channel", channel),
            ("token", token)));
        return await connection.CallAsync("core.hello", parameters, ct).ConfigureAwait(false);
    }

    /// <summary>Прямой вызов произвольного метода (тесты и служебные запросы).</summary>
    public Task<JsonElement> CallRawAsync(string method, JsonElement? parameters, CancellationToken ct) =>
        connection.CallAsync(method, parameters, ct);

    /// <summary>state.get — снимок состояния: revision, data, instance_id, event_seq.</summary>
    public async Task<JsonElement> GetStateAsync(CancellationToken ct) =>
        await connection.CallAsync("state.get", null, ct).ConfigureAwait(false);

    public async Task<JsonElement> GetHealthAsync(CancellationToken ct) =>
        await connection.CallAsync("core.health", null, ct).ConfigureAwait(false);

    public async Task<JsonElement> GetNodesAsync(int catalogRev, CancellationToken ct) =>
        await connection.CallAsync("connection.nodes",
            RpcParams.ToElement(RpcParams.Of(("catalog_rev", catalogRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> SelectNodeAsync(string operationId, string nodeId, int expectedConfigRev, int catalogRev, CancellationToken ct) =>
        await connection.CallAsync("connection.select",
            RpcParams.ToElement(RpcParams.Of(
                ("operation_id", operationId),
                ("node_id", nodeId),
                ("expected_config_rev", expectedConfigRev),
                ("catalog_rev", catalogRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> StartAsync(string operationId, int expectedConfigRev, CancellationToken ct) =>
        await connection.CallAsync("connection.start",
            RpcParams.ToElement(RpcParams.Of(("operation_id", operationId), ("expected_config_rev", expectedConfigRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> StopAsync(string operationId, int expectedConfigRev, CancellationToken ct) =>
        await connection.CallAsync("connection.stop",
            RpcParams.ToElement(RpcParams.Of(("operation_id", operationId), ("expected_config_rev", expectedConfigRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> RestartAsync(string operationId, int expectedConfigRev, CancellationToken ct) =>
        await connection.CallAsync("connection.restart",
            RpcParams.ToElement(RpcParams.Of(("operation_id", operationId), ("expected_config_rev", expectedConfigRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> PanicDisableAsync(string operationId, CancellationToken ct) =>
        await connection.CallAsync("panic.disable_all",
            RpcParams.ToElement(RpcParams.Of(("operation_id", operationId))), ct).ConfigureAwait(false);

    public async Task<JsonElement> SubscribeEventsAsync(string instanceId, long afterSeq, CancellationToken ct) =>
        await connection.CallAsync("events.subscribe",
            RpcParams.ToElement(RpcParams.Of(("instance_id", instanceId), ("after_seq", afterSeq))), ct).ConfigureAwait(false);

    public async Task<JsonElement> ProfilesListAsync(CancellationToken ct) =>
        await connection.CallAsync("profiles.list", null, ct).ConfigureAwait(false);

    public async Task<JsonElement> ProfilesApplyAsync(string operationId, string profileId, int expectedConfigRev, CancellationToken ct) =>
        await connection.CallAsync("profiles.apply",
            RpcParams.ToElement(RpcParams.Of(
                ("operation_id", operationId),
                ("profile_id", profileId),
                ("expected_config_rev", expectedConfigRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> SettingsGetAsync(CancellationToken ct) =>
        await connection.CallAsync("settings.get", null, ct).ConfigureAwait(false);

    /// <summary>patch — JSON-строка, не объект (требование контракта).</summary>
    public async Task<JsonElement> SettingsPatchAsync(string operationId, string patchJson, int expectedConfigRev, CancellationToken ct) =>
        await connection.CallAsync("settings.patch",
            RpcParams.ToElement(RpcParams.Of(
                ("operation_id", operationId),
                ("patch", patchJson),
                ("expected_config_rev", expectedConfigRev))), ct).ConfigureAwait(false);

    public async Task<JsonElement> ChecksRunAsync(string operationId, CancellationToken ct) =>
        await connection.CallAsync("checks.run",
            RpcParams.ToElement(RpcParams.Of(("operation_id", operationId))), ct).ConfigureAwait(false);

    public async Task<JsonElement> JobsGetAsync(string operationId, string? jobId, CancellationToken ct) =>
        await connection.CallAsync("jobs.get",
            RpcParams.ToElement(RpcParams.Of(
                ("operation_id", operationId),
                ("job_id", jobId))), ct).ConfigureAwait(false);
}