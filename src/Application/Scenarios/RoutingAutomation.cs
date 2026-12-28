using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Представление панели «Режим» (автоматика ядра, automation version 1).</summary>
public sealed record AutomationView(
    string PresetText,
    string DefaultPathText,
    string UnknownDestinationsText,
    string ActiveChecksText,
    string PoolText,
    string BudgetText,
    string SelfHealingText,
    string SwitchesText,
    string EffectiveModeText,
    string SummaryText);

/// <summary>
/// Сборка панели «Режим» из источников: settings.get (automation + switches),
/// routing.state.automation, reachability.status (automation, budget_bytes, effective_mode).
/// Пресет automatic и правило path=auto — разные понятия, подписи не смешиваются.
/// </summary>
public static class AutomationModel
{
    public const string NoData = "нет данных";

    public static string PresetLabel(string? preset) => preset switch
    {
        "manual" => "Режим автоматики: ручной",
        "profile" => "Режим автоматики: профиль",
        "automatic" => "Режим автоматики: автоматический",
        null => "Режим автоматики: " + NoData,
        _ => $"Режим автоматики: {preset}",
    };

    /// <summary>Подпись правила профиля с path=auto (НЕ связывать с пресетом automatic).</summary>
    public static string RuleAutoLabel => "Правило: авто по проверкам";

    /// <summary>
    /// Честная подпись последнего действия ядра (automation.last_action):
    /// сырой код ядра показывается только если перевод неизвестен (пакет 8).
    /// </summary>
    public static string ActionLabel(string action) => action switch
    {
        "reconfigure_xray" => "перенастройка движка (xray)",
        _ => action,
    };

    /// <summary>
    /// Честная подпись причины последнего действия (automation.last_reason):
    /// «применено» — политика применена движку, это не сбой; отказ/невыполнение
    /// формулируются как отказ (пакет 8). Сырой код — если перевод неизвестен.
    /// </summary>
    public static string ReasonLabel(string reason) => reason switch
    {
        "applied" => "применено (политика применена движку)",
        "restart_failed" => "отказ перезапуска (сбой)",
        "executor_unavailable" => "исполнитель недоступен — перенастройка не выполнялась",
        "waiting_for_tunnel_health" => "ожидание здоровья туннеля — перенастройка отложена",
        _ => reason,
    };

    public static AutomationView Build(JsonNode? settingsResult, JsonNode? routingResult, JsonNode? reachStatus)
    {
        var settings = settingsResult?["settings"] as JsonObject;
        var savedAuto = settings?["automation"] as JsonObject;
        var topAuto = settingsResult?["automation"] as JsonObject;
        var routingAuto = routingResult?["automation"] as JsonObject;
        var reachAuto = reachStatus?["automation"] as JsonObject;

        var preset = JsonNodeHelpers.GetString(savedAuto?["preset"])
            ?? JsonNodeHelpers.GetString(topAuto?["preset"])
            ?? JsonNodeHelpers.GetString(routingAuto?["preset"])
            ?? JsonNodeHelpers.GetString(reachAuto?["preset"]);
        var defaultPath = JsonNodeHelpers.GetString(savedAuto?["default_path"]);
        var budget = JsonNodeHelpers.GetString(savedAuto?["budget"]);

        var switches = topAuto?["switches"] as JsonObject;
        var unknown = SwitchValue(switches, "unknown_destinations");
        var activeChecks = SwitchValue(switches, "active_checks");
        var fallback = SwitchValue(switches, "fallback");

        var pool = savedAuto?["pool"] as JsonObject ?? topAuto?["pool"] as JsonObject;
        var allow = (pool?["allow"] as JsonArray)?.OfType<JsonValue>()
            .Select(a => a.TryGetValue(out string? s) ? s : null).Where(s => s is not null)
            .ToList() ?? [];
        var maxReady = pool?["max_ready"] is JsonValue mv && mv.TryGetValue(out int mr) ? mr.ToString() : null;
        var poolText = pool is null
            ? "пул: " + NoData
            : $"пул: allow={(allow.Count > 0 ? string.Join(", ", allow) : "(не ограничен)")}, max_ready={maxReady ?? NoData}";

        var budgetBytes = TryLong(routingAuto?["budget_bytes"]) ?? TryLong(reachStatus?["budget_bytes"]) ?? TryLong(topAuto?["budget_bytes"]);
        var budgetText = budgetBytes is null
            ? "Бюджет: " + NoData
            : $"Бюджет диагностических загрузок: {FormatBytes(budgetBytes.Value)} за скользящий час"
                + (budget is null ? string.Empty : $" (уровень: {budget})");

        var lastAction = JsonNodeHelpers.GetString(routingAuto?["last_action"]);
        var lastReason = JsonNodeHelpers.GetString(routingAuto?["last_reason"]);
        var selfHealing = new StringBuilder("самовосстановление: ");
        selfHealing.Append(fallback is null ? NoData : $"fallback={fallback}");
        if (lastAction is not null)
            selfHealing.Append($"; последнее действие: {ActionLabel(lastAction)}"
                + (lastReason is null ? string.Empty : $"; причина: {ReasonLabel(lastReason)}"));
        else
            selfHealing.Append("; действий не было");

        var switchesText = switches is null || switches.Count == 0
            ? "Переключатели: " + NoData
            : "Переключатели (desired/effective/source/reason):\n"
                + string.Join("\n", switches.Select(kv =>
                    $"  {kv.Key}: {SwitchDetail(kv.Value)}"));

        var effectiveMode = JsonNodeHelpers.GetString(reachStatus?["effective_mode"]);
        var effectiveModeText = effectiveMode is null
            ? "Фактический режим адаптации: " + NoData
            : $"Фактический режим адаптации: {effectiveMode}"
                + (effectiveMode == "tun_full"
                    ? " (полный туннель: адаптивный прямой выход ограничен, переключение уже открытого потока невозможно — только новые соединения)"
                    : string.Empty);

        var summary = new StringBuilder();
        summary.AppendLine(PresetLabel(preset));
        summary.AppendLine($"default_path: {defaultPath ?? NoData}");
        summary.AppendLine($"Неизвестные назначения: {unknown ?? NoData} (default_path — по умолчанию; auto — адаптивное решение)");
        summary.AppendLine($"Активные проверки: {activeChecks ?? NoData}");
        summary.AppendLine(poolText);
        summary.AppendLine(budgetText);
        summary.AppendLine(selfHealing.ToString());
        summary.AppendLine(effectiveModeText);
        summary.Append("Пресет automatic — режим автоматики ядра; правило path=auto — отдельное понятие ("
            + RuleAutoLabel + ").");

        return new AutomationView(
            PresetLabel(preset),
            $"default_path: {defaultPath ?? NoData} (direct/proxy/block — путь для неизвестных целей)",
            unknown ?? NoData,
            activeChecks ?? NoData,
            poolText,
            budgetText,
            selfHealing.ToString(),
            switchesText,
            effectiveModeText,
            summary.ToString());
    }

