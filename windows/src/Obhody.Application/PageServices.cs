using System.Text.Json;
using Obhody.Domain;

namespace Obhody.Application;

/// <summary>Элемент профиля из profiles.list.</summary>
public sealed record ProfileItem(string Id, string Name);

/// <summary>Профили: profiles.list / profiles.apply.</summary>
public sealed class ProfilesService(ICoreGateway gateway)
{
    private readonly ICoreGateway _gateway = gateway;

    public async Task<IReadOnlyList<ProfileItem>> ListAsync(CancellationToken ct)
    {
        var result = await _gateway.RawCallAsync("profiles.list", null, ct).ConfigureAwait(false);
        var items = new List<ProfileItem>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("profiles", out var array)
            && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var profile in array.EnumerateArray())
            {
                var id = profile.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                var name = profile.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? id : id;
                items.Add(new ProfileItem(id, name));
            }
        }

        return items;
    }

    public async Task<ProfileApplyResult> ApplyAsync(string operationId, string profileId, int expectedConfigRev, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
            ["profile_id"] = profileId,
            ["expected_config_rev"] = expectedConfigRev,
        });
        var result = await _gateway.RawCallAsync("profiles.apply", parameters, ct).ConfigureAwait(false);
        return new ProfileApplyResult(
            Deferred: result.ValueKind == JsonValueKind.Object &&
                      result.TryGetProperty("deferred", out var d) && d.ValueKind == JsonValueKind.True,
            AppliedProfile: ReadString(result, "applied_profile"),
            ConfigRev: result.ValueKind == JsonValueKind.Object &&
                       result.TryGetProperty("config_rev", out var r) && r.TryGetInt32(out var rev) ? rev : expectedConfigRev);
    }

    internal static string? ReadString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}

public sealed record ProfileApplyResult(bool Deferred, string? AppliedProfile, int ConfigRev);

/// <summary>Настройки: settings.get / settings.patch.</summary>
public sealed class SettingsService(ICoreGateway gateway)
{
    private readonly ICoreGateway _gateway = gateway;

    public async Task<SettingsModel> GetAsync(CancellationToken ct)
    {
        var result = await _gateway.RawCallAsync("settings.get", null, ct).ConfigureAwait(false);
        var revision = result.ValueKind == JsonValueKind.Object &&
                       result.TryGetProperty("config_rev", out var r) && r.TryGetInt32(out var rev) ? rev : 0;
        var settings = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("settings", out var s)
            ? s.Clone()
            : JsonSerializer.SerializeToElement(new { });
        return new SettingsModel(revision, settings);
    }

    public async Task<int> PatchAsync(string operationId, string patchJson, int expectedConfigRev, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
            ["patch"] = patchJson,
            ["expected_config_rev"] = expectedConfigRev,
        });
        var result = await _gateway.RawCallAsync("settings.patch", parameters, ct).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object &&
               result.TryGetProperty("config_rev", out var r) && r.TryGetInt32(out var rev) ? rev : expectedConfigRev;
    }
}

public sealed record SettingsModel(int ConfigRev, JsonElement Settings)
{
    public string? Mode => TryGetString("mode");
    public string? Raw => Settings.GetRawText();

    private string? TryGetString(string name) =>
        Settings.ValueKind == JsonValueKind.Object && Settings.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}

/// <summary>Проверки: checks.run + jobs.get.</summary>
public sealed class ChecksService(ICoreGateway gateway)
{
    private readonly ICoreGateway _gateway = gateway;

    public async Task<string> RunAsync(string operationId, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
        });
        var result = await _gateway.RawCallAsync("checks.run", parameters, ct).ConfigureAwait(false);
        return ProfilesService.ReadString(result, "job_id") ?? string.Empty;
    }

    public async Task<CheckJob> GetAsync(string operationId, string jobId, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
            ["job_id"] = jobId,
        });
        var result = await _gateway.RawCallAsync("jobs.get", parameters, ct).ConfigureAwait(false);
        return new CheckJob(
            State: ProfilesService.ReadString(result, "state") ?? "unknown",
            Raw: result.GetRawText());
    }
}

public sealed record CheckJob(string State, string Raw);

/// <summary>Компоненты: честный статус из core.health (readiness).</summary>
public sealed class ComponentsService(ICoreGateway gateway)
{
    private readonly ICoreGateway _gateway = gateway;

    public async Task<IReadOnlyList<ComponentStatus>> GetAsync(CancellationToken ct)
    {
        var health = await _gateway.RawCallAsync("core.health", null, ct).ConfigureAwait(false);
        var items = new List<ComponentStatus>();
        if (health.ValueKind != JsonValueKind.Object)
        {
            return items;
        }

        if (health.TryGetProperty("readiness", out var readiness) && readiness.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in readiness.EnumerateObject())
            {
                var value = property.Value;
                var state = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString() ?? "unknown",
                    JsonValueKind.True => "ok",
                    JsonValueKind.False => "missing",
                    _ => "unknown",
                };
                items.Add(new ComponentStatus(property.Name, state));
            }
        }

        return items;
    }
}

public sealed record ComponentStatus(string Name, string State)
{
    /// <summary>Метка для StatusBadge: ok/warn/error/idle.</summary>
    public string BadgeTag => State switch
    {
        "ok" or "true" => "ok",
        "missing" or "false" => "error",
        "degraded" or "warn" => "warn",
        _ => "idle",
    };
}

/// <summary>
/// Журнал действий: кольцевой буфер в памяти. Секреты и токены не пишутся;
/// записи обезличены по построению (только состояния и коды).
/// </summary>
public sealed class LogJournal
{
    private const int Capacity = 500;
    private readonly Queue<JournalEntry> _entries = new();
    private readonly object _gate = new();

    public event Action? Changed;

    public void Add(string text)
    {
        lock (_gate)
        {
            _entries.Enqueue(new JournalEntry(DateTimeOffset.UtcNow, text));
            while (_entries.Count > Capacity)
            {
                _entries.Dequeue();
            }
        }

        Changed?.Invoke();
    }

    public IReadOnlyList<JournalEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }
}

public sealed record JournalEntry(DateTimeOffset At, string Text);