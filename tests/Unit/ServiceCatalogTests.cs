using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Unit-тесты каталога сервисов: отображение routing_catalog/service_catalog_meta,
/// перевод VERIFY_FAILED reason_code в русский текст, лимит 256 КиБ, импорт/откат.
/// </summary>
public class ServiceCatalogTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "BypassTrayCatalog-" + Guid.NewGuid().ToString("N"));

    public ServiceCatalogTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Build_ShowsCatalogAndMeta()
    {
        var settings = new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["routing_catalog"] = new JsonObject
                {
                    ["arena"] = new JsonArray("arena.example", "203.0.113.0/24"),
                },
                ["service_catalog"] = new JsonObject
                {
                    ["version"] = 1,
                    ["revision"] = "abcd1234",
                    ["source"] = "package",
                    ["groups"] = new JsonArray(new JsonObject { ["id"] = "partner_stream" }),
                },
                ["service_catalog_meta"] = new JsonObject
                {
                    ["publisher"] = "partner",
                    ["key_id"] = "partner-2026",
                    ["revision"] = "2026.12.21-1",
                    ["catalog_version"] = 2,
                    ["source"] = "package",
                },
            },
        };
        var view = ServiceCatalogModel.Build(settings);
        Assert.Contains("arena.example", view.CatalogText);
        Assert.Contains("publisher=partner", view.MetaText);
        Assert.Contains("key_id=partner-2026", view.MetaText);
        Assert.Contains("catalog_version=2", view.MetaText);
        Assert.Contains("видео", view.ScenarioText.ToLowerInvariant());
        Assert.Contains("tun_full", view.ScenarioText);
    }

    [Theory]
    [InlineData("too_large", "256 КиБ")]
    [InlineData("bad_format", "не разобран")]
    [InlineData("version_conflict", "Конфликт версий")]
    [InlineData("digest_mismatch", "Контрольная сумма")]
    [InlineData("no_trusted_key", "service_catalog_keys.json")]
    [InlineData("unknown_key", "service_catalog_keys.json")]
    [InlineData("bad_signature", "ed25519")]
    [InlineData("invalid_catalog", "валидацию")]
    [InlineData("compile_failed", "Xray/sing-box")]
    public void VerifyFailedText_AllReasonCodes_Russian(string code, string fragment)
    {
        Assert.Contains(fragment, ServiceCatalogModel.VerifyFailedText(code));
    }

    [Fact]
    public void VerifyFailedText_NoTrustedKey_ExplainsKeysFile()
    {
        var text = ServiceCatalogModel.VerifyFailedText("no_trusted_key");
        Assert.Contains("ключ подписи не доверен", text.ToLowerInvariant());
        Assert.Contains("service_catalog_keys.json", text);
    }

    [Fact]
    public async Task Import_TooLarge_RejectedBeforeCall()
    {
        var gateway = new FakeGateway();
        var path = Path.Combine(_tempDir, "big.json");
        await File.WriteAllBytesAsync(path, new byte[ServiceCatalogModel.MaxPackageBytes + 1]);

        var importer = new ServiceCatalogImporter(gateway);
        var outcome = await importer.ImportAsync(path, null, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("256 КиБ", outcome.Message);
        Assert.Equal(0, gateway.InvokeCount("service_catalog.import"));
    }

    [Fact]
    public async Task Import_ValidPackage_SendsImportAction()
    {
        var gateway = new FakeGateway();
        JsonObject? captured = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            switch (method)
            {
                case "service_catalog.import":
                    captured = parameters;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["action"] = "import",
                        ["config_rev"] = 4,
                        ["catalog_version"] = 2,
                        ["revision"] = "abcd1234",
                        ["source"] = "package",
                        ["publisher"] = "partner",
                        ["key_id"] = "partner-2026",
                    });
                case "routing.state":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "p" });
                default:
                    throw new InvalidOperationException(method);
            }
        };

        var package = new JsonObject
        {
            ["format_version"] = 1,
            ["catalog_version"] = 2,
            ["publisher"] = "partner",
            ["revision"] = "2026.12.21-1",
            ["key_id"] = "partner-2026",
            ["payload"] = new JsonObject { ["version"] = 1, ["groups"] = new JsonArray() },
            ["sha256"] = new string('a', 64),
            ["signature"] = new string('b', 128),
        };
        var path = Path.Combine(_tempDir, "package.json");
        await File.WriteAllTextAsync(path, package.ToJsonString());

        var importer = new ServiceCatalogImporter(gateway);
        var outcome = await importer.ImportAsync(path, 3, CancellationToken.None);
        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("import", captured!["action"]?.GetValue<string>());
        Assert.NotNull(captured["package"]);
        Assert.Equal(3L, captured["expected_config_rev"]!.GetValue<long>());
        Assert.Contains("routing_active: p", outcome.Message); // перечитали routing.state после импорта
    }

    [Fact]
    public async Task Import_NoTrustedKey_RussianText()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, parameters) => method switch
        {
            "service_catalog.import" => throw new CoreCallException(new CoreErrorInfo(
                -32010, "VERIFY_FAILED", "проверка не пройдена", CoreErrorCategory.VerifyFailed,
                "no_trusted_key", null, null)),
            _ => throw new InvalidOperationException(method),
        };

        var path = Path.Combine(_tempDir, "package.json");
        await File.WriteAllTextAsync(path, "{}");
        var importer = new ServiceCatalogImporter(gateway);
        var outcome = await importer.ImportAsync(path, null, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("service_catalog_keys.json", outcome.Message);
    }

    [Fact]
    public async Task Rollback_SendsRollbackAction()
    {
        var gateway = new FakeGateway();
        JsonObject? captured = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "service_catalog.import")
            {
                captured = parameters;
                return Task.FromResult<JsonNode?>(new JsonObject { ["action"] = "rollback", ["config_rev"] = 5 });
            }
            if (method == "routing.state") return Task.FromResult<JsonNode?>(new JsonObject());
            throw new InvalidOperationException(method);
        };

        var importer = new ServiceCatalogImporter(gateway);
        var outcome = await importer.RollbackAsync(CancellationToken.None);
        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("rollback", captured!["action"]?.GetValue<string>());
    }
}