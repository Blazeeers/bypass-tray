using Obhody.Domain;
using Xunit;

namespace Obhody.Tests;

public class DomainTests
{
    private static CoreSnapshot Snapshot(
        string instanceId = "inst-1",
        long eventSeq = 5,
        SessionState session = SessionState.Running,
        string? activeNode = "node-a",
        string? appliedNode = "node-a",
        string? pendingNode = null) => new()
    {
        InstanceId = instanceId,
        EventSeq = eventSeq,
        ConfigRev = 3,
        CatalogRev = 2,
        Session = session,
        Generation = 7,
        Observation = SessionObservation.SupervisorWorker,
        ActiveNode = activeNode,
        AppliedNode = appliedNode,
        PendingNode = pendingNode,
        Nodes =
        [
            new CatalogNode("node-a", "Сервер A", false),
            new CatalogNode("node-b", "Сервер B", false),
        ],
    };

    [Fact]
    public void DuplicateEventIsIgnored()
    {
        var current = Snapshot(eventSeq: 10);
        var outcome = SnapshotReducer.ApplyEvent(current, "inst-1", 10, out _);
        Assert.Equal(ReduceOutcome.Duplicate, outcome);
    }

    [Fact]
    public void OlderEventIsDuplicate()
    {
        var current = Snapshot(eventSeq: 10);
        var outcome = SnapshotReducer.ApplyEvent(current, "inst-1", 9, out _);
        Assert.Equal(ReduceOutcome.Duplicate, outcome);
    }

    [Fact]
    public void InstanceChangeRequiresResync()
    {
        var current = Snapshot(instanceId: "inst-1");
        var outcome = SnapshotReducer.ApplyEvent(current, "inst-2", 11, out _);
        Assert.Equal(ReduceOutcome.ResyncRequired, outcome);
    }

    [Fact]
    public void NewerEventIsApplied()
    {
        var current = Snapshot(eventSeq: 10);
        var outcome = SnapshotReducer.ApplyEvent(current, "inst-1", 11, out _);
        Assert.Equal(ReduceOutcome.Applied, outcome);
    }

    [Fact]
    public void GraphShowsDeferredCaptionForPendingNode()
    {
        var snapshot = Snapshot(pendingNode: "node-b");
        var graph = GraphBuilder.Build(snapshot);

        Assert.Equal("После перезапуска → Сервер B", graph.DeferredCaption);
        var pendingEdge = graph.Nodes.First(n => n.Id == "node-b");
        Assert.Equal(PathStatus.Deferred, pendingEdge.Status);
        var appliedNode = graph.Nodes.First(n => n.Id == "node-a");
        Assert.Equal(PathStatus.Confirmed, appliedNode.Status);
    }

    [Fact]
    public void GraphWithoutPendingHasNoCaption()
    {
        var graph = GraphBuilder.Build(Snapshot());
        Assert.Null(graph.DeferredCaption);
    }

    [Fact]
    public void UnknownPendingNodeDoesNotProduceCaption()
    {
        var snapshot = Snapshot(pendingNode: "node-gone");
        var graph = GraphBuilder.Build(snapshot);
        Assert.Null(graph.DeferredCaption);
    }

    [Fact]
    public void RestartAppliesPendingNode()
    {
        // Новое поколение: applied_node = прежний pending_node, pending очищен.
        var afterRestart = Snapshot(appliedNode: "node-b", pendingNode: null);
        var graph = GraphBuilder.Build(afterRestart);

        Assert.Null(graph.DeferredCaption);
        Assert.Equal(PathStatus.Confirmed, graph.Nodes.First(n => n.Id == "node-b").Status);
        Assert.Equal("node-b", afterRestart.EffectiveWorkingNode);
    }

    [Fact]
    public void StoppedSessionFallsBackToActiveNode()
    {
        var snapshot = Snapshot(session: SessionState.Stopped, activeNode: "node-a", appliedNode: "node-a");
        Assert.Equal("node-a", snapshot.EffectiveWorkingNode);
    }

    [Fact]
    public void SelectNodeDisabledWithoutTransport()
    {
        var link = new SnapshotLink(LinkState.Disconnected, DateTimeOffset.UtcNow, Snapshot());
        var availability = ActionAvailabilityRules.SelectNode(link, "node-b");
        Assert.False(availability.Enabled);
        Assert.Equal("Нет связи с ядром", availability.DisabledReason);
    }

    [Fact]
    public void SelectNodeEnabledForKnownNodeWhenConnected()
    {
        var link = new SnapshotLink(LinkState.Connected, DateTimeOffset.UtcNow, Snapshot());
        Assert.True(ActionAvailabilityRules.SelectNode(link, "node-b").Enabled);
        Assert.False(ActionAvailabilityRules.SelectNode(link, "node-x").Enabled);
    }

    [Fact]
    public void PanicAvailableInAnyConnectedState()
    {
        var link = new SnapshotLink(LinkState.Connected, DateTimeOffset.UtcNow,
            Snapshot(session: SessionState.Degraded));
        Assert.True(ActionAvailabilityRules.PanicDisable(link).Enabled);
    }

    [Fact]
    public void StartOnlyFromStopped()
    {
        var running = new SnapshotLink(LinkState.Connected, DateTimeOffset.UtcNow, Snapshot());
        var stopped = new SnapshotLink(LinkState.Connected, DateTimeOffset.UtcNow,
            Snapshot(session: SessionState.Stopped));
        Assert.False(ActionAvailabilityRules.Start(running).Enabled);
        Assert.True(ActionAvailabilityRules.Start(stopped).Enabled);
    }
}