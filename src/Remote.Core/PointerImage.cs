using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Remote.Core;

public enum PointerStyle : byte { Default, Hidden, Image }
public sealed record PointerImage(PointerStyle Style, int Width, int Height, int HotX, int HotY, byte[] Rgba)
{
    internal static readonly PointerImage Default = new(PointerStyle.Default, 0, 0, 0, 0, []);
    internal static readonly PointerImage Hidden = new(PointerStyle.Hidden, 0, 0, 0, 0, []);
}

internal sealed class RdpPointers(Action<PointerImage> changed, Func<int, uint> palette)
{
    // Matches the pointer cache sizes advertised in the activation capabilities.
    private readonly PointerImage?[] cache = new PointerImage[20];
    internal void Slow(ref Reader r)
    {
        int type = r.U16(); r.U16();
        switch (type)
        {
            case 1: changed(r.U32() == 0 ? PointerImage.Hidden : PointerImage.Default); break;
            case 6: Color(ref r, 24); break;
            case 7: Cached(r.U16()); break;
            case 8: int depth = r.U16(); Color(ref r, depth); break;
        }
    }
    internal void Fast(int type, ref Reader r)
    {
        switch (type)
        {
            case 5: changed(PointerImage.Hidden); break;
            case 6: changed(PointerImage.Default); break;
            case 9: Color(ref r, 24); break;
            case 10: Cached(r.U16()); break;
            case 11: int depth = r.U16(); Color(ref r, depth); break;
        }
    }
    private void Cached(int index)
    {
        if ((uint)index < cache.Length && cache[index] is { } shape) changed(shape);
    }
    private void Color(ref Reader r, int depth)
    {
        int index = r.U16(), hotX = r.U16(), hotY = r.U16(), w = r.U16(), h = r.U16();
        int andSize = r.U16(), xorSize = r.U16();
        var xor = r.Take(xorSize); var mask = r.Take(andSize);
        if (index >= cache.Length || w is < 1 or > 96 || h is < 1 or > 96 ||
            depth is not (1 or 4 or 8 or 15 or 16 or 24 or 32)) return;
        int storage = depth == 15 ? 16 : depth;
        int xorStride = ((w * storage + 15) / 16) * 2, maskStride = ((w + 15) / 16) * 2;
        if (xor.Length < xorStride * h || (mask.Length < maskStride * h && (depth != 32 || mask.Length != 0)))
            throw new InvalidDataException("RDP 指针图像长度无效。");
        bool hasAlpha = false;
        if (depth == 32)
            for (int i = 3; i < xorStride * h; i += 4)
                if (xor[i] != 0) { hasAlpha = true; break; }
        var rgba = new byte[w * h * 4];
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        for (int y = 0; y < h; y++)
        {
            int row = h - y - 1;
            var line = xor.Slice(row * xorStride, xorStride);
            for (int x = 0; x < w; x++)
            {
                uint rgb = depth switch
                {
                    1 => (line[x / 8] & (128 >> (x % 8))) != 0 ? 0xffffffu : 0,
                    4 => palette((line[x / 2] >> (x % 2 == 0 ? 4 : 0)) & 15),
                    8 => palette(line[x]),
                    15 => From555(BinaryPrimitives.ReadUInt16LittleEndian(line[(2 * x)..])),
                    16 => PixelConvert.Color565(BinaryPrimitives.ReadUInt16LittleEndian(line[(2 * x)..])) & 0xffffff,
                    _ => line[x * (depth / 8) + 2] | (uint)line[x * (depth / 8) + 1] << 8 | (uint)line[x * (depth / 8)] << 16
                };
                bool keep = mask.Length != 0 && (mask[row * maskStride + x / 8] & (128 >> (x % 8))) != 0;
                uint alpha = hasAlpha ? line[x * 4 + 3] : keep && rgb == 0 ? 0u : 255u;
                // OS/HTML cursor images cannot invert the underlying desktop. Give inverse pixels a contrasting stipple.
                if (!hasAlpha && keep && rgb != 0) rgb = ((x + y) & 1) == 0 ? 0xffffffu : 0;
                pixels[y * w + x] = rgb | alpha << 24;
            }
        }
        var image = new PointerImage(PointerStyle.Image, w, h, Math.Min(hotX, w - 1), Math.Min(hotY, h - 1), rgba);
        cache[index] = image; changed(image);
    }
    private static uint From555(ushort v)
    {
        uint r = (uint)(v >> 10) & 31, g = (uint)(v >> 5) & 31, b = (uint)v & 31;
        return (r << 3 | r >> 2) | ((g << 3 | g >> 2) << 8) | ((b << 3 | b >> 2) << 16);
    }
}
