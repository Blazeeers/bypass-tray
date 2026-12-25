using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Сценарий экрана «Сеть»: audit-предпросмотр (dry_run), apply с expected_config_rev,
/// rollback, guard.arm → «только Linux», system.elevated → права, droute → FEATURE_UNAVAILABLE.
/// </summary>
public class NetworkModelTests
{
    private static (NetworkModel Model, FakeGateway Gateway) CreateWith(FakeGateway gateway) =>
        (new NetworkModel(gateway, new CallJournal()), gateway);

    [Fact]
    public async Task Refresh_ParsesNetworksAndRoutes()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "networks.list" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["current"] = "home",
                    ["networks"] = new JsonObject
                    {
                        ["home"] = new JsonObject { ["strategy"] = "remember", ["note"] = "домашняя" },
                    },
                }),
                "routes.list" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["overrides"] = new JsonArray(new JsonObject
                    {
                        ["domain"] = "example.com",
                        ["path"] = "vpn",
                        ["source"] = "profile",
                    }),
                    ["effective"] = new JsonObject { ["example.com"] = "vpn" },
                    ["last_audit_ms"] = 12345,
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var (model, _) = CreateWith(gateway);
        var (networks, routes) = await model.RefreshAsync(CancellationToken.None);
        Assert.Contains("current: home", networks);
        Assert.Contains("home: remember", networks);
        Assert.Contains("example.com → vpn", routes);
        Assert.Contains("last_audit_ms: 12345", routes);
    }

    [Fact]
    public async Task Audit_DryRun_ReturnsDiffRows_NoApply()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "routes.audit" => Task.FromResult<JsonNode?>(new JsonObject { ["job_id"] = "job-a", ["state"] = "queued" }),
                "jobs.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["job_id"] = "job-a",
                    ["state"] = "succeeded",
                    ["result"] = new JsonObject
                    {
                        ["verdicts"] = new JsonArray(new JsonObject
                        {
                            ["domain"] = "example.com",
                            ["direct_ok"] = true,
                            ["direct_detail"] = "ok",
                            ["proxy_ok"] = false,
                            ["proxy_checked"] = true,
                        }),
                        ["changed"] = new JsonArray("example.com"),
                        ["applied"] = false,
                    },
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.AuditAsync(dryRun: true, full: false, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Single(result.Rows);
        Assert.Equal("example.com", result.Rows[0].Domain);
        Assert.False(result.Applied);
        var audit = gateway.Calls.Single(c => c.Method == "routes.audit");
        Assert.Equal(true, audit.Parameters?["dry_run"]?.GetValue<bool>());
        Assert.NotNull(audit.Parameters?["operation_id"]);
        Assert.Equal(0, gateway.InvokeCount("routes.apply")); // предпросмотр не применяет
    }

    [Fact]
    public async Task Apply_SendsExpectedRev_ThenReReadsListAndAudit()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "routes.apply" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["restart"] = new JsonObject { ["status"] = "ok" },
                }),
                "routes.audit" => Task.FromResult<JsonNode?>(new JsonObject { ["job_id"] = "job-a2", ["state"] = "queued" }),
                "jobs.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["job_id"] = "job-a2",
                    ["state"] = "succeeded",
                    ["result"] = new JsonObject
                    {
                        ["verdicts"] = new JsonArray(),
                        ["changed"] = new JsonArray(),
                        ["applied"] = true,
                    },
                }),
                "networks.list" => Task.FromResult<JsonNode?>(new JsonObject { ["current"] = "home", ["networks"] = new JsonObject() }),
                "routes.list" => Task.FromResult<JsonNode?>(new JsonObject { ["overrides"] = new JsonArray(), ["last_audit_ms"] = 0 }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ApplyAsync(7, CancellationToken.None);
        Assert.True(result.Success);
        var apply = gateway.Calls.Single(c => c.Method == "routes.apply");
        Assert.Equal(7L, apply.Parameters?["expected_config_rev"]?.GetValue<long>());
        Assert.True(gateway.InvokeCount("routes.list") >= 1);  // перечитано после применения
        Assert.True(gateway.InvokeCount("routes.audit") >= 1); // audit после применения
    }

    [Fact]
    public async Task Rollback_SendsOperationId_ThenReReadsList()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "routes.rollback" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["rolled_back"] = true,
                    ["snapshots_left"] = 2,
                }),
                "networks.list" => Task.FromResult<JsonNode?>(new JsonObject { ["current"] = "home", ["networks"] = new JsonObject() }),
                "routes.list" => Task.FromResult<JsonNode?>(new JsonObject { ["overrides"] = new JsonArray(), ["last_audit_ms"] = 0 }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.RollbackAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("rolled_back: True", result.Message);
        var rollback = gateway.Calls.Single(c => c.Method == "routes.rollback");
        Assert.NotNull(rollback.Parameters?["operation_id"]);
        Assert.True(gateway.InvokeCount("routes.list") >= 1);
    }

    [Fact]
    public async Task GuardArm_FeatureUnavailable_ReportsLinuxOnly()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "guard.arm"
                ? Task.FromException<JsonNode?>(FeatureUnavailable("guard.arm недоступен на windows"))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.GuardArmAsync("inst-1", null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("только Linux", result.Error);
        Assert.Contains("не поддерживается", result.Error);
    }

    [Fact]
    public async Task Elevated_PermissionDenied_ReportsAdminRequired()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "system.elevated"
                ? Task.FromException<JsonNode?>(PermissionDenied())
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.ElevatedAsync("tun_create", "bypass", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("права администратора", result.Error);
    }

    [Fact]
    public async Task DrouteInstall_FeatureUnavailable_ReportsUnsupportedBuild()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "droute.install"
                ? Task.FromException<JsonNode?>(FeatureUnavailable("адаптер DRoute не подключён"))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var (model, _) = CreateWith(gateway);
        var result = await model.DrouteInstallAsync(CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("не поддерживается этой сборкой", result.Error);
    }

    [Fact]
    public async Task Elevated_InvalidOperation_RejectedLocally()
    {
        var gateway = new FakeGateway();
        var (model, _) = CreateWith(gateway);
        var result = await model.ElevatedAsync("reboot", "x", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(0, gateway.InvokeCount("system.elevated"));
    }

    private static CoreCallException FeatureUnavailable(string message) =>
        new(new BypassTray.Application.Core.CoreErrorInfo(
            -32011, "FEATURE_UNAVAILABLE", message,
            BypassTray.Application.Core.CoreErrorCategory.FeatureUnavailable, null, null, null));

    private static CoreCallException PermissionDenied() =>
        new(new BypassTray.Application.Core.CoreErrorInfo(
            -32004, "PERMISSION_DENIED", "нужны права",
            BypassTray.Application.Core.CoreErrorCategory.PermissionDenied, null, null, null));
}