using System.Text;

namespace Remote.Core;

internal sealed class ChannelFragments
{
    private byte[]? buffer;
    private int offset;
    internal byte[]? Add(ReadOnlySpan<byte> packet)
    {
        var r = new Reader(packet); uint total = r.U32(), flags = r.U32();
        if ((flags & 0x30) != 0 && (flags & 3) == 0 && r.Left == 0) return null;
        if (total > 8 * 1024 * 1024 || (flags & 0x00200000) != 0) throw new InvalidDataException("虚拟通道数据过大或压缩未协商。");
        if ((flags & 1) != 0)
        {
            if (buffer != null) throw new InvalidDataException("虚拟通道消息重叠。");
            buffer = new byte[total]; offset = 0;
        }
        if (buffer == null || buffer.Length != total || r.Left > buffer.Length - offset) throw new InvalidDataException("虚拟通道分片无效。");
        int n = r.Left; r.End().CopyTo(buffer.AsSpan(offset)); offset += n;
        if ((flags & 2) == 0) return null;
        if (offset != total) throw new InvalidDataException("虚拟通道消息不完整。");
        var full = buffer; buffer = null; return full;
    }
}

internal sealed partial class ClipboardChannel(Action<byte[]> send, Action<string> receive)
{
    internal delegate void LoginPaste(ReadOnlySpan<byte> utf16);
    private LoginPaste? loginPaste;
    private uint loginFormat;
    private bool waitingForLoginOffer;
    private readonly object gate = new();
    private string ownText = "";
    private bool hasText;
    private bool ready, longNames, pending, replaced;
    private bool server, allowHostFiles;
    private bool serverDesktopPaused;
    private uint requestedFormat, nextFormat;
    // Format list responses have no request ID. They acknowledge advertisements in wire order.
    private long sentLists, acknowledgedLists, pasteList;
    private TaskCompletionSource<bool>? pasteAcknowledged;
    private TaskCompletionSource? pasteRead;
    internal bool WaitingForRemoteData { get { lock (gate) return pending; } }
    internal void StartServer(bool files, LoginPaste? onLoginPaste = null)
    {
        lock (gate)
        {
            server = true; allowHostFiles = files; loginPaste = onLoginPaste;
            Capabilities(files ? 14u : 2u);
            Message(1, 0, []);
        }
    }

    internal bool RequestLoginPaste()
    {
        lock (gate)
        {
            if (loginPaste == null) return false;
            if (pending || waitingForLoginOffer) return true;
            if (loginFormat != 0) { Request(loginFormat); return true; }
            return waitingForLoginOffer = !ready;
        }
    }

    internal void FinishLogin()
    {
        lock (gate)
        {
            loginPaste = null; waitingForLoginOffer = false; loginFormat = 0;
            if (pending) { replaced = true; nextFormat = 0; }
        }
    }

    private void Capabilities(uint features)
    {
        var caps = new Packet(); caps.U16(1); caps.U16(0); caps.U16(1); caps.U16(12);
        caps.U32(2); caps.U32(features); Message(7, 0, caps.Array());
    }

    internal void ClearOffer()
    {
        lock (gate)
        {
            ReplacingRemoteSelection(); ownText = ""; hasText = false; ownFiles = [];
            if (ready) Advertise();
        }
    }

