using System.Runtime.InteropServices;
using Avalonia.Input.Platform;
using Remote.Core;

namespace Remote.Host;

internal sealed class LinuxDesktop : IHostDesktop
{
    private const string X11 = "libX11.so.6", Xtst = "libXtst.so.6", RandR = "libXrandr.so.2";
    private readonly LinuxDesktopAccess access;
    private readonly nint display;
    private readonly int screen, left, top, sourceWidth, sourceHeight;
    private readonly X11FrameSource frames;
    private readonly SharedHostInput.Session inputs;
    private char highSurrogate;
    public IHostClipboard? Clipboard { get; }
    public int Width => frames.Width;
    public int Height => frames.Height;
    public bool TracksDamage => frames.TracksDamage;

    internal static void Initialize() => XInitThreads();
    internal static void Verify()
    {
        nint d = Open();
        try { using var guard = new LinuxDesktopAccess(VirtualTerminal(d)); }
        finally { XCloseDisplay(d); }
    }
    private static nint Open()
    {
        nint d = XOpenDisplay(0);
        if (d == 0) throw new IOException("无法打开当前用户的 X11 显示，请检查 DISPLAY 和 XAUTHORITY。");
        try
        {
            if (XTestQueryExtension(d, out _, out _, out _, out _) == 0) throw new IOException("X11 显示缺少 XTEST 键鼠扩展。");
            return d;
        }
        catch { XCloseDisplay(d); throw; }
    }
    internal LinuxDesktop(ClientDesktop requested, IClipboard? clipboard, SharedHostInput sharedInput)
    {
        display = Open();
        try
        {
            access = new(VirtualTerminal(display));
            screen = XDefaultScreen(display);
            nuint root = XRootWindow(display, screen);
            var area = Monitor(display, root, screen);
            (left, top, sourceWidth, sourceHeight) = area;
            var visual = Marshal.PtrToStructure<Visual>(XDefaultVisual(display, screen));
            if (visual.Class != 4) throw new IOException("X11 需要使用 TrueColor 显示模式。");
            frames = new((uint)root, XDefaultDepth(display, screen), (uint)visual.Red, (uint)visual.Green, (uint)visual.Blue,
                left, top, sourceWidth, sourceHeight, requested);
            inputs = new(sharedInput, Send);
            if (clipboard != null) Clipboard = new LinuxClipboard(clipboard);
        }
        catch { frames?.Dispose(); access?.Dispose(); XCloseDisplay(display); throw; }
    }
    private static int VirtualTerminal(nint d)
    {
        nuint atom = XInternAtom(d, "XFree86_VT", 1);
        if (atom == 0) return 0;
        int error = XGetWindowProperty(d, XRootWindow(d, XDefaultScreen(d)), atom, 0, 1, 0, 0,
            out nuint type, out int format, out nuint count, out _, out nint data);
        try
        {
            if (error != 0) throw new IOException("无法读取 Xorg 所在的物理终端。");
            if (type == 0) return 0;
            if (format != 32 || count != 1 || data == 0) throw new IOException("Xorg 物理终端信息无效。");
            return checked((int)Marshal.ReadIntPtr(data));
        }
        finally { if (data != 0) XFree(data); }
    }
    private static (int, int, int, int) Monitor(nint d, nuint root, int screen)
    {
        try
        {
            if (XRRQueryVersion(d, out int major, out int minor) != 0 && (major > 1 || major == 1 && minor >= 5))
            {
                nint data = XRRGetMonitors(d, root, 1, out int count);
                if (data != 0)
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            var m = Marshal.PtrToStructure<MonitorInfo>(data + i * Marshal.SizeOf<MonitorInfo>());
                            if ((m.Primary != 0 || count == 1) && m.Width > 0 && m.Height > 0) return (m.X, m.Y, m.Width, m.Height);
                        }
                    }
                    finally { XRRFreeMonitors(data); }
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return (0, 0, XDisplayWidth(d, screen), XDisplayHeight(d, screen));
    }
    public ReadOnlySpan<byte> Capture(bool force, out Area region) { access.Check(); return frames.Read(force, out region); }
    public void CheckAccess() => access.Check();
    public void Input(ReadOnlySpan<HostInput> events) { access.Check(); inputs.Input(events); XFlush(display); }
    public IHostAudio OpenAudio(int rate) => new LinuxLoopbackAudio(rate);
    public void ReleaseInput()
    {
        bool active = true;
        try { access.Check(); } catch (UnauthorizedAccessException) { active = false; }
        inputs.Release(active); XFlush(display);
    }
    public void Dispose()
    {
        (Clipboard as IDisposable)?.Dispose();
        frames.Dispose(); XCloseDisplay(display); access.Dispose();
    }

