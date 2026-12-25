using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Управляемые часы для тестов TTL.</summary>
public sealed class MutableClock : IClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    public DateTimeOffset UtcNow => Now;
}

/// <summary>
/// Unit-тесты routing.action_required: токен не попадает в сериализованное
/// состояние, истечение TTL, allow_once/ignore/change_profile с фейковым шлюзом.
/// </summary>
public class RoutingActionRequiredTests
{
    private static CoreEvent Event(JsonObject data) =>
        new("instance-1", 42, "routing.action_required", data);

    private static JsonObject EventData(string token = "deadbeef-token") => new()
    {
        ["type"] = "routing.action_required",
        ["scope"] = "adaptive",
        ["reason"] = "quality_degraded",
        ["blocked_by"] = "ask_before_switch",
        ["allowed_actions"] = new JsonArray("allow_once", "change_profile", "ignore"),
        ["token"] = token,
        ["policy_revision"] = "rev-1",
        ["generation"] = "gen-2",
        ["expires_at_ms"] = DateTimeOffset.UtcNow.AddSeconds(120).ToUnixTimeMilliseconds(),
        ["host"] = "game.example",
        ["port"] = 10830,
        ["protocol"] = "udp",
        ["old_decision"] = "direct",
        ["new_decision"] = "proxy",
    };

    [Fact]
    public void Token_NotInSerializedState()
    {
        var controller = new RoutingActionRequiredController(new FakeGateway(), new SystemClock());
        controller.OnCoreEvent(Event(EventData("secret-token-123")));

        var card = controller.Current;
        Assert.NotNull(card);
        Assert.Equal("secret-token-123", card!.Token); // токен есть в памяти
        var json = card.ToJsonObject().ToJsonString(null);
        Assert.DoesNotContain("secret-token-123", json);
        Assert.DoesNotContain("secret-token-123", card.Display);
        Assert.DoesNotContain("secret-token-123", card.ToString());
    }

    [Fact]
    public void OtherTopic_Ignored()
    {
        var controller = new RoutingActionRequiredController(new FakeGateway(), new SystemClock());
        controller.OnCoreEvent(new CoreEvent("instance-1", 1, "node.changed", new JsonObject()));
        Assert.Null(controller.Current);
    }

    [Fact]
    public async Task Expired_Ttl_RemovesCardAndReloadsState()
    {
        var clock = new MutableClock();
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, parameters) => method switch
        {
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "p" }),
            _ => throw new InvalidOperationException(method),
        };
        var controller = new RoutingActionRequiredController(gateway, clock);

        var data = EventData();
        data["expires_at_ms"] = clock.Now.AddSeconds(-1).ToUnixTimeMilliseconds(); // уже истёк
        controller.OnCoreEvent(Event(data));
        Assert.NotNull(controller.Current);
        Assert.True(controller.IsExpired());

        var message = await controller.ExpireAsync(CancellationToken.None);
        Assert.Null(controller.Current);
        Assert.Contains("устарел", message);
        Assert.Contains("routing_active: p", message);
        Assert.Equal(1, gateway.InvokeCount("routing.state"));
    }

    [Fact]
    public async Task Respond_AllowOnce_SendsToken()
    {
        var gateway = new FakeGateway();
        JsonObject? captured = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "routing.respond")
            {
                captured = parameters;
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "accepted" });
            }
            throw new InvalidOperationException(method);
        };
        var controller = new RoutingActionRequiredController(gateway, new SystemClock());
        controller.OnCoreEvent(Event(EventData()));

        var outcome = await controller.RespondAsync("allow_once", null, null, CancellationToken.None);
        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("allow_once", captured!["action"]?.GetValue<string>());
        Assert.Equal("deadbeef-token", captured["token"]?.GetValue<string>());
        Assert.Null(controller.Current); // карточка снята после ответа
    }

    [Fact]
    public async Task Respond_Ignore_WithoutToken_StillSends()
    {
        var gateway = new FakeGateway();
        JsonObject? captured = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "routing.respond")
            {
                captured = parameters;
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "ignored" });
            }
            throw new InvalidOperationException(method);
        };
        var controller = new RoutingActionRequiredController(gateway, new SystemClock());
        var data = EventData();
        data.Remove("token"); // мягкое ограничение без токена
        controller.OnCoreEvent(Event(data));

        var outcome = await controller.RespondAsync("ignore", null, null, CancellationToken.None);
        Assert.True(outcome.Success);
        Assert.False(captured!.ContainsKey("token"), "токена нет — в патч не кладём");
    }

    [Fact]
    public async Task Respond_ChangeProfile_RequiresPatchAndNoModules()
    {
        var gateway = new FakeGateway();
        JsonObject? captured = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "routing.respond")
            {
                captured = parameters;
                return Task.FromResult<JsonNode?>(new JsonObject { ["status"] = "applied", ["config_rev"] = 5 });
            }
            throw new InvalidOperationException(method);
        };
        var controller = new RoutingActionRequiredController(gateway, new SystemClock());
        controller.OnCoreEvent(Event(EventData()));

        var noPatch = await controller.RespondAsync("change_profile", null, null, CancellationToken.None);
        Assert.False(noPatch.Success);
        Assert.Contains("patch", noPatch.Message);

        var patch = new JsonObject { ["routing_active"] = "gaming" };
        var outcome = await controller.RespondAsync("change_profile", patch, 5, CancellationToken.None);
        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("change_profile", captured!["action"]?.GetValue<string>());
        Assert.Equal(5L, captured["expected_config_rev"]!.GetValue<long>());
        Assert.Equal("gaming", captured["patch"]!["routing_active"]!.GetValue<string>());
        Assert.All(gateway.Calls, call => Assert.DoesNotContain("modules", call.Method));
    }

    [Fact]
    public async Task Respond_ActionNotAllowed_Rejected()
    {
        var gateway = new FakeGateway();
        var controller = new RoutingActionRequiredController(gateway, new SystemClock());
        var data = EventData();
        data["allowed_actions"] = new JsonArray("ignore"); // только ignore
        controller.OnCoreEvent(Event(data));

        var outcome = await controller.RespondAsync("allow_once", null, null, CancellationToken.None);
        Assert.False(outcome.Success);
        Assert.Contains("не разрешено", outcome.Message);
    }

    [Fact]
    public void ReasonAndBlockedBy_Russian()
    {
        Assert.Contains("деградация", RoutingActionRequiredController.ReasonText("quality_degraded"));
        Assert.Contains("найден лучший", RoutingActionRequiredController.ReasonText("quality_rank"));
        Assert.Contains("подтверждение", RoutingActionRequiredController.BlockedByText("ask_before_switch"));
        Assert.Contains("бюджет", RoutingActionRequiredController.BlockedByText("switch_budget_exhausted"));
    }
}