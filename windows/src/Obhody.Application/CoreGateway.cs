using Obhody.Domain;

namespace Obhody.Application;

/// <summary>Результат мутации ядра с признаком отложенного применения.</summary>
public sealed record MutationResult(bool Deferred, string? AppliedNode, string? PendingNode);

/// <summary>
/// Интерфейс доступа к ядру для Application. Реализация строится на
/// CoreApiClient; в тестах подменяется без сокета и UI.
/// </summary>
public interface ICoreGateway
{
    Task<CoreSnapshot> GetSnapshotAsync(CancellationToken ct);
    Task<MutationResult> SelectNodeAsync(string operationId, string nodeId, int expectedConfigRev, int catalogRev, CancellationToken ct);
    Task<MutationResult> RestartAsync(string operationId, int expectedConfigRev, CancellationToken ct);
    Task<MutationResult> StartAsync(string operationId, int expectedConfigRev, CancellationToken ct);
    Task<MutationResult> StopAsync(string operationId, int expectedConfigRev, CancellationToken ct);
    Task<MutationResult> PanicDisableAsync(string operationId, CancellationToken ct);

    /// <summary>Прямой вызов публичного метода (страницы: профили, настройки, проверки).</summary>
    Task<System.Text.Json.JsonElement> RawCallAsync(string method, System.Text.Json.JsonElement? parameters, CancellationToken ct);
}