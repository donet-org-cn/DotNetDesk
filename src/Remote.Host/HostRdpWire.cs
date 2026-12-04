using System.Buffers;
using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Remote.Core;

namespace Remote.Host;

internal readonly record struct ClientDesktop(int Width, int Height, int Depth, int Channels, uint KeyboardLayout = 0x409)
{
    internal (int Width, int Height) Fit(int sourceWidth, int sourceHeight)
    {
        double scale = Math.Min(1, Math.Min((double)Width / sourceWidth, (double)Height / sourceHeight));
        return (Math.Max(1, (int)Math.Round(sourceWidth * scale)), Math.Max(1, (int)Math.Round(sourceHeight * scale)));
    }
}
internal enum InvitationState { Accepted, Missing, Invalid }

internal sealed class HostRdpWire(Stream tls)
{
    internal const int ServerId = 1002, Global = 1003, UserId = 1006;
    internal const uint ShareId = 0x103ea;
    private static readonly byte[] GccId = [0, 5, 0, 20, 124, 0, 1];
    private readonly object writes = new();
    private readonly ArrayBufferWriter<byte> clipboardWrites = new(16384), soundWrites = new(16384), driveWrites = new(16384);
    internal int ClipboardId { get; private set; }
    internal int SoundId { get; private set; }
    internal int DriveId { get; private set; }
    private bool supportsErrorInfo;

    internal static uint SelectTls(Stream stream)
    {
        var (fast, data) = Transport.ReadFrame(stream, false);
        var r = new Reader(data);
        if (fast || r.U8() != data.Length - 1 || r.U8() != 0xe0)
            throw new InvalidDataException("无效的 RDP X.224 请求。");
        r.Be16();
        ushort reference = r.Be16(); r.U8();
        var extension = r.End();
        if (extension.Length > 0 && extension[0] != 1)
        {
            int cookieEnd = extension.IndexOf("\r\n"u8);
            extension = cookieEnd >= 0 ? extension[(cookieEnd + 2)..] : [];
        }
        uint offered = 0;
        if (extension.Length >= 8 && extension[0] == 1 && BinaryPrimitives.ReadUInt16LittleEndian(extension[2..]) == 8)
            offered = BinaryPrimitives.ReadUInt32LittleEndian(extension[4..]);
        bool secure = (offered & 1) != 0;
        var confirm = new Packet(); confirm.U8(14); confirm.U8(0xd0); confirm.Be16(reference); confirm.Be16(0); confirm.U8(0);
        confirm.U8(secure ? 2 : 3); confirm.U8(0); confirm.U16(8); confirm.U32(1);
        Transport.WriteTpkt(stream, confirm.Array(), false);
        if (!secure) throw new AuthenticationException("客户端需要允许直接 RDP TLS 连接。");
        return offered;
    }

    internal ClientDesktop Exchange(uint offered)
    {
        var client = ReadSettings(Transport.ReadMcs(tls));
        var core = new Packet(); core.U32(0x80004); core.U32(offered);
        var security = new Packet(); security.Zero(8);
        var network = new Packet(); network.U16(Global); network.U16(client.Channels);
        for (int i = 0; i < client.Channels; i++) network.U16(Channel(i));
        if ((client.Channels & 1) != 0) network.U16(0);
        var blocks = new Packet(); blocks.Block(0x0c01, core); blocks.Block(0x0c02, security); blocks.Block(0x0c03, network);
        var gcc = new Packet(); gcc.Bytes(GccId); gcc.U8(0x2a);
        gcc.Bytes([0x14, 0x76, 0x0a, 1, 1, 0, 1, 0xc0, 0]); gcc.Bytes("McDn"u8);
        gcc.PerLength(blocks.Length); gcc.Bytes(blocks.Array());
        var ber = new AsnWriter(AsnEncodingRules.BER);
        using (ber.PushSequence(new Asn1Tag(TagClass.Application, 102, true)))
        {
            ber.WriteEncodedValue([10, 1, 0]); ber.WriteInteger(0);
            RdpNegotiation.Domain(ber, 34, 2, 0, 65535); ber.WriteOctetString(gcc.Array());
        }
        Transport.WriteTpkt(tls, ber.Encode());
        byte[] erect = Transport.ReadMcs(tls);
        if (erect.Length is < 5 or > 16 || (erect[0] & 0xfc) != 4 ||
            !Transport.ReadMcs(tls).AsSpan().SequenceEqual(new byte[] { 0x28 }))
            throw new InvalidDataException("RDP 客户端无法加入 MCS 域。");
        Transport.WriteTpkt(tls, [0x2e, 0, 0, UserId - 1001]);
        var remaining = new HashSet<int> { UserId, Global };
        for (int i = 0; i < client.Channels; i++) remaining.Add(Channel(i));
        while (remaining.Count > 0)
        {
            var join = new Reader(Transport.ReadMcs(tls));
            if (join.U8() != 0x38 || join.Be16() != UserId - 1001)
                throw new InvalidDataException("无效的 RDP 通道发起者。");
            int id = join.Be16();
            if (!remaining.Remove(id) || join.Left != 0)
                throw new InvalidDataException("无效或重复的 RDP 通道请求。");
            // The ID is repeated in a successful MCS Channel Join Confirm.
            var accepted = new Packet(); accepted.U8(0x3e); accepted.U8(0); accepted.Be16(UserId - 1001);
            accepted.Be16(id); accepted.Be16(id);
            Transport.WriteTpkt(tls, accepted.Array());
        }
        return client;
    }

