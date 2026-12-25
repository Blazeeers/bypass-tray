using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Graph;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Unit-тесты поставщика графа: один запрос в полёте, пауза вида со свежим снимком,
/// смена instance_id не смешивается со старыми наблюдениями, опрос только по запросу.
/// </summary>
public class GraphProviderTests
{
    private static JsonObject Connections(params string[] flowIds) =>
        new()
        {
            ["connections"] = new JsonArray([.. flowIds.Select(id => (JsonNode)new JsonObject
            {
                ["flow_id"] = id,
                ["target"] = "masked.example",
                ["port"] = 443,
                ["protocol"] = "tcp",
                ["upstream"] = "direct",
                ["rx_bytes"] = 100,
                ["tx_bytes"] = 50,
                ["age_ms"] = 1000,
                ["first_reply"] = true,
            })]),
            ["next_cursor"] = "",
        };

    private static FakeGateway ScriptedGateway()
    {
        var gateway = new FakeGateway();
        gateway.Snapshot = gateway.Snapshot with { InstanceId = "inst-1" };
        gateway.InvokeHandler = (method, _) => method switch
        {
            "connections.list" => Task.FromResult<JsonNode?>(Connections("f1", "f2")),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["effective_mode"] = "adaptive" }),
            "state.get" => Task.FromResult<JsonNode?>(new JsonObject { ["data"] = new JsonObject { ["capture"] = "tun" } }),
            "quality.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        return gateway;
    }

    [Fact]
    public async Task Refresh_BuildsModelFromRealMethodShapes()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);

        var model = provider.Current;
        Assert.NotNull(model);
        Assert.Equal("inst-1", model!.InstanceId); // из снимка FakeGateway
        Assert.Contains(model.Vertices, v => v.Kind == VertexKind.ProgramOrTarget);
        Assert.Contains(model.Vertices, v => v.Id == "capture" && v.Observed);
        Assert.Single(provider.Traffic); // один цикл опроса — одна точка ряда
    }

    [Fact]
    public async Task Refresh_SingleInFlight_NoOverlap()
    {
        var gateway = ScriptedGateway();
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        gateway.InvokeHandler = async (method, _) =>
        {
            if (method == "connections.list")
            {
                started.SetResult();
                await release.Task;
            }
            return await ScriptedGateway().InvokeHandler!(method, null);
        };

        var provider = new GraphProvider(gateway, new SystemClock());
        var first = provider.RefreshAsync(CancellationToken.None);
        await started.Task;
        var second = provider.RefreshAsync(CancellationToken.None); // второй вызов отбрасывается
        await second;
        release.SetResult();
        await first;

        Assert.Equal(1, gateway.InvokeCount("connections.list"));
    }

    [Fact]
    public async Task PauseView_ResumesWithFreshSnapshot()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        var pointsBefore = provider.Traffic.Count;

        provider.SetPaused(true);
        Assert.True(provider.IsPaused);
        await provider.RefreshAsync(CancellationToken.None); // ручной вызов работает
        var callsPaused = gateway.InvokeCount("connections.list");

        provider.SetPaused(false); // возврат из паузы: свежий снимок
        await Task.Delay(200); // асинхронный RefreshAsync из SetPaused

        Assert.False(provider.IsPaused);
        Assert.True(gateway.InvokeCount("connections.list") > callsPaused);
        Assert.True(provider.Traffic.Count <= pointsBefore + 2); // ряд не смешан со старым
    }

    [Fact]
    public async Task InstanceChange_ModelCarriesNewInstance_TrafficNotMixed()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        Assert.Equal("inst-1", provider.Current!.InstanceId);

        gateway.Snapshot = gateway.Snapshot with { InstanceId = "inst-2" };
        await provider.RefreshAsync(CancellationToken.None);
        Assert.Equal("inst-2", provider.Current!.InstanceId);
        // Ряд трафика начат заново: точки старого экземпляра не смешаны.
        Assert.Single(provider.Traffic);
    }

    [Fact]
    public async Task Filter_AppliedToModel_NotToDrawing()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, provider.Current!.Vertices.Count(v => v.Kind == VertexKind.ProgramOrTarget));

        provider.Filter = new GraphFilter(Protocol: "udp"); // потоки tcp — отфильтрованы
        var model = provider.Current!;
        Assert.DoesNotContain(model.Vertices, v => v.Kind == VertexKind.ProgramOrTarget);
        Assert.Contains(model.Vertices, v => v.Id == "capture"); // структурные вершины на месте
    }

    [Fact]
    public async Task CaptureAndDiff_BeforeAfter()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        var before = provider.CaptureForCompare();
        Assert.NotNull(before);

        var diff = provider.BuildDiff(before);
        Assert.Empty(diff.AddedVertices);
        Assert.Empty(diff.RemovedVertices);
    }
}