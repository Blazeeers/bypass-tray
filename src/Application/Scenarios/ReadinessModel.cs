using System.Text.Json.Nodes;
using BypassTray.Application.State;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Раздельная диагностика готовности из core.health: каждое значение своим StatusView.</summary>
public sealed record ReadinessReport(
    StatusView Daemon,
    StatusView Storage,
    StatusView Worker,
    StatusView Config,
    StatusView Executor,
    StatusView Session,
    string Version,
    string InstanceId,
    string ExecutorDetail,
    string SessionDetail,
    IReadOnlyList<StatusView> Items,
    string? NextAction = null)
{
    public static ReadinessReport? TryBuild(JsonNode? health)
    {
        if (health is not JsonObject root)
            return null;

        var readiness = root["readiness"] as JsonObject;
        var session = root["session"] as JsonObject;
        var executor = root["executor"] as JsonObject;

        var status = JsonNodeHelpers.GetString(root["status"]) ?? "нет данных";
        var version = JsonNodeHelpers.GetString(root["version"]) ?? "нет данных";
        var instanceId = JsonNodeHelpers.GetString(root["instance_id"]) ?? "нет данных";
        var nextAction = JsonNodeHelpers.GetString(root["next_action"]);

        var daemon = new StatusView("Демон", status, status switch
        {
            "ok" => StatusKind.Ok,
            "degraded" => StatusKind.Warn,
            "blocked" => StatusKind.Error,
            _ => StatusKind.Unknown,
        });

        var storage = BoolView(readiness, "storage", "Хранилище");
        var worker = BoolView(readiness, "worker", "Worker");
        var config = BoolView(readiness, "config", "Конфигурация");

        // Конфигурация: чего не хватает (config_missing из core.health).
        if (readiness?["config"] is JsonValue cfgValue && cfgValue.TryGetValue(out bool cfgReady) && !cfgReady)
        {
            var missing = root["config_missing"] as JsonArray;
            var names = new List<string>();
            if (missing is not null)
                foreach (var v in missing.OfType<JsonValue>())
                    if (v.TryGetValue(out string? s) && s is not null)
                        names.Add(s);
            config = new StatusView("Конфигурация",
                names.Count > 0 ? "не настроена: " + string.Join(", ", names) : "не настроена",
                StatusKind.Warn);
        }

        // Исполнитель: executor.path known/unknown/verified/suspect/unavailable + http_path + свежесть 15 с.
        var path = JsonNodeHelpers.GetString(executor?["path"]) ?? "unknown";
        var pathStale = executor?["path_stale"] is JsonValue staleValue && staleValue.TryGetValue(out bool stale) && stale;
        var measuredAt = JsonNodeHelpers.GetString(executor?["path_measured_at"]);
        var httpPath = readiness?["http_path"] is JsonValue hpValue && hpValue.TryGetValue(out bool hp) && hp;
        var executorKind = path switch
        {
            "verified" => StatusKind.Ok,
            "suspect" => StatusKind.Warn,
            "unavailable" => StatusKind.Error,
            _ => StatusKind.Unknown,
        };
        var executorView = new StatusView("Исполнитель",
            pathStale ? $"{path} (измерение устарело, срок 15 с)" : path,
            pathStale && executorKind == StatusKind.Ok ? StatusKind.Warn : executorKind);
        var executorDetail = $"readiness.http_path: {(httpPath ? "проверен" : "не проверен")}; "
            + $"path_measured_at: {(string.IsNullOrEmpty(measuredAt) ? "нет данных" : measuredAt)}; "
            + $"path_stale: {(pathStale ? "да" : "нет")}";

        // Сессия: readiness.session + session.state/generation/observation/reason.
        var sessionState = JsonNodeHelpers.GetString(session?["state"]) ?? "нет данных";
        var generation = session?["generation"] is JsonValue genValue && genValue.TryGetValue(out long gen) ? gen.ToString() : "—";
        var observation = JsonNodeHelpers.GetString(session?["observation"]) ?? "—";
        var reason = JsonNodeHelpers.GetString(session?["reason"]);
        var sessionView = new StatusView("Сеанс (готовность)",
            sessionState,
            sessionState switch
            {
                "running" => StatusKind.Ok,
                "degraded" => StatusKind.Error,
                "starting" or "stopping" or "recovery" => StatusKind.Warn,
                "stopped" => StatusKind.Off,
                _ => StatusKind.Unknown,
            });
        var sessionDetail = $"state: {sessionState}; generation: {generation}; observation: {observation}"
            + (reason is null ? string.Empty : $"; reason: {reason}");

        return new ReadinessReport(
            daemon, storage, worker, config, executorView, sessionView,
            version, instanceId, executorDetail, sessionDetail,
            [daemon, storage, worker, config, executorView, sessionView],
            nextAction);
    }

    private static StatusView BoolView(JsonObject? readiness, string key, string name) =>
        readiness?[key] is JsonValue value && value.TryGetValue(out bool ready)
            ? new StatusView(name, ready ? "готов" : "не готов", ready ? StatusKind.Ok : StatusKind.Warn)
            : new StatusView(name, "нет данных", StatusKind.Unknown);
}

