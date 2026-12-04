using System.Formats.Asn1;
using System.Security.Authentication;
using System.Text;

namespace Remote.Core;

internal static class RdpNegotiation
{
    internal static int SelectSecurity(Stream s)
    {
        Transport.WriteTpkt(s, [14, 0xe0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 11, 0, 0, 0], false);
        var (fast, data) = Transport.ReadFrame(s, false);
        var r = new Reader(data);
        int length = r.U8();
        if (fast || length != data.Length - 1 || r.U8() != 0xd0)
            throw new InvalidDataException("RDP 服务器没有确认 X.224 连接。");
        r.Take(5);
        if (r.Left < 8) throw new AuthenticationException("服务器未协商 TLS。");
        int type = r.U8(); r.U8();
        if (r.U16() != 8) throw new InvalidDataException("无效的 RDP 协商长度。");
        uint value = r.U32();
        if (type != 2 || value is not (1 or 2 or 8)) throw new AuthenticationException($"RDP 安全协商失败（0x{value:X8}）。");
        return (int)value;
    }
    internal static byte[] ConnectInitial(ConnectionOptions o, int security, string[] channels)
    {
        var core = new Packet();
        core.U32(0x80004); core.U16(o.Width); core.U16(o.Height);
        core.U16(0xca01); core.U16(0xaa03); core.U32(0x409); core.U32(26000);
        core.Wide("DotNetDesk"); core.Zero(12);
        core.U32(4); core.U32(0); core.U32(12); core.Zero(64);
        core.U16(0xca03); core.U16(1); core.U32(0); core.U16(24); core.U16(15); core.U16(3);
        core.Zero(64); core.U8(0); core.U8(0); core.U32((uint)security);
        var sec = new Packet(); sec.Zero(8);
        var net = new Packet(); net.U32((uint)channels.Length);
        foreach (var ch in channels)
        {
            net.Bytes(Encoding.ASCII.GetBytes(ch.PadRight(8, '\0')));
            net.U32(ch == "cliprdr" ? 0xc0200000 : 0xc0000000);
        }
        var blocks = new Packet(); blocks.Block(0xc001, core); blocks.Block(0xc002, sec); blocks.Block(0xc003, net);
        var conference = new Packet();
        conference.Bytes([0, 8, 0, 16, 0, 1, 0xc0, 0]); conference.Bytes("Duca"u8);
        conference.PerLength(blocks.Length); conference.Bytes(blocks.Array());
        var gcc = new Packet(); gcc.Bytes([0, 5, 0, 20, 124, 0, 1]); gcc.PerLength(conference.Length); gcc.Bytes(conference.Array());
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence(new Asn1Tag(TagClass.Application, 101, true)))
        {
            w.WriteOctetString([1]); w.WriteOctetString([1]); w.WriteBoolean(true);
            Domain(w, 34, 2, 0, 65535);
            Domain(w, 1, 1, 1, 1056);
            Domain(w, 65535, 64535, 65535, 65535);
            w.WriteOctetString(gcc.Array());
        }
        return w.Encode();
    }
    internal static void Domain(AsnWriter w, int channels, int users, int tokens, int pdu)
    {
        using (w.PushSequence())
            foreach (var n in new[] { channels, users, tokens, 1, 0, 1, pdu, 2 }) w.WriteInteger(n);
    }
    internal static (int Global, int[] Channels) ServerSettings(byte[] data, int requested)
    {
        var seq = new AsnReader(data, AsnEncodingRules.BER).ReadSequence(new Asn1Tag(TagClass.Application, 102, true));
        if (!seq.ReadEnumeratedBytes().Span.SequenceEqual(new byte[] { 0 })) throw new IOException("MCS 连接被拒绝。");
        seq.ReadInteger(); seq.ReadSequence();
        var gcc = new Reader(seq.ReadOctetString());
        if (!gcc.Take(7).SequenceEqual(new byte[] { 0, 5, 0, 20, 124, 0, 1 })) throw new InvalidDataException("无效的 GCC 标识。");
        gcc.PerLength(); // T.124 permits the historical fixed connectPDU length 0x2a.
        if (gcc.U8() != 0x14) throw new InvalidDataException("无效的会议响应。");
        gcc.Be16(); gcc.Take(gcc.PerLength());
        if (!gcc.Take(4).SequenceEqual(new byte[] { 0, 1, 0xc0, 0 }) || !gcc.Take(4).SequenceEqual("McDn"u8))
            throw new InvalidDataException("服务器缺少 GCC 用户数据。");
        var blocks = new Reader(gcc.Take(gcc.PerLength()));
        while (blocks.Left > 0)
        {
            int type = blocks.U16();
            var b = new Reader(blocks.Take(blocks.U16() - 4));
            if (type != 0x0c03) continue;
            int global = b.U16(), count = b.U16();
            if (count > requested) throw new InvalidDataException("服务器返回了多余的静态通道。");
            int[] ids = new int[count];
            for (int i = 0; i < count; i++) ids[i] = b.U16();
            return (global, ids);
        }
        throw new InvalidDataException("服务器缺少 MCS 通道信息。");
    }
    internal static (int User, HashSet<int> Accepted) Join(Stream stream, int global, int[] channels)
    {
        Transport.WriteTpkt(stream, [4, 1, 0, 1, 0]);
        Transport.WriteTpkt(stream, [0x28]);
        var attach = new Reader(Transport.ReadMcs(stream));
        if (attach.U8() != 0x2e || attach.U8() != 0) throw new IOException("MCS Attach User 被拒绝。");
        int offset = attach.Be16(), user = 1001 + offset;
        var assigned = new HashSet<int> { user };
        if (global == 0 || !assigned.Add(global) || channels.Any(id => id != 0 && !assigned.Add(id)))
            throw new InvalidDataException("MCS 通道编号无效或重复。");
        var accepted = new HashSet<int>();
        foreach (int channel in new[] { user, global }.Concat(channels).Where(id => id != 0))
        {
            var join = new Packet(); join.U8(0x38); join.Be16(offset); join.Be16(channel);
            Transport.WriteTpkt(stream, join.Array());
            var reply = new Reader(Transport.ReadMcs(stream));
            int tag = reply.U8(), result = reply.U8();
            if ((tag & 0xfc) != 0x3c || reply.Be16() != offset || reply.Be16() != channel)
                throw new InvalidDataException("服务器返回了不匹配的通道确认。");
            if (result == 0)
            {
                if ((tag & 2) == 0 || reply.Be16() != channel) throw new InvalidDataException("无效的通道确认。");
                accepted.Add(channel);
            }
            else if (channel == user || channel == global) throw new IOException("服务器拒绝加入主 RDP 通道。");
        }
        return (user, accepted);
    }
    internal static byte[] Info(ConnectionOptions options, bool nla, System.Net.IPAddress address)
    {
        var c = options.Credential();
        var w = new Packet();
        w.U32(0x40); w.U32(0);
        uint flags = 0x173;
        string password = nla ? "" : c.Password;
        if (!nla && password.Length > 0) flags |= 8;
        if (!options.Audio) flags |= 0x80000;
        w.U32(flags);
        string[] strings = [c.Domain, c.UserName, password, "", ""];
        foreach (var value in strings) w.U16(value.Length * 2);
        foreach (var value in strings) w.Wide(value + "\0");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        w.U16(address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 23 : 2);
        string module = typeof(RdpNegotiation).Assembly.Location;
        if (module.Length is 0 or > 255) module = "Remote.Core.dll";
        foreach (var value in new[] { address + "\0", module + "\0" })
        { w.U16(value.Length * 2); w.Wide(value); }
        w.Zero(172); w.U32(0); w.U32(7); w.U16(0);
        return w.Array();
    }
    internal const int FragmentBufferSize = 8 * 1024 * 1024;
    internal static byte[] Capabilities(int width, int height, int depth, bool cacheV2, bool multifragment)
    {
        var caps = new Packet();
        int count = 0;
        void Add(int type, Packet body) { caps.Block(type, body); count++; }
        var g = new Packet();
        g.U16(1); g.U16(3); g.U16(0x200); g.Zero(4); g.U16(0x405); g.Zero(8);
        Add(1, g);
        Add(2, BitmapCapabilities(width, height, depth));
        Add(3, BitmapOnlyOrders());
        // Both revisions have a 36-byte payload. Zero entries and no MemBlt orders select bitmap updates.
        var cache = new Packet(); cache.Zero(36); Add(cacheV2 ? 19 : 4, cache);
        var pointer = new Packet(); pointer.U16(1); pointer.U16(20); pointer.U16(20); Add(8, pointer);
        var input = new Packet(); input.U16(0x11); input.U16(0); input.U32(0x409);
        input.U32(4); input.U32(0); input.U32(12); input.Zero(64); Add(13, input);
        var brush = new Packet(); brush.U32(0); Add(15, brush);
        var glyph = new Packet(); glyph.Zero(48); Add(16, glyph); // GLYPH_SUPPORT_NONE
        var vc = new Packet(); vc.U32(0); vc.U32(1600); Add(20, vc);
        var share = new Packet(); share.U16(0); share.U16(0); Add(9, share);
        var sound = new Packet(); sound.U16(0); sound.U16(0); Add(12, sound);
        var font = new Packet(); font.U16(1); font.U16(0); Add(14, font);
        var control = new Packet(); control.U32(0); control.U16(2); control.U16(2); Add(5, control);
        var color = new Packet(); color.U16(6); color.U16(0); Add(10, color);
        var activation = new Packet(); activation.Zero(8); Add(7, activation);
        if (multifragment)
        {
            var fragments = new Packet(); fragments.U32(FragmentBufferSize); Add(26, fragments);
        }
        var all = new Packet(); all.U16(count); all.U16(0); all.Bytes(caps.Array()); return all.Array();
    }

    internal static Packet BitmapCapabilities(int width, int height, int depth)
    {
        var b = new Packet();
        foreach (int n in new[] { depth, 1, 1, 1, width, height, 0, 1, 1, 0x0800, 1, 0 }) b.U16(n);
        return b;
    }

    internal static Packet BitmapOnlyOrders()
    {
        var order = new Packet();
        order.Zero(20); order.U16(1); order.U16(20); order.U16(0); order.U16(1);
        order.U16(0); order.U16(0x2a); order.Zero(32); order.Zero(12); order.Zero(8);
        return order;
    }
}
