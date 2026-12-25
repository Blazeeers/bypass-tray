using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Сценарий экрана «Проверки»: запуск checks.run (очередь jobs, BUSY), отмена jobs.cancel,
/// health.get/health.run, reachability.status/explain/reset, валидация целей и host.
/// </summary>
public class ChecksModelTests
{
    private static (ChecksModel Model, FakeGateway Gateway, CallJournal Journal) Create()
    {
        var gateway = new FakeGateway();
        var journal = new CallJournal();
        return (new ChecksModel(gateway, journal), gateway, journal);
    }

    [Fact]
    public async Task RunChecks_EmptyTargets_ClientError_NoRpc()
    {
        var (model, gateway, _) = Create();
        var result = await model.RunChecksAsync([], CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("targets", result.Error);
        Assert.Equal(0, gateway.InvokeCount("checks.run"));
    }

    [Fact]
    public async Task RunChecks_NonHttpTarget_Rejected()
    {
        var (model, gateway, _) = Create();
        var result = await model.RunChecksAsync(["ftp://example.com"], CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(0, gateway.InvokeCount("checks.run"));
    }

    [Fact]
    public async Task RunChecks_Queued_ThenSucceeded_PollsJobsGet()
    {
        var (model, gateway, _) = Create();
        var jobPolls = 0;
        gateway.InvokeHandler = (method, _) => method switch
        {
            "checks.run" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["job_id"] = "job-1",
                ["state"] = "queued",
            }),
            "jobs.get" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["job_id"] = "job-1",
                ["state"] = Interlocked.Increment(ref jobPolls) >= 2 ? "succeeded" : "running",
                ["result"] = new JsonObject
                {
                    ["targets"] = new JsonArray(new JsonObject
                    {
                        ["url"] = "https://example.com/probe",
                        ["ok"] = true,
                        ["elapsed_ms"] = 42,
                    }),
                },
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };

        var result = await model.RunChecksAsync(["https://example.com/probe"], CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("job-1", result.JobId);
        Assert.Contains("https://example.com/probe", result.Summary);
        Assert.True(gateway.InvokeCount("checks.run") >= 1);
        Assert.True(gateway.InvokeCount("jobs.get") >= 2);
    }

    [Fact]
    public async Task RunChecks_Busy_ReturnsBusyMessage()
    {
        var (model, gateway, _) = Create();
        gateway.InvokeHandler = (method, _) => method == "checks.run"
            ? Task.FromException<JsonNode?>(FakeGateway.BusyWithMissing())
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

        var result = await model.RunChecksAsync(["https://example.com"], CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("BUSY", result.Error);
    }

    [Fact]
    public async Task CancelJob_SendsJobsCancelWithJobId()
    {
        var (model, gateway, _) = Create();
        var message = await model.CancelJobAsync("job-9", CancellationToken.None);
        Assert.Contains("job-9", message);
        var call = gateway.Calls.Single(c => c.Method == "jobs.cancel");
        Assert.Equal("job-9", call.Parameters?["job_id"]?.GetValue<string>());
    }

    [Fact]
    public async Task HealthGet_ParsesReportItems()
    {
        var (model, gateway, _) = Create();
        gateway.InvokeHandler = (method, _) => method == "health.get"
            ? Task.FromResult<JsonNode?>(new JsonObject
            {
                ["report"] = new JsonObject
                {
                    ["dns"] = new JsonObject { ["status"] = "ok", ["detail"] = "42ms" },
                    ["tun"] = new JsonObject { ["status"] = "bad", ["detail"] = "нет прав" },
                },
            })
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

        var items = await model.GetHealthAsync(CancellationToken.None);
        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.Id == "dns" && i.Status == "ok");
        Assert.Contains(items, i => i.Id == "tun" && i.Status == "bad");
    }

    [Fact]
    public async Task RunHealth_SendsOperationId_ThenHealthGet()
    {
        var (model, gateway, _) = Create();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "health.run" => Task.FromResult<JsonNode?>(new JsonObject { ["job_id"] = "job-h", ["state"] = "queued" }),
            "jobs.get" => Task.FromResult<JsonNode?>(new JsonObject { ["job_id"] = "job-h", ["state"] = "succeeded" }),
            "health.get" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["report"] = new JsonObject { ["dns"] = new JsonObject { ["status"] = "ok" } },
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };

        var result = await model.RunHealthAsync(null, CancellationToken.None);
        Assert.True(result.Success);
        var run = gateway.Calls.Single(c => c.Method == "health.run");
        Assert.NotNull(run.Parameters?["operation_id"]); // operation_id создан до отправки
    }

