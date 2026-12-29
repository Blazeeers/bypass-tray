using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Узел каталога с показателями качества для экрана «Узлы VPN».</summary>
public sealed record VpnNodeView(
    string Id,
    string Name,
    string EngineText,
    string AvailabilityText,
    string SpeedText,
    string CoverageText,
    string LastSeenText,
    string SourceText,
    string? ErrorText,
    bool IsActive,
    bool IsApplied,
    bool IsPending,
    string Note)
{
    /// <summary>Пояснение для выбранного узла: применён / отложен / не выбран.</summary>
    public string SelectionNote => Note;
}

/// <summary>Сборка списка узлов: connection.nodes + quality.nodes + state.get + routing.state.</summary>
public static class VpnNodesModel
{
    /// <summary>
    /// Пакет C2 (п.6): ядро метаданные узла не всегда отдаёт — вместо «Нет данных» (звучит как сбой)
    /// показываем «—» и поясняем, что это отсутствие данных ядра, а не ошибка клиента.
    /// </summary>
    public const string NoData = "—";

    /// <summary>Короткая подсказка: почему в колонках «—».</summary>
    public const string MetadataHint = "ядро не отдаёт метаданные узла (движок/доступность/скорость)";

    public static IReadOnlyList<VpnNodeView> Build(
        JsonNode? nodesResult,
        JsonNode? qualityResult,
        JsonNode? stateData,
        JsonNode? routingResult)
    {
        var catalogNodes = (nodesResult?["nodes"] as JsonArray)?
            .OfType<JsonObject>().ToList() ?? [];

        var quality = (qualityResult?["nodes"] as JsonArray)?
            .OfType<JsonObject>()
            .ToDictionary(q => JsonNodeHelpers.GetString(q["node"]) ?? string.Empty)
            ?? new();

        var activeNode = JsonNodeHelpers.GetString(stateData?["active_node"]);
        var appliedNode = JsonNodeHelpers.GetString(stateData?["applied_node"]);
        var pendingNode = JsonNodeHelpers.GetString(stateData?["pending_node"]);

        var pool = (routingResult?["pool"]?["nodes"] as JsonArray)?
            .OfType<JsonObject>()
            .ToDictionary(p => JsonNodeHelpers.GetString(p["id"]) ?? string.Empty)
            ?? new();

        var views = new List<VpnNodeView>();
        foreach (var node in catalogNodes)
        {
            var id = JsonNodeHelpers.GetString(node["id"]) ?? "?";
            var name = JsonNodeHelpers.GetString(node["name"]) ?? id;
            var engine = JsonNodeHelpers.GetString(node["engine"]);
            var nodeError = JsonNodeHelpers.GetString(node["error"]);

            quality.TryGetValue(id, out var qualityNode);
            pool.TryGetValue(id, out var poolNode);

            views.Add(new VpnNodeView(
                id,
                name,
                engine is null ? NoData : engine,
                FormatAvailability(poolNode),
                FormatSpeed(qualityNode),
                FormatCoverage(qualityNode),
                FormatLastSeen(qualityNode),
                qualityNode is null ? NoData : SourceText(JsonNodeHelpers.GetString(qualityNode["source"])),
                nodeError,
                IsActive: activeNode == id,
                IsApplied: appliedNode == id,
                IsPending: pendingNode == id,
                Note: pendingNode == id
                    ? "Применится после перезапуска сеанса (отложенный выбор при активном сеансе)."
                    : appliedNode == id
                        ? "Применён текущим поколением сеанса."
                        : activeNode == id
                            ? "Выбран клиентом."
                            : string.Empty));
        }

        return views;
    }

    /// <summary>Узел без метаданных от ядра (движок/доступность/скорость — «—»): показывать подсказку.</summary>
    public static bool HasMissingMetadata(VpnNodeView view) =>
        view.EngineText == NoData || view.AvailabilityText == NoData || view.SpeedText == NoData;

