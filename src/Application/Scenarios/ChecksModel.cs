using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Строка отчёта health.get (id, состояние ok/bad/warn, деталь; пакет 6: путь и время проверки).</summary>
public sealed record HealthItemView(string Id, string Status, string Detail)
{
    /// <summary>Путь пробы (контракт ядра: items[].path) или null (старый формат).</summary>
    public string? Path { get; init; }

    /// <summary>Время проверки (items[].at_ms, unix ms); null — API не дало время.</summary>
    public long? AtMs { get; init; }

    /// <summary>Пункт как запись диагностики (для HealthDiagnostics.Describe).</summary>
    public HealthReportEntry ToEntry() => new(Id, Path, Status, Detail, AtMs, null);

    public string Display => $"{Id}: {Status}{(Detail.Length > 0 ? " — " + Detail : string.Empty)}";
}

/// <summary>Итог прогона заданий (checks.run / health.run): job_id, состояние, результат.</summary>
public sealed record JobRunResult(bool Success, string JobId, string State, string Summary, string? Error)
{
    public static JobRunResult Failure(string error) => new(false, string.Empty, string.Empty, string.Empty, error);
}

/// <summary>Поля reachability.status (только то, что реально вернуло ядро).</summary>
public sealed record ReachabilityStatusView(
    string? Mode,
    string? EffectiveMode,
    long? Generation,
    long? CacheSize,
    long? ActiveTcp,
    long? ActiveUdp,
    long? QueueDepth,
    long? Dropped,
    long? ProbeCountsRun,
    long? LastFlush,
    IReadOnlyList<string> DegradedReasons,
    IReadOnlyList<string> Capabilities,
    string? AutomationPreset,
    long? BudgetBytes,
    string? Error)
{
    public static ReachabilityStatusView Empty { get; } =
        new(null, null, null, null, null, null, null, null, null, null, [], [], null, null, null);

    public string Display
    {
        get
        {
            if (Error is not null)
                return Error;
            var parts = new List<string>
            {
                "mode: " + (Mode ?? "нет данных"),
                "effective_mode: " + (EffectiveMode ?? "нет данных"),
                "generation: " + (Generation?.ToString() ?? "нет данных"),
                "cache_size: " + (CacheSize?.ToString() ?? "нет данных"),
                "active_tcp: " + (ActiveTcp?.ToString() ?? "нет данных"),
                "active_udp: " + (ActiveUdp?.ToString() ?? "нет данных"),
                "queue_depth: " + (QueueDepth?.ToString() ?? "нет данных"),
                "dropped: " + (Dropped?.ToString() ?? "нет данных"),
                "probe_counts.run: " + (ProbeCountsRun?.ToString() ?? "нет данных"),
                "last_flush: " + (LastFlush?.ToString() ?? "нет данных"),
                "automation_preset: " + (AutomationPreset ?? "нет данных"),
                "budget_bytes: " + (BudgetBytes?.ToString() ?? "нет данных"),
            };
            if (DegradedReasons.Count > 0)
                parts.Add("degraded: " + string.Join(", ", DegradedReasons));
            if (Capabilities.Count > 0)
                parts.Add("capabilities: " + string.Join(", ", Capabilities));
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>Поля reachability.explain (только реально вернувшиеся поля; отсутствующие — «Нет данных»).</summary>
public sealed record ReachabilityExplainView(
    string? Route,
    string? Reason,
    string? Confidence,
    long? AgeMs,
    long? TtlMs,
    bool? Preferred,
    long? LastConfirmed,
    string? State,
    string? DecisionSource,
    string? AutomationPreset,
    string? CachedState,
    long? CachedLastGoodMs,
    string? Family,
    string? Scope,
    string? Error)
{
    public static ReachabilityExplainView Empty { get; } =
        new(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);

    private static string OrNone(string? value) => string.IsNullOrEmpty(value) ? "Нет данных" : value;

    public string Display
    {
        get
        {
            if (Error is not null)
                return Error;
            var parts = new List<string>
            {
                "путь: " + OrNone(Route),
                "причина: " + OrNone(Reason),
                "confidence: " + OrNone(Confidence),
                "age_ms: " + (AgeMs?.ToString() ?? "Нет данных"),
                "ttl_ms: " + (TtlMs?.ToString() ?? "Нет данных"),
                "preferred: " + (Preferred?.ToString() ?? "Нет данных"),
                "last_confirmed: " + (LastConfirmed?.ToString() ?? "Нет данных"),
                "state: " + OrNone(State),
                "decision_source: " + OrNone(DecisionSource),
                "automation_preset: " + OrNone(AutomationPreset),
                "cached_state: " + OrNone(CachedState),
                "cached_last_good_ms: " + (CachedLastGoodMs?.ToString() ?? "Нет данных"),
                "family: " + OrNone(Family),
                "scope: " + OrNone(Scope),
            };
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Сценарий экрана «Проверки»: checks.run + задания очереди (jobs.get/list/cancel),
/// health.get/health.run, reachability.status/explain/reset. Просмотр экрана не
/// запускает health.run в цикле — только явная кнопка. Все вызовы — через ICoreGateway.
/// </summary>
public sealed class ChecksModel
{
    private static readonly Regex DomainRegex = new(
        @"^(?=.{1,253}$)([a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(\.[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)+$|^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$",
        RegexOptions.Compiled);

    private readonly ICoreGateway _gateway;
    private readonly CallJournal _journal;

    public ChecksModel(ICoreGateway gateway, CallJournal journal)
    {
        _gateway = gateway;
        _journal = journal;
    }

    /// <summary>Текущее задание очереди (checks.run/health.run) — для отмены jobs.cancel.</summary>
    public string? CurrentJobId { get; private set; }

    /// <summary>Флаг свежести последнего отчёта health.get (верхний fresh ядра; null — не дан).</summary>
    public bool? LastReportFresh { get; private set; }

    /// <summary>Время составления последнего отчёта health.get (report.at_ms; null — не дано).</summary>
    public long? LastReportAtMs { get; private set; }

    /// <summary>Валидация цели checks.run: http/https URL (ядро требует targets; пустой список не принимается).</summary>
    public static bool IsValidCheckTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || !Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri))
            return false;
        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(uri.Host);
    }

    /// <summary>Валидация host для reachability.explain: домен или IP (Windows: host — домен или IP).</summary>
    public static bool IsValidHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        host = host.Trim();
        if (IPAddress.TryParse(host, out _))
            return true;
        return DomainRegex.IsMatch(host);
    }

    public static bool IsValidPort(string portText) =>
        int.TryParse(portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535;

    /// <summary>checks.run: очередь заданий; ошибки BUSY/OPERATION_CONFLICT — текстом.</summary>
    public async Task<JobRunResult> RunChecksAsync(IReadOnlyList<string> targets, CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
            return JobRunResult.Failure(
                "Ядро требует список targets (http/https URL): пустой список не принимается. " +
                "Укажите хотя бы одну цель — ядро не описывает «проверки по умолчанию».");
        var invalid = targets.Where(t => !IsValidCheckTarget(t)).ToList();
        if (invalid.Count > 0)
            return JobRunResult.Failure(
                "Цели checks.run — http/https URL (docs/api.md): не прошли проверку: " + string.Join(", ", invalid.Take(3)));

        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["targets"] = new JsonArray([.. targets.Select(t => (JsonNode)t.Trim())]),
        };
        try
        {
            var result = await InvokeAsync("checks.run", parameters, cancellationToken).ConfigureAwait(false);
            var jobId = JsonNodeHelpers.GetString(result?["job_id"]) ?? string.Empty;
            CurrentJobId = jobId;
            var state = JsonNodeHelpers.GetString(result?["state"]) ?? "queued";
            return await WaitForJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return JobRunResult.Failure(Describe(ex));
        }
    }

    /// <summary>health.run(items?): активный прогон; затем health.get для отображения отчёта.</summary>
    public async Task<JobRunResult> RunHealthAsync(IReadOnlyList<string>? items, CancellationToken cancellationToken)
    {
        var parameters = new JsonObject { ["operation_id"] = OperationIds.New() };
        if (items is { Count: > 0 })
            parameters["items"] = new JsonArray([.. items.Select(i => (JsonNode)i)]);
        try
        {
            var result = await InvokeAsync("health.run", parameters, cancellationToken).ConfigureAwait(false);
            var jobId = JsonNodeHelpers.GetString(result?["job_id"]) ?? string.Empty;
            CurrentJobId = jobId;
            return await WaitForJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return JobRunResult.Failure(Describe(ex));
        }
    }

    /// <summary>Отмена задания очереди (jobs.cancel).</summary>
    public async Task<string> CancelJobAsync(string jobId, CancellationToken cancellationToken)
    {
        try
        {
            await InvokeAsync("jobs.cancel", new JsonObject { ["job_id"] = jobId }, cancellationToken).ConfigureAwait(false);
            return $"Задание {jobId}: отменено (jobs.cancel).";
        }
        catch (CoreCallException ex)
        {
            return Describe(ex);
        }
    }

    /// <summary>health.get: отчёт без мутаций (items — список проверок с состоянием).</summary>
    public async Task<IReadOnlyList<HealthItemView>> GetHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync("health.get", null, cancellationToken).ConfigureAwait(false);
            var report = HealthDiagnostics.Parse(result);
            LastReportFresh = report.Fresh;
            LastReportAtMs = report.ReportAtMs;
            return ParseHealthReport(result);
        }
        catch (CoreCallException ex)
        {
            LastReportFresh = null;
            LastReportAtMs = null;
            return [new HealthItemView("—", "ошибка", Describe(ex))];
        }
    }

    internal static IReadOnlyList<HealthItemView> ParseHealthReport(JsonNode? result)
    {
        // Пакет 6: фактический формат ядра — report.items[] {id, state, detail, at_ms};
        // старый формат (report.<имя> = {status, detail}) разбором сохранён.
        var report = HealthDiagnostics.Parse(result);
        return [.. report.Items.Select(e => new HealthItemView(e.Id, e.State, e.Detail)
        {
            Path = e.Path,
            AtMs = e.AtMs,
        })];
    }

    /// <summary>reachability.status: состояние reachability без мутаций.</summary>
    public async Task<ReachabilityStatusView> GetReachabilityStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync("reachability.status", null, cancellationToken).ConfigureAwait(false);
            return ParseReachabilityStatus(result);
        }
        catch (CoreCallException ex)
        {
            return ReachabilityStatusView.Empty with { Error = Describe(ex) };
        }
    }

    internal static ReachabilityStatusView ParseReachabilityStatus(JsonNode? result)
    {
        if (result is null)
            return ReachabilityStatusView.Empty with { Error = "Нет данных." };
        var degraded = new List<string>();
        if (result["degraded_reasons"] is JsonArray reasons)
            degraded.AddRange(reasons.OfType<JsonValue>()
                .Select(v => v.TryGetValue(out string? s) ? s : string.Empty)
                .Where(s => s.Length > 0));
        var capabilities = new List<string>();
        if (result["capabilities"] is JsonArray caps)
            capabilities.AddRange(caps.OfType<JsonValue>()
                .Select(v => v.TryGetValue(out string? s) ? s : string.Empty)
                .Where(s => s.Length > 0));
        return new ReachabilityStatusView(
            JsonNodeHelpers.GetString(result["mode"]),
            JsonNodeHelpers.GetString(result["effective_mode"]),
            TryInt64(result["generation"]),
            TryInt64(result["cache_size"]),
            TryInt64(result["active_tcp"]),
            TryInt64(result["active_udp"]),
            TryInt64(result["queue_depth"]),
            TryInt64(result["dropped"]),
            TryInt64(result["probe_counts"]?["run"]),
            TryInt64(result["last_flush"]),
            degraded,
            capabilities,
            JsonNodeHelpers.GetString(result["automation"]?["preset"]),
            TryInt64(result["automation"]?["budget_bytes"]),
            null);
    }

    /// <summary>reachability.explain: объяснение решения по цели (host, port, transport, process?, game_port?).</summary>
    public async Task<ReachabilityExplainView> ExplainAsync(
        string host, string portText, string transport, string? process, string? gamePortText, CancellationToken cancellationToken)
    {
        if (!IsValidHost(host))
            return ReachabilityExplainView.Empty with { Error = "Host — домен или IP (Windows: host — домен или IP)." };
        if (!IsValidPort(portText))
            return ReachabilityExplainView.Empty with { Error = "Порт — целое число 1..65535." };
        if (transport is not ("tcp" or "udp"))
            return ReachabilityExplainView.Empty with { Error = "Транспорт — tcp или udp." };

        var parameters = new JsonObject
        {
            ["host"] = host.Trim(),
            ["port"] = int.Parse(portText.Trim(), CultureInfo.InvariantCulture),
            ["transport"] = transport,
        };
        if (!string.IsNullOrWhiteSpace(process))
            parameters["process"] = process.Trim();
        if (!string.IsNullOrWhiteSpace(gamePortText) && IsValidPort(gamePortText))
            parameters["game_port"] = int.Parse(gamePortText.Trim(), CultureInfo.InvariantCulture);
        try
        {
            var result = await InvokeAsync("reachability.explain", parameters, cancellationToken).ConfigureAwait(false);
            return ParseExplain(result);
        }
        catch (CoreCallException ex)
        {
            return ReachabilityExplainView.Empty with { Error = Describe(ex) };
        }
    }

    internal static ReachabilityExplainView ParseExplain(JsonNode? result)
    {
        if (result is null)
            return ReachabilityExplainView.Empty with { Error = "Нет данных." };
        return new ReachabilityExplainView(
            JsonNodeHelpers.GetString(result["route"]),
            JsonNodeHelpers.GetString(result["reason"]),
            JsonNodeHelpers.GetString(result["confidence"]),
            TryInt64(result["age_ms"]),
            TryInt64(result["ttl_ms"]),
            result["preferred"] is JsonValue pv && pv.TryGetValue(out bool preferred) ? preferred : null,
            TryInt64(result["last_confirmed"]),
            JsonNodeHelpers.GetString(result["state"]),
            JsonNodeHelpers.GetString(result["decision_source"]),
            JsonNodeHelpers.GetString(result["automation"]?["preset"]),
            JsonNodeHelpers.GetString(result["cached"]?["state"]),
            TryInt64(result["cached"]?["last_good_ms"]),
            JsonNodeHelpers.GetString(result["family"]),
            JsonNodeHelpers.GetString(result["scope"]),
            null);
    }

    /// <summary>reachability.reset: сброс reachability (scope?, expected_config_rev); затем статус.</summary>
    public async Task<(string Message, ReachabilityStatusView Status)> ResetAsync(
        string? scope, long? expectedConfigRev, CancellationToken cancellationToken)
    {
        var parameters = new JsonObject { ["operation_id"] = OperationIds.New() };
        if (!string.IsNullOrWhiteSpace(scope))
            parameters["scope"] = scope.Trim();
        if (expectedConfigRev is { } rev)
            parameters["expected_config_rev"] = rev;
        try
        {
            var result = await InvokeAsync("reachability.reset", parameters, cancellationToken).ConfigureAwait(false);
            var removed = JsonNodeHelpers.GetString(result?["scope"]) ?? scope ?? "—";
            var status = await GetReachabilityStatusAsync(cancellationToken).ConfigureAwait(false);
            return ($"Reachability сброшен (scope: {removed}); статус перечитан.", status);
        }
        catch (CoreCallException ex)
        {
            return (Describe(ex), await GetReachabilityStatusAsync(cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>Опрос задания до терминального состояния (queued/running → succeeded/failed/cancelled).</summary>
    private async Task<JobRunResult> WaitForJobAsync(string jobId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(jobId))
            return JobRunResult.Failure("Ядро не вернуло job_id.");
        // Окно 60 с: пробы заданий могут занимать время (бюджет пробы ядра).
        for (var attempt = 0; attempt < 120; attempt++)
        {
            try
            {
                var job = await InvokeAsync("jobs.get", new JsonObject { ["job_id"] = jobId }, cancellationToken).ConfigureAwait(false);
                var state = JsonNodeHelpers.GetString(job?["state"]) ?? "unknown";
                switch (state)
                {
                    case "succeeded":
                    {
                        CurrentJobId = null;
                        var summary = SummarizeJobResult(job);
                        return new JobRunResult(true, jobId, state, summary, null);
                    }
                    case "failed":
                    {
                        CurrentJobId = null;
                        var error = JsonNodeHelpers.GetString(job?["error"]) ?? "задание завершилось ошибкой";
                        return new JobRunResult(false, jobId, state, SummarizeJobResult(job), error);
                    }
                    case "cancelled":
                        CurrentJobId = null;
                        return new JobRunResult(false, jobId, state, "Задание отменено.", "Отменено пользователем.");
                    default:
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
            catch (CoreCallException ex)
            {
                return JobRunResult.Failure(Describe(ex));
            }
        }
        return new JobRunResult(false, jobId, "timeout", string.Empty,
            "Задание не завершилось за отведённое время; проверьте jobs.list.");
    }

    internal static string SummarizeJobResult(JsonNode? job)
    {
        if (job?["result"] is not JsonObject result)
            return "Результат: нет данных.";
        var parts = new List<string>();
        if (result["targets"] is JsonArray targets)
        {
            foreach (var target in targets.OfType<JsonObject>())
            {
                var url = JsonNodeHelpers.GetString(target["url"]) ?? "?";
                var ok = target["ok"] is JsonValue ov && ov.TryGetValue(out bool okValue) && okValue;
                var ms = TryInt64(target["elapsed_ms"]);
                parts.Add($"{url}: {(ok ? "успех" : "отказ")}{(ms is { } m ? $" ({m} мс)" : string.Empty)}");
            }
        }
        else
        {
            foreach (var (key, value) in result)
                parts.Add($"{key}: {value?.ToJsonString()}");
        }
        return parts.Count > 0 ? string.Join("; ", parts) : "Результат: нет данных.";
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

    private static long? TryInt64(JsonNode? node) =>
        JsonNodeHelpers.TryGetInt64(node, out var value) ? value : null;

    internal static string Describe(CoreCallException ex)
    {
        var info = ex.Error;
        var suffix = info.ReasonCode is not null ? $" (reason_code: {info.ReasonCode})" : string.Empty;
        return $"{info.Kind}: {info.Message}{suffix}";
    }
}