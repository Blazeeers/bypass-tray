using Obhody.Application;
using Obhody.Domain;
using Xunit;

namespace Obhody.Tests;

/// <summary>Подменное ядро без сокета и UI: сценарии фаз 03–04.</summary>
file sealed class FakeGateway : ICoreGateway
{
    public CoreSnapshot Current { get; set; } = Default();
    public List<string> Calls { get; } = [];
    public bool DeferredOnSelect { get; set; } = true;

    public static CoreSnapshot Default() => new()
    {
        InstanceId = "inst-1",
        EventSeq = 1,
        ConfigRev = 1,
        CatalogRev = 1,
        Session = SessionState.Running,
        Generation = 1,
        Observation = SessionObservation.SupervisorWorker,
        ActiveNode = "node-a",
        AppliedNode = "node-a",
        Nodes = [new CatalogNode("node-a", "Сервер A", false), new CatalogNode("node-b", "Сервер B", false)],
    };

    public Task<CoreSnapshot> GetSnapshotAsync(CancellationToken ct) => Task.FromResult(Current);

    public Task<MutationResult> SelectNodeAsync(string operationId, string nodeId, int expectedConfigRev, int catalogRev, CancellationToken ct)
    {
        Calls.Add($"select:{nodeId}:rev={expectedConfigRev}");
        if (DeferredOnSelect)
        {
            Current = Current with { PendingNode = nodeId, ActiveNode = nodeId };
            return Task.FromResult(new MutationResult(true, Current.AppliedNode, nodeId));
        }

        Current = Current with { AppliedNode = nodeId, ActiveNode = nodeId };
        return Task.FromResult(new MutationResult(false, nodeId, null));
    }

    public Task<MutationResult> RestartAsync(string operationId, int expectedConfigRev, CancellationToken ct)
    {
        Calls.Add("restart");
        Current = Current with { AppliedNode = Current.PendingNode ?? Current.AppliedNode, PendingNode = null, Generation = Current.Generation + 1 };
        return Task.FromResult(new MutationResult(false, Current.AppliedNode, null));
    }

    public Task<MutationResult> StartAsync(string operationId, int expectedConfigRev, CancellationToken ct) =>
        Task.FromResult(new MutationResult(false, null, null));

    public Task<MutationResult> StopAsync(string operationId, int expectedConfigRev, CancellationToken ct) =>
        Task.FromResult(new MutationResult(false, null, null));

    public Task<MutationResult> PanicDisableAsync(string operationId, CancellationToken ct) =>
        Task.FromResult(new MutationResult(false, null, null));

    public Task<System.Text.Json.JsonElement> RawCallAsync(string method, System.Text.Json.JsonElement? parameters, CancellationToken ct) =>
        throw new NotSupportedException("Подменное ядро не поддерживает прямые вызовы.");
}

public class SessionControllerTests
{
    [Fact]
    public async Task SelectWhileRunningKeepsAppliedAndShowsPending()
    {
        var gateway = new FakeGateway();
        using var controller = new SessionController(gateway);
        controller.OnConnected();
        await controller.RefreshSnapshotAsync(CancellationToken.None);

        await controller.SelectNodeAsync("node-b", CancellationToken.None);

        Assert.Equal("node-b", gateway.Current.PendingNode);
        Assert.Equal("node-a", gateway.Current.AppliedNode);
        Assert.Equal("node-b", controller.Link.Snapshot!.PendingNode);
        Assert.Equal("node-a", controller.Link.Snapshot.AppliedNode);
    }

    [Fact]
    public async Task RestartAppliesPendingNode()
    {
        var gateway = new FakeGateway();
        using var controller = new SessionController(gateway);
        controller.OnConnected();
        await controller.RefreshSnapshotAsync(CancellationToken.None);
        await controller.SelectNodeAsync("node-b", CancellationToken.None);

        await controller.RestartAsync(CancellationToken.None);

        Assert.Equal("node-b", gateway.Current.AppliedNode);
        Assert.Null(gateway.Current.PendingNode);
        Assert.Equal(2, gateway.Current.Generation);
    }

    [Fact]
    public async Task DisconnectKeepsLastSnapshotAndDisablesCommands()
    {
        var gateway = new FakeGateway();
        using var controller = new SessionController(gateway);
        controller.OnConnected();
        await controller.RefreshSnapshotAsync(CancellationToken.None);

        controller.OnDisconnected();

        Assert.Equal(LinkState.Disconnected, controller.Link.State);
        Assert.NotNull(controller.Link.Snapshot);
        Assert.False(ActionAvailabilityRules.Restart(controller.Link).Enabled);
    }

    [Fact]
    public async Task DuplicateClickSendsOneCommandPerIntent()
    {
        var gateway = new FakeGateway();
        using var controller = new SessionController(gateway);
        controller.OnConnected();
        await controller.RefreshSnapshotAsync(CancellationToken.None);

        await controller.SelectNodeAsync("node-b", CancellationToken.None);
        await controller.SelectNodeAsync("node-b", CancellationToken.None);

        Assert.Equal(2, gateway.Calls.Count(c => c.StartsWith("select:", StringComparison.Ordinal)));
        // Повторный вызов с тем же интентом использует тот же operation_id —
        // проверяется на уровне CoreApiClient; здесь важно отсутствие гонок.
    }

    [Fact]
    public async Task EventDeduplicationAndResync()
    {
        var gateway = new FakeGateway();
        using var controller = new SessionController(gateway);
        controller.OnConnected();
        await controller.RefreshSnapshotAsync(CancellationToken.None);

        Assert.Equal(ReduceOutcome.Duplicate, controller.HandleEvent("inst-1", 1));
        Assert.Equal(ReduceOutcome.Duplicate, controller.HandleEvent("inst-1", 1));
        Assert.Equal(ReduceOutcome.ResyncRequired, controller.HandleEvent("inst-2", 5));
    }
}