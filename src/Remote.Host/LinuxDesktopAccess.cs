using System.Runtime.InteropServices;

namespace Remote.Host;

internal sealed class LinuxDesktopAccess : IDisposable
{
    private const string Systemd = "libsystemd.so.0";
    private readonly string? session;
    private nint bus;
    private string? objectPath;
    private long nextCheck;
    private readonly object gate = new();

    internal static string? EnvironmentError()
    {
        if (Environment.GetEnvironmentVariable("XDG_SESSION_CLASS") is "greeter" or "lock-screen")
            return "请在已登录用户的桌面中开启协助。";
        if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland" ||
            (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") != "x11" && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))))
            return "当前使用 Wayland。请在登录时选择 Xorg/X11 桌面，或使用独立的 Xvfb 桌面。";
        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) ? "找不到 X11 桌面，请在图形会话中启动被控端。" : null;
    }
    internal LinuxDesktopAccess(int physicalVt)
    {
        if (EnvironmentError() is { } error) throw new IOException(error);
        string display = Environment.GetEnvironmentVariable("DISPLAY")!;
        if (!Directory.Exists("/run/systemd/sessions")) return;
        string? current = Environment.GetEnvironmentVariable("XDG_SESSION_ID");
        bool registeredDisplay = false;
        foreach (string path in Directory.EnumerateFiles("/run/systemd/sessions"))
        {
            string id = Path.GetFileName(path);
            if (id.EndsWith(".ref", StringComparison.Ordinal)) continue;
            string? declared = sd_session_get_display(id, out nint name) >= 0 ? Take(name) : null;
            uint vt = 0;
            string? seat = null;
            if (physicalVt > 0 && string.IsNullOrEmpty(declared) && sd_session_get_vt(id, out vt) >= 0 && sd_session_get_seat(id, out nint seatName) >= 0)
                seat = Take(seatName);
            if (!MatchesDisplay(display, declared, physicalVt, vt, seat)) continue;
            registeredDisplay = true;
            if (sd_session_get_uid(id, out uint owner) < 0 || owner != geteuid()) continue;
            if (session == null || id == current || sd_session_is_active(id) > 0) session = id;
            if (id == current) break;
        }
        if (session == null && (registeredDisplay || physicalVt > 0)) throw new UnauthorizedAccessException("无法将此物理显示对应到当前用户的登录会话。请在桌面用户自己的会话中启动。");
        if (session == null) return; // An independent X server such as Xvfb has no logind seat.
        if (sd_session_get_class(session, out var kind) < 0 || Take(kind) is not ("user" or "user-early" or "user-light"))
            throw new UnauthorizedAccessException("登录界面与锁屏会话不能开启桌面协助。");
        if (sd_bus_open_system(out bus) < 0 || sd_bus_path_encode("/org/freedesktop/login1/session", session, out var encoded) < 0)
        { Dispose(); throw new IOException("无法核对 Linux 图形会话的锁定状态。"); }
        objectPath = Take(encoded);
        try { Check(); } catch { Dispose(); throw; }
    }
    // startx sessions may have no Display field in logind. Linux VTs belong to seat0.
    internal static bool MatchesDisplay(string display, string? declared, int physicalVt, uint sessionVt, string? seat) =>
        string.IsNullOrEmpty(declared) ? physicalVt > 0 && sessionVt == physicalVt && seat == "seat0" :
        DisplayNumber(declared) == DisplayNumber(display);

    private static string DisplayNumber(string display)
    {
        if (display.StartsWith("unix:", StringComparison.Ordinal)) display = display[4..];
        int screen = display.IndexOf('.', display.LastIndexOf(':') + 1);
        return screen >= 0 ? display[..screen] : display;
    }
    private static string Take(nint text)
    {
        try { return Marshal.PtrToStringUTF8(text) ?? ""; }
        finally { Marshal.FreeHGlobal(text); }
    }
    internal void Check()
    {
        if (session == null) return;
        lock (gate)
        {
            long now = Environment.TickCount64;
            if (now < nextCheck) return;
            if (sd_session_is_active(session) != 1 || sd_bus_get_property_trivial(bus, "org.freedesktop.login1",
                objectPath!, "org.freedesktop.login1.Session", "LockedHint", 0, (byte)'b', out int locked) < 0 || locked != 0)
                throw new UnauthorizedAccessException("Linux 桌面已锁定、切换用户或结束。");
            nextCheck = now + 100;
        }
    }
    public void Dispose() { if (bus != 0) bus = sd_bus_unref(bus); }
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport(Systemd)] private static extern int sd_session_get_display(string session, out nint value);
    [DllImport(Systemd)] private static extern int sd_session_get_vt(string session, out uint vt);
    [DllImport(Systemd)] private static extern int sd_session_get_seat(string session, out nint seat);
    [DllImport(Systemd)] private static extern int sd_session_get_uid(string session, out uint uid);
    [DllImport(Systemd)] private static extern int sd_session_get_class(string session, out nint value);
    [DllImport(Systemd)] private static extern int sd_session_is_active(string session);
    [DllImport(Systemd)] private static extern int sd_bus_open_system(out nint bus);
    [DllImport(Systemd)] private static extern nint sd_bus_unref(nint bus);
    [DllImport(Systemd)] private static extern int sd_bus_path_encode(string prefix, string external, out nint path);
    [DllImport(Systemd)] private static extern int sd_bus_get_property_trivial(nint bus, string service, string path, string iface, string property, nint error, byte type, out int value);
}
