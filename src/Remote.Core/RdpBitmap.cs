using System.Buffers;
using System.Runtime.InteropServices;

namespace Remote.Core;

internal sealed class RdpBitmap(FrameBuffer screen)
{
    private readonly uint[] palette = new uint[256];
    internal uint PaletteColor(int index) => palette[index] & 0xffffff;
    internal void SetPalette(ref Reader r)
    {
        r.U16();
        int count = checked((int)r.U32());
        if (count > 256) throw new InvalidDataException("调色板过大。");
        for (int i = 0; i < count; i++)
            palette[i] = 0xff000000u | r.U8() | ((uint)r.U8() << 8) | ((uint)r.U8() << 16);
    }
    internal bool Update(ref Reader r)
    {
        int count = r.U16();
        for (int i = 0; i < count; i++)
        {
            int x = r.U16(), y = r.U16(), right = r.U16(), bottom = r.U16();
            int w = r.U16(), h = r.U16(), bits = r.U16(), flags = r.U16();
            var data = r.Take(r.U16());
            FrameBuffer.CheckSize(w, h);
            var dest = new Area(x, y, right - x + 1, bottom - y + 1);
            if (dest.Width < 1 || dest.Width > w || dest.Height < 1 || dest.Height > h ||
                bits is not (8 or 15 or 16 or 24 or 32)) throw new InvalidDataException("无效的 RDP 位图。");
            int n = (bits + 7) / 8;
            var rgba = ArrayPool<uint>.Shared.Rent(w * h);
            try
            {
                if ((flags & 1) != 0)
                {
                    if ((flags & 0x400) == 0) { var b = new Reader(data); b.Take(8); data = b.End(); }
                    if (bits == 32) RdpPlanar.Decode(data, w, h, rgba.AsSpan(0, w * h));
                    else
                    {
                        var raw = ArrayPool<uint>.Shared.Rent(w * h);
                        try
                        {
                            DecodeRle(data, n, w, raw.AsSpan(0, w * h));
                            for (int row = 0; row < h; row++)
                            {
                                var source = raw.AsSpan(row * w, w);
                                var target = rgba.AsSpan((h - row - 1) * w, w);
                                if (bits == 16) PixelConvert.FromPacked565(source, target);
                                else for (int col = 0; col < w; col++) target[col] = Color(source[col], bits);
                            }
                        }
                        finally { ArrayPool<uint>.Shared.Return(raw); }
                    }
                }
                else
                {
                    int stride = (w * n + 3) & ~3;
                    if (data.Length == w * n * h) stride = w * n;
                    if (data.Length < stride * h) throw new InvalidDataException("位图行数据不完整。");
                    for (int row = 0; row < h; row++)
                    {
                        var line = data.Slice(row * stride, w * n);
                        var target = rgba.AsSpan((h - row - 1) * w, w);
                        if (bits == 16) PixelConvert.From565(MemoryMarshal.Cast<byte, ushort>(line), target);
                        else if (bits == 24) PixelConvert.From24(line, target, true);
                        else if (bits == 32) PixelConvert.FromBgra(MemoryMarshal.Cast<byte, uint>(line), target);
                        else
                        {
                            var source = new Reader(line);
                            for (int col = 0; col < w; col++) target[col] = Color(Pel(ref source, n), bits);
                        }
                    }
                }
                screen.Put(dest, MemoryMarshal.AsBytes(rgba.AsSpan(0, w * h)), 4 * w);
            }
            finally { ArrayPool<uint>.Shared.Return(rgba); }
        }
        return count != 0;
    }
    private uint Color(uint v, int bits)
    {
        if (bits == 8) return palette[v];
        if (bits == 16) return PixelConvert.Color565(v);
        if (bits == 15)
        {
            uint r = (v >> 10) & 31, g = (v >> 5) & 31, b = v & 31;
            return 0xff000000 | (r << 3 | r >> 2) | ((g << 3 | g >> 2) << 8) | ((b << 3 | b >> 2) << 16);
        }
        return 0xff000000 | ((v >> 16) & 255) | (v & 0xff00) | ((v & 255) << 16);
    }
    private static uint Pel(ref Reader r, int bytes) => bytes switch
    {
        1 => r.U8(),
        2 => r.U16(),
        3 => r.U16() | (uint)r.U8() << 16,
        4 => r.U32(),
        _ => throw new InvalidDataException("位图像素格式无效。")
    };
    internal static void DecodeRle(ReadOnlySpan<byte> encoded, int bytes, int width, Span<uint> output)
    {
        var r = new Reader(encoded);
        uint white = (1u << (8 * bytes)) - 1, fg = white;
        int pos = 0;
        bool lastBackground = false, firstLine = true;
        while (r.Left > 0)
        {
            if (firstLine && pos >= width) { firstLine = false; lastBackground = false; }
            int header = r.U8(), op, count;
            if (header < 0xc0)
            {
                op = header >> 5; count = header & 31;
                count = op == 2 ? (count == 0 ? r.U8() + 1 : count * 8) : (count == 0 ? r.U8() + 32 : count);
            }
            else if (header < 0xf0)
            {
                op = header >> 4; count = header & 15;
                count = op == 13 ? (count == 0 ? r.U8() + 1 : count * 8) : (count == 0 ? r.U8() + 16 : count);
            }
            else
            {
                op = header switch
                {
                    0xf0 => 0,
                    0xf1 => 1,
                    0xf2 => 2,
                    0xf3 => 3,
                    0xf4 => 4,
                    0xf6 => 12,
                    0xf7 => 13,
                    0xf8 => 14,
                    _ => header
                };
                count = header < 0xf9 ? r.U16() : header is 0xf9 or 0xfa ? 8 : 1;
            }
            if (op == 14) count *= 2;
            if (count < 1 || count > output.Length - pos) throw new InvalidDataException("RLE 段长度无效。");
            if (op is 12 or 13) { fg = Pel(ref r, bytes); op = op == 12 ? 1 : 2; }
            uint a = 0, b = 0;
            if (op is 3 or 14) a = Pel(ref r, bytes);
            if (op == 14) b = Pel(ref r, bytes);
            if (op is 3 or 0xfd or 0xfe)
            {
                output.Slice(pos, count).Fill(op == 3 ? a : op == 0xfd ? white : 0);
                pos += count; lastBackground = false; continue;
            }
            if (op == 0 && !lastBackground)
            {
                while (count > 0)
                {
                    int n = Math.Min(count, width - pos % width);
                    var run = output.Slice(pos, n);
                    if (pos < width) run.Clear(); else output.Slice(pos - width, n).CopyTo(run);
                    pos += n; count -= n;
                }
                lastBackground = true; continue;
            }
            int mask = op == 0xf9 ? 3 : 5;
            for (int j = 0; j < count; j++, pos++)
            {
                uint prev = pos < width ? 0 : output[pos - width];
                if (op == 2 && (j & 7) == 0) mask = r.U8();
                output[pos] = op switch
                {
                    0 => lastBackground && j == 0 ? prev ^ fg : prev,
                    1 => prev ^ fg,
                    2 or 0xf9 or 0xfa => (mask & (1 << (j & 7))) != 0 ? prev ^ fg : prev,
                    4 => Pel(ref r, bytes),
                    14 => (j & 1) == 0 ? a : b,
                    _ => throw new InvalidDataException("无效的 RLE 操作码。")
                };
            }
            lastBackground = op == 0;
        }
        if (pos != output.Length) throw new InvalidDataException("RLE 位图不完整。");
    }
}
