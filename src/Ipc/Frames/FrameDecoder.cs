namespace BypassTray.Ipc.Frames;

/// <summary>Накопитель байтов из TCP-потока: режет кадры по LF, переживает дробление и склейку.</summary>
public sealed class FrameDecoder
{
    private readonly List<byte> _buffer = [];

    public IReadOnlyList<JsonRpcFrame> Feed(ReadOnlySpan<byte> chunk)
    {
        _buffer.AddRange(chunk.ToArray());
        var frames = new List<JsonRpcFrame>();
        int start = 0;
        for (int i = 0; i < _buffer.Count; i++)
        {
            if (_buffer[i] != (byte)'\n') continue;
            var frameBytes = _buffer.GetRange(start, i - start + 1);
            frames.Add(JsonRpcFrame.Parse(frameBytes.ToArray()));
            start = i + 1;
            if (frameBytes.Count > JsonRpcFrame.MaxMessageBytes)
                throw new FormatException("Кадр превышает лимит 1 МиБ.");
        }
        if (start > 0) _buffer.RemoveRange(0, start);
        if (_buffer.Count > JsonRpcFrame.MaxMessageBytes)
            throw new FormatException("Накопитель превышает лимит 1 МиБ без завершённого кадра.");
        return frames;
    }
}