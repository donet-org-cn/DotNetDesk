using Remote.Core;

namespace Remote.Host;

internal readonly record struct HostInput(int Type, int Flags, int A, int B)
{
    internal const int ScanCode = 4, Unicode = 5, Mouse = 0x8001, ExtraMouse = 0x8002;

    internal static int Slow(ReadOnlySpan<byte> data, Span<HostInput> events)
    {
        var r = new Reader(data);
        int count = r.U16(); r.U16();
        if (count > events.Length || r.Left != count * 12) throw new InvalidDataException("无效的 RDP 输入事件数量。");
        for (int i = 0; i < count; i++)
        {
            r.U32();
            events[i] = new(r.U16(), r.U16(), r.U16(), r.U16());
        }
        return count;
    }

    internal static int Fast(byte first, ReadOnlySpan<byte> data, Span<HostInput> events)
    {
        var r = new Reader(data);
        int count = (first >> 2) & 15;
        if (count == 0) count = r.U8();
        if (count == 0 || count > events.Length) throw new InvalidDataException("无效的快速路径输入数量。");
        for (int i = 0; i < count; i++)
        {
            int header = r.U8();
            events[i] = (header >> 5) switch
            {
                0 => new(ScanCode, ((header & 1) << 15) | ((header & 6) << 7), r.U8(), 0),
                1 => new(Mouse, r.U16(), r.U16(), r.U16()),
                2 => new(ExtraMouse, r.U16(), r.U16(), r.U16()),
                3 => new(0, 0, header & 15, 0),
                4 => new(Unicode, (header & 1) << 15, r.U16(), 0),
                _ => throw new InvalidDataException("未协商此类型的快速路径输入。")
            };
        }
        if (r.Left != 0) throw new InvalidDataException("快速路径输入包含多余数据。");
        return count;
    }
}

internal interface IHostDesktop : IDisposable
{
    int Width { get; }
    int Height { get; }
    bool TracksDamage => false;
    bool IsPaused => false;
    // Packed BGRA for the specified desktop rectangle. An empty span means no capture was needed.
    ReadOnlySpan<byte> Capture(bool force, out Area region);
    void SuspendCapture() { }
    void Input(ReadOnlySpan<HostInput> events);
    void ReleaseInput();
    void CheckAccess() { }
    IHostClipboard? Clipboard => null;
    IHostAudio? OpenAudio(int rate) => null;
}

internal interface IHostClipboard
{
    bool SupportsFiles => false;
    bool TryReadChange(out string? text, out IReadOnlyList<Remote.Core.LocalClipboardFile>? files);
    bool TryWrite(string text);
    bool TryWriteFiles(Remote.Core.ClipboardFileOffer selection) => false;
}

internal interface IHostAudio : IDisposable
{
    byte[]? ReadPacket();
    void WaitForPacket(CancellationToken token) => token.WaitHandle.WaitOne(10);
}
