using System.Text.Json.Nodes;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Пункт отчёта health.get. Контракт ядра (bypass-manager-deepseek, internal/daemon/health.go):
/// report.items[] = {id, path, state, detail, ms, at_ms}; state — ok|warn|bad.
/// </summary>
public sealed record HealthReportEntry(
    string Id,
    string? Path,
    string State,
    string Detail,
    long? AtMs,
    long? Ms);

/// <summary>
/// Отчёт health.get: пункты и свежесть отчёта (report.at_ms, report.fresh_until_ms,
/// верхний fresh). Привязки к поколению сеанса в контракте ядра нет — устаревание
/// по сеансу клиент отслеживает сам (generationAtFetch/currentGeneration).
/// </summary>
public sealed record HealthReport(
    IReadOnlyList<HealthReportEntry> Items,
    long? ReportAtMs,
    long? FreshUntilMs,
    bool? Fresh)
{
    public static HealthReport Empty { get; } = new([], null, null, null);
}

/// <summary>
/// Диагностика одного пункта: состояние, причина и время проверки.
/// Четыре понятия разделены: запущен ли компонент (причина «off»), активность сеанса
/// (устаревание по generation), результат пробы (ok/bad/warn), свежесть (at_ms/fresh).
/// </summary>
public sealed record HealthDiagnosis(CheckState State, string Reason, string TimeText);

/// <summary>
/// Разбор ответа health.get и честная диагностика пунктов (пакет 6 ТЗ):
/// отрицательный статус без конкретной причины не показывается; время проверки берётся
/// только из ответа ядра (at_ms) — своё время получения не подставляется.
/// </summary>
public static class HealthDiagnostics
{
    public const string UnknownTime = "время проверки неизвестно";

    /// <summary>
    /// Разбор ответа health.get: фактический формат ядра (report.items[]) и старый
    /// формат (report.&lt;имя&gt; = {status, detail}) — оба поддерживаются.
    /// </summary>
    public static HealthReport Parse(JsonNode? healthGetResult)
    {
        if (healthGetResult?["report"] is not JsonObject report)
            return HealthReport.Empty;

        var items = new List<HealthReportEntry>();
        if (report["items"] is JsonArray array)
        {
            foreach (var node in array.OfType<JsonObject>())
            {
                var id = JsonNodeHelpers.GetString(node["id"]);
                if (id is null)
                    continue;
                items.Add(new HealthReportEntry(
                    id,
                    JsonNodeHelpers.GetString(node["path"]),
                    JsonNodeHelpers.GetString(node["state"])
                        ?? JsonNodeHelpers.GetString(node["status"])
                        ?? "нет данных",
                    JsonNodeHelpers.GetString(node["detail"]) ?? string.Empty,
                    JsonNodeHelpers.TryGetInt64(node["at_ms"], out var at) ? at : null,
                    JsonNodeHelpers.TryGetInt64(node["ms"], out var ms) ? ms : null));
            }
        }
        else
        {
            foreach (var (key, value) in report)
            {
                if (value is not JsonObject entry)
                    continue;
                items.Add(new HealthReportEntry(
                    key,
                    null,
                    JsonNodeHelpers.GetString(entry["status"]) ?? "нет данных",
                    JsonNodeHelpers.GetString(entry["detail"]) ?? string.Empty,
                    null,
                    null));
            }
        }

        return new HealthReport(
            items,
            JsonNodeHelpers.TryGetInt64(report["at_ms"], out var reportAt) ? reportAt : null,
            JsonNodeHelpers.TryGetInt64(report["fresh_until_ms"], out var until) ? until : null,
            healthGetResult["fresh"] is JsonValue freshValue && freshValue.TryGetValue(out bool fresh) ? fresh : null);
    }