/// <summary>Режимы захвата: формулировки из docs/DEVELOPERS.md («Захват трафика»).</summary>
public static class CaptureModes
{
    public const string ExistingProxy = "existing_proxy";
    public const string TunSplit = "tun_split";
    public const string TunFull = "tun_full";

    public static bool IsSupported(string? mode) =>
        mode is ExistingProxy or TunSplit or TunFull;

    /// <summary>Какой трафик попадает в ядро (текст для UI).</summary>
    public static string TrafficDescription(string? mode) => mode switch
    {
        ExistingProxy => "В ядро попадает только трафик приложений, использующих системный/локальный прокси "
            + "(локальный SOCKS-вход и системный прокси, без TUN).",
        TunSplit => "В ядро попадают все процессы, кроме исключённых: TUN захватывает трафик, "
            + "путь каждого потока выбирает планировщик — часть через VPN, часть напрямую.",
        TunFull => "В ядро попадают все процессы, кроме исключённых: строгий полный туннель, прямой выход запрещён.",
        _ => "Режим захвата не задан или не поддерживается сборкой.",
    };

    public static string ModeDescription(string? mode) => mode switch
    {
        ExistingProxy => "existing_proxy — только локальный SOCKS-вход и системный прокси, без TUN.",
        TunSplit => "tun_split — TUN захватывает трафик, путь потока выбирает планировщик (часть через VPN, часть напрямую).",
        TunFull => "tun_full — полный туннель, прямой выход запрещён.",
        _ => "неизвестный режим",
    };
}

/// <summary>Ресурс платформы из core.health platform.resources.</summary>
public sealed record PlatformResource(string Name, bool Enabled, string? Owner, string? Error)
{
    public static PlatformResource? From(JsonNode? node) =>
        node is JsonObject obj
            ? new PlatformResource(
                JsonNodeHelpers.GetString(obj["resource"]) ?? "?",
                obj["enabled"] is JsonValue ev && ev.TryGetValue(out bool enabled) && enabled,
                JsonNodeHelpers.GetString(obj["owner"]),
                JsonNodeHelpers.GetString(obj["error"]))
            : null;
}

/// <summary>Сравнение выбранного capture_mode с фактическими платформенными ресурсами.</summary>
public sealed record CaptureComparison(
    string? SelectedMode,
    string ModeText,
    string TrafficText,
    PlatformResource? SystemProxy,
    PlatformResource? Tun,
    string? ProxyNote,
    string? Warning)
{
    public static CaptureComparison Build(string? captureMode, JsonNode? health)
    {
        var resources = (health?["platform"]?["resources"] as JsonArray)?
            .Select(PlatformResource.From)
            .Where(r => r is not null)
            .Cast<PlatformResource>()
            .ToList() ?? [];
        var systemProxy = resources.FirstOrDefault(r => r.Name == "system_proxy");
        var tun = resources.FirstOrDefault(r => r.Name == "tun");

        string? proxyNote = null;
        if (systemProxy is { Owner: "foreign" })
            proxyNote = "Системный прокси занят другим владельцем (owner=foreign) — ограничение платформы, не ошибка клиента.";
        else if (systemProxy is { Enabled: false, Error: not null })
            proxyNote = $"Системный прокси недоступен: {systemProxy.Error}.";

        string? warning = null;
        if (captureMode is CaptureModes.TunSplit or CaptureModes.TunFull)
        {
            if (tun is null)
                warning = $"Выбран capture_mode={captureMode}, фактически: ресурс TUN не опубликован ядром. "
                    + "TUN-мост не поднимется — измените capture_mode в настройках ядра.";
            else if (!tun.Enabled || tun.Error is not null)
                warning = $"Выбран capture_mode={captureMode}, фактически: TUN недоступен"
                    + (tun.Error is null ? string.Empty : $" ({tun.Error})")
                    + ". TUN-мост не поднимется — захват в выбранном режиме не заработает; "
                    + "измените capture_mode в настройках ядра или выдайте права.";
        }

        return new CaptureComparison(
            captureMode,
            CaptureModes.ModeDescription(captureMode),
            CaptureModes.TrafficDescription(captureMode),
            systemProxy,
            tun,
            proxyNote,
            warning);
    }
}