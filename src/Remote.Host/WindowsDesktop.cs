using System.Diagnostics;
using System.Runtime.InteropServices;
using Remote.Core;

namespace Remote.Host;

internal sealed unsafe class WindowsDesktop : IHostDesktop
{
    private const uint SourceCopy = 0x00cc0020, CaptureLayeredWindows = 0x40000000;
    private readonly SharedHostInput.Session inputs;
    private IntPtr memory, bitmap, selected, pixels;
    internal static bool Available => OperatingSystem.IsWindows() && Environment.UserInteractive && OnInputDesktop();

    public int Width { get; }
    public int Height { get; }
    public IHostClipboard? Clipboard { get; }
    public IHostAudio? OpenAudio(int rate) => OperatingSystem.IsWindows() ? new WindowsLoopbackAudio(rate) : null;
    public void CheckAccess() => EnsureAvailable();

    internal WindowsDesktop(ClientDesktop requested, nint clipboardOwner = 0, SharedHostInput? sharedInput = null)
    {
        if (WindowsConsoleHandoff.IsDisconnected()) throw new UnauthorizedAccessException(DisconnectedMessage);
        EnsureAvailable();
        var (w, h) = PhysicalSize();
        (Width, Height) = requested.Fit(w, h);
        inputs = new(sharedInput ?? new(), e => e.Type is HostInput.ScanCode or HostInput.Unicode ? Key(e) : Mouse(e));
        if (clipboardOwner != 0) Clipboard = new WindowsClipboard(clipboardOwner);
    }

    private void CreateBuffer(IntPtr screen)
    {
        var info = new BitmapInfo { Size = 40, Width = Width, Height = -Height, Planes = 1, Bits = 32 };
        memory = CreateCompatibleDC(screen);
        bitmap = CreateDIBSection(screen, ref info, 0, out pixels, IntPtr.Zero, 0);
        if (memory == IntPtr.Zero || bitmap == IntPtr.Zero || pixels == IntPtr.Zero)
            throw new IOException("无法创建屏幕采集缓冲。");
        selected = SelectObject(memory, bitmap);
        if (selected == IntPtr.Zero || selected == new IntPtr(-1)) throw new IOException("无法选择屏幕采集位图。");
        // HALFTONE retains thin glyph strokes when an explicitly smaller session is requested.
        if (SetStretchBltMode(memory, 4) == 0 || !SetBrushOrgEx(memory, 0, 0, IntPtr.Zero))
            throw new IOException("无法设置屏幕采样质量。");
    }

    internal static void ConfigureDpi()
    {
        if (OperatingSystem.IsWindows()) SetProcessDpiAwarenessContext(new IntPtr(-4));
    }

