using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Remote.Core;

internal sealed class RdpSession : RemoteSession
{
    private readonly object writes = new();
    private readonly Dictionary<int, (string Name, ChannelFragments Fragments)> channels = [];
    private readonly Dictionary<string, int> ids = [];
    private readonly ClipboardChannel clipboard;
    private readonly SoundChannel sound;
    private readonly RdpBitmap bitmaps;
    private readonly RdpPointers pointers;
    private readonly RdpLicensing licensing;
    private DriveChannel? drive;
    private readonly MemoryStream fastParts = new();
    private int fastType = -1, global, user;
    private uint share;
    private volatile bool active;
    private bool receivedBitmap, loggedOn, assistanceHost;
    internal RdpSession(ConnectionOptions options) : base(options)
    {
        clipboard = new(b => ChannelSend("cliprdr", b), ClipboardReceived);
        sound = new(b => ChannelSend("rdpsnd", b), AudioReceived, SetAudioStatus);
        bitmaps = new(Screen);
        pointers = new(PointerChanged, bitmaps.PaletteColor);
        licensing = new(options, b => SendMcs(global, b));
    }
    protected override void Handshake()
    {
        var names = new List<string> { "cliprdr" };
        if (Options.SharedDirectory is { Length: > 0 } root)
        {
            drive ??= new(root, Options.ShareWritable, b => ChannelSend("rdpdr", b));
            names.Add("rdpdr");
        }
        if (Options.Audio) names.Add("rdpsnd");
        ConnectionStage = "RDP 安全协议协商";
        int security = RdpNegotiation.SelectSecurity(Wire);
        var tls = OpenCertificateTls((uint)security);
        bool nla = security is 2 or 8;
        if (nla) CredSsp.Login(Wire, Options, tls, stage => ConnectionStage = stage);
        if (security == 8)
        {
            ConnectionStage = "NLA 登录后的远程桌面访问授权";
            Span<byte> result = stackalloc byte[4]; Wire.ReadExactly(result);
            uint authorization = BinaryPrimitives.ReadUInt32LittleEndian(result);
            if (authorization == 5)
                throw new UnauthorizedAccessException("账户已通过身份验证，但服务器未授予远程桌面访问权限（0x00000005）。");
            if (authorization != 0)
                throw new IOException($"服务器返回了未知的远程桌面访问授权结果（0x{authorization:X8}）。");
        }
        ConnectionStage = "MCS 连接协商";
        Transport.WriteTpkt(Wire, RdpNegotiation.ConnectInitial(Options, security, names.ToArray()));
        var settings = RdpNegotiation.ServerSettings(Transport.ReadMcs(Wire), names.Count);
        global = settings.Global;
        ConnectionStage = "加入 RDP 会话通道";
        var joined = RdpNegotiation.Join(Wire, global, settings.Channels);
        user = joined.User;
        for (int i = 0; i < settings.Channels.Length; i++)
        {
            int id = settings.Channels[i];
            if (!joined.Accepted.Contains(id)) continue;
            channels.Add(id, (names[i], new())); ids.Add(names[i], id);
        }
        if (Options.Audio && !ids.ContainsKey("rdpsnd")) SetAudioStatus("服务器未接受 RDP 声音重定向");
        ConnectionStage = "RDP 客户端信息与许可交换";
        var info = RdpNegotiation.Info(Options, nla, LocalAddress);
        try { SendMcs(global, info); } finally { CryptographicOperations.ZeroMemory(info); }
        while (!active) Receive();
        Activated();
    }
    private void SendMcs(int id, ReadOnlySpan<byte> data)
    {
        var p = new Packet(); p.U8(0x64); p.Be16(user - 1001); p.Be16(id); p.U8(0x70);
        p.PerLength(data.Length); p.Bytes(data);
        lock (writes) Transport.WriteTpkt(Wire, p.Array());
    }
    private void ChannelSend(string name, byte[] data)
    {
        if (!ids.TryGetValue(name, out int id)) return;
        lock (writes)
        {
            for (int pos = 0; pos < data.Length; pos += 1600)
            {
                int n = Math.Min(1600, data.Length - pos);
                uint flags = name == "cliprdr" ? 0x10u : 0;
                if (pos == 0) flags |= 1;
                if (pos + n == data.Length) flags |= 2;
                var p = new Packet(); p.U32((uint)data.Length); p.U32(flags); p.Bytes(data.AsSpan(pos, n)); SendMcs(id, p.Array());
            }
        }
    }
    protected override void Receive()
    {
        var (fast, body) = Transport.ReadFrame(Wire);
        var r = new Reader(body);
        if (fast) { FastUpdates(ref r); return; }
        int type = r.U8();
        if ((type & 0xfc) == 0x20)
        {
            int reason = ((type & 3) << 1) | (r.U8() >> 7);
            string meaning = reason switch { 0 => "域已断开", 1 => "协议提供方主动断开", 2 => "令牌已被回收",
                3 => "用户主动断开", 4 => "通道已清除", _ => "未知原因" };
            throw new IOException($"服务器在「{ConnectionStage}」阶段断开了 RDP 通道（MCS {reason}，{meaning}）。");
        }
        if ((type & 0xfc) != 0x68) throw new InvalidDataException("未知的 MCS 数据类型。");
        r.Be16(); int channel = r.Be16(); r.U8();
        var data = r.Take(r.PerLength());
        if (channel == global) { Global(data); return; }
        if (!channels.TryGetValue(channel, out var entry)) return;
        if (entry.Fragments.Add(data) is not { } message) return;
        switch (entry.Name)
        {
            case "cliprdr": clipboard.Process(message); break;
            case "rdpdr": drive?.Process(message); break;
            case "rdpsnd": sound.Process(message); break;
        }
    }
    private void Global(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && (BinaryPrimitives.ReadUInt16LittleEndian(data) & 0x80) != 0 &&
            BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) == 0)
        {
            licensing.Process(data[4..]);
            return;
        }
        var r = new Reader(data);
        while (r.Left > 0)
        {
            int size = r.U16();
            if (size == 0x8000) { r.Take(6); continue; }
            var p = new Reader(r.Take(size - 2));
            int type = p.U16() & 15, source = p.U16();
            switch (type)
            {
                case 1: Demand(ref p, source); break;
                case 6: active = false; break;
                case 7:
                    p.Take(8); int kind = p.U8(), compression = p.U8(); p.U16();
                    if ((compression & 32) != 0) throw new InvalidDataException("服务端启用了未协商的批量压缩。");
                    if (kind == 2) Graphics(ref p);
                    else if (kind == 27) pointers.Slow(ref p);
                    else if (kind == 38 && p.Left >= 4 && p.U32() <= 2) loggedOn = true;
                    else if (kind == 40)
                    {
                        active = true;
                        ConnectionStage = receivedBitmap ? "远程会话传输" : "桌面已激活，等待首帧";
                    }
                    else if (kind == 47 && p.U32() is uint code && code != 0)
                        throw new IOException($"{DescribeDisconnect(code)}（0x{code:X8}，{ConnectionStage}）。");
                    break;
                case 10: throw new IOException("服务器请求重定向到其他会话主机。请直接连接目标主机。");
            }
        }
    }
    private protected override string UnexpectedDisconnect()
    {
        if (!active || !loggedOn || receivedBitmap) return base.UnexpectedDisconnect();
        const string reason = "连接中断，对端已确认登录，随后关闭了连接，未返回协议错误码";
        return assistanceHost ? reason + "。若 Remote.Host 在外层 mstsc 中运行，请还原该窗口。要关闭它，可在被控端选择“立即切换并断开 mstsc”" : reason;
    }
    private static string DescribeDisconnect(uint code) => code switch
    {
        1 => "远端管理员断开了会话", 2 => "远端管理员注销了会话",
        3 => "会话达到空闲时限", 4 => "会话达到登录时限", 5 => "另一个连接替换了此会话",
        7 => "服务器拒绝了连接，请核对远端访问权限，或确认被控端已允许协助",
        9 => "服务端拒绝访问桌面。使用 Remote.Host 时，请确认桌面已解锁。若外层 mstsc 已关闭，可用原 Windows 账户重新登录并在被控端切换到物理屏幕",
        0x112f => "服务端图形子系统无法继续提供画面。使用 Remote.Host 时可在被控端窗口查看具体原因",
        0x10d4 => "服务器拒绝了桌面激活报文中的共享标识", 0x10d5 => "服务器拒绝了桌面激活报文中的发起者标识",
        0x10e7 or 0x10e8 => "服务器拒绝了能力集的报文长度", 0x10e9 => "服务器未收到可用的指针缓存配置",
        0x10ea => "服务器拒绝了客户端在 Confirm Active 中提交的 RDP 能力集",
        _ => "RDP 服务器报告了会话错误"
    };
    private void Demand(ref Reader p, int source)
    {
        ConnectionStage = "桌面能力协商与激活";
        share = p.U32(); int descriptor = p.U16(), capLength = p.U16();
        assistanceHost = p.Take(descriptor).SequenceEqual("DotNetDesk\0"u8);
        receivedBitmap = loggedOn = false;
        var caps = new Reader(p.Take(capLength)); int count = caps.U16(); caps.U16();
        int w = Options.Width, h = Options.Height, depth = 16;
        bool cacheV2 = false, multifragment = false;
        for (int i = 0; i < count; i++)
        {
            int type = caps.U16(); var cap = new Reader(caps.Take(caps.U16() - 4));
            if (type == 18) cacheV2 = (cap.U8() & 1) != 0;
            if (type == 26) { cap.U32(); multifragment = true; }
            if (type != 2) continue;
            depth = cap.U16(); if (depth is not (8 or 15 or 16 or 24 or 32)) depth = 16;
            cap.Take(6); int serverWidth = cap.U16(), serverHeight = cap.U16();
            if (serverWidth != 0 && serverHeight != 0) { w = serverWidth; h = serverHeight; }
        }
        Screen.Resize(w, h);
        var sets = RdpNegotiation.Capabilities(w, h, depth, cacheV2, multifragment);
        var confirm = new Packet(); confirm.U32(share); confirm.U16(1002); confirm.U16(6); confirm.U16(sets.Length);
        confirm.Bytes("Desk\0\0"u8); confirm.Bytes(sets); SharePdu(3, confirm.Array());
        var sync = new Packet(); sync.U16(1); sync.U16(source); Data(31, sync.Array());
        Data(20, [4, 0, 0, 0, 0, 0, 0, 0]); Data(20, [1, 0, 0, 0, 0, 0, 0, 0]); Data(39, [0, 0, 0, 0, 3, 0, 50, 0]);
    }
    private void SharePdu(int type, byte[] body)
    {
        var w = new Packet(); w.U16(body.Length + 6); w.U16(type | 16); w.U16(user); w.Bytes(body); SendMcs(global, w.Array());
    }
    private void Data(int type, byte[] payload)
    {
        var w = new Packet(); w.U32(share); w.U8(0); w.U8(1); w.U16(payload.Length);
        w.U8(type); w.U8(0); w.U16(0); w.Bytes(payload); SharePdu(7, w.Array());
    }
    private void Graphics(ref Reader r)
    {
        switch (r.U16())
        {
            case 0: r.U16(); if (r.U16() != 0) throw new InvalidDataException("服务器发送了未协商的绘图指令。"); break;
            case 1:
                if (bitmaps.Update(ref r) && !receivedBitmap)
                {
                    receivedBitmap = true;
                    if (active) ConnectionStage = "远程会话传输";
                }
                break;
            case 2: bitmaps.SetPalette(ref r); break;
        }
    }
    private void FastUpdates(ref Reader r)
    {
        while (r.Left > 0)
        {
            int header = r.U8(), type = header & 15, frag = (header >> 4) & 3;
            if ((header & 0x80) != 0 && (r.U8() & 0x20) != 0) throw new InvalidDataException("未协商的快速路径压缩。");
            var data = r.Take(r.U16());
            if (frag != 0)
            {
                if (frag == 2 && fastType == -1) { fastType = type; fastParts.SetLength(0); }
                if (fastType != type || fastParts.Length + data.Length > RdpNegotiation.FragmentBufferSize) throw new InvalidDataException("快速路径分片无效。");
                fastParts.Write(data);
                if (frag != 1) continue;
                data = fastParts.GetBuffer().AsSpan(0, (int)fastParts.Length); fastType = -1;
            }
            var p = new Reader(data);
            if (type is 1 or 2) Graphics(ref p);
            else if (type == 0 && p.U16() != 0) throw new InvalidDataException("服务器发送了未协商的快速路径绘图指令。");
            else if (type is >= 5 and <= 11) pointers.Fast(type, ref p);
        }
    }
    public override bool CanPasteFiles => clipboard.CanPasteFiles;
    public override bool DriveReady => drive?.Accepted == true;
    public override RemoteClipboardFiles RemoteFiles => clipboard.RemoteFiles;
    public override Task<byte[]> ReadRemoteFile(long revision, int index, long offset, int size, bool querySize, CancellationToken ct) =>
        clipboard.FetchRange(revision,index,offset,size,querySize,ct);
    protected override ValueTask<string?> PrepareFilePaste(IReadOnlyList<LocalClipboardFile> files, CancellationToken token) =>
        CanPasteFiles ? clipboard.PreparePaste("",token,files) : ValueTask.FromResult<string?>("远端未启用文件剪贴板，请使用文件面板。");
    protected override ValueTask<string?> PreparePaste(string text, CancellationToken token) =>
        ids.ContainsKey("cliprdr") ? clipboard.PreparePaste(text, token) :
        ValueTask.FromResult<string?>("此 RDP 会话未启用剪贴板重定向，本次粘贴已取消。");
    protected override void SendInput(RemoteInput i)
    {
        if (!active) return;
        if (i.Kind == InputKind.ClipboardFiles)
        {
            if (CanPasteFiles && i.Files is { Count: > 0 } files) clipboard.OfferFiles(files);
            return;
        }
        if (i.Kind == InputKind.Clipboard)
        {
            if (ids.ContainsKey("cliprdr")) clipboard.Offer(i.Text ?? "");
            else ClipboardUnavailable("此 RDP 会话未启用剪贴板重定向。");
            return;
        }
        if (i.Kind == InputKind.Text)
        {
            foreach (char c in i.Text ?? "") { Event(5, 0, c, 0); Event(5, 0x8000, c, 0); }
            return;
        }
        if (i.Kind == InputKind.Key)
        {
            if (i.Code is > 0 and < 512) Event(4, (i.Down ? 0 : 0x8000) | (i.Code & 0x100), i.Code & 255, 0);
            return;
        }
        int flags = i.Kind switch
        {
            InputKind.Move => 0x800,
            InputKind.Button => (i.Code switch { 0 => 0x1000, 1 => 0x4000, 2 => 0x2000, _ => 0 }) | (i.Down ? 0x8000 : 0),
            InputKind.Wheel => 0x200 | (Math.Clamp(i.Code, -255, 255) & 0x1ff),
            _ => 0
        };
        var (width, height) = Screen.Size;
        if (flags != 0) Event(0x8001, flags, Math.Clamp(i.X, 0, width - 1), Math.Clamp(i.Y, 0, height - 1));
    }
    private void Event(int type, int flags, int a, int b)
    {
        var w = new Packet(); w.U16(1); w.U16(0); w.U32(0); w.U16(type); w.U16(flags); w.U16(a); w.U16(b); Data(28, w.Array());
    }
    protected override void ReleaseProtocol() { drive?.Dispose(); fastParts.Dispose(); licensing.Dispose(); }
}
