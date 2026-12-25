using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Итог операции переноса (plan/apply/analyze/import/restore/export).</summary>
public sealed record MigrationResult(bool Success, string Message, string? Error)
{
    public static MigrationResult Failure(string error) => new(false, string.Empty, error);
}

/// <summary>Результат transfer.analyze (только поля ответа ядра).</summary>
public sealed record TransferAnalyzeResult(
    bool Success,
    string? Format,
    IReadOnlyList<string> SettingsKeys,
    bool HasRoutes,
    long? Bytes,
    string? Sha256,
    IReadOnlyList<string> UnknownKeys,
    bool SecretsPresent,
    IReadOnlyList<string> Warnings,
    string? Error)
{
    public static TransferAnalyzeResult Failure(string error) =>
        new(false, null, [], false, null, null, [], false, [], error);

    public string Display
    {
        get
        {
            if (Error is not null)
                return Error;
            var parts = new List<string>
            {
                "формат: " + (Format?.ToString() ?? "нет данных"),
                "ключи settings: " + (SettingsKeys.Count > 0 ? string.Join(", ", SettingsKeys) : "нет"),
                "маршруты: " + (HasRoutes ? "есть" : "нет"),
                "байт: " + (Bytes?.ToString() ?? "нет данных"),
                "sha256: " + (Sha256 ?? "нет данных"),
            };
            if (UnknownKeys.Count > 0)
                parts.Add("неизвестные ключи: " + string.Join(", ", UnknownKeys));
            parts.Add("секреты в файле: " + (SecretsPresent ? "есть (не переносятся)" : "нет"));
            if (Warnings.Count > 0)
                parts.Add("предупреждения: " + string.Join("; ", Warnings));
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Сценарий экрана «Перенос»: migration.tray.plan/apply (перенос старого трея),
/// transfer.export/analyze/import/restore. Экспорт без секретов по умолчанию;
/// import_id для restore — operation_id импорта. Секреты и пути не логируются.
/// </summary>
public sealed class MigrationModel
{
    private readonly ICoreGateway _gateway;
    private readonly CallJournal _journal;

    public MigrationModel(ICoreGateway gateway, CallJournal journal)
    {
        _gateway = gateway;
        _journal = journal;
    }

    /// <summary>migration.tray.plan: предпросмотр плана переноса старого трея.</summary>
    public async Task<MigrationResult> PlanAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync("migration.tray.plan", null, cancellationToken).ConfigureAwait(false);
            var patch = result?["patch"] is JsonObject patchObj ? patchObj.ToJsonString() : "нет данных";
            var notes = result?["notes"] is JsonArray notesArr
                ? string.Join("; ", notesArr.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty))
                : "нет данных";
            var conflicts = result?["conflicts"] is JsonArray conflictsArr && conflictsArr.Count > 0
                ? "конфликты: " + string.Join(", ", conflictsArr.OfType<JsonValue>()
                    .Select(v => v.TryGetValue(out string? s) ? s : string.Empty))
                : "конфликтов нет";
            return new MigrationResult(true, $"План переноса: patch={patch}; notes={notes}; {conflicts}.", null);
        }
        catch (CoreCallException ex)
        {
            return DescribeMigration(ex, "migration.tray.plan");
        }
    }

    /// <summary>
    /// Резервная копия перед переносом: transfer.export (include_secrets=false по умолчанию).
    /// Возвращает operation_id экспорта (он же путь резерва) и текст результата.
    /// </summary>
    public async Task<MigrationResult> ExportBackupAsync(string path, bool includeSecrets, long expectedConfigRev, CancellationToken cancellationToken)
    {
        var operationId = OperationIds.New();
        var parameters = new JsonObject
        {
            ["operation_id"] = operationId,
            ["expected_config_rev"] = expectedConfigRev,
            ["path"] = path,
            ["include_secrets"] = includeSecrets,
        };
        try
        {
            var result = await InvokeAsync("transfer.export", parameters, cancellationToken).ConfigureAwait(false);
            var format = JsonNodeHelpers.GetString(result?["format"]);
            var rev = result?["config_rev"] is JsonValue rv && rv.TryGetValue(out long rvValue) ? rvValue.ToString() : "нет данных";
            var secrets = includeSecrets
                ? "ВНИМАНИЕ: экспорт с секретами — конфиденциальный файл."
                : "Секреты не включены (include_secrets=false).";
            return new MigrationResult(true,
                $"Резервная копия записана: format={format ?? "нет данных"}, config_rev={rev}. {secrets} (operation_id: {operationId})",
                null);
        }
        catch (CoreCallException ex)
        {
            return DescribeMigration(ex, "transfer.export");
        }
    }

    /// <summary>migration.tray.apply: перенос после плана, подтверждения и резервной копии.</summary>
    public async Task<MigrationResult> ApplyAsync(long expectedConfigRev, CancellationToken cancellationToken)
    {
        try
        {
            var result = await InvokeAsync("migration.tray.apply",
                new JsonObject
                {
                    ["operation_id"] = OperationIds.New(),
                    ["expected_config_rev"] = expectedConfigRev,
                }, cancellationToken).ConfigureAwait(false);
            var rev = result?["config_rev"] is JsonValue rv && rv.TryGetValue(out long rvValue) ? rvValue.ToString() : "нет данных";
            var notes = result?["notes"] is JsonArray notesArr
                ? string.Join("; ", notesArr.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty))
                : "нет данных";
            var plan = await PlanAsync(cancellationToken).ConfigureAwait(false);
            return new MigrationResult(true,
                $"Перенос выполнен: config_rev={rev}; notes={notes}. План перечитан: {plan.Message}",
                null);
        }
        catch (CoreCallException ex)
        {
            return DescribeMigration(ex, "migration.tray.apply");
        }
    }

    /// <summary>transfer.analyze(path): предпросмотр файла переноса (поддержанный формат — версия 1).</summary>
    public async Task<TransferAnalyzeResult> AnalyzeAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return TransferAnalyzeResult.Failure("Нужен путь к файлу переноса.");
        try
        {
            var result = await InvokeAsync("transfer.analyze",
                new JsonObject { ["path"] = path.Trim() }, cancellationToken).ConfigureAwait(false);
            var format = result?["format"] is JsonValue fv && fv.TryGetValue(out int fvValue)
                ? fvValue.ToString()
                : JsonNodeHelpers.GetString(result?["format"]);
            var keys = new List<string>();
            if (result?["settings_keys"] is JsonArray keysArr)
                keys.AddRange(keysArr.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty).Where(s => s.Length > 0));
            var unknown = new List<string>();
            if (result?["unknown_keys"] is JsonArray unknownArr)
                unknown.AddRange(unknownArr.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty).Where(s => s.Length > 0));
            var warnings = new List<string>();
            if (result?["warnings"] is JsonArray warningsArr)
                warnings.AddRange(warningsArr.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : string.Empty).Where(s => s.Length > 0));
            return new TransferAnalyzeResult(
                true,
                format,
                keys,
                result?["routes"] is JsonValue hv && hv.TryGetValue(out bool hvValue) && hvValue,
                result?["bytes"] is JsonValue bv && bv.TryGetValue(out long bvValue) ? bvValue : null,
                JsonNodeHelpers.GetString(result?["sha256"]),
                unknown,
                result?["secrets_present"] is JsonValue sv && sv.TryGetValue(out bool svValue) && svValue,
                warnings,
                null);
        }
        catch (CoreCallException ex)
        {
            return DescribeAnalyze(ex);
        }
    }

    /// <summary>
    /// transfer.import(operation_id, expected_config_rev, path, sha256?): импорт после анализа.
    /// Возвращает operation_id импорта — он же import_id для transfer.restore.
    /// </summary>
    public async Task<MigrationResult> ImportAsync(string path, string? sha256, long expectedConfigRev, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return MigrationResult.Failure("Нужен путь к файлу переноса.");
        var operationId = OperationIds.New();
        var parameters = new JsonObject
        {
            ["operation_id"] = operationId,
            ["expected_config_rev"] = expectedConfigRev,
            ["path"] = path.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(sha256))
            parameters["sha256"] = sha256.Trim();
        try
        {
            var result = await InvokeAsync("transfer.import", parameters, cancellationToken).ConfigureAwait(false);
            var applied = result?["applied"] is JsonValue av && av.TryGetValue(out long avValue) ? avValue.ToString() : "нет данных";
            var skipped = result?["skipped"] is JsonValue sv && sv.TryGetValue(out long svValue) ? svValue.ToString() : "нет данных";
            var rev = result?["config_rev"] is JsonValue rv && rv.TryGetValue(out long rvValue) ? rvValue.ToString() : "нет данных";
            return new MigrationResult(true,
                $"Импорт выполнен: applied={applied}, skipped={skipped}, config_rev={rev}. " +
                $"import_id для restore: {operationId}.",
                null);
        }
        catch (CoreCallException ex)
        {
            return DescribeMigration(ex, "transfer.import");
        }
    }

    /// <summary>transfer.restore(operation_id, expected_config_rev, import_id): откат импорта.</summary>
    public async Task<MigrationResult> RestoreAsync(string importId, long expectedConfigRev, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(importId))
            return MigrationResult.Failure("Нужен import_id (operation_id импорта).");
        try
        {
            var result = await InvokeAsync("transfer.restore",
                new JsonObject
                {
                    ["operation_id"] = OperationIds.New(),
                    ["expected_config_rev"] = expectedConfigRev,
                    ["import_id"] = importId.Trim(),
                }, cancellationToken).ConfigureAwait(false);
            var rev = result?["config_rev"] is JsonValue rv && rv.TryGetValue(out long rvValue) ? rvValue.ToString() : "нет данных";
            return new MigrationResult(true, $"Возврат к резерву импорта выполнен: config_rev={rev}.", null);
        }
        catch (CoreCallException ex)
        {
            return DescribeMigration(ex, "transfer.restore");
        }
    }

    private static MigrationResult DescribeMigration(CoreCallException ex, string method)
    {
        var info = ex.Error;
        return info.Category switch
        {
            CoreErrorCategory.FeatureUnavailable => MigrationResult.Failure(
                $"{method}: не поддерживается этой сборкой/ОС ({info.Message}" +
                (info.ReasonCode is not null ? $", reason_code: {info.ReasonCode}" : string.Empty) +
                "). migration.tray.plan/apply — перенос каталога старого трея; на Windows каталог не задан ядром."),
            CoreErrorCategory.VerifyFailed => MigrationResult.Failure(
                $"{method}: проверка не пройдена (reason_code: {info.ReasonCode ?? "нет данных"}; {info.Message}). " +
                "Сверьте отпечаток файла анализа и импорта."),
            CoreErrorCategory.StaleRevision => MigrationResult.Failure(
                $"{method}: ревизия устарела — перечитайте план и настройки, повторите."),
            _ => MigrationResult.Failure(ChecksModel.Describe(ex)),
        };
    }

    private static TransferAnalyzeResult DescribeAnalyze(CoreCallException ex)
    {
        var info = ex.Error;
        var message = info.Category switch
        {
            CoreErrorCategory.InvalidParams =>
                "Файл не разобран ядром: поддерживается формат переноса версии 1 (JSON: mode, routing_profiles, routing_active, xray_links, routing_rules). " +
                "Неизвестные ключи при импорте пропускаются. (" + info.Message + ")",
            CoreErrorCategory.VerifyFailed =>
                "Проверка файла не пройдена (reason_code: " + (info.ReasonCode ?? "нет данных") + ").",
            _ => ChecksModel.Describe(ex),
        };
        return TransferAnalyzeResult.Failure(message);
    }

    private async Task<JsonNode?> InvokeAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gateway.InvokeAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            _journal.Record(method, true);
            return result;
        }
        catch (CoreCallException ex)
        {
            _journal.Record(method, false, ex.Error.Kind);
            throw;
        }
    }
}