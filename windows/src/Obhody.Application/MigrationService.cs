using System.Text.Json;
using Obhody.Migration;

namespace Obhody.Application;

/// <summary>
/// Перенос данных старого клиента (фаза 06). Читает format 2.x, применяет
/// допустимые части через публичный API ядра. Ссылки и подписки с секретами
/// не переносятся автоматически — только после отдельного подтверждения.
/// </summary>
public sealed class MigrationService(ICoreGateway gateway)
{
    private readonly ICoreGateway _gateway = gateway;

    public async Task<MigrationReport> ExecuteAsync(string legacyDir, string operationIdPrefix, CancellationToken ct)
    {
        var applied = new List<string>();
        var skipped = new List<string>();
        var errors = new List<string>();

        var config = LegacyConfigReader.Read(legacyDir);
        foreach (var warning in config.Warnings)
        {
            errors.Add(warning);
        }

        int configRev = 0;
        try
        {
            var settings = await _gateway.RawCallAsync("settings.get", null, ct).ConfigureAwait(false);
            configRev = settings.ValueKind == JsonValueKind.Object &&
                        settings.TryGetProperty("config_rev", out var r) && r.TryGetInt32(out var rev) ? rev : 0;
        }
        catch (Exception ex)
        {
            errors.Add("settings.get: " + ex.Message);
            return new MigrationReport(applied, skipped, errors);
        }

        // Режим.
        if (config.Mode is { } mode)
        {
            try
            {
                var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["operation_id"] = operationIdPrefix + "-mode",
                    ["patch"] = JsonSerializer.Serialize(new { mode }),
                    ["expected_config_rev"] = configRev,
                });
                var result = await _gateway.RawCallAsync("settings.patch", patch, ct).ConfigureAwait(false);
                configRev = result.ValueKind == JsonValueKind.Object &&
                            result.TryGetProperty("config_rev", out var r) && r.TryGetInt32(out var rev) ? rev : configRev + 1;
                applied.Add($"режим: {mode}");
            }
            catch (Exception ex)
            {
                errors.Add("режим: " + ex.Message);
            }
        }

        // Профили: список в settings.profiles.
        if (config.Profiles.Count > 0)
        {
            try
            {
                var profilesJson = JsonSerializer.Serialize(config.Profiles.Select(p => new { id = p.Id, name = p.Name }));
                var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["operation_id"] = operationIdPrefix + "-profiles",
                    ["patch"] = JsonSerializer.Serialize(new { profiles = JsonSerializer.Deserialize<JsonElement>(profilesJson) }),
                    ["expected_config_rev"] = configRev,
                });
                var result = await _gateway.RawCallAsync("settings.patch", patch, ct).ConfigureAwait(false);
                configRev = result.ValueKind == JsonValueKind.Object &&
                            result.TryGetProperty("config_rev", out var r) && r.TryGetInt32(out var rev) ? rev : configRev + 1;
                applied.Add($"профили: {config.Profiles.Count} шт.");
            }
            catch (Exception ex)
            {
                errors.Add("профили: " + ex.Message);
            }
        }

        // Проверки: у ядра нет ключа health_items — честный пропуск.
        if (config.HealthItems.Count > 0)
        {
            skipped.Add($"проверки ({config.HealthItems.Count} шт.): у ядра нет хранилища health_items (CORE-04)");
        }

        // Ссылки и подписки: секреты — только через разрешённое хранилище.
        if (config.SubscriptionLinks.Count > 0)
        {
            skipped.Add($"ссылки/подписки ({config.SubscriptionLinks.Count} шт.): требуется подтверждение и разрешённое хранилище");
        }

        return new MigrationReport(applied, skipped, errors);
    }
}