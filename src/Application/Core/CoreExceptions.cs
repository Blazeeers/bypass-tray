namespace BypassTray.Application.Core;

/// <summary>
/// Генерация operation_id для изменяющих методов. operation_id создаётся ДО отправки;
/// RPC id, operation_id и job_id — разные сущности и не смешиваются.
/// </summary>
public static class OperationIds
{
    public static string New() => Guid.NewGuid().ToString("D");
}

/// <summary>Исключение: демон ядра не запущен (endpoint.json нет или не отвечает).</summary>
public sealed class CoreDaemonNotRunningException(string message, DaemonLaunchProposal? proposal)
    : Exception(message)
{
    /// <summary>Предложение запуска EXE ядра (null — путь к EXE неизвестен).</summary>
    public DaemonLaunchProposal? Proposal { get; } = proposal;
}

/// <summary>Классифицированная ошибка вызова ядра.</summary>
public sealed class CoreCallException(CoreErrorInfo error) : Exception(error.ToString())
{
    public CoreErrorInfo Error { get; } = error;
}

/// <summary>Ядро не подключено (или снимок устарел) — изменяющие действия запрещены.</summary>
public sealed class CoreNotConnectedException(string message) : Exception(message);