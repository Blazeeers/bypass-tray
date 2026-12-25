using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Логика сравнения zapret-стратегий: оба успешны / разница / неоднозначно → повтор пары.</summary>
public class ZapretCompareTests
{
    private static ZapretProbeResult Ok(int totalMs) => new(true, 10, 20, 30, totalMs - 60, totalMs, 200, null);
    private static ZapretProbeResult Fail() => new(false, null, null, null, null, null, null, "отказ соединения");
    private static Task<JsonNode?> Json(string text) => Task.FromResult<JsonNode?>(JsonNode.Parse(text));

    private static readonly IReadOnlyList<string> Targets = ["https://example.com/"];

    [Fact]
    public void NoTargets_NotComparable()
    {
        Assert.Equal(ZapretCompareOutcome.NoTargets,
            ZapretCompare.Decide(Ok(100), Ok(120), false, []));
    }

    [Fact]
    public void VpnActive_Ambiguous()
    {
        // VPN активен, влияние отдельным профилем отключить нельзя.
        Assert.Equal(ZapretCompareOutcome.Ambiguous,
            ZapretCompare.Decide(Ok(100), Ok(120), true, Targets));
        Assert.Contains("неоднозначно", ZapretCompare.Describe(ZapretCompareOutcome.Ambiguous));
    }

    [Fact]
    public void BothOk_SmallDiff_NoEffect()
    {
        Assert.Equal(ZapretCompareOutcome.BothOkNoEffect,
            ZapretCompare.Decide(Ok(100), Ok(120), false, Targets));
        Assert.Contains("эффект стратегии не установлен", ZapretCompare.Describe(ZapretCompareOutcome.BothOkNoEffect));
    }

    [Fact]
    public void BigDiff_Difference_RepeatPair()
    {
        Assert.Equal(ZapretCompareOutcome.Difference,
            ZapretCompare.Decide(Ok(100), Ok(2000), false, Targets));
    }

    [Fact]
    public void OneFailed_Failed()
    {
        Assert.Equal(ZapretCompareOutcome.Failed,
            ZapretCompare.Decide(Fail(), Ok(120), false, Targets));
        Assert.Equal(ZapretCompareOutcome.Failed,
            ZapretCompare.Decide(Ok(100), Fail(), false, Targets));
    }

    [Fact]
    public async Task Controller_RestoresStrategy_AfterProbe()
    {
        var calls = new List<string>();
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, parameters) =>
            {
                calls.Add(method);
                return method switch
                {
                    "modules.settings.get" => Json("""{"settings":{"profile_id":"strategy-a"}}"""),
                    "modules.runtime.stop" => Json("""{"observed":"stopped"}"""),
                    "modules.runtime.start" => Json("""{"observed":"running"}"""),
                    "modules.profiles.select" => Json("""{"revision":2}"""),
                    _ => Task.FromResult<JsonNode?>(null),
                };
            },
        };

        var controller = new ZapretCompareController(gateway)
        {
            Probe = (_, _) => Task.FromResult(Ok(100)),
        };
        var (outcome, text) = await controller.CompareAsync(Targets, vpnActive: false, "zapret2", CancellationToken.None);

        Assert.Equal(ZapretCompareOutcome.BothOkNoEffect, outcome);
        // Стратегия возвращена после пробы (profiles.select со прежней стратегией).
        var select = gateway.Calls.Single(c => c.Method == "modules.profiles.select");
        Assert.Equal("strategy-a", select.Parameters?["profile_id"]?.GetValue<string>());
        Assert.Contains("стратегия возвращена", text);
        // Пара замеров: выключенная + включённая обработка.
        Assert.Contains("выключенная обработка", text);
        Assert.Contains("включённая обработка", text);
    }

    [Fact]
    public async Task Controller_Difference_RepeatsPair()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "modules.settings.get" => Json("""{"settings":{"profile_id":"a"}}"""),
                "modules.runtime.stop" => Json("""{}"""),
                "modules.runtime.start" => Json("""{}"""),
                "modules.profiles.select" => Json("""{}"""),
                _ => Task.FromResult<JsonNode?>(null),
            },
        };

        int probeCount = 0;
        var controller = new ZapretCompareController(gateway)
        {
            Probe = (_, _) =>
            {
                probeCount++;
                // Чётные пробы (выключенная обработка) быстрые, нечётные (включённая) медленные — большая разница.
                return Task.FromResult(probeCount % 2 == 0 ? Ok(100) : Ok(3000));
            },
        };
        var (outcome, text) = await controller.CompareAsync(Targets, vpnActive: false, "zapret2", CancellationToken.None);

        Assert.Equal(ZapretCompareOutcome.Difference, outcome);
        Assert.Equal(4, probeCount); // пара + повтор пары
        Assert.Contains("повтор пары", text);
    }

    [Fact]
    public void SectionState_NotInstalled_InactiveWithReason()
    {
        var state = ZapretModel.Build(null, null, null, null);
        Assert.False(state.IsActive);
        Assert.Contains("не установлен", state.InactiveReason);
    }

    [Fact]
    public void SectionState_Installed_Active()
    {
        var getModule = JsonNode.Parse("""
        { "id": "zapret2", "version": "2.0", "source": "kit", "permissions": ["windivert"] }
        """)!.AsObject();
        var runtime = JsonNode.Parse("""
        {"count":1,"modules":[{"module_id":"zapret2","observed":"running","readiness":"degraded"}]}
        """)!.AsObject();
        var settings = JsonNode.Parse("""{"settings":{"profile_id":"tls16"}}""")!.AsObject();
        var profiles = JsonNode.Parse("""{"count":1,"profiles":[{"id":"tls16","compatible":true}]}""")!.AsObject();

        var state = ZapretModel.Build(getModule, runtime, settings, profiles);
        Assert.True(state.IsActive);
        Assert.Equal("tls16", state.Strategy);
        Assert.True(state.Running);
        Assert.Contains("zapret2", state.Display);
    }
}