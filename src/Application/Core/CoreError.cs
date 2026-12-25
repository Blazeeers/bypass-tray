using System.Text.Json.Nodes;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Core;

/// <summary>Класс ошибки ядра — тип для UI (конфликт, устаревшая ревизия, …).</summary>
public enum CoreErrorCategory
{
    Busy,
    StaleRevision,
    ApiIncompatible,
    FeatureUnavailable,
    PermissionDenied,
    OutcomeUnknown,
    InvalidParams,
    MethodNotFound,
    ResyncRequired,
    OperationConflict,
    VerifyFailed,
    Internal,
    Transport,
    Timeout,
    Unknown,
}

/// <summary>Классифицированная ошибка IPC: код, русское сообщение, тип, вложенные поля.</summary>
public sealed record CoreErrorInfo(
    int Code,
    string Kind,
    string Message,
    CoreErrorCategory Category,
    string? ReasonCode,
    string? Reason,
    string? Detail)
{
    /// <summary>Совместимые версии API из ошибки API_INCOMPATIBLE.</summary>
    public IReadOnlyList<int> SupportedVersions { get; init; } = [];

    /// <summary>Недостающие возможности из ошибки API_INCOMPATIBLE.</summary>
    public IReadOnlyList<string> MissingCapabilities { get; init; } = [];

    /// <summary>Недостающие элементы профиля из BUSY (detail.missing: mode, active_profile, catalog, active_node).</summary>
    public IReadOnlyList<string> MissingItems { get; init; } = [];

    public override string ToString() => $"{Kind}: {Message}";
}

/// <summary>
/// Разбор ошибок ядра: error_codes реестра (-32xxx) → русское сообщение и тип;
/// вложенные поля error.data (kind, detail.reason_code, detail.reason, detail.detail,
/// detail.supported_versions, detail.missing) извлекаются.
/// </summary>
public static class CoreErrorClassifier
{
    public static CoreErrorInfo Classify(RpcErrorInfo error)
    {
        var data = error.Data;
        var kind = data?["kind"]?.GetValue<string>() ?? KindByCode(error.Code);
        var detail = data?["detail"] as JsonObject;

        var reasonCode = detail?["reason_code"]?.GetValue<string>();
        var reason = detail?["reason"]?.GetValue<string>();
        var detailText = detail?["detail"]?.GetValue<string>();

        var supported = new List<int>();
        if (detail?["supported_versions"] is JsonArray versions)
            foreach (var v in versions.OfType<JsonValue>())
                if (v.TryGetValue(out int vi))
                    supported.Add(vi);

        var missing = new List<string>();
        if (detail?["missing"] is JsonArray missingArray)
            foreach (var m in missingArray.OfType<JsonNode>())
                if (m is JsonValue mv && mv.TryGetValue(out string? ms))
                    missing.Add(ms);

        var category = CategoryFor(kind);
        var message = BuildMessage(kind, category, error.Message, reasonCode, reason, supported, missing);

        return new CoreErrorInfo(error.Code, kind, message, category, reasonCode, reason, detailText)
        {
            SupportedVersions = supported,
            MissingCapabilities = missing,
            MissingItems = missing,
        };
    }

    public static CoreErrorInfo FromTransport(string message) =>
        new(0, "TRANSPORT", message, CoreErrorCategory.Transport, null, null, null);

    public static CoreErrorInfo FromTimeout(string method) =>
        new(0, "TIMEOUT",
            $"Таймаут запроса {method}: результат неизвестен, проверьте состояние ядра",
            CoreErrorCategory.OutcomeUnknown, null, null, null);

    private static string KindByCode(int code) => code switch
    {
        -32700 => "PARSE_ERROR",
        -32600 => "INVALID_REQUEST",
        -32601 => "METHOD_NOT_FOUND",
        -32602 => "INVALID_PARAMS",
        -32603 => "INTERNAL_ERROR",
        -32001 => "API_INCOMPATIBLE",
        -32002 => "BUSY",
        -32003 => "STALE_REVISION",
        -32004 => "PERMISSION_DENIED",
        -32005 => "RESYNC_REQUIRED",
        -32006 => "OPERATION_CONFLICT",
        -32007 => "OUTCOME_UNKNOWN",
        -32008 => "UPDATE_IN_PROGRESS",
        -32009 => "DATA_INCOMPATIBLE",
        -32010 => "VERIFY_FAILED",
        -32011 => "FEATURE_UNAVAILABLE",
        -32012 => "RESPONSE_TOO_LARGE",
        _ => "UNKNOWN",
    };

