using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Сводка состояния ядра для экранов (только данные из Application-слоя).</summary>
public sealed record CoreStatusView(
    ReadinessReport? Readiness,
    CaptureComparison? Capture,
    string? SessionState,
    bool? PanicDisabled,
    long? Generation,
    string? Observation,
    IReadOnlyList<VpnNodeView> Nodes,
    string? NodesError,
    string? QualityEmptyReason,
    IReadOnlyList<string> QualityTargets,
    string? AutomationPreset,
    DateTimeOffset FetchedAt,
    string? Error,
    bool? ZapretUserOff = null,
    bool? TgwsManualOff = null)
{
    public static CoreStatusView Empty { get; } =
        new(null, null, null, null, null, null, [], null, null, [], null, DateTimeOffset.MinValue, null);
}

/// <summary>Итог выбора узла: применён / отложен (pending) / ошибка.</summary>
public sealed record SelectNodeResult(bool Success, bool Pending, string Message, ScreenId? SuggestedScreen = null);

/// <summary>
/// Периодическая выборка core.health, settings.get, state.get, connection.nodes, quality.nodes,
/// routing.state и построение представлений. UI вызывает только через этот класс и ICoreGateway.
/// </summary>
public sealed class CoreMonitor
{
    private readonly ICoreGateway _gateway;
    private readonly IClock _clock;
    private int? _catalogRev;
    private int _inFlight;

    public CoreMonitor(ICoreGateway gateway, IClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    public event Action<CoreStatusView>? Updated;

    public CoreStatusView Current { get; private set; } = CoreStatusView.Empty;

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            return;
        try
        {
            if (!_gateway.IsConnected)
            {
                Publish(CoreStatusView.Empty with { FetchedAt = _clock.UtcNow, Error = "Ядро не подключено." });
                return;
            }

            ReadinessReport? readiness = null;
            CaptureComparison? capture = null;
            string? sessionState = null;
            bool? panicDisabled = null;
            long? generation = null;
            string? observation = null;
            IReadOnlyList<VpnNodeView> nodes = [];
            string? nodesError = null;
            string? qualityEmptyReason = null;
            IReadOnlyList<string> targets = [];
            string? automationPreset = null;
            bool? zapretUserOff = null;
            bool? tgwsManualOff = null;
            var errors = new List<string>();

            try
            {
                var health = await _gateway.InvokeAsync("core.health", null, cancellationToken).ConfigureAwait(false);
                readiness = ReadinessReport.TryBuild(health);
                var settings = await _gateway.InvokeAsync("settings.get", null, cancellationToken).ConfigureAwait(false);
                var captureMode = JsonNodeHelpers.GetString(settings?["settings"]?["capture_mode"])
                    ?? JsonNodeHelpers.GetString(settings?["capture_mode"]);
                automationPreset = ReadAutomationPreset(settings);
                // Пакет 6: тумблеры «выключен настройкой» — из тех же settings.get (без новых вызовов).
                zapretUserOff = ReadBoolFlag(settings, "zapret_user_off");
                tgwsManualOff = ReadBoolFlag(settings, "tgws_manual_off");

                var targetsResult = await _gateway.InvokeAsync("settings.get",
                    new JsonObject { ["keys"] = new JsonArray("quality_test_targets") }, cancellationToken).ConfigureAwait(false);
                targets = ExtractTargets(targetsResult);

                var snapshot = await _gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                // state.get может не дать состояние сеанса (пустой профиль fresh) —
                // берём его из core.health session.state (тот же источник, что readiness).
                sessionState = snapshot.SessionState
                    ?? JsonNodeHelpers.GetString(health?["session"]?["state"]);
                panicDisabled = snapshot.PanicDisabled;
                var stateData = await ReadStateDataAsync(cancellationToken).ConfigureAwait(false);
                // state.get на свежем профиле может не дать session (data={}) —
                // fallback на core.health session {state, generation, observation, reason?}.
                generation = stateData?["session"]?["generation"] is JsonValue genValue
                    && genValue.TryGetValue(out long gen) ? gen
                    : health?["session"]?["generation"] is JsonValue healthGenValue
                        && healthGenValue.TryGetValue(out long healthGen) ? healthGen
                        : null;
                observation = JsonNodeHelpers.GetString(stateData?["session"]?["observation"])
                    ?? JsonNodeHelpers.GetString(health?["session"]?["observation"]);
                // Пакет 6: режим захвата — settings.capture_mode, запасной источник — state.get
                // (публичный снимок содержит ключи настроек; вызовов не добавляет).
                captureMode ??= JsonNodeHelpers.GetString(stateData?["capture_mode"]);
                capture = CaptureComparison.Build(captureMode, health);

                var nodesResult = await _gateway.InvokeAsync("connection.nodes", null, cancellationToken).ConfigureAwait(false);
                if (nodesResult?["catalog_rev"] is JsonValue revValue && revValue.TryGetValue(out int rev))
                    _catalogRev = rev;
                var quality = await _gateway.InvokeAsync("quality.nodes", null, cancellationToken).ConfigureAwait(false);
                var routing = await _gateway.InvokeAsync("routing.state", null, cancellationToken).ConfigureAwait(false);
                nodes = VpnNodesModel.Build(nodesResult, quality, stateData, routing);
                qualityEmptyReason = VpnNodesModel.QualityEmptyReason(quality, nodesResult);
            }
            catch (CoreCallException ex)
            {
                errors.Add(ex.Error.Message);
            }
            catch (CoreNotConnectedException ex)
            {
                errors.Add(ex.Message);
            }

            Publish(new CoreStatusView(
                readiness, capture, sessionState, panicDisabled, generation, observation,
                nodes, nodesError, qualityEmptyReason, targets, automationPreset, _clock.UtcNow,
                errors.Count > 0 ? string.Join("; ", errors) : null,
                zapretUserOff, tgwsManualOff));
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
    }

    /// <summary>connection.select: выбор узла каталога; при активном сеансе выбор может стать pending.</summary>
    public async Task<SelectNodeResult> SelectNodeAsync(string nodeId, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return new SelectNodeResult(false, false, "Ядро не подключено.", ScreenId.Session);
        if (_catalogRev is not { } catalogRev)
            return new SelectNodeResult(false, false,
                "Каталог узлов ещё не прочитан: дождитесь обновления данных (connection.nodes).", ScreenId.VpnNodes);

        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["node_id"] = nodeId,
            ["expected_config_rev"] = _gateway.CurrentSnapshot.Revision ?? 0,
            ["catalog_rev"] = catalogRev,
        };

        try
        {
            var result = await _gateway.InvokeAsync("connection.select", parameters, cancellationToken).ConfigureAwait(false);
            var deferred = result?["deferred"] is JsonValue dv && dv.TryGetValue(out bool isDeferred) && isDeferred;

            // Не утверждаем, что узел применён: сверяем pending_node/applied_node в state.get.
            var stateData = await ReadStateDataAsync(cancellationToken).ConfigureAwait(false);
            var pendingNode = JsonNodeHelpers.GetString(stateData?["pending_node"]);
            var appliedNode = JsonNodeHelpers.GetString(stateData?["applied_node"]);

            if (pendingNode == nodeId || (deferred && pendingNode is not null))
                return new SelectNodeResult(true, true,
                    $"Узел {nodeId} выбран; применится после перезапуска сеанса (отложенный выбор при активном сеансе).");
            if (appliedNode == nodeId)
                return new SelectNodeResult(true, false, $"Узел {nodeId} применён текущим поколением сеанса.");
            return new SelectNodeResult(true, false,
                $"Узел {nodeId} выбран (active_node). Applied: {appliedNode ?? "нет данных"}.");
        }
        catch (CoreCallException ex)
        {
            var screen = ex.Error.Category == CoreErrorCategory.StaleRevision ? (ScreenId?)ScreenId.Profiles : ScreenId.VpnNodes;
            return new SelectNodeResult(false, false, ex.Error.Message, screen);
        }
    }