    private bool Send(HostInput e)
    {
        bool down = (e.Flags & 0x8000) == 0;
        if (e.Type == HostInput.ScanCode)
        {
            int key = EvdevKey(e.A, e.Flags);
            return key > 0 && XTestFakeKeyEvent(display, (uint)(key + 8), down ? 1 : 0, 0) != 0;
        }
        if (e.Type == HostInput.Unicode)
        {
            if (!down) return true;
            char ch = (char)e.A;
            if (char.IsHighSurrogate(ch)) { highSurrogate = ch; return true; }
            int scalar = char.IsLowSurrogate(ch) && highSurrogate != 0 ? char.ConvertToUtf32(highSurrogate, ch) : ch;
            highSurrogate = '\0';
            if (char.IsLowSurrogate(ch) && scalar == ch) return false;
            nuint sym = scalar switch { 8 => 0xff08, 9 => 0xff09, 10 or 13 => 0xff0d, < 32 => 0, <= 255 => (nuint)scalar, _ => (nuint)(0x01000000 | scalar) };
            if (sym == 0) return false;
            byte key = XKeysymToKeycode(display, sym);
            if (key != 0)
            {
                bool shift = XkbKeycodeToKeysym(display, key, 0, 0) != sym && XkbKeycodeToKeysym(display, key, 0, 1) == sym;
                if (shift) Modifier(0xffe1, true);
                Stroke(key);
                if (shift) Modifier(0xffe1, false);
            }
            else
            {
                // The standard GTK/IBus Unicode input sequence also handles supplementary characters.
                Modifier(0xffe3, true); Modifier(0xffe1, true); Stroke(XKeysymToKeycode(display, 'u'));
                Modifier(0xffe1, false); Modifier(0xffe3, false);
                foreach (char digit in scalar.ToString("x", System.Globalization.CultureInfo.InvariantCulture)) Stroke(XKeysymToKeycode(display, digit));
                Stroke(XKeysymToKeycode(display, 0xff0d));
            }
            return true;
        }
        if (e.A >= 0)
            XTestFakeMotionEvent(display, screen, left + Coordinate(e.A, Width, sourceWidth), top + Coordinate(e.B, Height, sourceHeight), 0);
        int buttons = e.Flags;
        if (e.Type == HostInput.Mouse && (buttons & 0x600) != 0)
        {
            int delta = buttons & 0x1ff; if (delta >= 256) delta -= 512;
            uint button = (buttons & 0x200) != 0 ? (delta > 0 ? 4u : 5u) : (delta > 0 ? 7u : 6u);
            for (int i = 0; i < (Math.Abs(delta) + 119) / 120; i++)
            { XTestFakeButtonEvent(display, button, 1, 0); XTestFakeButtonEvent(display, button, 0, 0); }
            return true;
        }
        int mouseButton = e.Type == HostInput.ExtraMouse ? (buttons & 3) switch { 1 => 8, 2 => 9, _ => 0 } :
            (buttons & 0x7000) switch { 0x1000 => 1, 0x2000 => 3, 0x4000 => 2, _ => 0 };
        return mouseButton == 0 || XTestFakeButtonEvent(display, (uint)mouseButton, down ? 0 : 1, 0) != 0;
    }
    private static int Coordinate(int p, int negotiated, int native) =>
        (int)((long)Math.Clamp(p, 0, negotiated - 1) * (native - 1) / Math.Max(1, negotiated - 1));
    private void Modifier(nuint sym, bool down) => XTestFakeKeyEvent(display, XKeysymToKeycode(display, sym), down ? 1 : 0, 0);
    private void Stroke(byte key) { if (key != 0) { XTestFakeKeyEvent(display, key, 1, 0); XTestFakeKeyEvent(display, key, 0, 0); } }
    internal static int EvdevKey(int code, int flags)
    {
        if ((flags & 0x200) != 0) return code == 0x45 ? 119 : 0;
        if ((flags & 0x100) == 0) return code is >= 1 and <= 0x53 or 0x56 or 0x57 or 0x58 ? code : code switch
            { 0x64 => 183, 0x65 => 184, 0x66 => 185, 0x67 => 186, 0x68 => 187, 0x69 => 188, _ => 0 };
        return code switch
        {
            0x1c => 96, 0x1d => 97, 0x35 => 98, 0x37 => 99, 0x38 => 100, 0x47 => 102, 0x48 => 103, 0x49 => 104,
            0x4b => 105, 0x4d => 106, 0x4f => 107, 0x50 => 108, 0x51 => 109, 0x52 => 110, 0x53 => 111,
            0x5b => 125, 0x5c => 126, 0x5d => 127, 0x20 => 113, 0x2e => 114, 0x30 => 115, _ => 0
        };
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Visual { public nint Ext; public nuint Id; public int Class; public nuint Red, Green, Blue; public int Bits, Entries; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public nuint Name; public int Primary, Automatic, Outputs, X, Y, Width, Height, MmWidth, MmHeight; public nint Devices; }
    [DllImport(X11)] private static extern int XInitThreads();
    [DllImport(X11)] private static extern nint XOpenDisplay(nint name);
    [DllImport(X11)] private static extern int XDefaultScreen(nint d);
    [DllImport(X11)] private static extern nuint XInternAtom(nint d, string name, int onlyIfExists);
    [DllImport(X11)] private static extern int XGetWindowProperty(nint d, nuint window, nuint property, nint offset, nint length,
        int delete, nuint requestedType, out nuint actualType, out int actualFormat, out nuint items, out nuint remaining, out nint data);
    [DllImport(X11)] private static extern int XFree(nint data);
    [DllImport(X11)] private static extern nuint XRootWindow(nint d, int screen);
    [DllImport(X11)] private static extern nint XDefaultVisual(nint d, int screen);
    [DllImport(X11)] private static extern int XDefaultDepth(nint d, int screen);
    [DllImport(X11)] private static extern int XDisplayWidth(nint d, int screen);
    [DllImport(X11)] private static extern int XDisplayHeight(nint d, int screen);
    [DllImport(X11)] private static extern int XFlush(nint d);
    [DllImport(X11)] private static extern int XCloseDisplay(nint d);
    [DllImport(X11)] private static extern byte XKeysymToKeycode(nint d, nuint symbol);
    [DllImport(X11)] private static extern nuint XkbKeycodeToKeysym(nint d, byte code, int group, int level);
    [DllImport(Xtst)] private static extern int XTestQueryExtension(nint d, out int eventBase, out int errorBase, out int major, out int minor);
    [DllImport(Xtst)] private static extern int XTestFakeKeyEvent(nint d, uint key, int press, nuint delay);
    [DllImport(Xtst)] private static extern int XTestFakeButtonEvent(nint d, uint button, int press, nuint delay);
    [DllImport(Xtst)] private static extern int XTestFakeMotionEvent(nint d, int screen, int x, int y, nuint delay);
    [DllImport(RandR)] private static extern int XRRQueryVersion(nint d, out int major, out int minor);
    [DllImport(RandR)] private static extern nint XRRGetMonitors(nint d, nuint root, int active, out int count);
    [DllImport(RandR)] private static extern void XRRFreeMonitors(nint monitors);
}
