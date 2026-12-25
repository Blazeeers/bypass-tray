using System.Text.Json.Nodes;
using BypassTray.Ipc.Endpoint;
using Xunit;

namespace BypassTray.Unit;

public class EndpointTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayEndpoint-" + Guid.NewGuid().ToString("N"));

    public EndpointTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void Write(string host, string token = "secret-token")
    {
        var info = new JsonObject
        {
            ["transport"] = "tcp",
            ["host"] = host,
            ["port"] = 49152,
            ["token"] = token,
        };
        File.WriteAllText(Path.Combine(_dir, EndpointFile.FileName), info.ToJsonString());
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    public void LocalHosts_AreAccepted(string host)
    {
        Write(host);
        var info = EndpointFile.TryRead(_dir, out var error);
        Assert.Null(error);
        Assert.NotNull(info);
        Assert.Equal(host, info!.Host);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.1")]
    [InlineData("example.com")]
    public void NonLocalHosts_AreRejected(string host)
    {
        Write(host);
        var info = EndpointFile.TryRead(_dir, out var error);
        Assert.Null(info);
        Assert.Contains("локальный адрес", error);
    }

    [Fact]
    public void MissingFile_IsRejected()
    {
        var info = EndpointFile.TryRead(_dir, out var error);
        Assert.Null(info);
        Assert.NotNull(error);
    }

    [Fact]
    public void BrokenJson_IsRejected_WithoutTokenLeak()
    {
        File.WriteAllText(Path.Combine(_dir, EndpointFile.FileName), "{ token: secret-token");
        var info = EndpointFile.TryRead(_dir, out var error);
        Assert.Null(info);
        Assert.DoesNotContain("secret-token", error ?? string.Empty);
    }

    [Fact]
    public void Token_NeverAppearsInToString()
    {
        Write("127.0.0.1", token: "super-secret");
        var info = EndpointFile.TryRead(_dir, out _);
        Assert.NotNull(info);
        Assert.DoesNotContain("super-secret", info!.ToString());
        Assert.Equal("tcp://127.0.0.1:49152", info.ToString());
    }

    [Fact]
    public void WrongTransport_IsRejected()
    {
        var info = new JsonObject
        {
            ["transport"] = "unix",
            ["host"] = "127.0.0.1",
            ["port"] = 1,
            ["token"] = "t",
        };
        File.WriteAllText(Path.Combine(_dir, EndpointFile.FileName), info.ToJsonString());
        Assert.Null(EndpointFile.TryRead(_dir, out var error));
        Assert.NotNull(error);
    }
}