    private static int Channel(int index) => 1007 + index;

    private ClientDesktop ReadSettings(byte[] packet)
    {
        var asn = new AsnReader(packet, AsnEncodingRules.BER);
        var fields = asn.ReadSequence(new Asn1Tag(TagClass.Application, 101, true));
        asn.ThrowIfNotEmpty();
        fields.ReadOctetString(); fields.ReadOctetString(); fields.ReadBoolean();
        for (int i = 0; i < 3; i++) fields.ReadSequence();
        var gcc = new Reader(fields.ReadOctetString()); fields.ThrowIfNotEmpty();
        if (!gcc.Take(7).SequenceEqual(GccId)) throw new InvalidDataException("无效的 RDP GCC 请求。");
        var conference = new Reader(gcc.Take(gcc.PerLength()));
        if (!conference.Take(12).SequenceEqual(new byte[] { 0, 8, 0, 16, 0, 1, 0xc0, 0, (byte)'D', (byte)'u', (byte)'c', (byte)'a' }))
            throw new InvalidDataException("RDP 客户端缺少 GCC 用户数据。");
        var blocks = new Reader(conference.Take(conference.PerLength()));
        int w = 0, h = 0, depth = 0, channels = 0;
        uint keyboardLayout = 0x409;
        bool networkSeen = false;
        while (blocks.Left > 0)
        {
            int type = blocks.U16();
            var body = new Reader(blocks.Take(blocks.U16() - 4));
            if (type == 0xc001)
            {
                if (depth != 0) throw new InvalidDataException("RDP 客户端重复发送显示能力。");
                body.U32(); w = body.U16(); h = body.U16(); int basic = body.U16();
                depth = basic == 0xca04 ? 24 : 16;
                if (body.Left < 6) throw new InvalidDataException("RDP 客户端缺少键盘布局。");
                body.U16(); keyboardLayout = body.U32();
                if (body.Left >= 126)
                {
                    body.Take(120);
                    int high = body.U16(), supported = body.U16(), flags = body.U16();
                    supportsErrorInfo = (flags & 1) != 0;
                    depth = (flags & 2) != 0 && (supported & 8) != 0 ? 32 : high == 24 ? 24 : 16;
                }
            }
            else if (type == 0xc003)
            {
                if (networkSeen) throw new InvalidDataException("RDP 客户端重复发送通道列表。");
                networkSeen = true;
                uint count = body.U32();
                if (count > 31 || body.Left != count * 12) throw new InvalidDataException("无效的静态通道列表。");
                channels = (int)count;
                for (int i = 0; i < channels; i++)
                {
                    var name = body.Take(8);
                    body.U32();
                    if (name.SequenceEqual("cliprdr\0"u8)) ClipboardId = Channel(i);
                    if (name.SequenceEqual("rdpsnd\0\0"u8)) SoundId = Channel(i);
                    if (name.SequenceEqual("rdpdr\0\0\0"u8)) DriveId = Channel(i);
                }
            }
        }
        if (depth == 0 || w is < 200 or > 8192 || h is < 200 or > 8192)
            throw new InvalidDataException("缺少可用的 RDP 桌面尺寸。");
        return new(Math.Min(w, 4096), Math.Min(h, 2160), depth, channels, keyboardLayout);
    }