    private static string SwitchDetail(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return NoData;
        var desired = JsonNodeHelpers.GetString(obj["desired"]) ?? obj["desired"]?.ToString() ?? NoData;
        var effective = JsonNodeHelpers.GetString(obj["effective"]) ?? obj["effective"]?.ToString() ?? NoData;
        var source = JsonNodeHelpers.GetString(obj["source"]) ?? NoData;
        var reason = JsonNodeHelpers.GetString(obj["reason"]);
        return $"desired={desired}, effective={effective}, source={source}"
            + (reason is null ? string.Empty : $", reason={reason}");
    }

    private static string? SwitchValue(JsonObject? switches, string name)
    {
        if (switches?[name] is not JsonObject obj)
            return null;
        return JsonNodeHelpers.GetString(obj["effective"]) ?? obj["effective"]?.ToString();
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        0 => "0 (пассивный режим)",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} КиБ",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} МиБ",
    };

    private static long? TryLong(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue(out long l)) return l;
            if (v.TryGetValue(out int i)) return i;
        }
        return null;
    }
}

/// <summary>
/// Редактирование automation через settings.patch {patch:{automation:{version:1,...}}}.
/// Ограничения ядра: неизвестные ключи/типы/версия и конфликт overrides с preset —
/// INVALID_PARAMS (текст ядра показывается как есть); legacy reachability.mode /
/// xray_stream_fallback не пишутся одновременно с automation; reset_overrides не
/// сочетается с overrides в одном патче.
/// </summary>
public sealed class RoutingAutomationEditor
{
    private readonly ICoreGateway _gateway;

    public RoutingAutomationEditor(ICoreGateway gateway) => _gateway = gateway;

    public async Task<RoutingWriteOutcome> PatchAsync(
        string? preset,
        string? defaultPath,
        string? budget,
        int? poolMaxReady,
        IReadOnlyList<string>? poolAllow,
        string? capture,
        JsonObject? overrides,
        bool resetOverrides,
        CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return RoutingWriteOutcome.Fail("Ядро не подключено.");
        if (resetOverrides && overrides is not null && overrides.Count > 0)
            return RoutingWriteOutcome.Fail(
                "reset_overrides=true не сочетается с overrides в одном патче: сначала сбросьте, затем задайте.");

        var automation = new JsonObject { ["version"] = 1 };
        if (preset is not null) automation["preset"] = preset;
        if (defaultPath is not null) automation["default_path"] = defaultPath;
        if (budget is not null) automation["budget"] = budget;
        if (capture is not null) automation["capture"] = capture;
        if (poolMaxReady is { } maxReady || poolAllow is not null)
        {
            var pool = new JsonObject();
            if (poolMaxReady is { } mr) pool["max_ready"] = mr;
            if (poolAllow is not null) pool["allow"] = new JsonArray([.. poolAllow.Select(a => (JsonNode)a)]);
            automation["pool"] = pool;
        }
        if (overrides is not null) automation["overrides"] = overrides;
        if (resetOverrides) automation["reset_overrides"] = true;

        // Legacy-ключи reachability.mode / xray_stream_fallback намеренно НЕ пишутся:
        // одновременно с automation ядро вернёт INVALID_PARAMS (миграцию делает ядро).
        RoutingProfilesData fresh;
        try
        {
            fresh = await new RoutingProfilesEditor(_gateway).LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return RoutingWriteOutcome.Fail("Не удалось прочитать настройки: " + ex.Error.Message);
        }

        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["expected_config_rev"] = fresh.ConfigRev,
            ["patch"] = new JsonObject { ["automation"] = automation },
        };

        try
        {
            await _gateway.InvokeAsync("settings.patch", parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            // Конфликт overrides с preset и прочие отказы — текст ошибки ядра без «исправлений».
            return RoutingWriteOutcome.Fail("Ядро отклонило режим: " + ex.Error.Message);
        }

        return new RoutingWriteOutcome(true, "Режим сохранён (automation version 1).");
    }
}