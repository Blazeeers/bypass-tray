using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Ipc.Frames;
using Xunit;

namespace BypassTray.Unit;

public class FrameDecoderTests
{
    private static byte[] Frame(string method) =>
        JsonRpcFrame.Serialize(JsonNode.Parse(
            $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{{}}}}")!.AsObject());

    [Fact]
    public void SplitFrame_DeliversOneFrame()
    {
        var data = Frame("core.hello");
        var decoder = new FrameDecoder();
        Assert.Empty(decoder.Feed(data[..5]));
        var frames = decoder.Feed(data[5..]);
        Assert.Single(frames);
        Assert.Equal("core.hello", frames[0].Method);
    }

    [Fact]
    public void GluedFrames_DeliverInOrder()
    {
        byte[] data = [.. Frame("core.health"), .. Frame("state.get")];
        var frames = new FrameDecoder().Feed(data);
        Assert.Equal(2, frames.Count);
        Assert.Equal("core.health", frames[0].Method);
        Assert.Equal("state.get", frames[1].Method);
    }

    [Fact]
    public void FrameWithoutLf_IsNotDelivered()
    {
        var data = Frame("core.health");
        data[^1] = (byte)' ';
        Assert.Empty(new FrameDecoder().Feed(data));
    }
}