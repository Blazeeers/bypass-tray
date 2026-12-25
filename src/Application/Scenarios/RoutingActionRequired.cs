using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Карточка подтверждения routing.action_required. Токен хранится ТОЛЬКО в памяти
/// (до ответа) и не участвует в Display/ToJsonObject/ToString — в настройки, журнал
/// и логи не попадает.
/// </summary>
public sealed record ActionRequiredCard
{
    public required string Scope { get; init; }
    public required string ReasonText { get; init; }
    public string? BlockedByText { get; init; }
    public required IReadOnlyList<string> AllowedActions { get; init; }
    public string? Token { get; init; }
    public string? PolicyRevision { get; init; }
    public string? Generation { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public string? DestinationText { get; init; }
    public string? OldDecision { get; init; }
    public string? NewDecision { get; init; }
    public string? RankScope { get; init; }
    public string? RankReason { get; init; }

    /// <summary>Текст карточки: цель/назначение, причина, варианты, таймер. Без токена.</summary>
    public string Display
    {
        get
        {
            var sb = new StringBuilder();
            if (DestinationText is not null) sb.AppendLine($"Назначение: {DestinationText}");
            sb.AppendLine($"Причина: {ReasonText}");
            if (BlockedByText is not null) sb.AppendLine($"Ограничение: {BlockedByText}");
            if (OldDecision is not null || NewDecision is not null)
                sb.AppendLine($"Решение: {OldDecision ?? "—"} → {NewDecision ?? "—"}"
                    + (RankScope is null ? string.Empty : $" (область: {RankScope})")
                    + (RankReason is null ? string.Empty : $" — {RankReason}"));
            sb.AppendLine($"Действия: {string.Join(", ", AllowedActions.Select(ActionLabel))}");
            sb.Append($"Токен: одноразовый, в памяти до ответа (не сохраняется). Истекает: {ExpiresAt.ToLocalTime():HH:mm:ss}");
            return sb.ToString();
        }
    }

    public static string ActionLabel(string action) => action switch
    {
        "allow_once" => "Разрешить один раз",
        "change_profile" => "Сменить профиль",
        "ignore" => "Игнорировать",
        _ => action,
    };

    /// <summary>Сериализуемое представление БЕЗ токена (для тестов и состояния).</summary>
    public JsonObject ToJsonObject() => new()
    {
        ["scope"] = Scope,
        ["reason"] = ReasonText,
        ["blocked_by"] = BlockedByText,
        ["allowed_actions"] = new JsonArray([.. AllowedActions.Select(a => (JsonNode)a)]),
        ["policy_revision"] = PolicyRevision,
        ["generation"] = Generation,
        ["expires_at_ms"] = ExpiresAt.ToUnixTimeMilliseconds(),
        ["destination"] = DestinationText,
        ["old_decision"] = OldDecision,
        ["new_decision"] = NewDecision,
    };

    public override string ToString() => Display;
}

/// <summary>
/// Сценарий подтверждения routing.action_required: приём события (topic),
/// таймер до expires_at_ms, routing.respond {operation_id, token?, action, patch?,
/// expected_config_rev?}. Автоматика не трогает модули: change_profile меняет
/// только routing/settings-поля; никаких modules.* вызовов.
/// </summary>
public sealed class RoutingActionRequiredController
{
    private readonly ICoreGateway _gateway;
    private readonly IClock _clock;
    private ActionRequiredCard? _card;

    public RoutingActionRequiredController(ICoreGateway gateway, IClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    public event Action<ActionRequiredCard?>? CardChanged;

    /// <summary>Текущая карточка (null — нет запроса).</summary>
    public ActionRequiredCard? Current => _card;

    /// <summary>Разбор события ядра; чужие темы игнорируются.</summary>
    public void OnCoreEvent(CoreEvent coreEvent)
    {
        if (coreEvent.Topic != "routing.action_required" || coreEvent.Data is not JsonObject data)
            return;

        var allowed = (data["allowed_actions"] as JsonArray)?.OfType<JsonValue>()
            .Select(a => a.TryGetValue(out string? s) ? s : string.Empty)
            .Where(s => s.Length > 0).ToList() ?? [];

        var expiresAt = ResolveExpiry(data);
        var host = JsonNodeHelpers.GetString(data["host"]);
        var port = JsonNodeHelpers.TryGetInt64(data["port"], out var p) ? p.ToString() : null;
        var protocol = JsonNodeHelpers.GetString(data["protocol"]);
        var destination = host is null
            ? JsonNodeHelpers.GetString(data["scope"])
            : $"{host}{(port is null ? string.Empty : ":" + port)}{(protocol is null ? string.Empty : "/" + protocol)}";

        _card = new ActionRequiredCard
        {
            Scope = JsonNodeHelpers.GetString(data["scope"]) ?? string.Empty,
            ReasonText = ReasonText(JsonNodeHelpers.GetString(data["reason"])),
            BlockedByText = BlockedByText(JsonNodeHelpers.GetString(data["blocked_by"])),
            AllowedActions = allowed,
            Token = JsonNodeHelpers.GetString(data["token"]), // только в памяти
            PolicyRevision = JsonNodeHelpers.GetString(data["policy_revision"]),
            Generation = JsonNodeHelpers.GetString(data["generation"]),
            ExpiresAt = expiresAt,
            DestinationText = destination,
            OldDecision = JsonNodeHelpers.GetString(data["old_decision"]),
            NewDecision = JsonNodeHelpers.GetString(data["new_decision"]),
            RankScope = JsonNodeHelpers.GetString(data["rank_scope"]),
            RankReason = JsonNodeHelpers.GetString(data["rank_reason"]),
        };
        CardChanged?.Invoke(_card);
    }

    private DateTimeOffset ResolveExpiry(JsonObject data)
    {
        if (JsonNodeHelpers.TryGetInt64(data["expires_at_ms"], out var expiresMs) && expiresMs > 0)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(expiresMs);
            }
            catch (ArgumentOutOfRangeException)
            {
                // ниже — запасной вариант от ttl_ms
            }
        }
        var ttlMs = JsonNodeHelpers.TryGetInt64(data["ttl_ms"], out var ttl) && ttl > 0 ? ttl : 120_000;
        return _clock.UtcNow.AddMilliseconds(ttlMs);
    }

