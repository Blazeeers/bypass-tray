using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Unit-тесты панели «Режим» (automation): сборка представления из источников,
/// различие «пресет automatic» и «правило path=auto», разбор INVALID_PARAMS
/// (конфликт overrides с preset, legacy-настройки) без «исправлений»,
/// reset_overrides не сочетается с overrides.
/// </summary>
public class RoutingAutomationTests
{
    private static JsonObject SettingsFixture() => new()
    {
        ["settings"] = new JsonObject
        {
            ["automation"] = new JsonObject
            {
                ["version"] = 1,
                ["preset"] = "automatic",
                ["default_path"] = "direct",
                ["budget"] = "balanced",
                ["capture"] = "existing",
                ["pool"] = new JsonObject
                {
                    ["allow"] = new JsonArray("node-a", "node-b"),
                    ["max_ready"] = 2,
                },
            },
        },
        ["automation"] = new JsonObject
        {
            ["preset"] = "automatic",
            ["custom"] = false,
            ["switches"] = new JsonObject
            {
                ["unknown_destinations"] = new JsonObject { ["desired"] = true, ["effective"] = true, ["source"] = "preset", ["reason"] = "automatic" },
                ["active_checks"] = new JsonObject { ["desired"] = true, ["effective"] = true, ["source"] = "preset" },
                ["fallback"] = new JsonObject { ["desired"] = true, ["effective"] = true, ["source"] = "preset" },
                ["select_path"] = new JsonObject { ["desired"] = true, ["effective"] = true, ["source"] = "preset" },
            },
            ["budget_bytes"] = 10 * 1024 * 1024,
        },
        ["config_rev"] = 3,
    };

    private static JsonObject RoutingFixture() => new()
    {
        ["routing_active"] = "p",
        ["automation"] = new JsonObject
        {
            ["preset"] = "automatic",
            ["last_action"] = "switch_node",
            ["last_reason"] = "rank:quality",
            ["budget_bytes"] = 10 * 1024 * 1024,
        },
    };

    private static JsonObject ReachFixture() => new()
    {
        ["mode"] = "all_captured",
        ["effective_mode"] = "all_captured",
        ["automation"] = new JsonObject { ["preset"] = "automatic", ["custom"] = false },
        ["budget_bytes"] = 10 * 1024 * 1024,
    };

    [Fact]
    public void Build_ShowsPresetPathBudgetPool()
    {
        var view = AutomationModel.Build(SettingsFixture(), RoutingFixture(), ReachFixture());
        Assert.Contains("Режим автоматики: автоматический", view.SummaryText);
        Assert.Contains("default_path: direct", view.SummaryText);
        Assert.Contains("max_ready=2", view.SummaryText);
        Assert.Contains("node-a", view.SummaryText);
        Assert.Contains("10 МиБ", view.SummaryText);
        Assert.Contains("switch_node", view.SelfHealingText);
        Assert.Contains("unknown_destinations", view.SwitchesText);
    }

    [Fact]
    public void TunFull_EffectiveMode_LimitedDirectNote()
    {
        var reach = ReachFixture();
        reach["effective_mode"] = "tun_full";
        var view = AutomationModel.Build(SettingsFixture(), RoutingFixture(), reach);
        Assert.Contains("полный туннель", view.EffectiveModeText);
        Assert.Contains("новые соединения", view.EffectiveModeText);
    }

    [Fact]
    public void PresetAutomatic_NotSameAsRuleAuto()
    {
        // разные подписи, не связывать
        Assert.Equal("Режим автоматики: автоматический", AutomationModel.PresetLabel("automatic"));
        Assert.Equal("Правило: авто по проверкам", AutomationModel.RuleAutoLabel);
        Assert.Contains("отдельное понятие", AutomationModel.Build(SettingsFixture(), RoutingFixture(), ReachFixture()).SummaryText);
    }

    [Fact]
    public async Task Patch_ConflictWithPreset_ShowsCoreText()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, parameters) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(SettingsFixture()),
            "settings.patch" => throw new CoreCallException(
                new CoreErrorInfo(
                    -32602, "INVALID_PARAMS",
                    "Ядро: конфликт overrides с preset manual", CoreErrorCategory.InvalidParams,
                    null, null, null)),
            _ => throw new InvalidOperationException(method),
        };

        var editor = new RoutingAutomationEditor(gateway);
        var outcome = await editor.PatchAsync("manual", null, null, null, null, null,
            new JsonObject { ["select_path"] = true }, false, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("конфликт overrides с preset manual", outcome.Message); // текст ядра как есть
    }

    [Fact]
    public async Task Patch_ResetOverridesWithOverrides_RejectedLocally()
    {
        var gateway = new FakeGateway();
        var editor = new RoutingAutomationEditor(gateway);
        var outcome = await editor.PatchAsync("automatic", null, null, null, null, null,
            new JsonObject { ["select_path"] = false }, true, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("не сочетается", outcome.Message);
        Assert.Equal(0, gateway.InvokeCount("settings.patch"));
    }

    [Fact]
    public async Task Patch_SendsAutomationOnly_NoLegacyKeys()
    {
        var gateway = new FakeGateway();
        JsonObject? capturedPatch = null;
        gateway.InvokeHandler = (method, parameters) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(SettingsFixture()),
            "settings.patch" => Task.FromResult<JsonNode?>((JsonNode?)(capturedPatch = parameters)),
            _ => throw new InvalidOperationException(method),
        };

        var editor = new RoutingAutomationEditor(gateway);
        var outcome = await editor.PatchAsync("automatic", "proxy", "economy", 3, ["node-a"], "existing", null, false,
            CancellationToken.None);
        Assert.True(outcome.Success, outcome.Message);
        var patch = Assert.IsType<JsonObject>(capturedPatch!["patch"]);
        var automation = Assert.IsType<JsonObject>(patch["automation"]);
        Assert.Equal(1, automation["version"]!.GetValue<int>());
        Assert.Equal("automatic", automation["preset"]!.GetValue<string>());
        Assert.Equal("proxy", automation["default_path"]!.GetValue<string>());
        Assert.Equal(3, automation["pool"]!["max_ready"]!.GetValue<int>());
        Assert.False(patch.ContainsKey("reachability"), "legacy reachability.mode не пишется с automation");
        Assert.False(patch.ContainsKey("xray_stream_fallback"), "legacy xray_stream_fallback не пишется с automation");
    }

    [Fact]
    public async Task Patch_LegacyInvalidParams_TextPassedThrough()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, parameters) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(SettingsFixture()),
            "settings.patch" => throw new CoreCallException(
                new CoreErrorInfo(
                    -32602, "INVALID_PARAMS",
                    "Ядро: противоречие legacy reachability.mode и automation.preset",
                    CoreErrorCategory.InvalidParams, null, null, null)),
            _ => throw new InvalidOperationException(method),
        };

        var editor = new RoutingAutomationEditor(gateway);
        var outcome = await editor.PatchAsync("manual", null, null, null, null, null, null, false, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("противоречие legacy", outcome.Message);
    }
}