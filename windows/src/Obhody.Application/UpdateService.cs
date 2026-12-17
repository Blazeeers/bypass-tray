using System.Text.Json;

namespace Obhody.Application;

/// <summary>
/// Обновления (фаза 07): updater.check/policy/status и транзакции ядра
/// prepare/commit/abort_update. Долгие операции идут через operation_id;
/// подпись и хеш проверяются до установки (требование контракта).
/// </summary>
public sealed class UpdateService(ICoreGateway gateway)
{
    private readonly ICoreGateway _gateway = gateway;

    public async Task<string> CheckAsync(string operationId, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
        });
        var result = await _gateway.RawCallAsync("updater.check", parameters, ct).ConfigureAwait(false);
        return ProfilesService.ReadString(result, "job_id") ?? string.Empty;
    }

    public async Task<string> GetPolicyAsync(CancellationToken ct)
    {
        var result = await _gateway.RawCallAsync("updater.policy.get", null, ct).ConfigureAwait(false);
        return result.GetRawText();
    }

    public async Task SetPolicyAsync(string operationId, string policyJson, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
            ["policy"] = policyJson,
        });
        await _gateway.RawCallAsync("updater.policy.set", parameters, ct).ConfigureAwait(false);
    }

    public async Task<string> GetStatusAsync(CancellationToken ct)
    {
        var result = await _gateway.RawCallAsync("updater.status", null, ct).ConfigureAwait(false);
        return result.GetRawText();
    }

    public async Task PrepareUpdateAsync(string operationId, string artifact, string sha256, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
            ["artifact"] = artifact,
            ["sha256"] = sha256,
        });
        await _gateway.RawCallAsync("core.prepare_update", parameters, ct).ConfigureAwait(false);
    }

    public async Task CommitUpdateAsync(string operationId, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
        });
        await _gateway.RawCallAsync("core.commit_update", parameters, ct).ConfigureAwait(false);
    }

    public async Task AbortUpdateAsync(string operationId, CancellationToken ct)
    {
        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operation_id"] = operationId,
        });
        await _gateway.RawCallAsync("core.abort_update", parameters, ct).ConfigureAwait(false);
    }
}