using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ICSharpCode.SharpZipLib.Zip.Compression;
using SimdSkia.Imaging;

namespace Remote.Core;

internal sealed class VncRectangles(Stream wire, FrameBuffer screen)
{
    private readonly Inflater zrle = new(), zlib = new();
    private readonly Inflater[] tight = [new(), new(), new(), new()];
    private readonly uint[] tile = new uint[64 * 64], palette = new uint[256];
    private readonly byte[] rgbTile = new byte[64 * 64 * 3];
    private static int Byte(Stream s) => s.ReadByte() is int n and >= 0 ? n : throw new EndOfStreamException();
    private static int U16(Stream s) { Span<byte> b = stackalloc byte[2]; s.ReadExactly(b); return BinaryPrimitives.ReadUInt16BigEndian(b); }
    private static int Length(Stream s, int max = 64 * 1024 * 1024)
    {
        Span<byte> b = stackalloc byte[4]; s.ReadExactly(b); uint n = BinaryPrimitives.ReadUInt32BigEndian(b);
        return n <= max ? (int)n : throw new InvalidDataException("VNC 编码数据过大。");
    }
    private static uint Color(Stream s, int bytes = 4)
    {
        Span<byte> b = stackalloc byte[4]; s.ReadExactly(b[..bytes]); b[3] = 255;
        return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }
    private static int CompactLength(Stream s)
    {
        int low = Byte(s);
        if (low < 128) return low;
        int mid = Byte(s);
        return (low & 127) | ((mid & 127) << 7) | (mid < 128 ? 0 : Byte(s) << 14);
    }
    internal void Draw(Area a, int encoding)
    {
        var (w, h) = screen.Size;
        if (a.Width < 1 || a.Height < 1 || a.X < 0 || a.Y < 0 || a.X > w - a.Width || a.Y > h - a.Height)
            throw new InvalidDataException("VNC 矩形越界。");
        switch (encoding)
        {
            case 0: Raw(a, wire); break;
            case 1: screen.Copy(a, U16(wire), U16(wire)); break;
            case 2:
            case 4:
                int count = Length(wire, 1_000_000); screen.Fill(a, Color(wire));
                for (int i = 0; i < count; i++)
                {
                    uint color = Color(wire);
                    int x, y, rw, rh;
                    if (encoding == 2) { x = U16(wire); y = U16(wire); rw = U16(wire); rh = U16(wire); }
                    else { x = Byte(wire); y = Byte(wire); rw = Byte(wire); rh = Byte(wire); }
                    screen.Fill(Sub(a, x, y, rw, rh), color);
                }
                break;
            case 5: Hextile(a); break;
            case 6:
                using (var data = Inflate(zlib, Length(wire))) { Raw(a, data); data.End(); }
                break;
            case 7: Tight(a); break;
            case 16:
                using (var data = Inflate(zrle, Length(wire))) { Zrle(a, data); data.End(); }
                break;
            default: throw new InvalidDataException($"未协商的 VNC 图像编码 {encoding}。");
        }
    }
    private static Area Sub(Area a, int x, int y, int w, int h)
    {
        if (w < 1 || h < 1 || x > a.Width - w || y > a.Height - h) throw new InvalidDataException("VNC 子矩形越界。");
        return new(a.X + x, a.Y + y, w, h);
    }
    private void Raw(Area a, Stream source)
    {
        int size = a.Width * a.Height * 4;
        var raw = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var pixels = raw.AsSpan(0, size); source.ReadExactly(pixels);
            PixelConvert.Opaque(pixels); screen.Put(a, pixels, a.Width * 4);
        }
        finally { ArrayPool<byte>.Shared.Return(raw); }
    }
    private void Hextile(Area area)
    {
        uint bg = 0xff000000, fg = bg;
        for (int y = 0; y < area.Height; y += 16)
            for (int x = 0; x < area.Width; x += 16)
            {
                var a = Sub(area, x, y, Math.Min(16, area.Width - x), Math.Min(16, area.Height - y));
                int flags = Byte(wire);
                if ((flags & 1) != 0) { Raw(a, wire); continue; }
                if ((flags & 2) != 0) bg = Color(wire);
                if ((flags & 4) != 0) fg = Color(wire);
                screen.Fill(a, bg);
                if ((flags & 8) == 0) continue;
                int count = Byte(wire);
                for (int i = 0; i < count; i++)
                {
                    uint color = (flags & 16) != 0 ? Color(wire) : fg;
                    int xy = Byte(wire), wh = Byte(wire);
                    screen.Fill(Sub(a, xy >> 4, xy & 15, (wh >> 4) + 1, (wh & 15) + 1), color);
                }
            }
    }
    private void Zrle(Area area, Stream data)
    {
        for (int y = 0; y < area.Height; y += 64)
            for (int x = 0; x < area.Width; x += 64)
            {
                var a = Sub(area, x, y, Math.Min(64, area.Width - x), Math.Min(64, area.Height - y));
                int mode = Byte(data), colors = mode & 127;
                if (mode == 129 || (mode > 16 && mode < 128)) throw new InvalidDataException("无效的 ZRLE 模式。");
                for (int i = 0; i < colors; i++) palette[i] = Color(data, 3);
                if (mode == 1) { screen.Fill(a, palette[0]); continue; }
                int total = a.Width * a.Height;
                if (mode == 0)
                {
                    var rgb = rgbTile.AsSpan(0, total * 3); data.ReadExactly(rgb);
                    PixelConvert.From24(rgb, tile.AsSpan(0, total), false);
                }
                else if (mode < 128)
                {
                    int bits = colors <= 2 ? 1 : colors <= 4 ? 2 : 4;
                    for (int row = 0; row < a.Height; row++)
                    {
                        int packed = 0;
                        for (int col = 0; col < a.Width; col++)
                        {
                            int offset = col * bits % 8;
                            if (offset == 0) packed = Byte(data);
                            int index = (packed >> (8 - bits - offset)) & ((1 << bits) - 1);
                            if (index >= colors) throw new InvalidDataException("无效的 ZRLE 调色板索引。");
                            tile[row * a.Width + col] = palette[index];
                        }
                    }
                }
                else
                {
                    for (int pos = 0; pos < total;)
                    {
                        uint color; bool run = true;
                        if (colors == 0) color = Color(data, 3);
                        else
                        {
                            int code = Byte(data); run = (code & 128) != 0;
                            if ((code & 127) >= colors) throw new InvalidDataException("无效的 ZRLE 游程索引。");
                            color = palette[code & 127];
                        }
                        int n = 1;
                        if (run)
                        {
                            int increment;
                            do { increment = Byte(data); n += increment; if (n > total - pos) throw new InvalidDataException("ZRLE 游程越界。"); }
                            while (increment == 255);
                        }
                        tile.AsSpan(pos, n).Fill(color); pos += n;
                    }
                }
                screen.Put(a, MemoryMarshal.AsBytes(tile.AsSpan(0, total)), a.Width * 4);
            }
    }
    private void Tight(Area a)
    {
        int control = Byte(wire);
        for (int i = 0; i < 4; i++) if ((control & (1 << i)) != 0) tight[i].Reset();
        int mode = control >> 4;
        if (mode == 8) { screen.Fill(a, Color(wire, 3)); return; }
        if (mode == 9)
        {
            var jpeg = new byte[CompactLength(wire)]; wire.ReadExactly(jpeg);
            var info = Sdcb.SimdCodecs.Jpeg.JpegDecoder.ReadInfo(jpeg);
            if (info.Width != a.Width || info.Height != a.Height) throw new InvalidDataException("Tight JPEG 尺寸不符。");
            using var image = JpegCodec.Decode(jpeg); screen.Put(a, image.GetPixelSpan(), image.RowBytes); return;
        }
        if (mode > 7) throw new InvalidDataException("未知的 Tight 模式。");
        int filter = (mode & 4) == 0 ? 0 : Byte(wire);
        if (filter > 2) throw new InvalidDataException("未知的 Tight 过滤器。");
        int colors = 0, stride = a.Width * 3;
        if (filter == 1)
        {
            colors = Byte(wire) + 1;
            for (int i = 0; i < colors; i++) palette[i] = Color(wire, 3);
            stride = colors == 2 ? (a.Width + 7) / 8 : a.Width;
        }
        int size = stride * a.Height;
        byte[] raw = ArrayPool<byte>.Shared.Rent(size);
        uint[] pixels = ArrayPool<uint>.Shared.Rent(a.Width * a.Height);
        try
        {
            if (size < 12) wire.ReadExactly(raw.AsSpan(0, size));
            else { using var stream = Inflate(tight[mode & 3], CompactLength(wire)); stream.ReadExactly(raw.AsSpan(0, size)); stream.End(); }
            if (filter == 2)
                for (int y = 0; y < a.Height; y++)
                    for (int x = 0; x < stride; x++)
                    {
                        int pos = y * stride + x, above = y == 0 ? 0 : raw[pos - stride];
                        int left = x < 3 ? 0 : raw[pos - 3], corner = y == 0 || x < 3 ? 0 : raw[pos - stride - 3];
                        raw[pos] = unchecked((byte)(raw[pos] + Math.Clamp(above + left - corner, 0, 255)));
                    }
            if (filter == 1)
                for (int y = 0; y < a.Height; y++)
                    for (int x = 0; x < a.Width; x++)
                    {
                        int index = colors == 2 ? (raw[y * stride + x / 8] >> (7 - x % 8)) & 1 : raw[y * stride + x];
                        if (index >= colors) throw new InvalidDataException("无效的 Tight 调色板索引。");
                        pixels[y * a.Width + x] = palette[index];
                    }
            else PixelConvert.From24(raw.AsSpan(0, size), pixels.AsSpan(0, a.Width * a.Height), false);
            screen.Put(a, MemoryMarshal.AsBytes(pixels.AsSpan(0, a.Width * a.Height)), a.Width * 4);
        }
        finally { ArrayPool<byte>.Shared.Return(raw); ArrayPool<uint>.Shared.Return(pixels); }
    }
    private InflatePart Inflate(Inflater inflater, int length)
    {
        var compressed = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            wire.ReadExactly(compressed.AsSpan(0, length));
            if (inflater.IsFinished) inflater.Reset();
            inflater.SetInput(compressed, 0, length);
            return new(inflater, compressed);
        }
        catch { ArrayPool<byte>.Shared.Return(compressed); throw; }
    }
    private sealed class InflatePart(Inflater inflater, byte[] compressed) : Stream
    {
        private readonly byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        private int start, end;
        private bool disposed;
        private bool Refill()
        {
            if (start < end) return true;
            start = 0; end = inflater.Inflate(buffer, 0, buffer.Length);
            if (end == 0 && !inflater.IsFinished && !inflater.IsNeedingInput) throw new InvalidDataException("无效的 VNC 压缩流。");
            return end != 0;
        }
        public void End() { if (ReadByte() != -1) throw new InvalidDataException("VNC 解压数据超过矩形尺寸。"); }
        public override int ReadByte() => Refill() ? buffer[start++] : -1;
        public override int Read(Span<byte> dst)
        {
            if (!Refill()) return 0;
            int n = Math.Min(end - start, dst.Length); buffer.AsSpan(start, n).CopyTo(dst); start += n; return n;
        }
        public override int Read(byte[] b, int o, int n) => Read(b.AsSpan(o, n));
        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                ArrayPool<byte>.Shared.Return(buffer); ArrayPool<byte>.Shared.Return(compressed);
            }
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin where) => throw new NotSupportedException();
        public override void SetLength(long n) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }
}
