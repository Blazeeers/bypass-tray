using System.Text;
using BypassTray.Ipc.Frames;
using Xunit;

namespace BypassTray.Unit;

public class FrameLimitTests
{
    [Fact]
    public void FrameOverOneMiB_IsProtocolError()
    {
        var decoder = new FrameDecoder();
        var oversized = new byte[JsonRpcFrame.MaxMessageBytes + 100];
        Array.Fill(oversized, (byte)'x');
        Assert.Throws<FormatException>(() => decoder.Feed(oversized));
    }

    [Fact]
    public void FrameExactlyOneMiB_WithLf_IsAccepted()
    {
        var decoder = new FrameDecoder();
        // Ровно 1 МиБ включая завершающий LF — в пределах лимита.
        var frame = BuildFrameOfLength(JsonRpcFrame.MaxMessageBytes);
        var frames = decoder.Feed(frame);
        Assert.Single(frames);
    }

    [Fact]
    public void DepthOver32_IsProtocolError()
    {
        var deep = new StringBuilder();
        for (var i = 0; i < 34; i++)
            deep.Append('[');
        deep.Append('1');
        for (var i = 0; i < 34; i++)
            deep.Append(']');
        var bytes = Encoding.UTF8.GetBytes(
            $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"core.health\",\"params\":{deep}}}\n");
        Assert.Throws<FormatException>(() => JsonRpcFrame.Parse(bytes));
    }

    [Fact]
    public void Depth32_IsAccepted()
    {
        var deep = new StringBuilder();
        for (var i = 0; i < 31; i++)
            deep.Append('[');
        deep.Append('1');
        for (var i = 0; i < 31; i++)
            deep.Append(']');
        var bytes = Encoding.UTF8.GetBytes(
            $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"core.health\",\"params\":{deep}}}\n");
        var frame = JsonRpcFrame.Parse(bytes);
        Assert.Equal("core.health", frame.Method);
    }

    private static byte[] BuildFrameOfLength(int totalLength)
    {
        // {"jsonrpc":"2.0","id":1,"method":"core.health","params":{}} + заполнитель до totalLength-1 + LF
        var prefix = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"core.health\",\"params\":{";
        var padLength = totalLength - prefix.Length - 3; // минус LF и две закрывающие скобки
        var frame = prefix + new string(' ', Math.Max(0, padLength)) + "}}\n";
        return Encoding.UTF8.GetBytes(frame);
    }
}