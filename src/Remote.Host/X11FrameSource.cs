using System.Numerics;
using System.Runtime.InteropServices;
using Remote.Core;

namespace Remote.Host;

// XCB replies and MIT-SHM memory remain valid until the next capture on the output worker.
internal sealed unsafe class X11FrameSource : IDisposable
{
    private readonly nint connection;
    private readonly uint root, red, green, blue;
    private readonly int x, y, width, height, scanlinePad, bytesPerPixel, size;
    private readonly bool littleEndian, nativeBgra;
    private readonly int[] columns, rows, xFractions, yFractions;
    private readonly byte[]? output, converted;
    private uint segment;
    private nint shared, reply;
    private X11Damage? damage;
    private long nextAudit;
    internal int Width { get; }
    internal int Height { get; }
    internal bool TracksDamage => damage != null;

    internal X11FrameSource(uint root, int depth, uint red, uint green, uint blue, int x, int y, int width, int height, ClientDesktop requested)
    {
        this.root = root; this.red = red; this.green = green; this.blue = blue;
        this.x = x; this.y = y; this.width = width; this.height = height;
        if (width < 1 || height < 1 || (long)width * height > 33_554_432) throw new IOException("X11 显示区域尺寸无效。");
        (Width, Height) = requested.Fit(width, height);
        columns = []; rows = []; xFractions = []; yFractions = [];
        connection = xcb_connect(0, out _);
        try
        {
            if (connection == 0 || xcb_connection_has_error(connection) != 0) throw new IOException("无法连接当前 X11 显示。");
            var setup = xcb_get_setup(connection);
            littleEndian = Marshal.ReadByte(setup, 30) == 0;
            byte* formats = (byte*)xcb_setup_pixmap_formats(setup);
            for (int i = 0; i < xcb_setup_pixmap_formats_length(setup); i++, formats += 8)
            {
                if (formats[0] != depth) continue;
                bytesPerPixel = formats[1] / 8;
                int pad = formats[2];
                if (pad is 8 or 16 or 32) scanlinePad = pad / 8;
                break;
            }
            if (bytesPerPixel is < 2 or > 4 || scanlinePad == 0 || red == 0 || green == 0 || blue == 0)
                throw new IOException("X11 需要使用 TrueColor 显示模式。");
            size = checked(Stride(width) * height);
            nativeBgra = bytesPerPixel == 4 && littleEndian && red == 0xff0000 && green == 0xff00 && blue == 0xff;
            if (!nativeBgra) converted = new byte[checked(width * height * 4)];
            if (Width != width || Height != height)
            {
                output = new byte[checked(Width * Height * 4)];
                columns = new int[Width]; xFractions = new int[Width];
                rows = new int[Height]; yFractions = new int[Height];
                for (int i = 0; i < Width; i++) (columns[i], xFractions[i]) = Sample(i, width, Width);
                for (int i = 0; i < Height; i++) (rows[i], yFractions[i]) = Sample(i, height, Height);
            }
            // Asking libxcb to issue a request for an absent extension can close the whole connection.
            if (QueryExtension(connection, "MIT-SHM", out _))
                try { Attach(); } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
            damage = X11Damage.TryCreate(connection, root);
        }
        catch { Dispose(); throw; }
    }

    private void Attach()
    {
        int id = shmget(0, (nuint)size, 0x200 | 0x180); // IPC_CREAT, owner read/write.
        if (id < 0) return;
        nint memory = shmat(id, 0, 0);
        try
        {
            if (memory == -1) return;
            uint xid = xcb_generate_id(connection);
            var error = xcb_request_check(connection, xcb_shm_attach_checked(connection, xid, (uint)id, 0));
            if (error != 0) { NativeMemory.Free((void*)error); return; }
            if (xcb_connection_has_error(connection) != 0) return;
            segment = xid; shared = memory;
        }
        finally
        {
            shmctl(id, 0, 0); // The kernel removes the segment when both clients detach, including after a crash.
            if (memory != -1 && shared == 0) shmdt(memory);
        }
    }
    private int Stride(int pixelWidth) => (pixelWidth * bytesPerPixel + scanlinePad - 1) & -scanlinePad;

