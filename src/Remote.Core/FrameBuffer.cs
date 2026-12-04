using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SimdSkia;

namespace Remote.Core;

public readonly record struct Area(int X, int Y, int Width, int Height);
public sealed record FramePatch(Area Area, int DesktopWidth, int DesktopHeight, PixelBuffer Pixels) : IDisposable
{
    public void Dispose() => Pixels.Dispose();
}

public sealed class FrameBuffer : IDisposable
{
    private readonly object gate = new();
    private PixelBuffer? pixels;
    private readonly List<Area> dirty = new(8);
    public (int Width, int Height) Size { get { lock (gate) return (pixels?.Width ?? 0, pixels?.Height ?? 0); } }

    internal static void CheckSize(int w, int h)
    {
        if (w < 1 || h < 1 || w > 8192 || h > 8192 || (long)w * h > 16_777_216)
            throw new InvalidDataException("远端画面尺寸超出限制。");
    }
    internal void Resize(int w, int h)
    {
        CheckSize(w, h);
        lock (gate)
        {
            if (pixels?.Width == w && pixels.Height == h) return;
            pixels?.Dispose();
            pixels = new PixelBuffer(w, h, PixelFormat.Rgba8888, AlphaFormat.Opaque);
            MemoryMarshal.Cast<byte, uint>(pixels.GetPixelSpan()).Fill(0xff000000);
            dirty.Clear();
            dirty.Add(new(0, 0, w, h));
        }
    }
    private PixelBuffer Check(Area r)
    {
        if (pixels == null || r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 ||
            r.Width > pixels.Width - r.X || r.Height > pixels.Height - r.Y)
            throw new InvalidDataException("远端矩形超出画面。");
        return pixels;
    }
    private void Mark(Area r)
    {
        // Keep far-apart edits separate. A blinking caret and a clock should not force a full-screen copy.
        for (int i = dirty.Count - 1; i >= 0; i--)
        {
            var a = dirty[i]; var joined = Union(a, r);
            if (joined == a) return;
            if (AreaSize(joined) > (AreaSize(a) + AreaSize(r)) * 5 / 4 + 64) continue;
            dirty.RemoveAt(i); r = joined;
        }
        if (dirty.Count == 8)
        {
            int best = 0; long waste = long.MaxValue;
            for (int i = 0; i < dirty.Count; i++)
            {
                long cost = AreaSize(Union(dirty[i], r)) - AreaSize(dirty[i]);
                if (cost < waste) { best = i; waste = cost; }
            }
            dirty[best] = Union(dirty[best], r); return;
        }
        dirty.Add(r);
    }
    private static long AreaSize(Area a) => (long)a.Width * a.Height;
    private static Area Union(Area a, Area r)
    {
        int x = Math.Min(a.X, r.X), y = Math.Min(a.Y, r.Y);
        return new(x, y, Math.Max(a.X + a.Width, r.X + r.Width) - x,
            Math.Max(a.Y + a.Height, r.Y + r.Height) - y);
    }
    internal void Put(Area r, ReadOnlySpan<byte> rgba, int stride)
    {
        lock (gate)
        {
            var p = Check(r);
            for (int y = 0; y < r.Height; y++)
                rgba.Slice(y * stride, r.Width * 4).CopyTo(p.GetRowSpan(r.Y + y)[(4 * r.X)..]);
            Mark(r);
        }
    }
    internal void Fill(Area r, uint color)
    {
        lock (gate)
        {
            var p = Check(r);
            for (int y = r.Y; y < r.Y + r.Height; y++)
                MemoryMarshal.Cast<byte, uint>(p.GetRowSpan(y)).Slice(r.X, r.Width).Fill(color);
            Mark(r);
        }
    }
    internal void Copy(Area dest, int sx, int sy)
    {
        lock (gate)
        {
            var p = Check(dest);
            Check(new(sx, sy, dest.Width, dest.Height));
            for (int i = 0; i < dest.Height; i++)
            {
                int row = sy < dest.Y ? dest.Height - 1 - i : i;
                p.GetRowSpan(sy + row).Slice(sx * 4, dest.Width * 4)
                    .CopyTo(p.GetRowSpan(dest.Y + row)[(dest.X * 4)..]);
            }
            Mark(dest);
        }
    }
    public FramePatch? TakePatch()
    {
        lock (gate)
        {
            if (dirty.Count == 0 || pixels == null) return null;
            var r = dirty[0];
            var copy = PixelBuffer.Rent(r.Width, r.Height, PixelFormat.Rgba8888, AlphaFormat.Opaque);
            for (int y = 0; y < r.Height; y++)
                pixels.GetRowSpan(r.Y + y).Slice(r.X * 4, r.Width * 4).CopyTo(copy.GetRowSpan(y));
            dirty.RemoveAt(0);
            return new(r, pixels.Width, pixels.Height, copy);
        }
    }
    public void Dispose() { lock (gate) { pixels?.Dispose(); pixels = null; dirty.Clear(); } }
}

