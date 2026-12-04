using System.ComponentModel;
using System.Diagnostics;

namespace Remote.Host;

internal sealed class LinuxNetworkDrive
{
    internal string Location { get; }
    private LinuxNetworkDrive(string location) => Location = location;
    internal static async Task<LinuxNetworkDrive> Connect(string uri, CancellationToken ct)
    {
        var mount = new LinuxNetworkDrive(uri);
        try { await Run("mount", uri, ct).ConfigureAwait(false); return mount; }
        catch { await mount.Disconnect().ConfigureAwait(false); throw; }
    }
    internal async Task Disconnect()
    {
        try { await Run("mount", Location, CancellationToken.None, unmount: true).ConfigureAwait(false); }
        catch (IOException) { } // The user can also eject a drive from their file manager.
    }
    internal static Task Open(string uri) => Run("open", uri, CancellationToken.None);
    private static async Task Run(string verb, string uri, CancellationToken ct, bool unmount = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(unmount ? 5 : 15));
        var info = new ProcessStartInfo("gio") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true };
        info.ArgumentList.Add(verb); if (unmount) info.ArgumentList.Add("--unmount"); info.ArgumentList.Add(uri);
        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception ex) { throw new IOException("Linux 文件管理器共享需要 GIO 和 GVfs WebDAV 后端。", ex); }
        process.StandardInput.Close();
        // A file manager may retain gio's output descriptors for the life of its window.
        var err = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested(); throw new IOException("Linux 文件管理器响应超时。");
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(err, stdout).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        if (process.ExitCode != 0) throw new IOException($"GIO 返回退出码 {process.ExitCode}，请检查文件管理器或 GVfs WebDAV 后端。");
    }
}
