using System.Text.Json.Nodes;

namespace BypassTray.Ipc.Transport;

/// <summary>Результат рукопожатия core.hello.</summary>
public sealed record HelloResult(
    int ApiVersion,
    string CoreVersion,
    IReadOnlyList<string> Capabilities,
    string? InstanceId,
    string Mode);

/// <summary>Сборка параметров и разбор результата core.hello. Токен не логируется.</summary>
public static class HelloClient
{
    public const string ClientName = "BypassTray";

    public static JsonObject BuildParams(string clientVersion, string channel, string token) => new()
    {
        ["client"] = ClientName,
        ["client_version"] = clientVersion,
        ["api_versions"] = new JsonArray(1),
        ["required"] = new JsonArray(),
        ["channel"] = channel,
        ["token"] = token,
    };

    public static HelloResult ParseResult(JsonObject result)
    {
        var apiVersion = JsonNodeHelpers.TryGetInt32(result["api_version"], out var vi) ? vi : 0;
        var coreVersion = JsonNodeHelpers.GetString(result["core_version"]) ?? string.Empty;
        var capabilities = new List<string>();
        if (result["capabilities"] is JsonArray caps)
            foreach (var cap in caps.OfType<JsonNode>())
                if (cap is JsonValue cv && cv.TryGetValue(out string? capName))
                    capabilities.Add(capName);
        var instanceId = JsonNodeHelpers.GetString(result["instance_id"]);
        var mode = JsonNodeHelpers.GetString(result["mode"]) ?? string.Empty;
        return new HelloResult(apiVersion, coreVersion, capabilities, instanceId, mode);
    }
}