    internal InvitationState Authenticate(CheckPassword verify)
    {
        byte[] frame = Transport.ReadMcs(tls);
        try
        {
            var payload = ClientData(frame, out int channel);
            var r = new Reader(payload);
            if (channel != Global || (r.U32() & 0x48) != 0x40) return InvitationState.Invalid;
            r.U32();
            uint flags = r.U32();
            if ((flags & 0x82000) != 0) SoundId = 0;
            if ((flags & 0x10) == 0 || (flags & 0x40000) != 0) return InvitationState.Invalid;
            int domainLength = r.U16(), nameLength = r.U16(), passwordLength = r.U16();
            int shellLength = r.U16(), directoryLength = r.U16();
            Field(ref r, domainLength, 512);
            var name = Field(ref r, nameLength, 512);
            var password = Field(ref r, passwordLength, 128);
            Field(ref r, shellLength, 1024); Field(ref r, directoryLength, 1024);
            string account = Encoding.Unicode.GetString(name);
            var user = account.AsSpan(account.LastIndexOf('\\') + 1);
            if (password.IsEmpty) return InvitationState.Missing;
            return user.Equals("share", StringComparison.OrdinalIgnoreCase) && verify(password)
                ? InvitationState.Accepted : InvitationState.Invalid;
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    internal static bool VerifyCode(ReadOnlySpan<byte> password, ReadOnlySpan<byte> invitation)
    {
        Span<byte> hash = stackalloc byte[32];
        Span<byte> canonical = stackalloc byte[40];
        if (password.Length != canonical.Length) return false;
        password.CopyTo(canonical);
        for (int i = 0; i < canonical.Length; i += 2)
        {
            if (canonical[i] is >= (byte)'a' and <= (byte)'f') canonical[i] -= 32;
        }
        SHA256.HashData(canonical, hash);
        bool matches = CryptographicOperations.FixedTimeEquals(hash, invitation);
        CryptographicOperations.ZeroMemory(canonical); CryptographicOperations.ZeroMemory(hash);
        return matches;
    }

    private static ReadOnlySpan<byte> Field(ref Reader r, int length, int limit)
    {
        if ((length & 1) != 0 || length > limit) throw new InvalidDataException("无效的 RDP 登录字段长度。");
        var field = r.Take(length);
        if (r.U16() != 0) throw new InvalidDataException("RDP 登录字段缺少字符串终止符。");
        return field;
    }

    internal (bool Fast, byte First, byte[] Body) Read()
    {
        var (fast, body) = Transport.ReadFrame(tls, out byte first);
        return (fast, first, body);
    }

    internal static ReadOnlySpan<byte> ClientData(byte[] frame, out int channel)
    {
        var r = new Reader(frame);
        if (r.U8() != 0x64 || r.Be16() != UserId - 1001) throw new InvalidDataException("无效的 RDP MCS 输入。");
        channel = r.Be16();
        if ((r.U8() & 0x30) != 0x30) throw new InvalidDataException("不支持此 RDP MCS 分段方式。");
        var p = r.Take(r.PerLength());
        if (r.Left != 0) throw new InvalidDataException("RDP MCS 报文包含多余数据。");
        return p;
    }

    internal void License() => Send([0x80, 0, 0, 0, 0xff, 3, 16, 0, 7, 0, 0, 0, 2, 0, 0, 0, 4, 0, 0, 0]);

    internal void ErrorInfo(int code)
    {
        if (!supportsErrorInfo) return;
        var error = new Packet(); error.U32((uint)code);
        Data(47, error.Array());
    }

    internal void Demand(int width, int height, int depth)
    {
        var sets = new Packet();
        var general = new Packet(); general.U16(1); general.U16(3); general.U16(0x200);
        general.Zero(4); general.U16(0x0404); general.Zero(6); general.U8(1); general.U8(1);
        sets.Block(1, general);
        sets.Block(2, RdpNegotiation.BitmapCapabilities(width, height, depth));
        sets.Block(3, RdpNegotiation.BitmapOnlyOrders());
        var pointer = new Packet(); pointer.U16(1); pointer.U16(20); pointer.U16(20); sets.Block(8, pointer);
        var share = new Packet(); share.U16(ServerId); share.U16(0); sets.Block(9, share);
        var color = new Packet(); color.U16(6); color.U16(0); sets.Block(10, color);
        var input = new Packet(); input.U16(0x39); input.Zero(82); sets.Block(13, input);
        var font = new Packet(); font.U16(1); font.U16(0); sets.Block(14, font);
        var channels = new Packet(); channels.U32(0); channels.U32(1600); sets.Block(20, channels);
        var demand = new Packet(); demand.U32(ShareId); demand.U16(11); demand.U16(sets.Length + 4);
        demand.Bytes("DotNetDesk\0"u8); demand.U16(9); demand.U16(0); demand.Bytes(sets.Array()); demand.U32(0);
        var p = new Packet(); p.U16(6 + demand.Length); p.U16(0x11); p.U16(ServerId); p.Bytes(demand.Array()); Send(p.Array());
    }

    internal void Data(int kind, ReadOnlySpan<byte> body, ArrayBufferWriter<byte>? batch = null)
    {
        int length = 18 + body.Length;
        int header = TransportHeaderLength(length);
        int total = header + length;
        if (batch != null && batch.WrittenCount + total > 16384) Flush(batch);
        byte[]? rented = batch == null ? ArrayPool<byte>.Shared.Rent(total) : null;
        try
        {
            Span<byte> frame = rented != null ? rented.AsSpan(0, total) : batch!.GetSpan(total)[..total];
            WriteTransportHeader(frame, header, Global);
            Span<byte> p = frame[header..];
            BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)length);
            BinaryPrimitives.WriteUInt16LittleEndian(p[2..], 0x17);
            BinaryPrimitives.WriteUInt16LittleEndian(p[4..], (ushort)(kind == 47 ? 0 : ServerId));
            BinaryPrimitives.WriteUInt32LittleEndian(p[6..], ShareId);
            p[10] = 0; p[11] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(p[12..], (ushort)length);
            p[14] = (byte)kind; p[15] = p[16] = p[17] = 0;
            body.CopyTo(p[18..]);
            if (batch != null) batch.Advance(total);
            else lock (writes) tls.Write(frame);
        }
        finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
    }

