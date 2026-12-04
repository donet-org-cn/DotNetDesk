using System.Buffers.Binary;
using System.Text;

namespace Remote.Core;

// A bounded view, also used for nested PDUs so a bad length cannot consume its neighbour.
internal ref struct Reader(ReadOnlySpan<byte> bytes)
{
    private ReadOnlySpan<byte> rest = bytes;
    public readonly int Left => rest.Length;
    public ReadOnlySpan<byte> Take(int count)
    {
        if ((uint)count > (uint)rest.Length) throw new InvalidDataException("RDP 数据包长度无效。");
        var value = rest[..count];
        rest = rest[count..];
        return value;
    }
    public byte U8() => Take(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public ushort Be16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
    public int PerLength()
    {
        int hi = U8();
        return hi < 128 ? hi : ((hi & 127) << 8) | U8();
    }
    public string Wide(int count)
    {
        if ((count & 1) != 0) throw new InvalidDataException("无效的 UTF-16 字符串。");
        return Encoding.Unicode.GetString(Take(count)).TrimEnd('\0');
    }
    public ReadOnlySpan<byte> End() => Take(Left);
}

internal sealed class Packet
{
    private readonly MemoryStream data = new();
    public int Length => (int)data.Length;
    public byte[] Array() => data.ToArray();
    public void Bytes(ReadOnlySpan<byte> value) => data.Write(value);
    public void Zero(int count) => data.Write(new byte[count]);
    public void U8(int value) => data.WriteByte(checked((byte)value));
    public void U16(int value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, checked((ushort)value));
        Bytes(b);
    }
    public void Be16(int value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, checked((ushort)value));
        Bytes(b);
    }
    public void U32(uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        Bytes(b);
    }
    public void I64(long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        Bytes(b);
    }
    public void PerLength(int value)
    {
        if (value < 128) U8(value);
        else if (value <= 0x7fff) Be16(value | 0x8000);
        else throw new InvalidDataException("单个 MCS 数据包过大。");
    }
    public void Wide(string value) => Bytes(Encoding.Unicode.GetBytes(value));
    public void Block(int type, Packet body)
    {
        U16(type);
        U16(body.Length + 4);
        Bytes(body.Array());
    }
}

internal static class Transport
{
    internal static void WriteTpkt(Stream stream, ReadOnlySpan<byte> data, bool x224 = true)
    {
        int header = x224 ? 7 : 4;
        byte[] frame = GC.AllocateUninitializedArray<byte>(checked(header + data.Length));
        frame[0] = 3;
        frame[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), checked((ushort)frame.Length));
        if (x224) { frame[4] = 2; frame[5] = 0xf0; frame[6] = 0x80; }
        data.CopyTo(frame.AsSpan(header));
        stream.Write(frame);
    }

    internal static (bool Fast, byte[] Body) ReadFrame(Stream stream, bool x224 = true) => ReadFrame(stream, out _, x224);

    internal static (bool Fast, byte[] Body) ReadFrame(Stream stream, out byte first, bool x224 = true)
    {
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header[..2]);
        first = header[0];
        if (header[0] != 3)
        {
            if ((header[0] & 0xc3) != 0) throw new InvalidDataException("无效的快速路径头。");
            int length = header[1], size = 2;
            if (length >= 128)
            {
                stream.ReadExactly(header[2..3]);
                length = ((length & 127) << 8) | header[2];
                size++;
            }
            if (length < size) throw new InvalidDataException("无效的快速路径长度。");
            var fast = new byte[length - size];
            stream.ReadExactly(fast);
            return (true, fast);
        }
        stream.ReadExactly(header[2..]);
        int total = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
        if (header[1] != 0 || total < (x224 ? 7 : 4)) throw new InvalidDataException("无效的 TPKT 头。");
        if (x224)
        {
            stream.ReadExactly(header[..3]);
            if (!header[..3].SequenceEqual(new byte[] { 2, 0xf0, 0x80 }))
                throw new InvalidDataException("对端结束连接或返回了无效的 X.224 数据。");
        }
        var body = GC.AllocateUninitializedArray<byte>(total - (x224 ? 7 : 4));
        stream.ReadExactly(body);
        return (false, body);
    }
    internal static byte[] ReadMcs(Stream stream)
    {
        var frame = ReadFrame(stream);
        return !frame.Fast ? frame.Body : throw new InvalidDataException("连接阶段收到快速路径数据。");
    }
}
