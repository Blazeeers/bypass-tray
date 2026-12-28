using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.State;

namespace BypassTray.Application.Abstractions;

/// <summary>Состояние связи с ядром для индикатора «Ядро».</summary>
public enum CoreConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Stale,
    Error,
}

/// <summary>Событие ядра из канала events.</summary>
public sealed record CoreEvent(string InstanceId, long Seq, string Topic, JsonNode? Data);

/// <summary>Результат проверки возможности вызвать метод: допущен или заблокирован с причиной.</summary>
public sealed record CoreCallBlock(bool Allowed, string? Reason);

/// <summary>Черновик для повторного применения после STALE_REVISION.</summary>
public sealed record StaleDraft(string Method, JsonObject Parameters, int ExpectedRevision);

/// <summary>
/// Сценарий связи с ядром. UI и ViewModel зависят только от этого интерфейса:
/// никаких обращений к сокету или файлу endpoint из обработчиков кнопок.
/// </summary>
public interface ICoreGateway
{
    /// <summary>Метка источника: «Реальное ядро» или «Симуляция».</summary>
    string Source { get; }

    bool IsConnected { get; }

    /// <summary>Пользователь отключился вручную в этой сессии: автоподключение и автоповтор запрещены.</summary>
    bool UserDisconnected { get; }

    /// <summary>Endpoint демона без токена (transport://host:port) или null.</summary>
    string? EndpointText { get; }

    /// <summary>Версия ядра из core.hello или null.</summary>
    string? CoreVersion { get; }

    CoreConnectionState State { get; }

    /// <summary>Текущий неизменяемый снимок (может быть устаревшим: IsStale).</summary>
    AppSnapshot CurrentSnapshot { get; }

    event Action<AppSnapshot>? SnapshotChanged;

    /// <summary>События ядра в порядке прихода (после дедупликации).</summary>
    event Action<CoreEvent>? CoreEventReceived;

    Task<AppSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);

    /// <summary>Подключиться к ядру; componentsDirectory — каталог компонентов приложения
    /// (для -components ядра; пустой — каталог не передаётся).</summary>
    Task ConnectAsync(string coreDirectory, string testDirectory, CancellationToken cancellationToken, string? componentsDirectory = null);

    /// <summary>Отключиться от ядра (команда stop, если соединение активно).</summary>
    Task DisconnectAsync(CancellationToken cancellationToken);

    /// <summary>Остановить сессию ядра. Никогда не завершает чужие процессы демона.</summary>
    Task StopAsync(CancellationToken cancellationToken);

    /// <summary>Вызов метода commands-канала; для изменяющих — operation_id до отправки.</summary>
    Task<JsonNode?> InvokeAsync(string method, JsonObject? parameters, CancellationToken cancellationToken = default);

    /// <summary>Проверка capability: допущен ли метод, и если нет — причина блокировки.</summary>
    CoreCallBlock CanCall(string method);

    Task<JsonNode?> ListJobsAsync(string? state, int? limit, CancellationToken cancellationToken = default);

    Task<JsonNode?> GetJobAsync(string jobId, CancellationToken cancellationToken = default);

    Task<JsonNode?> CancelJobAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>Черновик, сохранённый при STALE_REVISION (для повторного применения).</summary>
    StaleDraft? Draft { get; }

    /// <summary>Повторно применить черновик с актуальной ревизией.</summary>
    Task<JsonNode?> ReapplyDraftAsync(CancellationToken cancellationToken = default);

    /// <summary>Предложение запуска EXE ядра (есть ли путь к bypass-manager.exe).</summary>
    DaemonLaunchProposal? LaunchProposal { get; }

    /// <summary>Обновить путь к EXE ядра (мастер первого запуска): влияет на предложение запуска демона.</summary>
    void UpdateCoreExePath(string? path);

    /// <summary>Запустить демон (если есть EXE), дождаться нового endpoint.json и подключиться.</summary>
    Task RelaunchDaemonAsync(CancellationToken cancellationToken);
}