    /// <summary>Почемуquality.nodes пуст: причина для «Нет данных».</summary>
    public static string QualityEmptyReason(JsonNode? qualityResult, JsonNode? nodesResult) =>
        (qualityResult?["nodes"] as JsonArray)?.Count > 0
            ? string.Empty
            : "Пассивные наблюдения ещё не собраны: quality.nodes пуст (нет активного потока через узлы). "
                + "Показатели появятся после запуска сеанса и прохождения трафика.";

    public static string FormatAvailability(JsonObject? poolNode)
    {
        var status = JsonNodeHelpers.GetString(poolNode?["status"]);
        return status switch
        {
            "ready" => "готов",
            "degraded" => "деградация",
            "cold" => "холодный",
            "starting" => "запускается",
            "draining" => "дренируется",
            "failed" => "отказ",
            _ => NoData,
        };
    }

    public static string FormatSpeed(JsonObject? qualityNode)
    {
        var rx = TryInt64(qualityNode?["rx_bps"]);
        var tx = TryInt64(qualityNode?["tx_bps"]);
        if (rx is null && tx is null)
            return NoData;
        return $"↓ {FormatRate(rx)} ↑ {FormatRate(tx)}";
    }

    public static string FormatCoverage(JsonObject? qualityNode)
    {
        var coverage = qualityNode?["coverage"];
        if (coverage is null || !TryGetDouble(coverage, out var value))
            return NoData;
        return $"покрытие {value * 100:0}%";
    }

    public static string FormatLastSeen(JsonObject? qualityNode)
    {
        var lastSeen = qualityNode?["last_seen_ms"];
        if (lastSeen is null || !TryGetInt64(lastSeen, out var ms) || ms <= 0)
            return NoData;
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss");
        }
        catch (ArgumentOutOfRangeException)
        {
            return NoData;
        }
    }

    public static string SourceText(string? source) => source switch
    {
        "passive" => "пассивное наблюдение",
        "active" => "активный тест",
        null => NoData,
        _ => source,
    };

    private static string FormatRate(long? bps) => bps switch
    {
        null => NoData,
        < 1024 => $"{bps} Б/с",
        < 1024 * 1024 => $"{bps / 1024.0:0.#} КБ/с",
        _ => $"{bps / (1024.0 * 1024.0):0.#} МБ/с",
    };

    private static long? TryInt64(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue(out long l))
                return l;
            if (v.TryGetValue(out int i))
                return i;
            if (v.TryGetValue(out double d))
                return (long)d;
        }
        return null;
    }

    private static bool TryGetInt64(JsonNode? node, out long value)
    {
        if (node is JsonValue v && v.TryGetValue(out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryGetDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue v && v.TryGetValue(out value))
            return true;
        value = 0;
        return false;
    }
}

/// <summary>Итог сценария теста скорости.</summary>
public enum QualityTestOutcome
{
    NotConfigured,
    Running,
    Completed,
    Failed,
    Cancelled,
    Timeout,
    Error,
}

public sealed record QualityTestResult(
    QualityTestOutcome Outcome,
    string Message,
    string? State = null,
    string? Target = null)
{
    public static QualityTestResult NotConfigured(string message) => new(QualityTestOutcome.NotConfigured, message);
}

/// <summary>
/// Сценарий quality.test: предупреждение о расходе трафика до запуска (оценка байт по режиму),
/// опрос status до терминального состояния (idle|running|done|failed|cancelled), отмена, история.
/// Цель не настроена (quality_test_targets пуст) — тест не запускается.
/// </summary>
public sealed class QualityTestController
{
    private static readonly string[] TerminalStates = ["idle", "done", "failed", "cancelled"];
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly ICoreGateway _gateway;
    private readonly IClock _clock;
    private string? _activeOperationId;
    private int _inFlight;

