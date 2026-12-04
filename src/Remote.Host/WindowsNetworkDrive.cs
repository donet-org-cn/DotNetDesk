using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Remote.Host;

internal sealed class WindowsNetworkDrive(string unc, string? letter) : IDisposable
{
    internal string Location => letter == null ? unc + "\\" : letter + "\\";
    private static readonly object mappings = new();
    private bool disposed;

    internal static WindowsNetworkDrive Connect(string unc, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("资源管理器共享盘需要 Windows。");
        int length = 256;
        var provider = new StringBuilder(length);
        int error = WNetGetProviderNameW(0x002e0000, provider, ref length);
        if (error != 0) throw Failure(error);
        // The OS also arbitrates letters allocated by other programs and other host processes.
        uint occupied = GetLogicalDrives();
        var resource = new NetResource { Type = 1, Remote = unc, Provider = provider.ToString() };
        for (char disk = 'Z'; disk >= 'D'; disk--)
        {
            ct.ThrowIfCancellationRequested();
            if ((occupied & (1u << (disk - 'A'))) != 0) continue;
            resource.Local = disk + ":";
            error = WNetAddConnection2W(ref resource, null, null, 4); // CONNECT_TEMPORARY
            if (error is 85 or 1202) continue;
            if (error != 0) throw Failure(error);
            var mounted = new WindowsNetworkDrive(unc, resource.Local);
            SHChangeNotify(0x100, 5, mounted.Location, 0);
            return mounted;
        }
        ct.ThrowIfCancellationRequested();
        resource.Local = null;
        error = WNetAddConnection2W(ref resource, null, null, 4);
        return error == 0 ? new(unc, null) : throw Failure(error);
    }
    private static IOException Failure(int code) =>
        new($"无法映射共享盘（Windows {code}）。{new Win32Exception(code).Message}。请检查 Windows 的 WebClient 服务，再重试映射。");

    public void Dispose()
    {
        lock (mappings)
        {
            if (disposed) return;
            disposed = true;
            if (letter != null)
            {
                int size = 1024; var current = new StringBuilder(size);
                if (WNetGetConnectionW(letter, current, ref size) != 0 ||
                    !string.Equals(current.ToString().TrimEnd('\\'), unc, StringComparison.OrdinalIgnoreCase)) return;
            }
            if (WNetCancelConnection2W(letter ?? unc, 0, true) == 0 && letter != null)
                SHChangeNotify(0x80, 5, Location, 0);
        }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string? Local, Remote, Comment, Provider;
    }
    [DllImport("kernel32.dll")] private static extern uint GetLogicalDrives();
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetProviderNameW(uint netType, StringBuilder provider, ref int length);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetAddConnection2W(ref NetResource resource, string? password, string? user, int flags);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string local, StringBuilder remote, ref int length);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int action, uint flags, string path, nint unused);
}
