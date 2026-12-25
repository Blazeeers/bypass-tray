using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Строка diff-списка маршрутов (routes.audit: добавлено/изменено/удалено).</summary>
public sealed record RouteDiffRow(string Domain, string Change, string Detail);

/// <summary>Итог routes.audit: вердикты по доменам и сводка изменений.</summary>
public sealed record RouteAuditResult(
    bool Success,
    IReadOnlyList<RouteDiffRow> Rows,
    string Summary,
    IReadOnlyList<string> Changed,
    bool Applied,
    string? Error)
{
    public static RouteAuditResult Failure(string error) => new(false, [], string.Empty, [], false, error);
}

/// <summary>Итог операции маршрутов (apply/rollback/droute/guard/elevated).</summary>
public sealed record NetworkOperationResult(bool Success, string Message, string? Error)
{
    public static NetworkOperationResult Failure(string error) => new(false, string.Empty, error);
}

/// <summary>
/// Сценарий экрана «Сеть»: networks.list, routes.list/audit/apply/rollback,
/// system.elevated, droute.install/uninstall, guard.arm. Опрос — только по кнопке
/// или при открытии экрана. Ответы networks.list/routes.list показываются как есть:
/// ядро возвращает запомненные решения о сетях и слои маршрутизации (домен → путь),
/// а не таблицу адаптеров/маршрутов ОС.
/// </summary>
public sealed class NetworkModel
{
    private readonly ICoreGateway _gateway;
    private readonly CallJournal _journal;

    public NetworkModel(ICoreGateway gateway, CallJournal journal)
    {
        _gateway = gateway;
        _journal = journal;
    }

    /// <summary>Сводка networks.list + routes.list (только чтение).</summary>
    public async Task<(string NetworksText, string RoutesText)> RefreshAsync(CancellationToken cancellationToken)
    {
        var networksText = "Нет данных.";
        var routesText = "Нет данных.";
        try
        {
            var networks = await InvokeAsync("networks.list", null, cancellationToken).ConfigureAwait(false);
            networksText = FormatNetworks(networks);
        }
        catch (CoreCallException ex)
        {
            networksText = ChecksModel.Describe(ex);
        }
        try
        {
            var routes = await InvokeAsync("routes.list", null, cancellationToken).ConfigureAwait(false);
            routesText = FormatRoutes(routes);
        }
        catch (CoreCallException ex)
        {
            routesText = ChecksModel.Describe(ex);
        }
        return (networksText, routesText);
    }

    internal static string FormatNetworks(JsonNode? result)
    {
        if (result is null)
            return "Нет данных.";
        var parts = new List<string>();
        var current = JsonNodeHelpers.GetString(result["current"]);
        parts.Add("current: " + (current ?? "нет данных"));
        if (result["networks"] is JsonObject networks)
        {
            foreach (var (key, value) in networks)
            {
                if (value is JsonObject remembered)
                {
                    var strategy = JsonNodeHelpers.GetString(remembered["strategy"]) ?? "нет данных";
                    var note = JsonNodeHelpers.GetString(remembered["note"]);
                    parts.Add($"{key}: {strategy}{(note is not null ? " — " + note : string.Empty)}");
                }
                else
                {
                    parts.Add($"{key}: {value?.ToJsonString()}");
                }
            }
        }
        return parts.Count > 1
            ? string.Join("; ", parts)
            : "Нет данных (networks.list пуст).";
    }

    internal static string FormatRoutes(JsonNode? result)
    {
        if (result is null)
            return "Нет данных.";
        var parts = new List<string>();
        var lastAudit = JsonNodeHelpers.TryGetInt64(result["last_audit_ms"], out var lastAuditValue)
            ? lastAuditValue.ToString()
            : "нет данных";
        parts.Add("last_audit_ms: " + lastAudit);
        if (result["overrides"] is JsonArray overrides && overrides.Count > 0)
        {
            foreach (var item in overrides.OfType<JsonObject>())
            {
                var domain = JsonNodeHelpers.GetString(item["domain"]) ?? "?";
                var path = JsonNodeHelpers.GetString(item["path"]) ?? "?";
                var source = JsonNodeHelpers.GetString(item["source"]) ?? "?";
                parts.Add($"{domain} → {path} (source: {source})");
            }
        }
        else
        {
            parts.Add("overrides: нет");
        }
        if (result["effective"] is JsonObject effective && effective.Count > 0)
        {
            var effectiveText = string.Join(", ", effective.Select(kv => $"{kv.Key} → {kv.Value?.ToJsonString()}"));
            parts.Add("effective: " + effectiveText);
        }
        return string.Join("; ", parts);
    }

