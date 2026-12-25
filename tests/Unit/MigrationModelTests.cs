using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Сценарий экрана «Перенос»: analyze → import → restore; экспорт без секретов по умолчанию;
/// план переноса трея; FEATURE_UNAVAILABLE и VERIFY_FAILED с reason_code.
/// </summary>
public class MigrationModelTests
{
    private static (MigrationModel Model, FakeGateway Gateway) CreateWith(FakeGateway gateway) =>
        (new MigrationModel(gateway, new CallJournal()), gateway);

    [Fact]
    public async Task Analyze_ParsesFormatAndWarnings()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.analyze"
                ? Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["format"] = 1,
                    ["settings_keys"] = new JsonArray("mode", "routing_active"),
                    ["routes"] = true,
                    ["bytes"] = 2048,
                    ["sha256"] = "abc123",
                    ["unknown_keys"] = new JsonArray("legacy_field"),
                    ["secrets_present"] = true,
                    ["warnings"] = new JsonArray("секреты в файле не переносятся"),
                })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.AnalyzeAsync("C:\\temp\\transfer.json", CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("1", result.Format);
        Assert.Equal("abc123", result.Sha256);
        Assert.True(result.SecretsPresent);
        Assert.Contains("legacy_field", result.UnknownKeys);
        Assert.Contains("формат: 1", result.Display);
    }

    [Fact]
    public async Task Analyze_InvalidFile_ExplainsFormat()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.analyze"
                ? Task.FromException<JsonNode?>(new CoreCallException(new CoreErrorInfo(
                    -32002, "INVALID_PARAMS", "файл не разобран", CoreErrorCategory.InvalidParams, null, null, null)))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.AnalyzeAsync("bad.bin", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("формат переноса версии 1", result.Error);
    }

    [Fact]
    public async Task Import_ReturnsImportId_ForRestore()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.import"
                ? Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["applied"] = 3,
                    ["skipped"] = 1,
                    ["config_rev"] = 9,
                })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ImportAsync("C:\\temp\\transfer.json", "abc123", 8, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("import_id для restore:", result.Message);
        var import = gateway.Calls.Single(c => c.Method == "transfer.import");
        Assert.NotNull(import.Parameters?["operation_id"]);
        Assert.Equal("abc123", import.Parameters?["sha256"]?.GetValue<string>());
        Assert.Equal(8L, import.Parameters?["expected_config_rev"]?.GetValue<long>());
    }

    [Fact]
    public async Task Restore_UsesImportId()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.restore"
                ? Task.FromResult<JsonNode?>(new JsonObject { ["restored"] = true, ["config_rev"] = 10 })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.RestoreAsync("op-123", 9, CancellationToken.None);
        Assert.True(result.Success);
        var restore = gateway.Calls.Single(c => c.Method == "transfer.restore");
        Assert.Equal("op-123", restore.Parameters?["import_id"]?.GetValue<string>());
    }

    [Fact]
    public async Task ExportBackup_NoSecretsByDefault()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.export"
                ? Task.FromResult<JsonNode?>(new JsonObject { ["format"] = 1, ["config_rev"] = 5 })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ExportBackupAsync("C:\\temp\\backup.json", includeSecrets: false, 5, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("Секреты не включены", result.Message);
        var export = gateway.Calls.Single(c => c.Method == "transfer.export");
        Assert.Equal(false, export.Parameters?["include_secrets"]?.GetValue<bool>());
    }

    [Fact]
    public async Task ExportBackup_WithSecrets_WarnsConfidential()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.export"
                ? Task.FromResult<JsonNode?>(new JsonObject { ["format"] = 1, ["config_rev"] = 5 })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ExportBackupAsync("C:\\temp\\backup.json", includeSecrets: true, 5, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("конфиденциальный файл", result.Message);
    }

    [Fact]
    public async Task TrayPlan_FeatureUnavailable_ExplainsPlatform()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "migration.tray.plan"
                ? Task.FromException<JsonNode?>(new CoreCallException(new CoreErrorInfo(
                    -32011, "FEATURE_UNAVAILABLE", "каталог трея не задан",
                    CoreErrorCategory.FeatureUnavailable, "TRAY_DIR_NOT_SET", null, null)))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.PlanAsync(CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("не поддерживается", result.Error);
    }

    [Fact]
    public async Task TrayApply_ThenReReadsPlan()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "migration.tray.apply" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["config_rev"] = 6,
                    ["notes"] = new JsonArray("перенесено"),
                }),
                "migration.tray.plan" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["patch"] = new JsonObject { ["mode"] = "auto" },
                    ["notes"] = new JsonArray(),
                    ["conflicts"] = new JsonArray(),
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ApplyAsync(5, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("План перечитан", result.Message);
        Assert.Equal(1, gateway.InvokeCount("migration.tray.plan"));
    }

    [Fact]
    public async Task Import_VerifyFailed_ReportsReasonCode()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "transfer.import"
                ? Task.FromException<JsonNode?>(new CoreCallException(new CoreErrorInfo(
                    -32010, "VERIFY_FAILED", "отпечаток не совпал",
                    CoreErrorCategory.VerifyFailed, "SHA256_MISMATCH", null, null)))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ImportAsync("C:\\temp\\transfer.json", "bad", 5, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("SHA256_MISMATCH", result.Error);
    }
}