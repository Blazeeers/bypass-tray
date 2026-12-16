using System.Text.Json;

namespace Obhody.Windows;

/// <summary>Обнаружение endpoint.json каталога профиля. Токен не логируется.</summary>
public static class EndpointLocator
{
    public const string EndpointFileName = "endpoint.json";

    public static EndpointInfo? TryLocate(string dataDir)
    {
        var path = Path.Combine(dataDir, EndpointFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var transport = root.TryGetProperty("transport", out var t) ? t.GetString() : null;
            if (transport != "tcp")
            {
                return null;
            }

            var host = root.TryGetProperty("host", out var h) ? h.GetString() : "127.0.0.1";
            if (!string.IsNullOrEmpty(host) &&
                !host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                !host.Equals("::1", StringComparison.OrdinalIgnoreCase))
            {
                // Ограничение адреса loopback — требование плана, фаза 03.
                return null;
            }

            var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pi) ? pi : 0;
            var token = root.TryGetProperty("token", out var tok) ? tok.GetString() ?? "" : "";
            if (port <= 0 || port > 65535)
            {
                return null;
            }

            return new EndpointInfo(host ?? "127.0.0.1", port, token);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public sealed record EndpointInfo(string Host, int Port, string Token);
}