    private static CoreErrorCategory CategoryFor(string kind) => kind switch
    {
        "BUSY" => CoreErrorCategory.Busy,
        "STALE_REVISION" => CoreErrorCategory.StaleRevision,
        "API_INCOMPATIBLE" => CoreErrorCategory.ApiIncompatible,
        "FEATURE_UNAVAILABLE" => CoreErrorCategory.FeatureUnavailable,
        "PERMISSION_DENIED" => CoreErrorCategory.PermissionDenied,
        "OUTCOME_UNKNOWN" => CoreErrorCategory.OutcomeUnknown,
        "INVALID_PARAMS" or "INVALID_REQUEST" => CoreErrorCategory.InvalidParams,
        "METHOD_NOT_FOUND" => CoreErrorCategory.MethodNotFound,
        "RESYNC_REQUIRED" => CoreErrorCategory.ResyncRequired,
        "OPERATION_CONFLICT" => CoreErrorCategory.OperationConflict,
        "VERIFY_FAILED" => CoreErrorCategory.VerifyFailed,
        "INTERNAL_ERROR" => CoreErrorCategory.Internal,
        _ => CoreErrorCategory.Unknown,
    };

    private static string BuildMessage(
        string kind, CoreErrorCategory category, string rawMessage,
        string? reasonCode, string? reason, IReadOnlyList<int> supported, IReadOnlyList<string> missing)
    {
        var baseMessage = kind switch
        {
            "BUSY" => missing.Count > 0
                ? $"Для запуска не хватает: {string.Join(", ", missing)}."
                : "Ядро занято другой операцией (конфликт). Повторите позже.",
            "STALE_REVISION" => "Ревизия настроек устарела. Сохраните черновик и примените после обновления.",
            "API_INCOMPATIBLE" => supported.Count > 0
                ? $"Несовместимая версия API. Ядро поддерживает версии: {string.Join(", ", supported)}."
                : missing.Count > 0
                    ? $"Несовместимость API: Недостающие возможности: {string.Join(", ", missing)}."
                    : "Несовместимая версия API.",
            "FEATURE_UNAVAILABLE" => "Функция недоступна в текущей сборке/режиме (ограничение действия, не общий сбой).",
            "PERMISSION_DENIED" => "Отказ прав: операция не разрешена.",
            "OUTCOME_UNKNOWN" => "Результат операции неизвестен. Проверьте состояние ядра, не повторяйте с новым ID.",
            "INVALID_PARAMS" => "Неверные параметры запроса.",
            "METHOD_NOT_FOUND" => "Метод не найден в контракте ядра.",
            "RESYNC_REQUIRED" => "Требуется пересинхронизация: будет перечитан снимок.",
            "OPERATION_CONFLICT" => "Конфликт операций: тот же operation_id с другими параметрами.",
            "UPDATE_IN_PROGRESS" => "Идёт обновление ядра.",
            "DATA_INCOMPATIBLE" => "Данные несовместимы с текущей версией.",
            "VERIFY_FAILED" => "Проверка не пройдена.",
            "RESPONSE_TOO_LARGE" => "Ответ ядра превышает лимит протокола.",
            "PARSE_ERROR" => "Ошибка разбора кадра ядра.",
            "INTERNAL_ERROR" => "Внутренняя ошибка ядра.",
            _ => rawMessage,
        };

        var extra = reasonCode is not null || reason is not null
            ? " Причина: " + (reason ?? reasonCode) + "."
            : string.Empty;
        var text = baseMessage + extra;
        return category == CoreErrorCategory.Unknown && !string.IsNullOrEmpty(rawMessage)
            ? rawMessage
            : text;
    }
}