    internal void Virtual(int channel, ReadOnlySpan<byte> message)
    {
        const int chunkSize = 1600;
        var batch = channel == ClipboardId ? clipboardWrites : channel == DriveId ? driveWrites : soundWrites;
        lock (batch)
        {
            for (int offset = 0; offset < message.Length; offset += chunkSize)
            {
                int size = Math.Min(chunkSize, message.Length - offset);
                int header = TransportHeaderLength(8 + size), total = header + 8 + size;
                if (batch.WrittenCount + total > 16384) Flush(batch);
                Span<byte> frame = batch.GetSpan(total)[..total];
                WriteTransportHeader(frame, header, channel);
                Span<byte> chunk = frame[header..];
                BinaryPrimitives.WriteUInt32LittleEndian(chunk, (uint)message.Length);
                int flags = (offset == 0 ? 1 : 0) | (offset + size == message.Length ? 2 : 0) | (channel == ClipboardId ? 16 : 0);
                BinaryPrimitives.WriteUInt32LittleEndian(chunk[4..], (uint)flags);
                message.Slice(offset, size).CopyTo(chunk[8..]);
                batch.Advance(total);
            }
            Flush(batch);
        }
    }

    internal void Deactivate()
    {
        var p = new Packet(); p.U16(12); p.U16(0x16); p.U16(ServerId); p.U32(ShareId); p.U16(0); Send(p.Array());
    }

    internal void Flush(ArrayBufferWriter<byte> batch)
    {
        if (batch.WrittenCount == 0) return;
        lock (writes) tls.Write(batch.WrittenSpan);
        batch.Clear();
    }

    private static int TransportHeaderLength(int bodyLength)
    {
        if (bodyLength > 0x7fff) throw new InvalidDataException("单个 RDP MCS 更新过大。");
        return bodyLength <= 127 ? 14 : 15;
    }

    private static void WriteTransportHeader(Span<byte> block, int header, int channel)
    {
        int length = block.Length - header;
        block[0] = 3; block[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(block[2..], (ushort)block.Length);
        block[4] = 2; block[5] = 0xf0; block[6] = 0x80; block[7] = 0x68;
        BinaryPrimitives.WriteUInt16BigEndian(block[8..], ServerId - 1001);
        BinaryPrimitives.WriteUInt16BigEndian(block[10..], checked((ushort)channel));
        block[12] = 0x70;
        if (header == 14) block[13] = (byte)length;
        else BinaryPrimitives.WriteUInt16BigEndian(block[13..], (ushort)(0x8000 | length));
    }

    private void Send(ReadOnlySpan<byte> body, int channel = Global)
    {
        int header = TransportHeaderLength(body.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(header + body.Length);
        try
        {
            Span<byte> block = rented.AsSpan(0, header + body.Length);
            WriteTransportHeader(block, header, channel);
            body.CopyTo(block[header..]);
            lock (writes) tls.Write(block);
        }
        finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
    }

    internal void Logon()
    {
        var info = new Packet(); info.U32(0); info.U32(22); info.Wide("DotNetDesk\0"); info.Zero(30);
        info.U32(12); info.Wide("share\0"); info.Zero(500); info.U32(0);
        Data(38, info.Array());
    }
}