    internal void PauseServerDesktop(bool paused)
    {
        lock (gate)
        {
            if (serverDesktopPaused == paused) return;
            serverDesktopPaused = paused;
            if (!paused) return;
            lockedFiles.Clear();
            ClearOffer();
        }
    }
    internal void Offer(string text)
    {
        lock (gate) { ReplacingRemoteSelection(); ownFiles = []; ownText = text; hasText = true; if (ready) Advertise(); }
    }
    internal async ValueTask<string?> PreparePaste(string text, CancellationToken token, IReadOnlyList<LocalClipboardFile>? files = null)
    {
        Task? previousRead;
        lock (gate) previousRead = pasteRead?.Task;
        // A second paste must give the application time to fetch the first delayed-rendered format.
        if (previousRead != null && !previousRead.IsCompleted)
        {
            try { await previousRead.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false); }
            catch (TimeoutException) { /* The previous application may not accept paste. */ }
        }
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            pasteAcknowledged = confirmation; pasteList = sentLists + 1;
            pasteRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (files == null) Offer(text); else OfferFiles(files);
        }
        bool accepted = false;
        try
        {
            accepted = await confirmation.Task.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            return accepted ? null : "远端拒绝接收剪贴板内容，本次粘贴已取消。";
        }
        catch (TimeoutException) { return "远端未确认剪贴板重定向，本次粘贴已取消。"; }
        finally
        {
            lock (gate)
                if (ReferenceEquals(pasteAcknowledged, confirmation))
                {
                    pasteAcknowledged = null;
                    if (!accepted) pasteRead = null;
                }
        }
    }
    private void Message(int type, int flags, byte[] payload)
    {
        var w = new Packet(); w.U16(type); w.U16(flags); w.U32((uint)payload.Length); w.Bytes(payload); send(w.Array());
    }
    private void Advertise()
    {
        var format = new Packet();
        if (hasText) { format.U32(13); format.Zero(longNames ? 2 : 32); }
        else if (ownFiles.Count > 0 && fileStreaming)
        {
            format.U32(FileFormat);
            if (longNames) format.Wide(DescriptorName + "\0");
            else { format.Bytes(Encoding.ASCII.GetBytes(DescriptorName)); format.Zero(32 - DescriptorName.Length); }
        }
        sentLists++;
        Message(2, !longNames && ownFiles.Count > 0 ? 4 : 0, format.Array());
    }
    internal void Process(byte[] packet)
    {
        lock (gate)
        {
            var header = new Reader(packet); int type = header.U16(), flags = header.U16();
            var data = new Reader(header.Take(checked((int)header.U32())));
            switch (type)
            {
                case 7:
                    int n = data.U16(); data.U16();
                    for (int i = 0; i < n; i++)
                    {
                        int cap = data.U16(); var part = new Reader(data.Take(data.U16() - 4));
                        if (cap == 1)
                        {
                            part.U32(); uint bits = part.U32(); longNames = (bits & 2) != 0;
                            fileStreaming = (!server || allowHostFiles) && (bits & 4) != 0;
                            lockSupported = !server && fileStreaming && (bits & 16) != 0;
                        }
                    }
                    break;
                case 1 when !server:
                    Capabilities((longNames ? 2u : 0u) | (fileStreaming ? 12u : 0u) | (lockSupported ? 16u : 0u));
                    ready = true; Advertise(); break;
                case 2:
                    bool initializing = server && !ready;
                    if (server) ready = true;
                    InvalidateFiles();
                    uint selected = 0;
                    while (data.Left > 0)
                    {
                        uint id = data.U32(); string name;
                        if (longNames)
                        {
                            var chars = new StringBuilder(); int ch;
                            while ((ch = data.U16()) != 0) { if (chars.Length < 64) chars.Append((char)ch); }
                            name = chars.ToString();
                        }
                        else name = ((flags & 4) != 0 ? Encoding.ASCII : Encoding.Unicode).GetString(data.Take(32)).TrimEnd('\0');
                        if (loginPaste == null && fileStreaming && name == DescriptorName) selected = id;
                        else if (selected == 0 && id == 13) selected = id;
                    }
                    Message(3, 1, []);
                    if (serverDesktopPaused) break;
                    if (loginPaste != null)
                    {
                        loginFormat = selected;
                        if (pending) { replaced = true; nextFormat = selected; }
                        else if (waitingForLoginOffer)
                        {
                            waitingForLoginOffer = false;
                            if (selected != 0) Request(selected); else loginPaste([]);
                        }
                        break;
                    }
                    if (initializing && selected == 0 && (hasText || ownFiles.Count > 0)) Advertise();
                    if (pending) { replaced = true; nextFormat = selected; }
                    else if (selected != 0) Request(selected);
                    break;
                case 3:
                    if (acknowledgedLists < sentLists && ++acknowledgedLists == pasteList)
                        pasteAcknowledged?.TrySetResult((flags & 3) == 1);
                    break;
                case 4:
                    uint format = data.U32();
                    if (format == FileFormat && ownFiles.Count > 0 && fileStreaming)
                    { FileDescriptors(); pasteRead?.TrySetResult(); }
                    else if (format == 13 && hasText)
                    {
                        Message(5, 1, Encoding.Unicode.GetBytes(ownText.ReplaceLineEndings("\r\n") + "\0"));
                        pasteRead?.TrySetResult();
                    }
                    else Message(5, 2, []);
                    break;
                case 5 when pending:
                    pending = false;
                    if (replaced)
                    {
                        replaced = false;
                        if (nextFormat != 0) Request(nextFormat); else loginPaste?.Invoke([]);
                    }
                    else if (loginPaste != null)
                    {
                        var value = data.End();
                        int end = (flags & 3) == 1 && (value.Length & 1) == 0
                            ? System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(value).IndexOf('\0') : -1;
                        loginPaste(end >= 0 ? value[..(2 * end)] : []);
                    }
                    else if ((flags & 1) != 0)
                    {
                        if (requestedFormat != 13) ReadDescriptors(data.End());
                        else if (data.Left <= (RemoteSession.MaxClipboardChars + 1) * 2) receive(data.Wide(data.Left));
                    }
                    break;
                case 8: SendFileRange(ref data); break;
                case 10 when lockSupported && data.Left == 4:
                    if (lockedFiles.Count < 32) lockedFiles.TryAdd(data.U32(),ownFiles);
                    break;
                case 11 when lockSupported && data.Left == 4: lockedFiles.Remove(data.U32()); break;
                case 9:
                    if (requests.Remove(data.U32(),out var waiting))
                    {
                        if ((flags & 3) == 1 && data.Left <= RangeLimit) waiting.TrySetResult(data.End().ToArray());
                        else waiting.TrySetException(new IOException("远端拒绝读取此文件。"));
                    }
                    break;
            }
        }
    }
    private void Request(uint id) { pending = true; requestedFormat = id; var p = new Packet(); p.U32(id); Message(4,0,p.Array()); }
}