    internal ReadOnlySpan<byte> Read(bool force, out Area region)
    {
        Area dirty = default;
        try { if (damage != null) dirty = damage.Take(); }
        catch (IOException) { damage = null; } // Capture and compare pixels if this X server loses damage tracking.
        long now = Environment.TickCount64;
        bool audit = force || now >= nextAudit;
        if (audit) nextAudit = now + 3000; // Also catches direct-rendering drivers which miss damage notifications.
        if (damage == null || audit) region = new(0, 0, Width, Height);
        else
        {
            int l = Math.Max(0, dirty.X - x), r = Math.Min(width, dirty.X + dirty.Width - x);
            int t = Math.Max(0, dirty.Y - y), b = Math.Min(height, dirty.Y + dirty.Height - y);
            if (l >= r || t >= b) { region = default; return []; }
            if (output != null)
            {
                // Either neighbor of a bilinear sample may have changed.
                (l, r) = OutputRange(columns, l, r);
                (t, b) = OutputRange(rows, t, b);
                if (l == r || t == b) { region = default; return []; }
            }
            region = new(l, t, r - l, b - t);
        }
        Area read = region;
        if (output != null)
        {
            int l = columns[region.X], t = rows[region.Y];
            read = new(l, t, Math.Min(width, columns[region.X + region.Width - 1] + 2) - l,
                Math.Min(height, rows[region.Y + region.Height - 1] + 2) - t);
        }
        var pixels = ReadPixels(read);
        if (output == null) return pixels;
        var src = MemoryMarshal.Cast<byte, uint>(pixels);
        var scaled = MemoryMarshal.Cast<byte, uint>(output.AsSpan(0, region.Width * region.Height * 4));
        int dst = 0;
        for (int row = region.Y; row < region.Y + region.Height; row++)
        {
            int a = (rows[row] - read.Y) * read.Width, b = (Math.Min(rows[row] + 1, height - 1) - read.Y) * read.Width;
            for (int col = region.X; col < region.X + region.Width; col++)
            {
                int l = columns[col] - read.X, r = Math.Min(columns[col] + 1, width - 1) - read.X;
                scaled[dst++] = Mix(Mix(src[a + l], src[a + r], xFractions[col]),
                    Mix(src[b + l], src[b + r], xFractions[col]), yFractions[row]);
            }
        }
        return MemoryMarshal.AsBytes(scaled);
    }

