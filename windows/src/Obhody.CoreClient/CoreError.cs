namespace Obhody.CoreClient;

/// <summary>Коды ошибок ядра (contracts/ipc/v1/registry.json, error_codes).</summary>
public enum CoreErrorCode
{
    ParseError = -32700,
    InvalidRequest = -32600,
    MethodNotFound = -32601,
    InvalidParams = -32602,
    InternalError = -32603,
    ApiIncompatible = -32001,
    Busy = -32002,
    StaleRevision = -32003,
    PermissionDenied = -32004,
    ResyncRequired = -32005,
    OperationConflict = -32006,
    OutcomeUnknown = -32007,
    UpdateInProgress = -32008,
    DataIncompatible = -32009,
    VerifyFailed = -32010,
    FeatureUnavailable = -32011,
    ResponseTooLarge = -32012,
}

/// <summary>Ошибка RPC ядра. Содержит только типизированные поля без секретов.</summary>
public sealed class CoreRpcException(int code, string? kind, string? detail) : Exception(Describe(code, kind, detail))
{
    public int Code { get; } = code;
    public string? Kind { get; } = kind;
    public string? Detail { get; } = detail;

    public CoreErrorCode ErrorCode => Enum.IsDefined(typeof(CoreErrorCode), Code)
        ? (CoreErrorCode)Code
        : CoreErrorCode.InternalError;

    private static string Describe(int code, string? kind, string? detail) =>
        detail is null ? $"RPC {code}{(kind is null ? "" : $" ({kind})")}" : $"RPC {code} ({kind}): {detail}";
}