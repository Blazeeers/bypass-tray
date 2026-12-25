using System.Text.Json;

namespace BypassTray.Ipc.Endpoint;

/// <summary>
/// Описание эндпоинта демона из endpoint.json (ключи host, port, token, transport).
/// Токен не участвует в ToString и не попадает в сообщения об ошибках.
/// </summary>
public sealed record EndpointInfo(string Transport, string Host, int Port, string Token)
{
    public override string ToString() => $"{Transport}://{Host}:{Port}";
}

/// <summary>Чтение endpoint.json из каталога данных ядра.</summary>
public static class EndpointFile
{
    public const string FileName = "endpoint.json";

    /// <summary>Демон на Windows слушает TCP-loopback; unix-сокет — другая платформа.</summary>
    public const string ExpectedTransport = "tcp";

    /// <summary>Только локальные адреса Windows: 127.0.0.1, ::1, localhost.</summary>
    public static bool IsLocalHost(string host) =>
        host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
        || host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Читает endpoint.json; info=null — файл отсутствует или невалиден (error — причина без секрета).
    /// </summary>
    public static EndpointInfo? TryRead(string dataDir, out string? error)
    {
        error = null;
        var path = Path.Combine(dataDir, FileName);
        if (!File.Exists(path))
        {
            error = $"endpoint.json не найден в каталоге {dataDir}";
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"endpoint.json недоступен для чтения: {ex.Message}";
            return null;
        }

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            // Содержимое файла включает токен — в ошибку оно не попадает.
            error = "endpoint.json: не удалось разобрать JSON";
            return null;
        }

        var transport = root.TryGetProperty("transport", out var t) ? t.GetString() : null;
        var host = root.TryGetProperty("host", out var h) ? h.GetString() : null;
        var token = root.TryGetProperty("token", out var tok) ? tok.GetString() : null;
        var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pn) ? pn : 0;

        if (transport != ExpectedTransport)
        {
            error = $"endpoint.json: ожидается transport=\"{ExpectedTransport}\", получен \"{transport}\"";
            return null;
        }
        if (host is null || !IsLocalHost(host))
        {
            error = "endpoint.json: допустим только локальный адрес (127.0.0.1, ::1, localhost)";
            return null;
        }
        if (port is < 1 or > 65535)
        {
            error = "endpoint.json: некорректный порт";
            return null;
        }
        if (string.IsNullOrEmpty(token))
        {
            error = "endpoint.json: отсутствует токен локального сеанса";
            return null;
        }

        return new EndpointInfo(transport, host, port, token);
    }
}