    internal static (int Start, int End) OutputRange(int[] samples, int start, int end)
    {
        int LowerBound(int value)
        {
            int lo = 0, hi = samples.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (samples[mid] < value) lo = mid + 1; else hi = mid;
            }
            return lo;
        }
        return (LowerBound(start - 1), LowerBound(end));
    }

    private ReadOnlySpan<byte> ReadPixels(Area read)
    {
        if (reply != 0) { NativeMemory.Free((void*)reply); reply = 0; }
        int stride = Stride(read.Width), length = stride * read.Height;
        short px = checked((short)(x + read.X)), py = checked((short)(y + read.Y));
        nint data;
        if (shared != 0)
        {
            uint cookie = xcb_shm_get_image(connection, root, px, py, (ushort)read.Width, (ushort)read.Height, uint.MaxValue, 2, segment, 0);
            reply = xcb_shm_get_image_reply(connection, cookie, 0);
            if (reply == 0 || (uint)Marshal.ReadInt32(reply, 12) != length) throw CaptureError();
            data = shared;
        }
        else
        {
            uint cookie = xcb_get_image(connection, 2, root, px, py, (ushort)read.Width, (ushort)read.Height, uint.MaxValue);
            reply = xcb_get_image_reply(connection, cookie, 0);
            if (reply == 0 || xcb_get_image_data_length(reply) < length) throw CaptureError();
            data = xcb_get_image_data(reply);
        }
        var pixels = new ReadOnlySpan<byte>((void*)data, length);
        if (!nativeBgra)
        {
            var dest = MemoryMarshal.Cast<byte,uint>(converted.AsSpan(0, read.Width * read.Height * 4));
            for (int row = 0; row < read.Height; row++)
                for (int col = 0; col < read.Width; col++)
                {
                    int at = row * stride + col * bytesPerPixel; uint v = 0;
                    for (int b = 0; b < bytesPerPixel; b++) v |= (uint)pixels[at + b] << (8 * (littleEndian ? b : bytesPerPixel - b - 1));
                    dest[row * read.Width + col] = Channel(v, red) << 16 | Channel(v, green) << 8 | Channel(v, blue);
                }
            return MemoryMarshal.AsBytes(dest);
        }
        return pixels;
    }
    private static IOException CaptureError() => new("X11 屏幕已关闭或显示尺寸已改变，请重新连接。");
    private static uint Channel(uint value, uint mask)
    {
        int shift = BitOperations.TrailingZeroCount(mask);
        return (uint)((ulong)((value & mask) >> shift) * 255 / (mask >> shift));
    }
    private static (int At, int Fraction) Sample(int i, int source, int dest)
    {
        long pos = Math.Clamp((2L * i + 1) * source * 128 / dest - 128, 0, (source - 1L) * 256);
        return ((int)(pos >> 8), (int)(pos & 255));
    }
    private static uint Mix(uint a, uint b, int fraction)
    {
        uint f = (uint)fraction, g = 256 - f;
        return ((((a & 0xff00ff) * g + (b & 0xff00ff) * f) >> 8) & 0xff00ff) |
               ((((a & 0xff00) * g + (b & 0xff00) * f) >> 8) & 0xff00);
    }
    public void Dispose()
    {
        if (reply != 0) NativeMemory.Free((void*)reply);
        if (segment != 0) { xcb_shm_detach(connection, segment); xcb_flush(connection); }
        if (shared != 0) shmdt(shared);
        if (connection != 0) xcb_disconnect(connection);
    }
    private const string Xcb = "libxcb.so.1", Shm = "libxcb-shm.so.0";
    internal static bool QueryExtension(nint c, string name, out byte firstEvent)
    {
        firstEvent = 0;
        nint response = xcb_query_extension_reply(c, xcb_query_extension(c, (ushort)name.Length, name), 0);
        if (response == 0) return false;
        try { firstEvent = Marshal.ReadByte(response, 10); return Marshal.ReadByte(response, 8) != 0; }
        finally { NativeMemory.Free((void*)response); }
    }
    [DllImport(Xcb)] private static extern uint xcb_query_extension(nint c, ushort length, string name);
    [DllImport(Xcb)] private static extern nint xcb_query_extension_reply(nint c, uint cookie, nint error);
    [DllImport(Xcb)] private static extern nint xcb_connect(nint display, out int screen);
    [DllImport(Xcb)] private static extern int xcb_connection_has_error(nint c);
    [DllImport(Xcb)] private static extern nint xcb_get_setup(nint c);
    [DllImport(Xcb)] private static extern nint xcb_setup_pixmap_formats(nint setup);
    [DllImport(Xcb)] private static extern int xcb_setup_pixmap_formats_length(nint setup);
    [DllImport(Xcb)] private static extern uint xcb_generate_id(nint c);
    [DllImport(Xcb)] private static extern nint xcb_request_check(nint c, uint cookie);
    [DllImport(Xcb)] private static extern uint xcb_get_image(nint c, byte format, uint drawable, short x, short y, ushort w, ushort h, uint mask);
    [DllImport(Xcb)] private static extern nint xcb_get_image_reply(nint c, uint cookie, nint error);
    [DllImport(Xcb)] private static extern nint xcb_get_image_data(nint reply);
    [DllImport(Xcb)] private static extern int xcb_get_image_data_length(nint reply);
    [DllImport(Xcb)] private static extern int xcb_flush(nint c);
    [DllImport(Xcb)] private static extern void xcb_disconnect(nint c);
    [DllImport(Shm)] private static extern uint xcb_shm_attach_checked(nint c, uint segment, uint id, byte readOnly);
    [DllImport(Shm)] private static extern uint xcb_shm_detach(nint c, uint segment);
    [DllImport(Shm)] private static extern uint xcb_shm_get_image(nint c, uint drawable, short x, short y, ushort w, ushort h, uint mask, byte format, uint segment, uint offset);
    [DllImport(Shm)] private static extern nint xcb_shm_get_image_reply(nint c, uint cookie, nint error);
    [DllImport("libc")] private static extern int shmget(int key, nuint bytes, int flags);
    [DllImport("libc")] private static extern nint shmat(int id, nint address, int flags);
    [DllImport("libc")] private static extern int shmdt(nint address);
    [DllImport("libc")] private static extern int shmctl(int id, int command, nint info);
}