    private async Task<JsonObject?> ReadStateDataAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gateway.InvokeAsync("state.get", null, cancellationToken).ConfigureAwait(false);
            return result?["data"] as JsonObject;
        }
        catch (CoreCallException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ExtractTargets(JsonNode? result)
    {
        var targets = result?["settings"]?["quality_test_targets"] as JsonArray
            ?? result?["quality_test_targets"] as JsonArray;
        return targets is null
            ? []
            : [.. targets.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty).Where(s => s.Length > 0)];
    }

    /// <summary>Пресет автоматики из settings.get (те же источники, что AutomationModel.Build).</summary>
    private static string? ReadAutomationPreset(JsonNode? settings)
    {
        var settingsObject = settings?["settings"] as JsonObject;
        var savedAuto = settingsObject?["automation"] as JsonObject;
        var topAuto = settings?["automation"] as JsonObject;
        return JsonNodeHelpers.GetString(savedAuto?["preset"])
            ?? JsonNodeHelpers.GetString(topAuto?["preset"]);
    }

    /// <summary>Булев флаг из settings.get (settings.&lt;ключ&gt; или ключ верхнего уровня).</summary>
    private static bool? ReadBoolFlag(JsonNode? settings, string key)
    {
        var settingsObject = settings?["settings"] as JsonObject;
        return settingsObject?[key] is JsonValue v && v.TryGetValue(out bool value)
            ? value
            : settings?[key] is JsonValue topValue && topValue.TryGetValue(out bool top) ? top : null;
    }

    private void Publish(CoreStatusView view)
    {
        Current = view;
        Updated?.Invoke(view);
    }
}