    /// <summary>
    /// Диагностика пункта. Причина отрицательного статуса — одна из четырёх:
    /// «проверка не выполнялась», «результат устарел (проверено N назад, сеанс сменился)»,
    /// «компонент отключён настройкой», «подтверждённый сбой (текст)».
    /// </summary>
    /// <param name="generationAtFetch">Поколение сеанса на момент получения отчёта (null — неизвестно).</param>
    /// <param name="currentGeneration">Текущее поколение сеанса (null — неизвестно).</param>
    /// <param name="reportFresh">Флаг свежести отчёта от ядра (null — ядро не дало).</param>
    /// <param name="disabledByConfig">Компонент выключен настройкой (zapret_user_off/tgws_manual_off/модуль disabled).</param>
    /// <param name="observedRunning">Фактически запущен по modules.runtime.status (перекрёстная сверка).</param>
    public static HealthDiagnosis Describe(
        HealthReportEntry entry,
        DateTimeOffset now,
        long? generationAtFetch,
        long? currentGeneration,
        bool? reportFresh = null,
        bool? disabledByConfig = null,
        bool? observedRunning = null)
    {
        var age = AgeText(entry.AtMs, now);
        var detail = entry.Detail.Trim();
        var generationChanged = generationAtFetch.HasValue && currentGeneration.HasValue
            && generationAtFetch.Value != currentGeneration.Value;

        // Свежесть (понятие г): ответ прошлого сеанса и отчёт вне цикла свежести
        // не окрашивают текущее состояние как актуальный ok/bad.
        if (generationChanged)
            return new HealthDiagnosis(CheckState.NotTested,
                $"результат устарел ({age}, сеанс сменился) — текущее состояние не подтверждено", age);
        if (reportFresh == false)
            return new HealthDiagnosis(CheckState.NotTested,
                $"результат устарел ({age}, отчёт вне цикла свежести ядра) — текущее состояние не подтверждено", age);

        var state = entry.State.Trim().ToLowerInvariant();
        switch (state)
        {
            case "ok":
                return new HealthDiagnosis(CheckState.Ok,
                    detail.Length > 0 ? "проба успешна: " + detail : "проба успешна", age);
            case "warn":
                return new HealthDiagnosis(CheckState.NotTested,
                    "проверка не выполнялась" + (detail.Length > 0 ? ": " + detail : string.Empty), age);
            case "bad" when detail.Equals("off", StringComparison.OrdinalIgnoreCase):
                return OffDiagnosis(disabledByConfig, observedRunning, age);
            case "bad":
                return new HealthDiagnosis(CheckState.Error,
                    detail.Length > 0 ? "подтверждённый сбой: " + detail : "подтверждённый сбой (ядро без текста)", age);
            default:
                return new HealthDiagnosis(CheckState.NotTested,
                    "проверка не выполнялась" + (detail.Length > 0 ? ": " + detail : string.Empty), age);
        }
    }

    private static HealthDiagnosis OffDiagnosis(bool? disabledByConfig, bool? observedRunning, string age)
    {
        var reason = disabledByConfig == true
            ? "компонент отключён настройкой (не сбой)"
            : "компонент не запущен (ядро: detail «off»); ядро не различает «отключён настройкой» и «сбой»";
        if (observedRunning == true)
            reason += "; при этом modules.runtime.status: running — расхождение с ядром";
        return new HealthDiagnosis(CheckState.Disabled, reason, age);
    }

    /// <summary>
    /// Время проверки — только из at_ms ядра. Своего времени получения не подставляем:
    /// нет at_ms — «время проверки неизвестно».
    /// </summary>
    public static string AgeText(long? atMs, DateTimeOffset now)
    {
        if (atMs is not { } ms || ms <= 0)
            return UnknownTime;
        try
        {
            var delta = now - DateTimeOffset.FromUnixTimeMilliseconds(ms);
            if (delta < TimeSpan.Zero)
                delta = TimeSpan.Zero;
            return delta.TotalSeconds < 60
                ? $"проверено {(int)delta.TotalSeconds} с назад"
                : delta.TotalMinutes < 60
                    ? $"проверено {(int)delta.TotalMinutes} мин назад"
                    : delta.TotalHours < 48
                        ? $"проверено {(int)delta.TotalHours} ч назад"
                        : $"проверено {(int)delta.TotalDays} дн назад";
        }
        catch (ArgumentOutOfRangeException)
        {
            return UnknownTime;
        }
    }
}