    public QualityTestController(ICoreGateway gateway, IClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    public bool IsTestInFlight => Volatile.Read(ref _inFlight) != 0;

    /// <summary>Оценка расхода трафика до запуска (подтверждение пользователя).</summary>
    public static string EstimateText(string mode, long? bytes)
    {
        var limit = mode switch
        {
            "small" => "≈64 КиБ по умолчанию (жёсткий предел 256 КиБ, тайм-аут 5 с)",
            "extended" => "до 2 МиБ (тайм-аут 12 с)",
            "full" => bytes is { } b
                ? $"вручную: {FormatBytes(b)} (жёсткий предел 20 МиБ, тайм-аут 60 с)"
                : "только вручную: mode=\"full\" с явным bytes ≤ 20 МиБ (тайм-аут 60 с)",
            _ => "режим не поддерживается",
        };
        return $"Тест скорости: {limit}. Перед стартом резервируется 2×лимит в бюджете (обе стороны A/B); "
            + "списывается bytes_read×2 после завершения.";
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} КиБ",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} МиБ",
    };

    /// <summary>Проверка настроенных целей (quality_test_targets); пустой список — тест не запускать.</summary>
    public async Task<IReadOnlyList<string>> GetTargetsAsync(CancellationToken cancellationToken)
    {
        var result = await _gateway.InvokeAsync("settings.get",
            new JsonObject { ["keys"] = new JsonArray("quality_test_targets") }, cancellationToken).ConfigureAwait(false);
        var targets = result?["settings"]?["quality_test_targets"] as JsonArray
            ?? result?["quality_test_targets"] as JsonArray;
        return targets is null
            ? []
            : [.. targets.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty).Where(s => s.Length > 0)];
    }

    public async Task<QualityTestResult> StartAsync(
        string? target, string mode, long? bytes, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return new QualityTestResult(QualityTestOutcome.Error, "Ядро не подключено.");
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            return new QualityTestResult(QualityTestOutcome.Error, "Операция уже выполняется.");

        try
        {
            var targets = await GetTargetsAsync(cancellationToken).ConfigureAwait(false);
            if (targets.Count == 0)
                return QualityTestResult.NotConfigured(
                    "Цель теста не настроена: укажите quality_test_targets в настройках ядра "
                    + "(до 8 HTTPS URL с известным объектом). Тест не запущен.");

            var operationId = OperationIds.New();
            _activeOperationId = operationId;
            var parameters = new JsonObject
            {
                ["operation_id"] = operationId,
                ["action"] = "start",
                ["mode"] = mode,
            };
            if (target is not null) parameters["target"] = target;
            if (bytes is { } b) parameters["bytes"] = b;

            var result = await _gateway.InvokeAsync("quality.test", parameters, cancellationToken).ConfigureAwait(false);
            var state = JsonNodeHelpers.GetString(result?["state"]);
            return state == "running"
                ? new QualityTestResult(QualityTestOutcome.Running, "Тест запущен; идёт опрос статуса.", state, target)
                : Describe(state ?? "нет данных", result);
        }
        catch (CoreCallException ex)
        {
            return new QualityTestResult(QualityTestOutcome.Error, ex.Error.Message);
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
    }

    /// <summary>Опрос status до терминального состояния (idle|running|done|failed|cancelled).</summary>
    public async Task<QualityTestResult> WaitForTerminalAsync(CancellationToken cancellationToken)
    {
        if (_activeOperationId is null)
            return new QualityTestResult(QualityTestOutcome.Error, "Тест не запущен.");

        var timeout = TimeSpan.FromSeconds(70);
        var deadline = _clock.UtcNow + timeout;
        string? last = null;
        JsonNode? lastRaw = null;

        while (true)
        {
            var (state, raw, error) = await StatusCoreAsync(cancellationToken).ConfigureAwait(false);
            if (error is not null)
                return new QualityTestResult(QualityTestOutcome.Error, error, state);
            last = state;
            lastRaw = raw;
            if (state is not null && TerminalStates.Contains(state))
                return Describe(state, raw);

            if (_clock.UtcNow >= deadline)
                return new QualityTestResult(QualityTestOutcome.Timeout,
                    $"Тест не завершился за отведённое время (последнее состояние: {last ?? "нет данных"}).", last);

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<QualityTestResult> StatusAsync(CancellationToken cancellationToken)
    {
        var (state, _, error) = await StatusCoreAsync(cancellationToken).ConfigureAwait(false);
        return error is not null
            ? new QualityTestResult(QualityTestOutcome.Error, error, state)
            : new QualityTestResult(QualityTestOutcome.Running, string.Empty, state);
    }

    private async Task<(string? State, JsonNode? Raw, string? Error)> StatusCoreAsync(CancellationToken cancellationToken)
    {
        if (_activeOperationId is null)
            return (null, null, "Тест не запущен.");
        try
        {
            var result = await _gateway.InvokeAsync("quality.test",
                new JsonObject { ["operation_id"] = _activeOperationId, ["action"] = "status" },
                cancellationToken).ConfigureAwait(false);
            return (JsonNodeHelpers.GetString(result?["state"]), result, null);
        }
        catch (CoreCallException ex)
        {
            return (null, null, ex.Error.Message);
        }
    }

    public async Task<QualityTestResult> CancelAsync(CancellationToken cancellationToken)
    {
        if (_activeOperationId is null)
            return new QualityTestResult(QualityTestOutcome.Error, "Тест не запущен.");
        try
        {
            var result = await _gateway.InvokeAsync("quality.test",
                new JsonObject { ["operation_id"] = _activeOperationId, ["action"] = "cancel" },
                cancellationToken).ConfigureAwait(false);
            var state = JsonNodeHelpers.GetString(result?["state"]);
            _activeOperationId = null;
            return state == "cancelled"
                ? new QualityTestResult(QualityTestOutcome.Cancelled, "Тест отменён.", state)
                : Describe(state ?? "нет данных", result);
        }
        catch (CoreCallException ex)
        {
            return new QualityTestResult(QualityTestOutcome.Error, ex.Error.Message);
        }
    }

    /// <summary>История: samples, newest first.</summary>
    public async Task<JsonNode?> HistoryAsync(string? node, int? limit, CancellationToken cancellationToken)
    {
        var parameters = new JsonObject();
        if (node is not null) parameters["node"] = node;
        if (limit is { } l) parameters["limit"] = l;
        return await _gateway.InvokeAsync("quality.history", parameters, cancellationToken).ConfigureAwait(false);
    }

    private static QualityTestResult Describe(string state, JsonNode? result)
    {
        var details = new List<string> { $"состояние: {state}" };
        var steady = result?["steady_bps"];
        if (steady is JsonValue sv && sv.TryGetValue(out double bps) && bps > 0)
            details.Add($"steady: {bps / 1024.0:0.#} КБ/с");
        var ttfb = result?["ttfb_ms"];
        if (ttfb is JsonValue tv && tv.TryGetValue(out long ms) && ms > 0)
            details.Add($"ttfb: {ms} мс");
        var charged = result?["bytes_charged"];
        if (charged is JsonValue cv && cv.TryGetValue(out long bytes))
            details.Add($"списано в бюджет: {FormatBytes(bytes)}");
        var confidence = JsonNodeHelpers.GetString(result?["confidence"]);
        if (confidence is not null)
            details.Add($"достоверность: {confidence}");
        // Время результата (этап 5): finished_at_ms ядра (unix ms) → локальное время.
        if (result?["finished_at_ms"] is JsonValue fv && fv.TryGetValue(out long finishedMs) && finishedMs > 0)
            details.Add($"время результата: {DateTimeOffset.FromUnixTimeMilliseconds(finishedMs).ToLocalTime():HH:mm:ss}");
        var error = JsonNodeHelpers.GetString(result?["error"]);
        if (error is not null)
            details.Add($"ошибка: {error}");

        return state switch
        {
            "done" => new QualityTestResult(QualityTestOutcome.Completed, string.Join("; ", details), state),
            "failed" => new QualityTestResult(QualityTestOutcome.Failed, string.Join("; ", details), state),
            "cancelled" => new QualityTestResult(QualityTestOutcome.Cancelled, string.Join("; ", details), state),
            "idle" => new QualityTestResult(QualityTestOutcome.Completed, "Тест завершён (idle): " + string.Join("; ", details), state),
            _ => new QualityTestResult(QualityTestOutcome.Running, string.Join("; ", details), state),
        };
    }
}