    public bool IsExpired() => _card is not null && _clock.UtcNow >= _card.ExpiresAt;

    /// <summary>Истечение: убрать карточку, перечитать routing.state, сообщить «запрос устарел».</summary>
    public async Task<string> ExpireAsync(CancellationToken cancellationToken)
    {
        if (_card is null)
            return string.Empty;
        _card = null;
        CardChanged?.Invoke(null);
        var message = "Запрос устарел, состояние обновлено.";
        try
        {
            var routing = await _gateway.InvokeAsync("routing.state", null, cancellationToken).ConfigureAwait(false);
            var routingActive = JsonNodeHelpers.GetString(routing?["routing_active"]);
            if (routingActive is not null)
                message += $" routing_active: {routingActive}.";
        }
        catch (CoreCallException)
        {
            message += " routing.state не перечитан (ядро не отвечает).";
        }
        return message;
    }

    /// <summary>
    /// routing.respond: allow_once/ignore — с токеном (если есть); change_profile —
    /// patch + expected_config_rev (только routing/settings-поля, без modules.*).
    /// Токен не логируется и не сохраняется.
    /// </summary>
    public async Task<RoutingWriteOutcome> RespondAsync(
        string action, JsonObject? patch, long? expectedConfigRev, CancellationToken cancellationToken)
    {
        if (_card is not { } card)
            return RoutingWriteOutcome.Fail("Нет активного запроса подтверждения.");
        if (IsExpired())
            return RoutingWriteOutcome.Fail(await ExpireAsync(cancellationToken).ConfigureAwait(false));
        if (!card.AllowedActions.Contains(action))
            return RoutingWriteOutcome.Fail($"Действие «{action}» не разрешено для этого запроса.");

        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["action"] = action,
        };
        if (card.Token is not null) parameters["token"] = card.Token;
        if (action == "change_profile")
        {
            if (patch is null || patch.Count == 0)
                return RoutingWriteOutcome.Fail("change_profile требует patch (routing-поля профиля).");
            parameters["patch"] = patch;
            parameters["expected_config_rev"] = expectedConfigRev ?? 0;
        }

        try
        {
            var result = await _gateway.InvokeAsync("routing.respond", parameters, cancellationToken).ConfigureAwait(false);
            var status = JsonNodeHelpers.GetString(result?["status"]) ?? action;
            _card = null;
            CardChanged?.Invoke(null);
            return new RoutingWriteOutcome(true, $"Подтверждение отправлено ({ActionRequiredCard.ActionLabel(action)}): {status}.");
        }
        catch (CoreCallException ex)
        {
            return RoutingWriteOutcome.Fail("Ядро отклонило подтверждение: " + ex.Error.Message);
        }
    }

    public static string ReasonText(string? reason) => reason switch
    {
        "quality_degraded" => "деградация прямого пути (качество упало)",
        "quality_rank" => "найден лучший узел/путь, но автоматическое переключение ограничено",
        null => "нет данных",
        _ => reason,
    };

    public static string? BlockedByText(string? blockedBy) => blockedBy switch
    {
        "switch_node_off" => "автосмена узла выключена (switch_node=false)",
        "ask_before_switch" => "нужно подтверждение перед сменой (ask_before_switch=true)",
        "select_path_off" => "выбор пути выключен (select_path=false / manual)",
        "select_node_off" => "выбор узла выключен (select_node=false)",
        "fallback_off" => "резерв выключен (fallback=false)",
        "multi_node_off" => "многоузловой режим выключен (multi_node=false)",
        "switch_budget_exhausted" => "исчерпан бюджет автоматических переключений",
        "shared_network" => "общая сеть (несколько назначений делят один путь)",
        null => null,
        _ => blockedBy,
    };
}