    [Fact]
    public async Task ReachabilityStatus_ParsesFields()
    {
        var (model, gateway, _) = Create();
        gateway.InvokeHandler = (method, _) => method == "reachability.status"
            ? Task.FromResult<JsonNode?>(new JsonObject
            {
                ["mode"] = "auto",
                ["effective_mode"] = "auto",
                ["generation"] = 7,
                ["cache_size"] = 3,
                ["active_tcp"] = 2,
                ["active_udp"] = 1,
                ["automation"] = new JsonObject { ["preset"] = "automatic", ["budget_bytes"] = 1024 },
            })
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

        var status = await model.GetReachabilityStatusAsync(CancellationToken.None);
        Assert.Null(status.Error);
        Assert.Equal("auto", status.Mode);
        Assert.Equal(7, status.Generation);
        Assert.Equal(2, status.ActiveTcp);
        Assert.Equal("automatic", status.AutomationPreset);
        Assert.Contains("generation: 7", status.Display);
    }

    [Theory]
    [InlineData("", "443", "tcp")]
    [InlineData("bad host", "443", "tcp")]
    [InlineData("example.com", "0", "tcp")]
    [InlineData("example.com", "70000", "tcp")]
    [InlineData("example.com", "443", "quic")]
    public async Task Explain_InvalidInput_NoRpc(string host, string port, string transport)
    {
        var (model, gateway, _) = Create();
        var result = await model.ExplainAsync(host, port, transport, null, null, CancellationToken.None);
        Assert.NotNull(result.Error);
        Assert.Equal(0, gateway.InvokeCount("reachability.explain"));
    }

    [Fact]
    public async Task Explain_ValidTarget_ParsesResponse()
    {
        var (model, gateway, _) = Create();
        gateway.InvokeHandler = (method, _) => method == "reachability.explain"
            ? Task.FromResult<JsonNode?>(new JsonObject
            {
                ["route"] = "vpn",
                ["reason"] = "правило профиля",
                ["confidence"] = "high",
                ["age_ms"] = 100,
                ["ttl_ms"] = 5000,
            })
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });

        var result = await model.ExplainAsync("example.com", "443", "tcp", null, null, CancellationToken.None);
        Assert.Null(result.Error);
        Assert.Equal("vpn", result.Route);
        Assert.Contains("путь: vpn", result.Display);
        Assert.Contains("Нет данных", result.Display); // отсутствующие поля — «Нет данных»
    }

    [Fact]
    public async Task Reset_SendsReset_ThenReReadsStatus()
    {
        var (model, gateway, _) = Create();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "reachability.reset" => Task.FromResult<JsonNode?>(new JsonObject { ["scope"] = "all" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "auto" }),
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };

        var (message, status) = await model.ResetAsync(null, 5, CancellationToken.None);
        Assert.Contains("сброшен", message);
        Assert.Equal("auto", status.Mode);
        var reset = gateway.Calls.Single(c => c.Method == "reachability.reset");
        Assert.NotNull(reset.Parameters?["operation_id"]);
        Assert.Equal(5L, reset.Parameters?["expected_config_rev"]?.GetValue<long>());
        Assert.True(gateway.InvokeCount("reachability.status") >= 1); // статус перечитан после сброса
    }

    [Fact]
    public void Journal_RecordsCalls()
    {
        var (model, gateway, journal) = Create();
        gateway.InvokeHandler = (method, _) => method == "health.get"
            ? Task.FromResult<JsonNode?>(new JsonObject { ["report"] = new JsonObject() })
            : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        _ = model.GetHealthAsync(CancellationToken.None);
        Assert.NotNull(journal.LastFor("health.get"));
        Assert.True(journal.LastFor("health.get")!.Ok);
    }
}