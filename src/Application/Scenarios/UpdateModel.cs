using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Сценарий экрана «Обновления»: политика, статус, проверка, установка комплекта,
/// откат, модули — через UpdaterClient (bypass-updater serve). Ручная транзакция
/// core.prepare/commit/abort_update — через ICoreGateway (методы ядра, не апдейтера):
/// updater.install сам выполняет смену комплекта (блокировка профиля, демон остановлен)
/// и prepare/commit не дублирует.
/// </summary>
public sealed class UpdateModel
{
    private readonly ICoreGateway _gateway;
    private readonly UpdaterClient _updater;
    private readonly CallJournal _journal;

    public UpdateModel(ICoreGateway gateway, UpdaterClient updater, CallJournal journal)
    {
        _gateway = gateway;
        _updater = updater;
        _journal = journal;
    }

    public UpdaterConnectionState State { get; private set; } =
        UpdaterConnectionState.Unavailable("Апдейтер ещё не проверялся.", null);

    /// <summary>Подключение к апдейтеру (endpoint.json в &lt;coreDir&gt;/updater).</summary>
    public async Task<UpdaterConnectionState> ConnectAsync(CancellationToken cancellationToken)
    {
        State = await _updater.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        return State;
    }

    /// <summary>updater.policy.get: политика проверок (mode, interval_hours, active_session_only).</summary>
    public async Task<string> GetPolicyTextAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return State.Error ?? "Апдейтер не подключён.";
        try
        {
            var result = await _updater.CallAsync("updater.policy.get", null, cancellationToken).ConfigureAwait(false);
            Record("updater.policy.get", true);
            var mode = JsonNodeHelpers.GetString(result?["mode"]) ?? "нет данных";
            var hours = result?["interval_hours"] is JsonValue hv && hv.TryGetValue(out long hvValue) ? hvValue.ToString() : "нет данных";
            var only = result?["active_session_only"] is JsonValue av && av.TryGetValue(out bool avValue) && avValue ? "да" : "нет";
            return $"Политика: mode={mode}; interval_hours={hours}; active_session_only={only}.";
        }
        catch (CoreCallException ex)
        {
            Record("updater.policy.get", false, ex.Error.Kind);
            return "Ошибка политики: " + ChecksModel.Describe(ex);
        }
    }

    /// <summary>updater.policy.set(policy): режим manual|auto, интервал, только активный сеанс.</summary>
    public async Task<MigrationResult> SetPolicyAsync(string mode, int? intervalHours, bool? activeSessionOnly, CancellationToken cancellationToken)
    {
        if (mode is not ("manual" or "auto"))
            return MigrationResult.Failure("policy.mode — manual или auto (registry.json).");
        if (intervalHours is < 1)
            return MigrationResult.Failure("interval_hours — положительное целое (registry.json).");
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return MigrationResult.Failure(State.Error ?? "Апдейтер не подключён.");
        var policy = new JsonObject { ["mode"] = mode };
        if (intervalHours is { } hours)
            policy["interval_hours"] = hours;
        if (activeSessionOnly is { } only)
            policy["active_session_only"] = only;
        try
        {
            var result = await _updater.CallAsync("updater.policy.set",
                new JsonObject { ["policy"] = policy }, cancellationToken).ConfigureAwait(false);
            Record("updater.policy.set", true);
            var appliedMode = JsonNodeHelpers.GetString(result?["mode"]) ?? mode;
            return new MigrationResult(true, $"Политика обновлена: mode={appliedMode}.", null);
        }
        catch (CoreCallException ex)
        {
            Record("updater.policy.set", false, ex.Error.Kind);
            return MigrationResult.Failure("Ошибка записи политики: " + ChecksModel.Describe(ex));
        }
    }

    /// <summary>updater.status: текущая/активная версия, последняя проверка, журнал установок.</summary>
    public async Task<string> GetStatusTextAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return State.Error ?? "Апдейтер не подключён.";
        try
        {
            var result = await _updater.CallAsync("updater.status", null, cancellationToken).ConfigureAwait(false);
            Record("updater.status", true);
            var parts = new List<string>
            {
                "journal_empty: " + BoolText(result?["journal_empty"]),
                "in_flight: " + BoolText(result?["in_flight"]),
                "last_check: " + (JsonNodeHelpers.GetString(result?["last_check"]) ?? "нет данных"),
            };
            if (result?["phase"] is not null)
            {
                parts.Add("phase: " + JsonNodeHelpers.GetString(result["phase"]));
                parts.Add("install_id: " + (JsonNodeHelpers.GetString(result["install_id"]) ?? "нет данных"));
                parts.Add("version: " + (JsonNodeHelpers.GetString(result["version"]) ?? "нет данных"));
            }
            return string.Join("; ", parts) + ".";
        }
        catch (CoreCallException ex)
        {
            Record("updater.status", false, ex.Error.Kind);
            return "Ошибка статуса: " + ChecksModel.Describe(ex);
        }
    }

    /// <summary>updater.check: ручная проверка обновления; release_id — кандидат на установку.</summary>
    public async Task<MigrationResult> CheckAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return MigrationResult.Failure(State.Error ?? "Апдейтер не подключён.");
        try
        {
            var result = await _updater.CallAsync("updater.check",
                new JsonObject { ["operation_id"] = OperationIds.New() }, cancellationToken).ConfigureAwait(false);
            Record("updater.check", true);
            if (result?["in_progress"] is JsonValue iv && iv.TryGetValue(out bool ivValue) && ivValue)
                return new MigrationResult(true, "Проверка уже выполняется (in_progress).", null);
            var checkedFlag = result?["checked"] is JsonValue cv && cv.TryGetValue(out bool cvValue) && cvValue;
            if (!checkedFlag)
            {
                var reason = JsonNodeHelpers.GetString(result?["reason"]) ?? "нет данных";
                return new MigrationResult(true, $"Проверка: обновление не найдено ({reason}).", null);
            }
            var version = JsonNodeHelpers.GetString(result?["version"]) ?? "нет данных";
            var releaseId = JsonNodeHelpers.GetString(result?["release_id"]);
            return new MigrationResult(true,
                $"Проверка: доступна версия {version}" +
                (releaseId is not null ? $" (release_id: {releaseId})" : " (release_id: нет данных)"),
                null);
        }
        catch (CoreCallException ex)
        {
            Record("updater.check", false, ex.Error.Kind);
            return MigrationResult.Failure("Ошибка проверки: " + ChecksModel.Describe(ex));
        }
    }

    /// <summary>
    /// updater.install: установка комплекта (release_id, expected_active_version, kit_dir, candidate_dir).
    /// Требуется остановленный демон (блокировка профиля). VERIFY_FAILED — reason_code и объяснение.
    /// </summary>
    public async Task<MigrationResult> InstallAsync(
        string releaseId, string expectedActiveVersion, string kitDir, string candidateDir,
        bool? allowInterrupt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(releaseId))
            return MigrationResult.Failure("Нужен release_id из updater.check.");
        if (string.IsNullOrWhiteSpace(expectedActiveVersion))
            return MigrationResult.Failure("Нужна expected_active_version (текущая активная версия).");
        if (string.IsNullOrWhiteSpace(kitDir) || string.IsNullOrWhiteSpace(candidateDir))
            return MigrationResult.Failure("Нужны kit_dir и candidate_dir (выберите каталоги).");
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return MigrationResult.Failure(State.Error ?? "Апдейтер не подключён.");
        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["release_id"] = releaseId.Trim(),
            ["expected_active_version"] = expectedActiveVersion.Trim(),
            ["kit_dir"] = kitDir.Trim(),
            ["candidate_dir"] = candidateDir.Trim(),
        };
        if (allowInterrupt is { } interrupt)
            parameters["allow_interrupt"] = interrupt;
        try
        {
            var result = await _updater.CallAsync("updater.install", parameters, cancellationToken).ConfigureAwait(false);
            Record("updater.install", true);
            var installed = result?["installed"] is JsonValue iv && iv.TryGetValue(out bool ivValue) && ivValue;
            var version = JsonNodeHelpers.GetString(result?["version"]) ?? "нет данных";
            return new MigrationResult(true,
                $"Установка выполнена: installed={installed}, версия={version}. Перечитайте hello, health.get и настройки.",
                null);
        }
        catch (CoreCallException ex)
        {
            Record("updater.install", false, ex.Error.Kind);
            return DescribeUpdateError(ex.Error, "updater.install");
        }
    }

    /// <summary>updater.rollback: штатный откат комплекта (kit_dir; transaction_id — при наличии).</summary>
    public async Task<MigrationResult> RollbackAsync(string kitDir, string? transactionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(kitDir))
            return MigrationResult.Failure("Нужен kit_dir (каталог комплекта для возврата).");
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return MigrationResult.Failure(State.Error ?? "Апдейтер не подключён.");
        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["kit_dir"] = kitDir.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(transactionId))
            parameters["transaction_id"] = transactionId.Trim();
        try
        {
            var result = await _updater.CallAsync("updater.rollback", parameters, cancellationToken).ConfigureAwait(false);
            Record("updater.rollback", true);
            var rolledBack = result?["rolled_back"] is JsonValue rv && rv.TryGetValue(out bool rvValue) && rvValue;
            return new MigrationResult(true, $"Откат комплекта выполнен: rolled_back={rolledBack}.", null);
        }
        catch (CoreCallException ex)
        {
            Record("updater.rollback", false, ex.Error.Kind);
            return DescribeUpdateError(ex.Error, "updater.rollback");
        }
    }

    /// <summary>updater.modules.apply(module_id, kit_dir): установка/обновление модуля.</summary>
    public async Task<MigrationResult> ModulesApplyAsync(string moduleId, string kitDir, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(moduleId) || string.IsNullOrWhiteSpace(kitDir))
            return MigrationResult.Failure("Нужны module_id и kit_dir (registry.json).");
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return MigrationResult.Failure(State.Error ?? "Апдейтер не подключён.");
        try
        {
            var result = await _updater.CallAsync("updater.modules.apply",
                new JsonObject
                {
                    ["operation_id"] = OperationIds.New(),
                    ["module_id"] = moduleId.Trim(),
                    ["kit_dir"] = kitDir.Trim(),
                }, cancellationToken).ConfigureAwait(false);
            Record("updater.modules.apply", true);
            var applied = result?["applied"] is JsonValue av && av.TryGetValue(out bool avValue) && avValue;
            var version = JsonNodeHelpers.GetString(result?["version"]) ?? "нет данных";
            return new MigrationResult(true, $"Модуль {moduleId}: applied={applied}, версия={version}.", null);
        }
        catch (CoreCallException ex)
        {
            Record("updater.modules.apply", false, ex.Error.Kind);
            return DescribeUpdateError(ex.Error, "updater.modules.apply");
        }
    }

    /// <summary>updater.modules.rollback(module_id, kit_dir?, transaction_id?): откат модуля.</summary>
    public async Task<MigrationResult> ModulesRollbackAsync(string moduleId, string? kitDir, string? transactionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
            return MigrationResult.Failure("Нужен module_id (registry.json).");
        if (!await EnsureUpdaterAsync(cancellationToken).ConfigureAwait(false))
            return MigrationResult.Failure(State.Error ?? "Апдейтер не подключён.");
        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["module_id"] = moduleId.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(kitDir))
            parameters["kit_dir"] = kitDir.Trim();
        if (!string.IsNullOrWhiteSpace(transactionId))
            parameters["transaction_id"] = transactionId.Trim();
        try
        {
            var result = await _updater.CallAsync("updater.modules.rollback", parameters, cancellationToken).ConfigureAwait(false);
            Record("updater.modules.rollback", true);
            var rolledBack = result?["rolled_back"] is JsonValue rv && rv.TryGetValue(out bool rvValue) && rvValue;
            return new MigrationResult(true, $"Модуль {moduleId}: rolled_back={rolledBack}.", null);
        }
        catch (CoreCallException ex)
        {
            Record("updater.modules.rollback", false, ex.Error.Kind);
            return DescribeUpdateError(ex.Error, "updater.modules.rollback");
        }
    }

    /// <summary>core.prepare_update(transaction_id, allow_interrupt?): ручная транзакция ядра (блокировка настроек).</summary>
    public async Task<MigrationResult> PrepareUpdateAsync(string transactionId, bool? allowInterrupt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
            return MigrationResult.Failure("Нужен transaction_id (registry.json core.prepare_update).");
        var parameters = new JsonObject { ["transaction_id"] = transactionId.Trim() };
        if (allowInterrupt is { } interrupt)
            parameters["allow_interrupt"] = interrupt;
        return await CoreTransactionAsync("core.prepare_update", parameters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>core.commit_update(transaction_id): фиксация транзакции (событие update.committed).</summary>
    public async Task<MigrationResult> CommitUpdateAsync(string transactionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
            return MigrationResult.Failure("Нужен transaction_id (registry.json core.commit_update).");
        return await CoreTransactionAsync("core.commit_update",
            new JsonObject { ["transaction_id"] = transactionId.Trim() }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>core.abort_update(transaction_id): отмена транзакции (событие update.aborted).</summary>
    public async Task<MigrationResult> AbortUpdateAsync(string transactionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
            return MigrationResult.Failure("Нужен transaction_id (registry.json core.abort_update).");
        return await CoreTransactionAsync("core.abort_update",
            new JsonObject { ["transaction_id"] = transactionId.Trim() }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MigrationResult> CoreTransactionAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gateway.InvokeAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            _journal.Record(method, true);
            var status = JsonNodeHelpers.GetString(result?["status"]) ?? "нет данных";
            var already = result?["already"] is JsonValue av && av.TryGetValue(out bool avValue) && avValue;
            return new MigrationResult(true, $"{method}: status={status}{(already ? " (already)" : string.Empty)}.", null);
        }
        catch (CoreCallException ex)
        {
            _journal.Record(method, false, ex.Error.Kind);
            return MigrationResult.Failure(ChecksModel.Describe(ex));
        }
    }

    private async Task<bool> EnsureUpdaterAsync(CancellationToken cancellationToken)
    {
        if (_updater.IsConnected)
            return true;
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        return State.Connected;
    }

    private static MigrationResult DescribeUpdateError(CoreErrorInfo info, string method) =>
        info.Kind switch
        {
            "VERIFY_FAILED" => MigrationResult.Failure(
                $"{method}: проверка не пройдена (reason_code: {info.ReasonCode ?? "нет данных"}; {info.Message}). " +
                "Без подписанного кандидата установка не выполняется."),
            "BUSY" => MigrationResult.Failure(
                $"{method}: ядро занято или демон не остановлен (блокировка профиля). " +
                "Остановите демон и повторите. (" + info.Message + ")"),
            "UPDATE_IN_PROGRESS" => MigrationResult.Failure(
                $"{method}: идёт обновление (UPDATE_IN_PROGRESS). Дождитесь завершения транзакции."),
            "FEATURE_UNAVAILABLE" => MigrationResult.Failure(
                $"{method}: не поддерживается этой сборкой ({info.Message})."),
            _ => MigrationResult.Failure($"{info.Kind}: {info.Message}"),
        };

    private static string BoolText(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue(out bool value) ? (value ? "да" : "нет") : "нет данных";

    private void Record(string method, bool ok, string? errorCode = null) => _journal.Record(method, ok, errorCode);
}