    public ReadOnlySpan<byte> Capture(bool force, out Area region)
    {
        region = new(0, 0, Width, Height);
        EnsureAvailable();
        var (w, h) = PhysicalSize();
        IntPtr screen = GetDC(IntPtr.Zero);
        try
        {
            if (screen == IntPtr.Zero) throw new IOException("无法读取 Windows 主屏（GetDC）。");
            if (memory == IntPtr.Zero) CreateBuffer(screen);
            bool nativeSize = w == Width && h == Height;
            bool Copy(uint operation) => nativeSize
                ? BitBlt(memory, 0, 0, Width, Height, screen, 0, 0, operation)
                : StretchBlt(memory, 0, 0, Width, Height, screen, 0, 0, w, h, operation);
            if (!Copy(SourceCopy | CaptureLayeredWindows))
            {
                EnsureAvailable();
                if (!Copy(SourceCopy))
                {
                    int error = Marshal.GetLastPInvokeError();
                    string operation = nativeSize ? nameof(BitBlt) : nameof(StretchBlt);
                    string detail = error == 0 ? operation : $"{operation}，Win32 {error}";
                    throw new IOException($"Windows 主屏采集失败（{detail}）。");
                }
            }
            if (!GdiFlush()) throw new IOException("Windows 未能完成屏幕缓冲区写入（GdiFlush）。");
            EnsureAvailable();
            return new ReadOnlySpan<byte>((void*)pixels, Width * Height * 4);
        }
        catch (IOException e)
        {
            // A device change can invalidate a previously compatible memory DC.
            ReleaseBuffer();
            if (WindowsConsoleHandoff.IsDisconnected()) throw new UnauthorizedAccessException(DisconnectedMessage, e);
            if (GetSystemMetrics(0x1000) != 0) // SM_REMOTESESSION
                throw new IOException(e.Message + " Remote.Host 正运行在 Windows 远程桌面会话中。请还原外层 mstsc 窗口。共享物理显示器时，请在物理控制台中启动 Remote.Host。", e);
            uint console = WTSGetActiveConsoleSessionId();
            using var process = Process.GetCurrentProcess();
            if (console == uint.MaxValue) throw new IOException(e.Message + " Windows 当前没有连接物理控制台。", e);
            if (console != (uint)process.SessionId)
                throw new IOException(e.Message + $" Remote.Host 位于会话 {process.SessionId}，物理控制台位于会话 {console}。请在物理桌面中启动 Remote.Host。", e);
            throw;
        }
        finally { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); }
    }

    public void Input(ReadOnlySpan<HostInput> events)
    {
        EnsureAvailable();
        inputs.Input(events);
    }

    private static bool Key(HostInput input)
    {
        bool unicode = input.Type == HostInput.Unicode;
        bool release = (input.Flags & 0x8000) != 0;
        int prefix = unicode ? 0 : input.Flags & 0x300;
        if (!unicode && input.A is < 1 or > 255) return false;
        bool pause = prefix == 0x200 && input.A == 0x45;
        uint flags = unicode ? 4u : pause ? 0u : 8u | (prefix == 0x100 ? 1u : 0);
        if (release) flags |= 2;
        var native = new NativeInput
        {
            Type = 1,
            Payload = new InputPayload { Keyboard = new KeyboardInput { Key = (ushort)(pause ? 0x13 : 0), Scan = (ushort)(pause ? 0 : input.A), Flags = flags } }
        };
        return SendInput(1, ref native, sizeof(NativeInput)) == 1;
    }

    private bool Mouse(HostInput input)
    {
        int x = (int)(Math.Clamp(input.A, 0, Width - 1) * 65535L / Math.Max(Width - 1, 1));
        int y = (int)(Math.Clamp(input.B, 0, Height - 1) * 65535L / Math.Max(Height - 1, 1));
        uint flags = input.A < 0 ? 0u : 0x8001u, data = 0;
        bool down = (input.Flags & 0x8000) != 0;
        int changed = input.Flags & 0x7000, extra = input.Flags & 3;
        if (input.Type == HostInput.ExtraMouse)
        {
            if (extra == 0) return false;
            flags |= down ? 0x80u : 0x100u;
            data = (uint)extra;
        }
        else if ((input.Flags & 0x600) != 0)
        {
            flags |= (input.Flags & 0x200) != 0 ? 0x800u : 0x1000u;
            int delta = input.Flags & 0x1ff;
            data = unchecked((uint)(delta >= 256 ? delta - 512 : delta));
            changed = 0;
        }
        else
        {
            if ((changed & 0x1000) != 0) flags |= down ? 2u : 4u;
            if ((changed & 0x2000) != 0) flags |= down ? 8u : 16u;
            if ((changed & 0x4000) != 0) flags |= down ? 32u : 64u;
        }
        var native = new NativeInput
        {
            Payload = new InputPayload { Mouse = new MouseInput { X = x, Y = y, Data = data, Flags = flags } }
        };
        return SendInput(1, ref native, sizeof(NativeInput)) == 1;
    }

    public void ReleaseInput() => inputs.Release(Available);

    private static (int Width, int Height) PhysicalSize()
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        return w > 0 && h > 0 ? (w, h) : throw new IOException("Windows 当前没有可共享的主屏。");
    }

    private static void EnsureAvailable()
    {
        if (!Available) throw new UnauthorizedAccessException(WindowsConsoleHandoff.IsDisconnected()
            ? DisconnectedMessage : "请在已登录并解锁的 Windows 桌面上开启协助。");
    }

    private const string DisconnectedMessage = "外层 Windows 远程桌面已断开。请用原 Windows 账户重新登录，在被控端选择“立即切换并断开 mstsc”，再连接协助端口。";

    private static bool OnInputDesktop()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            Span<char> name = stackalloc char[64];
            fixed (char* p = name)
                if (!GetUserObjectInformationW(desktop, 2, p, (uint)(name.Length * 2), out _)) return false;
            int end = name.IndexOf('\0');
            return end >= 0 && MemoryExtensions.Equals(name[..end], "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    public void Dispose()
    {
        (Clipboard as IDisposable)?.Dispose();
        ReleaseBuffer();
    }

    private void ReleaseBuffer()
    {
        if (selected != IntPtr.Zero && selected != new IntPtr(-1)) SelectObject(memory, selected);
        if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        if (memory != IntPtr.Zero) DeleteDC(memory);
        memory = bitmap = selected = pixels = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, Bits;
        private uint compression, sizeImage;
        private int xPelsPerMeter, yPelsPerMeter;
        private uint colorsUsed, colorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        internal uint Type;
        internal InputPayload Payload;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputPayload
    {
        [FieldOffset(0)] internal MouseInput Mouse;
        [FieldOffset(0)] internal KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y;
        internal uint Data, Flags;
        private uint time;
        private IntPtr extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort Key, Scan;
        internal uint Flags;
        private uint time;
        private IntPtr extra;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr dpi);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetUserObjectInformationW(IntPtr handle, int index, void* info, uint size, out uint required);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref NativeInput inputs, int size);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int xx, int yy, uint op);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool StretchBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int xx, int yy, int sourceWidth, int sourceHeight, uint op);
}