    /// <summary>routes.audit(dry_run?, full?): предпросмотр изменений (diff-список).</summary>
    public async Task<RouteAuditResult> AuditAsync(bool dryRun, bool full, CancellationToken cancellationToken)
    {
        var parameters = new JsonObject { ["operation_id"] = OperationIds.New() };
        if (dryRun)
            parameters["dry_run"] = true;
        if (full)
            parameters["full"] = true;
        try
        {
            var result = await InvokeAsync("routes.audit", parameters, cancellationToken).ConfigureAwait(false);
            var jobId = JsonNodeHelpers.GetString(result?["job_id"]) ?? string.Empty;
            if (string.IsNullOrEmpty(jobId))
                return RouteAuditResult.Failure("Ядро не вернуло job_id.");
            var job = await WaitForJobAsync(jobId, cancellationToken).ConfigureAwait(false);
            return ParseAudit(job);
        }
        catch (CoreCallException ex)
        {
            return RouteAuditResult.Failure(ChecksModel.Describe(ex));
        }
    }

    internal static RouteAuditResult ParseAudit(JsonNode? job)
    {
        var state = JsonNodeHelpers.GetString(job?["state"]) ?? "unknown";
        if (state != "succeeded")
        {
            var error = JsonNodeHelpers.GetString(job?["error"]) ?? $"задание завершилось состоянием {state}";
            return RouteAuditResult.Failure(error);
        }
        var rows = new List<RouteDiffRow>();
        var changed = new List<string>();
        var applied = job?["result"]?["applied"] is JsonValue av && av.TryGetValue(out bool appliedValue) && appliedValue;
        if (job?["result"]?["verdicts"] is JsonArray verdicts)
        {
            foreach (var verdict in verdicts.OfType<JsonObject>())
            {
                var domain = JsonNodeHelpers.GetString(verdict["domain"]) ?? "?";
                var directOk = verdict["direct_ok"] is JsonValue dov && dov.TryGetValue(out bool directValue) && directValue;
                var proxyOk = verdict["proxy_ok"] is JsonValue pov && pov.TryGetValue(out bool proxyValue) && proxyValue;
                var proxyChecked = verdict["proxy_checked"] is JsonValue pcv && pcv.TryGetValue(out bool proxyCheckedValue) && proxyCheckedValue;
                var detail = JsonNodeHelpers.GetString(verdict["direct_detail"]) ?? string.Empty;
                rows.Add(new RouteDiffRow(domain,
                    directOk ? "direct доступен" : "direct недоступен",
                    $"proxy: {(proxyChecked ? (proxyOk ? "доступен" : "недоступен") : "не проверялся")}{(detail.Length > 0 ? "; " + detail : string.Empty)}"));
            }
        }
        if (job?["result"]?["changed"] is JsonArray changedArray)
            changed.AddRange(changedArray.OfType<JsonValue>()
                .Select(v => v.TryGetValue(out string? s) ? s : string.Empty)
                .Where(s => s.Length > 0));
        var summary = $"verdicts: {rows.Count}; changed: {changed.Count}; applied: {applied}";
        return new RouteAuditResult(true, rows, summary, changed, applied, null);
    }