internal sealed class SoundChannel(Action<byte[]> send, Action<AudioBlock> receive, Action<string>? status = null)
{
    private readonly List<RdpAudioFormat> formats = [];
    private (int Stamp, int Index, int Block, int Length, byte[] Prefix)? pending;
    private void Message(int type, byte[] body)
    {
        var p = new Packet(); p.U8(type); p.U8(0); p.U16(body.Length); p.Bytes(body); send(p.Array());
    }
    internal void Process(byte[] bytes)
    {
        if (pending is { } wave)
        {
            pending = null;
            if (bytes.Length != wave.Length || bytes.Length < 4) throw new InvalidDataException("音频分片长度无效。");
            wave.Prefix.CopyTo(bytes, 0); Play(wave.Stamp, wave.Index, wave.Block, bytes); return;
        }
        var header = new Reader(bytes);
        int type = header.U8(); header.U8(); int size = header.U16();
        var r = new Reader(type == 2 ? header.Take(12) : header.Take(size));
        switch (type)
        {
            case 7:
                r.Take(14); int count = r.U16(); int last = r.U8(), version = r.U16(); r.U8();
                formats.Clear(); var list = new Packet();
                for (int i = 0; i < count; i++)
                {
                    int tag = r.U16(), channels = r.U16(), rate = checked((int)r.U32());
                    uint avg = r.U32(); int align = r.U16(), bits = r.U16(); var extra = r.Take(r.U16());
                    var format = new RdpAudioFormat(tag,channels,rate,bits,align,extra.ToArray());
                    if (!format.Supported()) continue;
                    formats.Add(format);
                    list.U16(tag); list.U16(channels); list.U32((uint)rate); list.U32(avg); list.U16(align); list.U16(bits);
                    list.U16(extra.Length); list.Bytes(extra);
                }
                var reply = new Packet(); reply.U32(1); reply.U32(uint.MaxValue); reply.U32(0); reply.U16(0);
                reply.U16(formats.Count); reply.U8(last); reply.U16(Math.Min(8, version)); reply.U8(0); reply.Bytes(list.Array());
                Message(7, reply.Array()); if (version >= 6) Message(12, [2, 0, 0, 0]);
                status?.Invoke(formats.Count == 0 ? "RDP 服务端没有提供兼容的声音格式" : "RDP 声音格式已协商，等待远端播放"); break;
            case 1: status?.Invoke("远端已停止播放声音"); break;
            case 6: Message(6, r.Take(4).ToArray()); break;
            case 2:
            case 13:
                int stamp = r.U16(), index = r.U16(), block = r.U8(); r.Take(3);
                if (type == 2) pending = (stamp, index, block, size - 8, r.Take(4).ToArray());
                else { r.U32(); Play(stamp, index, block, r.End().ToArray()); }
                break;
        }
    }
    private void Play(int stamp, int index, int block, byte[] bytes)
    {
        if ((uint)index < formats.Count)
        {
            try { receive(formats[index].Decode(bytes)); }
            catch (InvalidDataException ex) { status?.Invoke(ex.Message); }
        }
        else status?.Invoke("服务端发送了未协商的声音格式");
        var ack = new Packet(); ack.U16(stamp); ack.U8(block); ack.U8(0); Message(5, ack.Array());
    }
}
