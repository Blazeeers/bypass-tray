using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Цикл «Проверить»: шаги с промежуточным статусом, отмена, ошибка шага останавливает цикл.</summary>
public class ModuleCheckRunnerTests
{
    private static FakeGateway GatewayWith(Func<string, JsonObject?, Task<JsonNode?>> handler) => new() { InvokeHandler = handler };

    private static Task<JsonNode?> Json(string text) => Task.FromResult<JsonNode?>(JsonNode.Parse(text));

    private static Task<JsonNode?> ModuleOk(string id = "tg-ws-proxy", bool enabled = true) =>
        Json($$"""{ "id": "{{id}}", "version": "1.0", "kind": "service", "enabled": {{enabled.ToString().ToLowerInvariant()}}, "status": "ready", "revision": 1 }""");

    private static ModuleCheckOptions Options(bool confirmEnable = true) => new(
        ProfileId: null,
        KitDir: null,
        ConfirmEnable: (_, _) => Task.FromResult(confirmEnable),
        AppProbe: null);

    [Fact]
    public async Task FullCycle_StepsInOrder_Ok()
    {
        var gateway = GatewayWith((method, _) => method switch
        {
            "modules.list" => Json("""{"count":1,"modules":[{"id":"tg-ws-proxy","enabled":true,"status":"ready"}]}"""),
            "modules.get" => ModuleOk(),
            "modules.plan" => Json("""{"plan":[{"id":"tg-ws-proxy","action":"none","status":"ready","requires":[],"conflicts":[]}],"checksum":"x","effects":false}"""),
            "modules.profiles.list" => Json("""{"count":0,"profiles":[]}"""),
            "modules.runtime.start" => Json("""{"module_id":"tg-ws-proxy","observed":"running"}"""),
            "modules.runtime.status" => Json("""{"count":1,"modules":[{"module_id":"tg-ws-proxy","observed":"running","readiness":"ready"}]}"""),
            _ => Task.FromResult<JsonNode?>(null),
        });

        var runner = new ModuleCheckRunner(gateway);
        var outcome = await runner.RunAsync("tg-ws-proxy", Options(), null, CancellationToken.None);

        Assert.Equal(ModuleCheckStepStatus.Ok, outcome.FinalStatus);
        // Порядок шагов: list → get → plan → apply(пропуск) → get → enable(пропуск) → profiles.list → validate/select(пропуск) → start → status → проба(наблюдение).
        Assert.Equal("modules.list", outcome.Steps[0].Name);
        Assert.Equal("modules.get", outcome.Steps[1].Name);
        Assert.Contains(outcome.Steps, s => s.Name.StartsWith("updater.modules.apply") && s.Status == ModuleCheckStepStatus.Skipped);
        Assert.Contains(outcome.Steps, s => s.Name.StartsWith("modules.enable") && s.Status == ModuleCheckStepStatus.Skipped);
        Assert.Contains(outcome.Steps, s => s.Name == "modules.runtime.start" && s.Status == ModuleCheckStepStatus.Ok);
        Assert.Contains(outcome.Steps, s => s.Name == "прикладная проба" && s.Status == ModuleCheckStepStatus.Skipped
            && s.Message.Contains("наблюдение"));
    }

    [Fact]
    public async Task StepError_HaltsCycle_RemainingSkipped()
    {
        var gateway = GatewayWith((method, _) => method switch
        {
            "modules.plan" => Task.FromException<JsonNode?>(new InvalidOperationException("план недоступен")),
            "modules.list" => Json("""{"count":1,"modules":[{"id":"x","enabled":true}]}"""),
            "modules.get" => ModuleOk("x"),
            _ => Task.FromResult<JsonNode?>(null),
        });

        var runner = new ModuleCheckRunner(gateway);
        var outcome = await runner.RunAsync("x", Options(), null, CancellationToken.None);

        Assert.Equal(ModuleCheckStepStatus.Failed, outcome.FinalStatus);
        var planStep = outcome.Steps.Single(s => s.Name.StartsWith("modules.plan"));
        Assert.Equal(ModuleCheckStepStatus.Failed, planStep.Status);
        // Остальные шаги после ошибки — skipped с явной причиной.
        Assert.All(outcome.Steps.Where(s => s.Index > planStep.Index),
            s => Assert.Equal(ModuleCheckStepStatus.Skipped, s.Status));
    }

    [Fact]
    public async Task Cancellation_StepCancelled_OutcomeCancelled()
    {
        var cts = new CancellationTokenSource();
        var gateway = GatewayWith((method, _) =>
        {
            if (method == "modules.list")
            {
                cts.Cancel(); // отмена во время первого шага
                return Json("""{"count":1,"modules":[{"id":"x","enabled":true}]}""");
            }
            return Task.FromResult<JsonNode?>(null);
        });

        var runner = new ModuleCheckRunner(gateway);
        var outcome = await runner.RunAsync("x", Options(), null, cts.Token);

        Assert.Equal(ModuleCheckStepStatus.Cancelled, outcome.FinalStatus);
        Assert.Contains(outcome.Steps, s => s.Status == ModuleCheckStepStatus.Cancelled);
    }

    [Fact]
    public async Task Enable_NotEnabled_WithoutConfirmation_Skipped()
    {
        var gateway = GatewayWith((method, _) => method switch
        {
            "modules.list" => Json("""{"count":1,"modules":[{"id":"x","enabled":false}]}"""),
            "modules.get" => ModuleOk("x", enabled: false),
            "modules.plan" => Json("""{"plan":[],"checksum":"x","effects":false}"""),
            "modules.profiles.list" => Json("""{"count":0,"profiles":[]}"""),
            "modules.runtime.start" => Json("""{"observed":"running"}"""),
            "modules.runtime.status" => Json("""{"count":1,"modules":[{"module_id":"x","observed":"running"}]}"""),
            _ => Task.FromResult<JsonNode?>(null),
        });

        var runner = new ModuleCheckRunner(gateway);
        // Подтверждения нет — enable не вызывается (молчаливое включение запрещено).
        var outcome = await runner.RunAsync("x", Options(confirmEnable: false), null, CancellationToken.None);

        Assert.DoesNotContain(gateway.Calls, c => c.Method == "modules.enable");
        Assert.Contains(outcome.Steps, s => s.Name.StartsWith("modules.enable") && s.Status == ModuleCheckStepStatus.Skipped);
    }

    [Fact]
    public async Task Enable_Confirmed_Called()
    {
        var gateway = GatewayWith((method, _) => method switch
        {
            "modules.list" => Json("""{"count":1,"modules":[{"id":"x","enabled":false}]}"""),
            "modules.get" => ModuleOk("x", enabled: false),
            "modules.plan" => Json("""{"plan":[],"checksum":"x","effects":false}"""),
            "modules.profiles.list" => Json("""{"count":0,"profiles":[]}"""),
            "modules.runtime.start" => Json("""{"observed":"running"}"""),
            "modules.runtime.status" => Json("""{"count":1,"modules":[{"module_id":"x","observed":"running"}]}"""),
            _ => Task.FromResult<JsonNode?>(null),
        });

        var runner = new ModuleCheckRunner(gateway);
        await runner.RunAsync("x", Options(confirmEnable: true), null, CancellationToken.None);
        Assert.Equal(1, gateway.InvokeCount("modules.enable"));
    }
}