    /// <summary>routes.apply(expected_config_rev): применение; затем routes.list и audit(dry_run).</summary>
    public async Task<NetworkOperationResult> ApplyAsync(long expectedConfigRev, CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync("routes.apply",
                new JsonObject
                {
                    ["operation_id"] = OperationIds.New(),
                    ["expected_config_rev"] = expectedConfigRev,
                }, cancellationToken).ConfigureAwait(false);
            var restart = result?["restart"] is JsonObject restartObj
                ? JsonNodeHelpers.GetString(restartObj["status"]) ?? "нет данных"
                : "нет данных";
            var routes = await RefreshAsync(cancellationToken).ConfigureAwait(false);
            var audit = await AuditAsync(dryRun: true, full: false, cancellationToken).ConfigureAwait(false);
            return new NetworkOperationResult(true,
                $"Маршруты применены (restart: {restart}); routes.list и audit(dry_run) перечитаны. {routes.RoutesText} {audit.Summary}",
                null);
        }
        catch (CoreCallException ex)
        {
            return NetworkOperationResult.Failure(ChecksModel.Describe(ex));
        }
    }

    /// <summary>routes.rollback(): откат к последнему снимку; затем routes.list.</summary>
    public async Task<NetworkOperationResult> RollbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync("routes.rollback",
                new JsonObject { ["operation_id"] = OperationIds.New() }, cancellationToken).ConfigureAwait(false);
            var rolledBack = result?["rolled_back"] is JsonValue rv && rv.TryGetValue(out bool rvValue) && rvValue;
            var left = result?["snapshots_left"] is JsonValue lv && lv.TryGetValue(out long lvValue)
                ? lvValue.ToString()
                : "нет данных";
            var routes = await RefreshAsync(cancellationToken).ConfigureAwait(false);
            return new NetworkOperationResult(true,
                $"Откат выполнен (rolled_back: {rolledBack}, snapshots_left: {left}); routes.list перечитан. {routes.RoutesText}",
                null);
        }
        catch (CoreCallException ex)
        {
            return NetworkOperationResult.Failure(ChecksModel.Describe(ex));
        }
    }

    /// <summary>
    /// system.elevated(operation, name): elevated-операция (tun_create/tun_remove/service_start/service_stop).
    /// Windows — помощник UAC; PERMISSION_DENIED — «нужны права администратора»;
    /// FEATURE_UNAVAILABLE — «не поддерживается этой сборкой».
    /// </summary>
    public async Task<NetworkOperationResult> ElevatedAsync(string operation, string name, CancellationToken cancellationToken)
    {
        if (operation is not ("tun_create" or "tun_remove" or "service_start" or "service_stop"))
            return NetworkOperationResult.Failure("operation — tun_create/tun_remove/service_start/service_stop (registry.json).");
        try
        {
            var result = await InvokeAsync("system.elevated",
                new JsonObject { ["operation"] = operation, ["name"] = name }, cancellationToken).ConfigureAwait(false);
            var status = JsonNodeHelpers.GetString(result?["status"]) ?? "нет данных";
            return new NetworkOperationResult(true, $"system.elevated {operation} {name}: {status}.", null);
        }
        catch (CoreCallException ex)
        {
            return DescribeNetworkError(ex, operation);
        }
    }

    /// <summary>droute.install: назначение DRoute из обработчика (адаптер DRoute ядра).</summary>
    public Task<NetworkOperationResult> DrouteInstallAsync(CancellationToken cancellationToken) =>
        DrouteAsync("droute.install", cancellationToken);

    /// <summary>droute.uninstall: откат назначения DRoute.</summary>
    public Task<NetworkOperationResult> DrouteUninstallAsync(CancellationToken cancellationToken) =>
        DrouteAsync("droute.uninstall", cancellationToken);

    private async Task<NetworkOperationResult> DrouteAsync(string method, CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync(method,
                new JsonObject { ["operation_id"] = OperationIds.New() }, cancellationToken).ConfigureAwait(false);
            var installed = result?["installed"] is JsonValue iv && iv.TryGetValue(out bool ivValue) && ivValue;
            var reason = JsonNodeHelpers.GetString(result?["reason"]);
            return new NetworkOperationResult(true,
                $"{method}: installed={installed}{(reason is not null ? "; " + reason : string.Empty)}.",
                null);
        }
        catch (CoreCallException ex)
        {
            return DescribeNetworkError(ex, method);
        }
    }

    /// <summary>guard.arm(instance_id, scope?): на Windows ожидается FEATURE_UNAVAILABLE — «только Linux».</summary>
    public async Task<NetworkOperationResult> GuardArmAsync(string instanceId, string? scope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return NetworkOperationResult.Failure("Нужен instance_id (registry.json guard.arm).");
        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["instance_id"] = instanceId.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(scope))
            parameters["scope"] = scope.Trim();
        try
        {
            var result = await InvokeAsync("guard.arm", parameters, cancellationToken).ConfigureAwait(false);
            var armed = result?["armed"] is JsonValue av && av.TryGetValue(out bool avValue) && avValue;
            return new NetworkOperationResult(true, $"guard.arm: armed={armed}.", null);
        }
        catch (CoreCallException ex)
        {
            return DescribeNetworkError(ex, "guard.arm");
        }
    }

    private static NetworkOperationResult DescribeNetworkError(CoreCallException ex, string method) =>
        ex.Error.Category switch
        {
            CoreErrorCategory.FeatureUnavailable => NetworkOperationResult.Failure(
                $"{method}: не поддерживается этой сборкой/платформой ({ChecksModel.Describe(ex)}). " +
                (method == "guard.arm" ? "guard.arm — только Linux." : string.Empty)),
            CoreErrorCategory.PermissionDenied => NetworkOperationResult.Failure(
                $"{method}: нужны права администратора. Запустите помощник от имени администратора " +
                $"или выполните операцию из elevated-контекста ({ChecksModel.Describe(ex)})."),
            CoreErrorCategory.Busy => NetworkOperationResult.Failure($"Ядро занято: {ChecksModel.Describe(ex)}"),
            _ => NetworkOperationResult.Failure(ChecksModel.Describe(ex)),
        };

    private async Task<JsonNode?> WaitForJobAsync(string jobId, CancellationToken cancellationToken)
    {
        // Окно 60 с: routes.audit пробит домены по 8 с (auditProbeTimeout ядра).
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var job = await InvokeAsync("jobs.get", new JsonObject { ["job_id"] = jobId }, cancellationToken).ConfigureAwait(false);
            var state = JsonNodeHelpers.GetString(job?["state"]) ?? "unknown";
            if (state is "succeeded" or "failed" or "cancelled")
                return job;
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        throw new CoreCallException(new CoreErrorInfo(0, "TIMEOUT",
            "Задание не завершилось за отведённое время; проверьте jobs.list.", CoreErrorCategory.Timeout, null, null, null));
    }

    private async Task<JsonNode?> InvokeAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gateway.InvokeAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            _journal.Record(method, true);
            return result;
        }
        catch (CoreCallException ex)
        {
            _journal.Record(method, false, ex.Error.Kind);
            throw;
        }
    }
}