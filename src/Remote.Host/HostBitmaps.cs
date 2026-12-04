using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Remote.Core;
using SimdSkia.Imaging;

namespace Remote.Host;

internal sealed class HostBitmaps(int width, int height, int depth, bool planar, HostRdpWire wire,
    int left = 0, int top = 0) : IDisposable
{
    private const int TileWidth = 64, TileHeight = 32;
    private const int PauseWidth = 320, PauseHeight = 108;
    private static readonly Lazy<byte[]> PauseImage = new(() =>
    {
        using var resource = typeof(HostBitmaps).Assembly.GetManifestResourceStream("Remote.Host.DesktopPaused.png")!;
        using var png = new MemoryStream();
        resource.CopyTo(png);
        using var image = PngCodec.Decode(png.ToArray());
        var pixels = image.CopyBytes();
        for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return pixels;
    });
    private readonly byte[] previous = ArrayPool<byte>.Shared.Rent(checked(width * height * 4));
    private readonly byte[] update = new byte[22 + TileWidth * TileHeight * 4];
    private readonly ArrayBufferWriter<byte> batch = new(16384);
    private readonly byte[] tile = new byte[TileWidth * TileHeight * 4];
    private bool containsFrame;
    private int position;

    internal void Frame(ReadOnlySpan<byte> bgra, bool full, CancellationToken token)
        => Frame(bgra, new(0, 0, width, height), full, token);

    internal void Paused(CancellationToken token)
    {
        Span<byte> frame = previous.AsSpan(0, width * height * 4);
        frame.Clear();
        if (width >= PauseWidth && height >= PauseHeight)
        {
            ReadOnlySpan<byte> card = PauseImage.Value;
            int offset = ((height - PauseHeight) / 2 * width + (width - PauseWidth) / 2) * 4;
            for (int row = 0; row < PauseHeight; row++)
                card.Slice(row * PauseWidth * 4, PauseWidth * 4).CopyTo(frame[(offset + row * width * 4)..]);
        }
        Frame(frame, true, token);
    }

    internal bool Frame(ReadOnlySpan<byte> bgra, Area region, bool full, CancellationToken token)
    {
        full |= !containsFrame;
        if (region.Width <= 0 || region.Height <= 0 || region.X < 0 || region.Y < 0 ||
            region.Width > width - region.X || region.Height > height - region.Y ||
            bgra.Length != (long)region.Width * region.Height * 4 ||
            full && (region.Width != width || region.Height != height))
            throw new InvalidDataException("屏幕更新区域或像素缓冲长度无效。");
        bool sent = false;
        uint rgb = depth == 16 ? 0x00f8fcf8u : 0x00ffffffu;
        if (!BitConverter.IsLittleEndian) rgb = BinaryPrimitives.ReverseEndianness(rgb);
        for (int y = 0; y < region.Height; y += TileHeight)
        {
            token.ThrowIfCancellationRequested();
            int h = Math.Min(TileHeight, region.Height - y);
            for (int x = 0; x < region.Width; x += TileWidth)
            {
                int w = Math.Min(TileWidth, region.Width - x);
                var source = bgra[(4 * (y * region.Width + x))..];
                Area changed = new(0, 0, w, h);
                if (!full)
                {
                    var last = previous.AsSpan(4 * ((region.Y + y) * width + region.X + x));
                    changed = ChangedBounds(MemoryMarshal.Cast<byte, uint>(source), region.Width,
                        MemoryMarshal.Cast<byte, uint>(last), width, w, h, rgb);
                    if (changed.Width == 0) continue;
                    source = source[(4 * (changed.Y * region.Width + changed.X))..];
                    last = last[(4 * (changed.Y * width + changed.X))..];
                    for (int row = 0; row < changed.Height; row++)
                        source.Slice(row * region.Width * 4, changed.Width * 4).CopyTo(last[(row * width * 4)..]);
                }
                Tile(source, region.Width, region.X + x + changed.X, region.Y + y + changed.Y, changed.Width, changed.Height);
                sent = true;
            }
        }
        wire.Flush(batch);
        if (full) bgra.CopyTo(previous);
        containsFrame = true;
        return sent;
    }

    private static Area ChangedBounds(ReadOnlySpan<uint> pixels, int stride, ReadOnlySpan<uint> previous,
        int previousStride, int w, int h, uint rgb)
    {
        int top = 0, bottom = h - 1;
        while (top < h && SameColors(pixels.Slice(top * stride, w), previous.Slice(top * previousStride, w), rgb)) top++;
        if (top == h) return default;
        while (bottom > top && SameColors(pixels.Slice(bottom * stride, w), previous.Slice(bottom * previousStride, w), rgb)) bottom--;
        int left = w, right = 0;
        for (int y = top; y <= bottom && (left > 0 || right < w); y++)
        {
            var a = pixels.Slice(y * stride, w);
            var b = previous.Slice(y * previousStride, w);
            if (left > 0 && !SameColors(a[..left], b[..left], rgb))
            {
                int x = 0;
                while (((a[x] ^ b[x]) & rgb) == 0) x++;
                left = x;
            }
            if (right < w && !SameColors(a[right..], b[right..], rgb))
            {
                int x = w;
                while (((a[x - 1] ^ b[x - 1]) & rgb) == 0) x--;
                right = x;
            }
        }
        return new(left, top, right - left, bottom - top + 1);
    }

    private static bool SameColors(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, uint rgb)
    {
        // XRGB padding and the low bits discarded by RGB565 are invisible at the negotiated color depth.
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var mask = new Vector<uint>(rgb);
            for (; i <= a.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                if (((new Vector<uint>(a[i..]) ^ new Vector<uint>(b[i..])) & mask) != Vector<uint>.Zero) return false;
        }
        for (; i < a.Length; i++) if (((a[i] ^ b[i]) & rgb) != 0) return false;
        return true;
    }

    private void Tile(ReadOnlySpan<byte> frame, int stride, int x, int y, int w, int h)
    {
        int rowSize = (w * (depth / 8) + 3) & ~3;
        int length = rowSize * h, flags = 0;
        int compressed = planar && depth == 32 ? EncodePlanar(frame, stride, 0, 0, w, h, tile.AsSpan(0, length - 1)) : 0;
        if (compressed > 0) { length = compressed; flags = 0x401; }
        else
        {
            for (int row = 0; row < h; row++)
            {
                var source = frame.Slice(4 * (h - row - 1) * stride, w * 4);
                var target = tile.AsSpan(row * rowSize, rowSize);
                if (depth == 32) { source.CopyTo(target); continue; }
                target.Clear();
                for (int col = 0; col < w; col++)
                {
                    var pixel = source[(col * 4)..];
                    if (depth == 24) pixel[..3].CopyTo(target[(col * 3)..]);
                    else
                    {
                        ushort rgb = (ushort)(((pixel[2] & 0xf8) << 8) | ((pixel[1] & 0xfc) << 3) | (pixel[0] >> 3));
                        BinaryPrimitives.WriteUInt16LittleEndian(target[(col * 2)..], rgb);
                    }
                }
            }
        }
        // Separate Bitmap Updates interoperate with Windows clients that only draw the first rectangle.
        // Coalesce the complete TPKTs into TLS records to retain throughput.
        position = 0; Write(1); Write(1);
        Write(left + x); Write(top + y); Write(left + x + w - 1); Write(top + y + h - 1);
        Write(w); Write(h); Write(depth); Write(flags); Write(length);
        tile.AsSpan(0, length).CopyTo(update.AsSpan(position));
        wire.Data(2, update.AsSpan(0, position + length), batch);
    }

    private void Write(int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(update.AsSpan(position), (ushort)value);
        position += 2;
    }

    // Opaque RDP 6.0 planes use bottom-up rows and zig-zag encoded vertical deltas.
    internal static int EncodePlanar(ReadOnlySpan<byte> source, int stride, int x, int y, int w, int h, Span<byte> output)
    {
        if (output.IsEmpty || w is < 1 or > 256) return 0;
        int pos = 0;
        output[pos++] = 0x30;
        Span<byte> row = stackalloc byte[w];
        for (int plane = 2; plane >= 0; plane--)
        {
            for (int scan = h - 1; scan >= 0; scan--)
            {
                int at = ((y + scan) * stride + x) * 4 + plane;
                for (int col = 0; col < w; col++, at += 4)
                {
                    if (scan == h - 1) row[col] = source[at];
                    else
                    {
                        int delta = unchecked((sbyte)(source[at] - source[at + stride * 4]));
                        row[col] = (byte)((delta << 1) ^ (delta >> 7));
                    }
                }
                int n = EncodeRow(row[..w], output[pos..]);
                if (n == 0) return 0;
                pos += n;
            }
        }
        return pos;
    }

    private static int EncodeRow(ReadOnlySpan<byte> row, Span<byte> output)
    {
        int x = 0, pos = 0;
        byte last = 0;
        while (x < row.Length)
        {
            if (pos == output.Length) return 0;
            int run = 0;
            while (run < 47 && x + run < row.Length && row[x + run] == last) run++;
            if (run >= 3)
            {
                output[pos++] = (byte)(run switch { < 16 => run, < 32 => ((run - 16) << 4) | 1, _ => ((run - 32) << 4) | 2 });
                x += run;
                continue;
            }
            int bytes = 1;
            while (bytes < 15 && x + bytes < row.Length)
            {
                int next = x + bytes;
                if (next + 2 < row.Length && row[next] == row[next - 1] &&
                    row[next + 1] == row[next] && row[next + 2] == row[next]) break;
                bytes++;
            }
            if (pos + 1 + bytes > output.Length) return 0;
            output[pos++] = (byte)(bytes << 4);
            row.Slice(x, bytes).CopyTo(output[pos..]); pos += bytes; x += bytes; last = row[x - 1];
        }
        return pos;
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(previous, clearArray: true);
        Array.Clear(update);
        Array.Clear(tile);
        batch.Clear();
    }
}
