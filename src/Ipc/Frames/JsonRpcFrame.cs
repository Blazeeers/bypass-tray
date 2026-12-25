using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BypassTray.Ipc.Frames;

/// <summary>Один кадр JSON-RPC 2.0: UTF-8 JSON, завершающийся переводом строки (LF).</summary>
public sealed class JsonRpcFrame
{
    public const string JsonRpcVersion = "2.0";
    public const int MaxMessageBytes = 1024 * 1024; // 1 МиБ, из message_limits реестра

    private JsonRpcFrame(JsonObject body) => Body = body;

    public JsonObject Body { get; }

    public string Method => Body["method"]?.GetValue<string>() ?? string.Empty;

    public static JsonRpcFrame Parse(ReadOnlySpan<byte> utf8WithTrailingLf)
    {
        if (utf8WithTrailingLf.Length == 0 || utf8WithTrailingLf[^1] != (byte)'\n')
            throw new FormatException("Кадр должен завершаться LF.");
        JsonObject? json;
        try
        {
            json = JsonSerializer.Deserialize<JsonObject>(utf8WithTrailingLf[..^1],
                new JsonSerializerOptions { MaxDepth = 32 });
        }
        catch (JsonException ex)
        {
            // Глубина > 32 и прочий мусор — ошибка протокола (разрыв соединения).
            throw new FormatException("Кадр не разобран: " + ex.Message, ex);
        }
        if (json is null)
            throw new FormatException("Пустой кадр.");
        if (json["jsonrpc"]?.GetValue<string>() != JsonRpcVersion)
            throw new FormatException($"Ожидался jsonrpc=\"{JsonRpcVersion}\".");
        return new JsonRpcFrame(json);
    }

    public static byte[] Serialize(JsonObject body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        if (bytes.Length > MaxMessageBytes)
            throw new FormatException($"Кадр превышает лимит {MaxMessageBytes} байт.");
        return [.. bytes, (byte)'\n'];
    }
}