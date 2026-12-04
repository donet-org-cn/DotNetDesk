using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace Remote.Core;

// Lossless ARGB plane compression, MS-RDPEGDI 2.2.2.5.1. Desktop compositing is opaque.
internal static class RdpPlanar
{
    internal static void Decode(ReadOnlySpan<byte> data, int width, int height, Span<uint> output)
    {
        var reader = new Reader(data);
        int format = reader.U8();
        if ((format & 15) != 0) throw new InvalidDataException("服务端发送了未协商的有损 RDP 平面编码。");
        bool compressed = (format & 16) != 0;
        int size = checked(width * height);
        var rented = ArrayPool<byte>.Shared.Rent(checked(size * 3));
        try
        {
            var red = rented.AsSpan(0, size);
            var green = rented.AsSpan(size, size);
            var blue = rented.AsSpan(2 * size, size);
            if ((format & 32) == 0) ReadPlane(ref reader, red, width, compressed);
            ReadPlane(ref reader, red, width, compressed);
            ReadPlane(ref reader, green, width, compressed);
            ReadPlane(ref reader, blue, width, compressed);
            if (reader.Left > (compressed ? 0 : 1)) throw new InvalidDataException("平面位图结尾含有额外数据。");
            for (int row = 0; row < height; row++)
            {
                int p = row * width;
                Pack(red.Slice(p, width), green.Slice(p, width), blue.Slice(p, width), output.Slice((height - row - 1) * width, width));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private static void ReadPlane(ref Reader reader, scoped Span<byte> plane, int width, bool compressed)
    {
        if (!compressed) { reader.Take(plane.Length).CopyTo(plane); return; }
        for (int y = 0; y < plane.Length; y += width)
        {
            var row = plane.Slice(y, width);
            int x = 0; byte last = 0;
            while (x < width)
            {
                byte control = reader.U8();
                int raw = control >> 4, run = control & 15;
                if (run is 1 or 2) { run = 16 * run + raw; raw = 0; }
                if (raw + run == 0 || raw + run > width - x) throw new InvalidDataException("RDP 平面行长度无效。");
                if (raw != 0)
                {
                    var values = reader.Take(raw); values.CopyTo(row[x..]); x += raw; last = values[^1];
                }
                row.Slice(x, run).Fill(last); x += run;
            }
            if (y == 0) continue;
            var previous = plane.Slice(y - width, width);
            int i = 0;
            if (Vector.IsHardwareAccelerated)
                for (; i <= width - Vector<byte>.Count; i += Vector<byte>.Count)
                {
                    var encoded = new Vector<byte>(row[i..]);
                    var delta = (encoded >> 1) ^ (Vector<byte>.Zero - (encoded & Vector<byte>.One));
                    (new Vector<byte>(previous[i..]) + delta).CopyTo(row[i..]);
                }
            for (; i < width; i++)
            {
                int v = row[i];
                row[i] = unchecked((byte)(previous[i] + ((v >> 1) ^ -(v & 1))));
            }
        }
    }

    private static void Pack(ReadOnlySpan<byte> red, ReadOnlySpan<byte> green, ReadOnlySpan<byte> blue, Span<uint> dst)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
            for (; i <= dst.Length - 16; i += 16)
            {
                var r = MemoryMarshal.Read<Vector128<byte>>(red[i..]);
                var g = MemoryMarshal.Read<Vector128<byte>>(green[i..]);
                var b = MemoryMarshal.Read<Vector128<byte>>(blue[i..]);
                Pack8(Vector128.WidenLower(r), Vector128.WidenLower(g), Vector128.WidenLower(b), dst[i..]);
                Pack8(Vector128.WidenUpper(r), Vector128.WidenUpper(g), Vector128.WidenUpper(b), dst[(i + 8)..]);
            }
        for (; i < dst.Length; i++) dst[i] = 0xff000000u | red[i] | (uint)green[i] << 8 | (uint)blue[i] << 16;
    }
    private static void Pack8(Vector128<ushort> r, Vector128<ushort> g, Vector128<ushort> b, Span<uint> dst)
    {
        var rg = r | (g << 8);
        var alpha = Vector128.Create(0xff000000u);
        (alpha | Vector128.WidenLower(rg) | (Vector128.WidenLower(b) << 16)).CopyTo(dst);
        (alpha | Vector128.WidenUpper(rg) | (Vector128.WidenUpper(b) << 16)).CopyTo(dst[4..]);
    }
}
