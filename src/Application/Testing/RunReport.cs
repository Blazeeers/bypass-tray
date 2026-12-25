using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using BypassTray.Application.State;
using BypassTray.Diagnostics.Masking;

namespace BypassTray.Application.Testing;

/// <summary>
/// Разрешённый список полей маркеров «до/после» (ТЗ этап 8): состояние сеанса,
/// revision, event_seq, instance_id, количество узлов/правил/модулей, статусы,
/// коды ошибок, счётчики, времена. Всё остальное в отчёт не попадает.
/// </summary>
public static class SafeMarkers
{
    /// <summary>Маркеры из снимка состояния (только разрешённые поля).</summary>
    public static IReadOnlyDictionary<string, string> FromSnapshot(AppSnapshot snapshot) =>
        new Dictionary<string, string>
        {
            ["session_state"] = snapshot.SessionState ?? "нет данных",
            ["revision"] = snapshot.Revision?.ToString() ?? "нет данных",
            ["event_seq"] = snapshot.EventSeq?.ToString() ?? "нет данных",
            ["instance_id"] = snapshot.InstanceId ?? "нет данных",
            ["capabilities_count"] = snapshot.Capabilities.Count.ToString(),
            ["is_stale"] = snapshot.IsStale ? "да" : "нет",
        };

    /// <summary>Маркеры-счётчики из ответов ядра: узлы, правила, модули, статус, код ошибки.</summary>
    public static IReadOnlyDictionary<string, string> FromJsonCounts(JsonNode? nodes, JsonNode? rules, JsonNode? modules)
    {
        var markers = new Dictionary<string, string>();
        if (nodes is JsonArray nodesArray)
            markers["nodes"] = nodesArray.Count.ToString();
        if (rules is JsonObject rulesObject)
        {
            var count = 0;
            foreach (var profile in rulesObject)
                if (profile.Value is JsonObject profileObj && profileObj["rules"] is JsonArray profileRules)
                    count += profileRules.Count;
            markers["rules"] = count.ToString();
        }
        if (modules is JsonArray modulesArray)
            markers["modules"] = modulesArray.Count.ToString();
        return markers;
    }

    /// <summary>Маркер статуса/кода ошибки из ответа (только разрешённые поля).</summary>
    public static void AddStatus(JsonNode? node, string key, Dictionary<string, string> markers)
    {
        if (node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue(out string? text))
            markers[key] = text;
    }
}

/// <summary>Строка отчёта по одному сценарию.</summary>
public sealed record ScenarioReportEntry(
    string Id,
    string Title,
    TestMode Mode,
    TestRunStatus Status,
    DateTimeOffset? StartedAt,
    TimeSpan? Duration,
    string Expected,
    string Actual,
    string? FailureStage,
    IReadOnlyDictionary<string, string> MarkersBefore,
    IReadOnlyDictionary<string, string> MarkersAfter,
    string Evidence,
    string CleanupResult,
    string? NotVerifiedReason);

/// <summary>Модель отчёта одного прогона.</summary>
public sealed record RunReportModel(
    DateTimeOffset GeneratedAt,
    string ClientVersion,
    string CoreVersion,
    string OsVersion,
    IReadOnlyList<ScenarioReportEntry> Entries);

