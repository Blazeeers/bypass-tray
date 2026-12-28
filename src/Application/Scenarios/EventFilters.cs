using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Важность события (этап 5): фильтр по важности — все / важные / ошибки.</summary>
public enum EventSeverity
{
    /// <summary>Информационное событие.</summary>
    Info,

    /// <summary>Предупреждение (требует внимания, не ошибка).</summary>
    Warning,

    /// <summary>Ошибка (отказ операции, сбой).</summary>
    Error,
}

/// <summary>Диапазон времени для фильтра событий.</summary>
public enum EventTimeRange
{
    /// <summary>Последние 5 минут.</summary>
    Last5Minutes,

    /// <summary>Последние 15 минут.</summary>
    Last15Minutes,

    /// <summary>Последний час.</summary>
    LastHour,

    /// <summary>Все события журнала.</summary>
    All,
}

/// <summary>Подписи фильтров (для ComboBox).</summary>
public static class EventFilterLabels
{
    public static string TimeRange(EventTimeRange range) => range switch
    {
        EventTimeRange.Last5Minutes => "5 минут",
        EventTimeRange.Last15Minutes => "15 минут",
        EventTimeRange.LastHour => "час",
        EventTimeRange.All => "все",
        _ => range.ToString(),
    };

    public static string Severity(EventSeverity? severity) => severity switch
    {
        null => "все",
        EventSeverity.Error => "ошибки",
        EventSeverity.Warning => "важные",
        EventSeverity.Info => "информационные",
        _ => severity.GetValueOrDefault().ToString(),
    };

    public static IReadOnlyList<EventTimeRange> TimeRanges { get; } =
        [EventTimeRange.Last5Minutes, EventTimeRange.Last15Minutes, EventTimeRange.LastHour, EventTimeRange.All];

    public static IReadOnlyList<EventSeverity?> Severities { get; } =
        [null, EventSeverity.Error, EventSeverity.Warning, EventSeverity.Info];
}

/// <summary>Строка события журнала: тема, важность, время получения, сообщение.</summary>
public sealed record EventRow(string Topic, EventSeverity Severity, DateTimeOffset ReceivedAt, string Message)
{
    public string TimeText => ReceivedAt.ToLocalTime().ToString("HH:mm:ss");

    /// <summary>Важность по-русски (для списка; цвет сопровождает текст).</summary>
    public string SeverityText => Severity switch
    {
        EventSeverity.Error => "ошибка",
        EventSeverity.Warning => "важно",
        _ => "информация",
    };
}

/// <summary>
/// Классификация важности события по теме (чистая логика): ошибки — отказ операции/сбой,
/// предупреждения — требуют внимания, остальное — информационные.
/// </summary>
public static class EventSeverityClassifier
{
    /// <summary>Темы ошибок: явный отказ, сбой, откат, паника.</summary>
    private static readonly string[] ErrorTopics =
    [
        "routing.action_required", "update.aborted", "update.failed", "panic", "error", "failed",
    ];

    /// <summary>Темы предупреждений: смена решения, деградация, устаревание.</summary>
    private static readonly string[] WarningTopics =
    [
        "node.changed", "path.changed", "degraded", "stale", "resync", "automation",
    ];

    public static EventSeverity FromTopic(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return EventSeverity.Info;
        foreach (var error in ErrorTopics)
            if (topic.Contains(error, StringComparison.OrdinalIgnoreCase))
                return EventSeverity.Error;
        foreach (var warning in WarningTopics)
            if (topic.Contains(warning, StringComparison.OrdinalIgnoreCase))
                return EventSeverity.Warning;
        return EventSeverity.Info;
    }
}

/// <summary>Фильтрация событий журнала по времени и важности (чистая логика для Unit-тестов).</summary>
public static class EventFilterModel
{
    /// <summary>Глубина журнала: сколько событий хранит VM.</summary>
    public const int JournalCapacity = 50;

    /// <summary>
    /// Отфильтровать события: по времени получения (относительно now) и по важности.
    /// severity=null — все важности; range=All — без ограничения времени.
    /// </summary>
    public static IReadOnlyList<EventRow> Filter(
        IReadOnlyList<EventRow> events, EventTimeRange range, EventSeverity? severity, DateTimeOffset now)
    {
        var cutoff = range switch
        {
            EventTimeRange.Last5Minutes => now.AddMinutes(-5),
            EventTimeRange.Last15Minutes => now.AddMinutes(-15),
            EventTimeRange.LastHour => now.AddHours(-1),
            _ => (DateTimeOffset?)null,
        };
        return events.Where(e =>
            (cutoff is null || e.ReceivedAt >= cutoff)
            && (severity is null || e.Severity == severity)).ToList();
    }
}

/// <summary>
/// Честный текст события (пакет 8): automation.action различает «политика
/// применена» (ok=true) и «действие не выполнено» (ok=false); причина
/// escalation — «сервис уведён через VPN, доступность проверяется», а не сбой.
/// Прочие темы сохраняют прежний вид (seq N).
/// </summary>
public static class EventMessageFormatter
{
    public static string Format(CoreEvent evt)
    {
        var seq = $"seq {evt.Seq}";
        if (evt.Topic != "automation.action" || evt.Data is not JsonObject data)
            return seq;
        var action = ActionLabel(JsonNodeHelpers.GetString(data["action"]));
        var target = JsonNodeHelpers.GetString(data["target"]);
        var group = JsonNodeHelpers.GetString(data["group"]);
        var reason = JsonNodeHelpers.GetString(data["reason"]);
        var ok = data["ok"] is JsonValue ov && ov.TryGetValue(out bool okValue) && okValue;
        var what = string.IsNullOrEmpty(target) ? action : $"{action} ({target})";
        if (!string.IsNullOrEmpty(group))
            what += $", группа: {group}";
        var reasonText = string.IsNullOrEmpty(reason) ? string.Empty : "; причина: " + ReasonText(reason);
        return ok
            ? $"Действие выполнено: {what}{reasonText} ({seq})"
            : $"Действие не выполнено: {what}{reasonText} ({seq})";
    }

    private static string? ActionLabel(string? action) => action switch
    {
        "reconfigure_xray" => "перенастройка движка (xray)",
        "enable_overrides" => "включение оверрайдов",
        "remove_overrides" => "снятие оверрайдов",
        "service_start" => "запуск службы",
        "service_stop" => "остановка службы",
        "service_restart" => "перезапуск службы",
        "audit_routes" => "аудит маршрутов",
        "tun_start" => "включение TUN",
        "tun_stop" => "выключение TUN",
        _ => action,
    };

    private static string ReasonText(string reason) => reason switch
    {
        "escalation" => "политика эскалации применена: сервис уведён через VPN, доступность ресурса проверяется",
        "escalation_recover" => "эскалация снята: восстановление подтверждено или смена сети",
        "zapret_off" => "zapret выключен: домены уведены через VPN (политика применена)",
        "user_on" => "пользователь включил zapret: оверрайды сняты",
        "user_off" => "пользователь выключил zapret",
        "zapret_heal" => "автоподъём zapret",
        "tgws_heal" => "автоперезапуск tg-ws-proxy",
        "settings" => "смена настроек",
        "catalog" => "смена каталога",
        "user" => "намерение пользователя",
        "forced" => "принудительный режим",
        "stream_fallback" => "резерв потока",
        "tun" => "TUN",
        "applied" => "применено",
        "restart_failed" => "отказ перезапуска (сбой)",
        "executor_unavailable" => "исполнитель недоступен — не выполнялось",
        "waiting_for_tunnel_health" => "ожидание здоровья туннеля — отложено",
        _ => reason,
    };
}