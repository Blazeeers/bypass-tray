using System.Text.Json;

namespace Obhody.Migration;

/// <summary>Результат чтения старого config.json (format 2.x).</summary>
public sealed record LegacyConfig(
    string? Mode,
    string? ScenarioId,
    IReadOnlyList<LegacyProfile> Profiles,
    IReadOnlyList<string> SubscriptionLinks,
    IReadOnlyList<LegacyHealthItem> HealthItems,
    IReadOnlyList<string> Warnings)
{
    public static LegacyConfig Empty { get; } = new(null, null, [], [], [], []);
}

public sealed record LegacyProfile(string Id, string Name, string? SnapshotJson);

public sealed record LegacyHealthItem(string Id, string Title, string Kind, string Level);

/// <summary>Что переносится, что требует подтверждения, что отбрасывается.</summary>
public sealed record MigrationPlan(
    IReadOnlyList<PlanItem> Migrate,
    IReadOnlyList<PlanItem> NeedsConfirmation,
    IReadOnlyList<PlanItem> Discarded);

public sealed record PlanItem(string Field, string Description, string Disposition);

/// <summary>Итог переноса: что применено, что пропущено, где ошибки.</summary>
public sealed record MigrationReport(
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Errors);

/// <summary>
/// Чтение каталога старого клиента. Ничего не пишет и не выполняет;
/// битый JSON даёт пустой результат с предупреждением, без падения.
/// </summary>
public static class LegacyConfigReader
{
    public const string ConfigFileName = "config.json";

    public static LegacyConfig Read(string legacyDir)
    {
        var path = Path.Combine(legacyDir, ConfigFileName);
        if (!File.Exists(path))
        {
            return LegacyConfig.Empty;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            return LegacyConfig.Empty with { Warnings = ["config.json не читается — перенос невозможен"] };
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return LegacyConfig.Empty with { Warnings = ["config.json: ожидался объект JSON"] };
            }

            var warnings = new List<string>();
            var mode = ReadMode(root, warnings);
            var scenario = ReadString(root, "scenario_id");
            var profiles = ReadProfiles(root, warnings);
            var links = ReadLinks(root);
            var health = ReadHealth(root);

            return new LegacyConfig(mode, scenario, profiles, links, health, warnings);
        }
    }

    private static string? ReadMode(JsonElement root, List<string> warnings)
    {
        var routing = ReadString(root, "routing_mode");
        if (routing is null)
        {
            return null;
        }

        if (routing is "blocked" or "all")
        {
            return routing;
        }

        warnings.Add($"routing_mode «{routing}» неизвестен — перенесён как blocked");
        return "blocked";
    }

    private static List<LegacyProfile> ReadProfiles(JsonElement root, List<string> warnings)
    {
        if (!root.TryGetProperty("profiles", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<LegacyProfile>();
        foreach (var profile in array.EnumerateArray())
        {
            var id = profile.ValueKind == JsonValueKind.Object ? ReadString(profile, "id") : null;
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var name = ReadString(profile, "name") ?? id;
            string? snapshot = null;
            if (profile.TryGetProperty("snapshot", out var snap) && snap.ValueKind == JsonValueKind.Object)
            {
                snapshot = snap.GetRawText();
            }

            items.Add(new LegacyProfile(id, name, snapshot));
        }

        if (items.Count == 0)
        {
            warnings.Add("профили в config.json отсутствуют");
        }

        return items;
    }

    private static List<string> ReadLinks(JsonElement root)
    {
        var links = new List<string>();
        if (root.TryGetProperty("xray_links", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in array.EnumerateArray())
            {
                if (link.ValueKind == JsonValueKind.String && link.GetString() is { } text && text.Length > 0)
                {
                    links.Add(text);
                }
            }
        }

        if (ReadString(root, "xray_subscription") is { Length: > 0 } subscription)
        {
            links.Add(subscription);
        }

        return links;
    }

    private static List<LegacyHealthItem> ReadHealth(JsonElement root)
    {
        if (!root.TryGetProperty("health_items", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<LegacyHealthItem>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = ReadString(item, "id");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            items.Add(new LegacyHealthItem(
                id,
                ReadString(item, "title") ?? id,
                ReadString(item, "kind") ?? "builtin",
                ReadString(item, "level") ?? "minor"));
        }

        return items;
    }

    private static string? ReadString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}

/// <summary>Составление плана переноса из прочитанного конфига.</summary>
public static class MigrationPlanner
{
    public static MigrationPlan Plan(LegacyConfig config)
    {
        var migrate = new List<PlanItem>();
        var confirm = new List<PlanItem>();
        var discarded = new List<PlanItem>();

        if (config.Mode is { } mode)
        {
            migrate.Add(new PlanItem("mode", $"Режим работы: {mode}", "переносится"));
        }

        foreach (var profile in config.Profiles)
        {
            migrate.Add(new PlanItem($"profile:{profile.Id}", $"Профиль «{profile.Name}»", "переносится"));
        }

        foreach (var item in config.HealthItems)
        {
            migrate.Add(new PlanItem($"health:{item.Id}", $"Проверка «{item.Title}»", "переносится"));
        }

        if (config.SubscriptionLinks.Count > 0)
        {
            confirm.Add(new PlanItem("links",
                $"Ссылки и подписки ({config.SubscriptionLinks.Count} шт.) — содержат секреты",
                "переносится только через разрешённое хранилище после подтверждения"));
        }

        if (config.ScenarioId is { Length: > 0 } scenario)
        {
            confirm.Add(new PlanItem("scenario", $"Сценарий «{scenario}»", "требует подтверждения выбора профиля"));
        }

        discarded.Add(new PlanItem("zapret_dir", "Каталоги и пути старого клиента", "не переносятся"));
        discarded.Add(new PlanItem("state", "Состояние сеанса старого клиента", "не переносится"));

        foreach (var warning in config.Warnings)
        {
            discarded.Add(new PlanItem("warning", warning, "предупреждение чтения"));
        }

        return new MigrationPlan(migrate, confirm, discarded);
    }
}