/// <summary>
/// Отчёт прогона (report.md / report.json). Все строковые значения проходят через
/// один SecretMasker.Document: токены, пароли, tg- и https-ссылки, пути с именем
/// пользователя скрываются, домены/IP получают стабильные псевдонимы в пределах
/// отчёта (согласованы между md и json — один экземпляр маски). Вложенные ошибки
/// (error.data.detail.reason, cause) рекурсивно маскируются через <see cref="Sanitize"/>.
/// </summary>
public static class RunReportWriter
{
    public static string ToJson(RunReportModel model, SecretMasker.Document masker)
    {
        var payload = new
        {
            generated_at = model.GeneratedAt.ToString("O"),
            versions = new
            {
                client = masker.Mask(model.ClientVersion),
                core = masker.Mask(model.CoreVersion),
                os = masker.Mask(model.OsVersion),
            },
            scenarios = model.Entries.Select(e => new
            {
                id = e.Id,
                title = masker.Mask(e.Title),
                mode = ModeLabel(e.Mode),
                status = StatusLabel(e.Status),
                started_at = e.StartedAt?.ToString("O"),
                duration_ms = (long?)(e.Duration?.TotalMilliseconds),
                expected = masker.Mask(e.Expected),
                actual = masker.Mask(e.Actual),
                failure_stage = e.FailureStage,
                markers_before = MaskMap(e.MarkersBefore, masker),
                markers_after = MaskMap(e.MarkersAfter, masker),
                evidence = masker.Mask(e.Evidence),
                cleanup_result = masker.Mask(e.CleanupResult),
                not_verified_reason = e.NotVerifiedReason is null ? null : masker.Mask(e.NotVerifiedReason),
            }).ToList(),
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        });
    }

    public static string ToMarkdown(RunReportModel model, SecretMasker.Document masker)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Отчёт прогона испытаний Bypass Tray (обезличенный)");
        sb.AppendLine();
        sb.AppendLine($"- сформирован: {model.GeneratedAt:O}");
        sb.AppendLine($"- клиент: `{masker.Mask(model.ClientVersion)}`");
        sb.AppendLine($"- ядро: `{masker.Mask(model.CoreVersion)}`");
        sb.AppendLine($"- ОС: `{masker.Mask(model.OsVersion)}`");
        sb.AppendLine();
        sb.AppendLine("| ID | Название | Режим | Статус | Ожидаемое | Фактическое | Этап сбоя | Очистка |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var e in model.Entries)
        {
            sb.AppendLine($"| {e.Id} | {masker.Mask(e.Title)} | {ModeLabel(e.Mode)} | {StatusLabel(e.Status)} "
                + $"| {masker.Mask(e.Expected)} | {masker.Mask(e.Actual)} "
                + $"| {(e.FailureStage is null ? "—" : e.FailureStage.ToString())} | {masker.Mask(e.CleanupResult)} |");
        }
        sb.AppendLine();
        sb.AppendLine("## Маркеры до/после (разрешённый список полей)");
        sb.AppendLine();
        foreach (var e in model.Entries)
        {
            sb.AppendLine($"### {e.Id} — {masker.Mask(e.Title)}");
            sb.AppendLine();
            sb.AppendLine($"- время: {e.StartedAt?.ToString("O") ?? "—"}, длительность: {FormatDuration(e.Duration)}");
            sb.AppendLine($"- источник доказательства: {masker.Mask(e.Evidence)}");
            sb.AppendLine($"- до: {FormatMarkers(e.MarkersBefore, masker)}");
            sb.AppendLine($"- после: {FormatMarkers(e.MarkersAfter, masker)}");
            if (e.NotVerifiedReason is not null)
                sb.AppendLine($"- не проверено: {masker.Mask(e.NotVerifiedReason)}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// Рекурсивное маскирование вложенных ошибок (error.data.detail.reason, cause и т.п.):
    /// все строковые значения узла проходят через маски. Возвращает новый узел.
    /// </summary>
    public static JsonNode? Sanitize(JsonNode? node, SecretMasker.Document masker)
    {
        switch (node)
        {
            case JsonObject obj:
                var result = new JsonObject();
                foreach (var kv in obj)
                    result[kv.Key] = Sanitize(kv.Value, masker);
                return result;
            case JsonArray arr:
                var array = new JsonArray();
                foreach (var item in arr)
                    array.Add(Sanitize(item, masker));
                return array;
            case JsonValue value when value.TryGetValue(out string? text):
                return JsonValue.Create(masker.Mask(text));
            default:
                return node?.DeepClone();
        }
    }

    public static string ModeLabel(TestMode mode) => mode switch
    {
        TestMode.AutoNoNetwork => "авто без сети",
        TestMode.IntegrationDaemon => "интеграционный с демоном",
        TestMode.ControlledBench => "контролируемый стенд",
        TestMode.Manual => "ручной",
        _ => mode.ToString(),
    };

    public static string StatusLabel(TestRunStatus status) => status switch
    {
        TestRunStatus.Passed => "пройден",
        TestRunStatus.Failed => "провален",
        TestRunStatus.Skipped => "пропущен",
        TestRunStatus.NotVerified => "Не проверено",
        _ => status.ToString(),
    };

    private static Dictionary<string, string> MaskMap(
        IReadOnlyDictionary<string, string> markers, SecretMasker.Document masker) =>
        markers.ToDictionary(kv => kv.Key, kv => masker.Mask(kv.Value));

    private static string FormatMarkers(IReadOnlyDictionary<string, string> markers, SecretMasker.Document masker) =>
        markers.Count == 0 ? "—" : string.Join(", ", markers.Select(kv => $"{kv.Key}: {masker.Mask(kv.Value)}"));

    private static string FormatDuration(TimeSpan? duration) =>
        duration is null ? "—" : $"{duration.Value.TotalSeconds:0.0} с";
}