internal static class PixelConvert
{
    internal static void FromBgra(ReadOnlySpan<uint> source, Span<uint> target)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= target.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            {
                var v = new Vector<uint>(source[i..]);
                (new Vector<uint>(0xff000000u) | ((v >> 16) & new Vector<uint>(255)) |
                    (v & new Vector<uint>(0xff00)) | ((v & new Vector<uint>(255)) << 16)).CopyTo(target[i..]);
            }
        for (; i < target.Length; i++)
        {
            uint v = source[i]; target[i] = 0xff000000u | ((v >> 16) & 255) | (v & 0xff00) | ((v & 255) << 16);
        }
    }
    internal static void From24(ReadOnlySpan<byte> rgb, Span<uint> dst, bool bgr)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var map = bgr
                ? Vector128.Create((byte)2, 1, 0, 255, 5, 4, 3, 255, 8, 7, 6, 255, 11, 10, 9, 255)
                : Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255);
            for (; i + 4 <= dst.Length && i * 3 + 16 <= rgb.Length; i += 4)
            {
                var v = MemoryMarshal.Read<Vector128<byte>>(rgb[(i * 3)..]);
                (Vector128.Shuffle(v, map).AsUInt32() | Vector128.Create(0xff000000u)).CopyTo(dst[i..]);
            }
        }
        for (; i < dst.Length; i++)
        {
            int p = 3 * i;
            dst[i] = 0xff000000u | rgb[p + (bgr ? 2 : 0)] | ((uint)rgb[p + 1] << 8) |
                ((uint)rgb[p + (bgr ? 0 : 2)] << 16);
        }
    }
    internal static void Opaque(Span<byte> rgba)
    {
        var words = MemoryMarshal.Cast<byte, uint>(rgba);
        int i = 0;
        var alpha = new Vector<uint>(0xff000000);
        if (Vector.IsHardwareAccelerated)
            for (; i <= words.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                (new Vector<uint>(words[i..]) | alpha).CopyTo(words[i..]);
        for (; i < words.Length; i++) words[i] |= 0xff000000;
    }
    internal static void From565(ReadOnlySpan<ushort> source, Span<uint> output)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= source.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
            {
                Vector.Widen(new Vector<ushort>(source[i..]), out var low, out var high);
                Convert565(low).CopyTo(output[i..]);
                Convert565(high).CopyTo(output[(i + Vector<uint>.Count)..]);
            }
        for (; i < source.Length; i++) output[i] = Color565(source[i]);
    }
    private static Vector<uint> Convert565(Vector<uint> v)
    {
        var r = v >> 11;
        var g = (v >> 5) & new Vector<uint>(63);
        var b = v & new Vector<uint>(31);
        return new Vector<uint>(0xff000000) | (r << 3) | (r >> 2) |
            (((g << 2) | (g >> 4)) << 8) | (((b << 3) | (b >> 2)) << 16);
    }
    internal static void FromPacked565(ReadOnlySpan<uint> source, Span<uint> output)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= source.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                Convert565(new Vector<uint>(source[i..])).CopyTo(output[i..]);
        for (; i < source.Length; i++) output[i] = Color565(source[i]);
    }
    internal static uint Color565(uint v)
    {
        uint r = v >> 11, g = (v >> 5) & 63, b = v & 31;
        return 0xff000000 | (r << 3) | (r >> 2) | (((g << 2) | (g >> 4)) << 8) |
            (((b << 3) | (b >> 2)) << 16);
    }
}
