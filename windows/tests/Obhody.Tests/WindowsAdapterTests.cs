using System.Text.Json;
using Obhody.Domain;
using Obhody.Windows;
using Xunit;

namespace Obhody.Tests;

public class EndpointLocatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obhody-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ValidEndpointIsLocated()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "endpoint.json"),
            """{"transport":"tcp","host":"127.0.0.1","port":4310,"token":"secret-token"}""");

        var info = EndpointLocator.TryLocate(_dir);
        Assert.NotNull(info);
        Assert.Equal(4310, info!.Port);
        Assert.Equal("127.0.0.1", info.Host);
    }

    [Fact]
    public void NonLoopbackHostIsRejected()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "endpoint.json"),
            """{"transport":"tcp","host":"10.0.0.5","port":4310,"token":"t"}""");

        Assert.Null(EndpointLocator.TryLocate(_dir));
    }

    [Fact]
    public void CorruptEndpointIsRejected()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "endpoint.json"), "{broken");
        Assert.Null(EndpointLocator.TryLocate(_dir));
    }

    [Fact]
    public void MissingEndpointIsRejected() =>
        Assert.Null(EndpointLocator.TryLocate(Path.Combine(Path.GetTempPath(), "obhody-missing-" + Guid.NewGuid().ToString("N"))));
}

public class SnapshotMapperTests
{
    [Fact]
    public void StateGetResponseIsMapped()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-9",
            event_seq = 42,
            data = new
            {
                config_rev = 5,
                catalog_rev = 3,
                connection = new
                {
                    desired = "on",
                    actual = "running",
                    selected = "node-a",
                    applied_node = "node-a",
                    pending_node = "node-b",
                },
                catalog = new
                {
                    rev = 3,
                    nodes = new[]
                    {
                        new { id = "node-a", name = "Сервер A", endpoint = (string?)null },
                        new { id = "node-b", name = "Сервер B", endpoint = (string?)"1.2.3.4:443" },
                    },
                },
            },
        });

        var snapshot = SnapshotMapper.MapStateGet(json);

        Assert.Equal("inst-9", snapshot.InstanceId);
        Assert.Equal(42, snapshot.EventSeq);
        Assert.Equal(5, snapshot.ConfigRev);
        Assert.Equal(SessionState.Running, snapshot.Session);
        Assert.Equal("node-a", snapshot.ActiveNode);
        Assert.Equal("node-a", snapshot.AppliedNode);
        Assert.Equal("node-b", snapshot.PendingNode);
        Assert.Equal(2, snapshot.Nodes.Count);
        Assert.True(snapshot.Nodes[1].EndpointVisible);
        Assert.True(snapshot.HasPendingNode);
    }

    [Fact]
    public void UnknownSessionValueFallsBackToStopped()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-1",
            event_seq = 1,
            data = new { connection = new { actual = "something-new" } },
        });

        var snapshot = SnapshotMapper.MapStateGet(json);
        Assert.Equal(SessionState.Stopped, snapshot.Session);
    }

    [Fact]
    public void MissingCatalogYieldsEmptyNodes()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-1",
            event_seq = 1,
            data = new { connection = new { actual = "stopped" } },
        });

        Assert.Empty(SnapshotMapper.MapStateGet(json).Nodes);
    }
}