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
    // Контрактный тест по ответу, записанному с живого демона 16de836
    // (обезличенные синтетические узлы): state.get отдаёт active_node/
    // applied_node на уровне data, ревизию — в revision, каталог — в data.catalog.
    [Fact]
    public void LiveStateGetFormatIsMapped()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            instance_id = "be043394f2b815ac",
            event_seq = 4,
            revision = 2,
            data = new
            {
                active_node = "node-a",
                active_profile = "main",
                applied_node = "node-a",
                catalog = new
                {
                    rev = 1,
                    nodes = new[]
                    {
                        new { id = "node-a", name = "Сервер A" },
                        new { id = "node-b", name = "Сервер B" },
                    },
                },
            },
        });

        var snapshot = SnapshotMapper.MapStateGet(json);

        Assert.Equal("be043394f2b815ac", snapshot.InstanceId);
        Assert.Equal(4, snapshot.EventSeq);
        Assert.Equal(2, snapshot.ConfigRev);
        Assert.Equal(1, snapshot.CatalogRev);
        Assert.Equal("node-a", snapshot.ActiveNode);
        Assert.Equal("node-a", snapshot.AppliedNode);
        Assert.Null(snapshot.PendingNode);
        Assert.Equal("main", snapshot.ActiveProfile);
        Assert.Equal(2, snapshot.Nodes.Count);
    }

    [Fact]
    public void MinimalSchemaConnectionFormatIsMapped()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-9",
            seq = 7,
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
            },
        });

        var snapshot = SnapshotMapper.MapStateGet(json);

        Assert.Equal(5, snapshot.ConfigRev);
        Assert.Equal(3, snapshot.CatalogRev);
        Assert.Equal("node-b", snapshot.PendingNode);
        Assert.Equal(7, snapshot.EventSeq);
    }

    [Fact]
    public void HealthSessionStateIsApplied()
    {
        var snapshot = SnapshotMapper.MapStateGet(JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-1",
            event_seq = 1,
            data = new { },
        }));

        var health = JsonSerializer.SerializeToElement(new
        {
            status = "ok",
            session = new
            {
                state = "degraded",
                generation = 3,
                observation = "worker_unavailable",
                reason = "исполнитель недоступен",
            },
        });

        var merged = SnapshotMapper.ApplyHealth(snapshot, health);

        Assert.Equal(SessionState.Degraded, merged.Session);
        Assert.Equal(3, merged.Generation);
        Assert.Equal(SessionObservation.WorkerUnavailable, merged.Observation);
    }

    [Fact]
    public void UnknownSessionValueFallsBackToStopped()
    {
        var health = JsonSerializer.SerializeToElement(new
        {
            session = new { state = "something-new", generation = 1 },
        });

        var snapshot = SnapshotMapper.MapStateGet(JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-1",
            event_seq = 1,
            data = new { },
        }));

        Assert.Equal(SessionState.Stopped, SnapshotMapper.ApplyHealth(snapshot, health).Session);
    }

    [Fact]
    public void MissingCatalogYieldsEmptyNodes()
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            instance_id = "inst-1",
            event_seq = 1,
            data = new { },
        });

        Assert.Empty(SnapshotMapper.MapStateGet(json).Nodes);
    }
}