using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Remote.Host;

internal readonly record struct HostActivity(string? Code, int Connected, int Pending, bool Accepting);

internal sealed class AssistanceServer(IPEndPoint address, HostIdentity identity, HostSettings settings,
    Func<ClientDesktop, IHostDesktop> openDesktop, Action<SharedDrive, bool>? driveChanged = null)
{
    private readonly TcpListener listener = new(address);
    private readonly object gate = new();
    private string? code;
    private byte[]? digest;
    private int reserved, connected;
    private bool accepting;
    internal IPEndPoint Endpoint => (IPEndPoint)listener.LocalEndpoint;
    internal string Fingerprint => identity.Fingerprint;

    private void RotateCode()
    {
        code = Convert.ToHexString(RandomNumberGenerator.GetBytes(10));
        digest = SHA256.HashData(Encoding.Unicode.GetBytes(code));
    }

    internal async Task Run(Func<IPEndPoint, CancellationToken, Task<bool>> confirm, Action<HostActivity> changed,
        Action<string> report, CancellationToken stop, TimeSpan? invitationLifetime = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var sessions = new List<Task>();
        if (!settings.UseFixedPassword) admission.CancelAfter(invitationLifetime ?? TimeSpan.FromMinutes(10));
        void Notify() => changed(new(code, connected, reserved - connected, accepting));
        try
        {
            listener.Start();
            lock (gate)
            {
                accepting = true;
                if (!settings.UseFixedPassword) RotateCode();
                Notify();
            }
            while (!admission.IsCancellationRequested)
            {
                var peer = await listener.AcceptTcpClientAsync(admission.Token).ConfigureAwait(false);
                sessions.RemoveAll(task => task.IsCompleted);
                // Leave room for TLS and the sign-in screen without allocating unbounded workers.
                if (sessions.Count >= settings.MaxConnections + 4) { peer.Dispose(); continue; }
                sessions.Add(Serve(peer));
            }
        }
        catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
        catch { lifetime.Cancel(); throw; }
        finally
        {
            listener.Stop();
            lock (gate) { accepting = false; code = null; digest = null; Notify(); }
            await Task.WhenAll(sessions).ConfigureAwait(false);
        }

        async Task Serve(TcpClient peer)
        {
            using var client = peer;
            bool admitted = false, sharing = false;
            byte[]? verified = null;
            using var expiry = admission.Token.Register(() =>
            {
                lock (gate) { if (!admitted) client.Dispose(); }
            });
            bool Verify(ReadOnlySpan<byte> password)
            {
                if (settings.UseFixedPassword) return settings.Password!.Matches(password);
                lock (gate)
                {
                    verified = digest;
                    return verified != null && HostRdpWire.VerifyCode(password, verified);
                }
            }
            async Task<bool> Admit(IPEndPoint source, CancellationToken token)
            {
                lock (gate)
                {
                    if (!accepting || admission.IsCancellationRequested || token.IsCancellationRequested) return false;
                    if (reserved >= settings.MaxConnections)
                    { report($"来自 {source} 的连接已验证，当前连接数已达上限。"); return false; }
                    if (!settings.UseFixedPassword)
                    {
                        if (verified == null || !ReferenceEquals(digest, verified)) return false;
                        RotateCode();
                    }
                    admitted = true; reserved++; Notify();
                }
                if (settings.AutoAccept) return true;
                return await confirm(source, token).ConfigureAwait(false);
            }
            void Sharing()
            {
                lock (gate) { sharing = true; connected++; Notify(); }
            }
            try
            {
                var session = new RdpShareSession(client, identity, Verify, settings.UseFixedPassword, Admit, openDesktop, Sharing, report, driveChanged);
                var result = await session.Run(lifetime.Token).ConfigureAwait(false);
                if (result == ShareResult.InvalidInvitation) report("有连接因账户或密码错误被拒绝。");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (!lifetime.IsCancellationRequested && !admission.IsCancellationRequested)
                    report(admitted ? "一条协助连接已中断。" : "一条连接在登录完成前已断开。");
            }
            finally
            {
                lock (gate)
                {
                    if (admitted) reserved--;
                    if (sharing) connected--;
                    if (admitted) Notify();
                }
            }
        }
    }
}
