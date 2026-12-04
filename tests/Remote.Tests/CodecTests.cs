using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Remote.Core;
using Xunit;
using Xunit.Abstractions;

namespace Remote.Tests;

public class CodecTests(ITestOutputHelper log)
{
    [Fact]
    public void SimdMatchesScalarWithUnalignedTails()
    {
        var random = new Random(903);
        for (int length = 1; length < 260; length++)
        {
            var bytes = new byte[length * 4 + 1]; random.NextBytes(bytes);
            var result = new uint[length];
            var raw = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan(1, length * 2));
            PixelConvert.From565(raw, result);
            for (int i = 0; i < length; i++) Assert.Equal(PixelConvert.Color565(raw[i]), result[i]);
            var packed = result.Select(value => value & 65535).ToArray();
            PixelConvert.FromPacked565(packed, result);
            for (int i = 0; i < length; i++) Assert.Equal(PixelConvert.Color565(packed[i]), result[i]);
            var bgra = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(1, length * 4));
            PixelConvert.FromBgra(bgra, result);
            for (int i = 0; i < length; i++)
                Assert.Equal(0xff000000u | bytes[1 + i * 4 + 2] | (uint)bytes[1 + i * 4 + 1] << 8 | (uint)bytes[1 + i * 4] << 16, result[i]);
            foreach (bool bgr in new[] { false, true })
            {
                PixelConvert.From24(bytes.AsSpan(1, length * 3), result, bgr);
                for (int i = 0; i < length; i++)
                {
                    int p = 1 + i * 3;
                    Assert.Equal(0xff000000u | bytes[p + (bgr ? 2 : 0)] | ((uint)bytes[p + 1] << 8) |
                        ((uint)bytes[p + (bgr ? 0 : 2)] << 16), result[i]);
                }
            }
            var old = bytes.ToArray(); PixelConvert.Opaque(bytes.AsSpan(1, length * 4));
            for (int i = 0; i < length * 4; i++) Assert.Equal(i % 4 == 3 ? 255 : old[i + 1], bytes[i + 1]);
        }
    }
    [Fact]
    public void FullHdConversionThroughput()
    {
        ushort[] source = new ushort[1920 * 1080]; uint[] target = new uint[source.Length];
        for (int i = 0; i < source.Length; i++) source[i] = (ushort)i;
        for (int i = 0; i < 20; i++) PixelConvert.From565(source, target);
        var sw = Stopwatch.StartNew(); long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 120; i++) PixelConvert.From565(source, target);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated; sw.Stop();
        log.WriteLine($"1920x1080 RGB565 → RGBA, 120 frames: {sw.Elapsed.TotalMilliseconds:F1} ms, {sw.Elapsed.TotalMilliseconds / 120:F3} ms/frame, {allocated} managed bytes, SIMD {System.Numerics.Vector.IsHardwareAccelerated}.");
        Assert.Equal(0, allocated); Assert.Equal(PixelConvert.Color565(source[^1]), target[^1]);
    }
    [Fact]
    public void DirtyUnionAndOverlappingCopyPreservePixels()
    {
        using var screen = new FrameBuffer(); screen.Resize(4, 4); screen.TakePatch()!.Dispose();
        screen.Fill(new(1, 1, 2, 1), 0xff332211); screen.Copy(new(1, 2, 2, 2), 1, 1);
        using var patch = screen.TakePatch()!;
        Assert.Equal(new Area(1, 1, 2, 3), patch.Area);
        Assert.Equal(0xff332211u, MemoryMarshal.Cast<byte, uint>(patch.Pixels.GetRowSpan(1))[1]);
        Assert.Equal(0xff000000u, MemoryMarshal.Cast<byte, uint>(patch.Pixels.GetRowSpan(2))[0]);
        Assert.Null(screen.TakePatch());
    }
    [Fact]
    public void DistantEditsRemainTwoSmallPatches()
    {
        using var screen = new FrameBuffer();
        screen.Resize(800, 600); screen.TakePatch()!.Dispose();
        var a = new Area(4, 5, 2, 2); var b = new Area(721, 542, 3, 2);
        screen.Fill(a, 0xffffffff); screen.Fill(b, 0xff000000);
        using var first = screen.TakePatch(); using var second = screen.TakePatch();
        Assert.Equal(a, first!.Area); Assert.Equal(b, second!.Area); Assert.Null(screen.TakePatch());
    }
    [Fact]
    public void RdpInterleavedRleAndBottomUpRows()
    {
        uint[] pixels = new uint[8];
        RdpBitmap.DecodeRle([0x84, 1, 0, 2, 0, 3, 0, 4, 0, 0x04], 2, 4, pixels);
        Assert.Equal(new uint[] { 1, 2, 3, 4, 1, 2, 3, 4 }, pixels);
        Assert.Throws<InvalidDataException>(() => RdpBitmap.DecodeRle([0xf0, 20, 0], 2, 4, pixels));
        using var screen = new FrameBuffer(); screen.Resize(2, 2);
        var data = new Packet(); foreach (int n in new[] { 1, 0, 0, 1, 1, 2, 2, 16, 0, 8, 0x001f, 0xffff, 0xf800, 0x07e0 }) data.U16(n);
        var r = new Reader(data.Array()); new RdpBitmap(screen).Update(ref r);
        using var patch = screen.TakePatch()!;
        Assert.Equal(new uint[] { 0xff0000ff, 0xff00ff00, 0xffff0000, 0xffffffff }, MemoryMarshal.Cast<byte, uint>(patch.Pixels.GetPixelSpan()).ToArray());
    }
    [Fact]
    public void RdpColorPointerPreservesTransparencyHotspotAndCache()
    {
        PointerImage? shape = null;
        var decoder = new RdpPointers(p => shape = p, _ => 0);
        var data = new Packet();
        foreach (int n in new[] { 1, 1, 0, 2, 1, 2, 6 }) data.U16(n);
        data.Bytes([3, 2, 1, 0, 0, 0, 0x40, 0]);
        var r = new Reader(data.Array()); decoder.Fast(9, ref r);
        Assert.Equal(new byte[] { 1, 2, 3, 255, 0, 0, 0, 0 }, shape!.Rgba); Assert.Equal(1, shape.HotX);
        var cached = shape; var hide = new Reader([]); decoder.Fast(5, ref hide); Assert.Equal(PointerStyle.Hidden, shape.Style);
        var slow = new Reader([7, 0, 0, 0, 1, 0]); decoder.Slow(ref slow); Assert.Same(cached, shape);
    }
    [Fact]
    public void RdpPlanarDecodesRawAlphaAndBottomUpDeltaRuns()
    {
        uint[] raw = new uint[4];
        RdpPlanar.Decode([0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0], 2, 2, raw);
        Assert.Equal(new uint[] { 0xff0b0703, 0xff0c0804, 0xff090501, 0xff0a0602 }, raw);
        const int width = 35;
        var pixels = new uint[2 * width];
        RdpPlanar.Decode([0x30,
            0x1f,50,0x31, 0x1f,9,0x31,
            0x1f,20,0x31, 0x32,
            0x1f,7,0x31, 0x1f,2,0x31], width, 2, pixels);
        Assert.All(pixels[..width], p => Assert.Equal(0xff08142du, p));
        Assert.All(pixels[width..], p => Assert.Equal(0xff071432u, p));
        Assert.Throws<InvalidDataException>(() => RdpPlanar.Decode([0x30, 0], 3, 1, new uint[3]));
    }
    [Fact]
    public void VncZrleUsesPersistentDeflateAcrossUpdates()
    {
        using var wire = new MemoryStream(); using var packed = new MemoryStream();
        using var z = new ZLibStream(packed, CompressionLevel.Fastest, true);
        int offset = 0;
        foreach (byte color in new byte[] { 11, 29 })
        {
            z.Write([1, color, 2, 3]); z.Flush(); var buf = packed.ToArray();
            byte[] size = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(size, buf.Length - offset);
            wire.Write(size); wire.Write(buf.AsSpan(offset)); offset = buf.Length;
        }
        wire.Position = 0; using var screen = new FrameBuffer(); screen.Resize(2, 1);
        var decoder = new VncRectangles(wire, screen);
        decoder.Draw(new(0, 0, 1, 1), 16); decoder.Draw(new(1, 0, 1, 1), 16);
        using var patch = screen.TakePatch()!;
        Assert.Equal(new byte[] { 11, 2, 3, 255, 29, 2, 3, 255 }, patch.Pixels.CopyBytes());
    }
    [Fact]
    public void TightPaletteAndHextileSubrectangles()
    {
        byte[] encoded = [0x40, 1, 1, 10, 0, 0, 20, 0, 0, 0x50, 14, 1, 2, 3, 0, 4, 5, 6, 0, 1, 0x10, 0];
        using var s = new FrameBuffer(); s.Resize(4, 2); var decoder = new VncRectangles(new MemoryStream(encoded), s);
        decoder.Draw(new(0, 0, 4, 1), 7); decoder.Draw(new(0, 1, 4, 1), 5);
        using var frame = s.TakePatch()!;
        Assert.Equal(new byte[] { 10, 20, 10, 20 }, new[] { 0, 4, 8, 12 }.Select(i => frame.Pixels.GetRowSpan(0)[i]));
        Assert.Equal(new byte[] { 4, 5, 6, 255 }, frame.Pixels.GetRowSpan(1).Slice(4, 4).ToArray());
    }
    [Theory]
    [InlineData("003.003", 3)]
    [InlineData("003.006", 3)]
    [InlineData("003.007", 7)]
    [InlineData("003.008", 8)]
    [InlineData("003.889", 8)]
    [InlineData("004.001", 8)]
    public void VncBannerNegotiatesPublishedWireVersion(string banner, int expected) =>
        Assert.Equal(expected, VncSession.Version(System.Text.Encoding.ASCII.GetBytes("RFB " + banner + "\n")));
}
