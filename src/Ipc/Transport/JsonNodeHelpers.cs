using System.Text.Json.Nodes;

namespace BypassTray.Ipc.Transport;

/// <summary>Разбор значений JsonNode (JsonObject отдаёт JsonNode, а не JsonElement).</summary>
public static class JsonNodeHelpers
{
    public static bool TryGetInt64(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue v)
            return false;
        if (v.TryGetValue(out long lv))
        {
            value = lv;
            return true;
        }
        if (v.TryGetValue(out int iv))
        {
            value = iv;
            return true;
        }
        return false;
    }

    public static bool TryGetInt32(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v)
            return false;
        if (v.TryGetValue(out int iv))
        {
            value = iv;
            return true;
        }
        if (v.TryGetValue(out long lv) && lv is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)lv;
            return true;
        }
        return false;
    }

    public static string? GetString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}