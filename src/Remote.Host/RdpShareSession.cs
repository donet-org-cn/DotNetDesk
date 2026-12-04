using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Remote.Core;

namespace Remote.Host;

internal enum ShareResult { InvalidInvitation, Declined, Disconnected }

internal sealed class RdpShareSession(
    TcpClient peer, HostIdentity identity, CheckPassword verify, bool fixedPassword,
    Func<IPEndPoint, CancellationToken, Task<bool>> approve, Func<ClientDesktop, IHostDesktop> openDesktop,
    Action onSharing, Action<string>? report = null, Action<SharedDrive, bool>? driveChanged = null)
{
    private static readonly byte[] FontMap = [0, 0, 0, 0, 3, 0, 4, 0];
    private int suppressOutput, fullFrame = 1, inputPending, desktopErrorReported, desktopPaused;
    private HostClipboardBridge? clipboard;
    private HostSoundChannel? sound;
    private ClipboardChannel? loginClipboard;
    private byte[]? pastedDigest;
    private readonly ChannelFragments clipParts = new();
    private HostDriveChannel? drives;

    internal Task<ShareResult> Run(CancellationToken lifetime) =>
        Task.Factory.StartNew(() => Serve(lifetime), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private ShareResult Serve(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var abort = stop.Token.Register(peer.Dispose);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var timeout = deadline.Token.Register(peer.Dispose);
        peer.NoDelay = true; peer.SendTimeout = 4000;
        var address = (IPEndPoint)peer.Client.RemoteEndPoint!;
        using var network = peer.GetStream();
        uint offered = HostRdpWire.SelectTls(network);
        using var tls = identity.Accept(network);
        var wire = new HostRdpWire(tls);
        var settings = wire.Exchange(offered);
        var invitation = wire.Authenticate(verify);
        bool prompted = invitation == InvitationState.Missing;
        bool planar = false;
        int loginWidth = Math.Max(InvitationPrompt.Width, settings.Width), loginHeight = settings.Height;
        if (prompted)
        {
            wire.License();
            wire.Demand(loginWidth, loginHeight, settings.Depth);
            planar = Activate(wire);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            report?.Invoke($"来自 {address} 的控制方正在登录。");
            invitation = Prompt(wire, loginWidth, loginHeight, settings, planar, stop.Token);
        }
        if (invitation != InvitationState.Accepted) { wire.ErrorInfo(7); return ShareResult.InvalidInvitation; }

        deadline.CancelAfter(Timeout.Infinite);
        using (var choice = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            choice.CancelAfter(TimeSpan.FromSeconds(25));
            bool allowed;
            try
            {
                var decision = approve(address, choice.Token);
                while (!decision.IsCompleted)
                {
                    choice.Token.ThrowIfCancellationRequested();
                    if (peer.Client.Poll(0, SelectMode.SelectRead) && peer.Available == 0)
                    { choice.Cancel(); return ShareResult.Disconnected; }
                    Task.WhenAny(decision, Task.Delay(200, choice.Token)).GetAwaiter().GetResult();
                }
                allowed = decision.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { allowed = false; }
            if (!allowed) { wire.ErrorInfo(7); return ShareResult.Declined; }
        }
        stop.Token.ThrowIfCancellationRequested();
        deadline.CancelAfter(TimeSpan.FromSeconds(16));
        using var desktop = OpenDesktop(wire, settings);
        if (desktop == null) return ShareResult.Disconnected;
        FrameBuffer.CheckSize(desktop.Width, desktop.Height);
        if (!prompted) wire.License();
        if (prompted) wire.Deactivate();
        wire.Demand(desktop.Width, desktop.Height, settings.Depth);
        planar = Activate(wire, reactivating: prompted, other: CheckLoginChannel);
        loginClipboard?.FinishLogin();
        wire.Logon();
        deadline.CancelAfter(Timeout.Infinite);
        stop.Token.ThrowIfCancellationRequested();
        onSharing();

        if (wire.ClipboardId != 0 && desktop.Clipboard is { } local)
            clipboard = new(desktop, local, b => wire.Virtual(wire.ClipboardId, b), s => report?.Invoke(s), stop.Token,
                loginClipboard, pastedDigest);
        if (wire.SoundId != 0)
        {
            sound = new(b => wire.Virtual(wire.SoundId, b));
            sound.Start();
        }
        using var devices = wire.DriveId == 0 ? null : new HostDriveChannel(address, b => wire.Virtual(wire.DriveId, b), driveChanged);
        drives = devices; drives?.Start();
        Task Worker(Action work) => Task.Factory.StartNew(() =>
        {
            try { work(); }
            catch { stop.Cancel(); throw; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var output = Worker(() =>
        {
            try { Publish(wire, desktop, settings.Depth, planar, stop.Token); }
            catch (UnauthorizedAccessException e) { if (!stop.IsCancellationRequested) ReportDesktopError(wire, e); }
            finally { stop.Cancel(); }
        });
        var audio = sound == null ? Task.CompletedTask : Worker(() => sound.Capture(desktop, s => report?.Invoke(s), stop.Token));
        try { ReadInputs(wire, desktop, stop.Token); }
        catch (UnauthorizedAccessException e) { if (!stop.IsCancellationRequested) ReportDesktopError(wire, e); }
        catch (EndOfStreamException) { }
        catch (IOException) when (stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            try { Task.WhenAll(output, audio).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException) { }
            finally { desktop.ReleaseInput(); }
        }
        return ShareResult.Disconnected;
    }

    private IHostDesktop? OpenDesktop(HostRdpWire wire, ClientDesktop settings)
    {
        try { return openDesktop(settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ReportDesktopError(wire, e);
            return null;
        }
    }

    private void ReportDesktopError(HostRdpWire wire, Exception error)
    {
        if (Interlocked.Exchange(ref desktopErrorReported, 1) != 0) return;
        report?.Invoke($"桌面共享已中断。{error.Message}");
        // Send the reason while the TLS transport is still open. The peer may already have left.
        try { wire.ErrorInfo(error is UnauthorizedAccessException ? 9 : 0x112f); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static bool Activate(HostRdpWire wire, bool reactivating = false, Action<HostRdpWire, byte[]>? other = null)
    {
        // Input queued while the host was deciding belongs to the invitation screen.
        // Confirm Active on the ordered transport marks the start of the approved desktop.
        var confirm = new Reader(TransportData(wire, awaitConfirmation: reactivating, other));
        var p = new Reader(confirm.Take(confirm.U16() - 2));
        if ((p.U16() & 15) != 3 || p.U16() != HostRdpWire.UserId || p.U32() != HostRdpWire.ShareId ||
            p.U16() != HostRdpWire.ServerId) throw new InvalidDataException("RDP 客户端未确认桌面能力。");
        int description = p.U16(), length = p.U16(); p.Take(description);
        var caps = new Reader(p.Take(length)); int count = caps.U16(); caps.U16();
        if (count is < 1 or > 64 || p.Left != 0 || confirm.Left != 0)
            throw new InvalidDataException("RDP 客户端能力数量有误。");
        bool planar = false, bitmap = false;
        for (int i = 0; i < count; i++)
        {
            int type = caps.U16();
            var body = new Reader(caps.Take(caps.U16() - 4));
            if (type == 1) { body.Take(10); planar = (body.U16() & 0x400) != 0; }
            if (type == 2) { body.Take(24); bitmap = true; }
        }
        if (!bitmap || caps.Left != 0) throw new InvalidDataException("RDP 客户端没有确认位图能力。");
        var sync = new Packet(); sync.U16(1); sync.U16(HostRdpWire.UserId); wire.Data(31, sync.Array());
        wire.Data(20, [4, 0, 0, 0, 0, 0, 0, 0]);
        bool granted = false;
        // Some clients send the font list in two PDUs. Complete activation on the last one.
        for (int attempts = 0; attempts < 64; attempts++)
        {
            var data = new Reader(TransportData(wire, other: other));
            while (data.Left > 0)
            {
                var payload = Data(ref data, out int kind);
                if (kind == 20 && payload.U16() == 1 && !granted)
                {
                    var grant = new Packet(); grant.U16(2); grant.U16(HostRdpWire.UserId); grant.U32(HostRdpWire.ServerId);
                    wire.Data(20, grant.Array()); granted = true;
                }
                if (kind != 39) continue;
                payload.Take(4);
                if ((payload.U16() & 2) == 0) continue;
                if (!granted) throw new InvalidDataException("RDP 客户端未请求控制通道。");
                wire.Data(40, FontMap); return planar;
            }
        }
        throw new InvalidDataException("RDP 客户端未完成桌面激活。");
    }

    private InvitationState Prompt(HostRdpWire wire, int width, int height, ClientDesktop settings, bool planar, CancellationToken token)
    {
        using var prompt = new InvitationPrompt(fixedPassword, verify, settings.KeyboardLayout);
        using var picture = new HostBitmaps(InvitationPrompt.Width, InvitationPrompt.Height, settings.Depth, planar, wire,
            (width - InvitationPrompt.Width) / 2, (height - InvitationPrompt.Height) / 2);
        picture.Frame(prompt.Draw(), true, token);
        if (wire.ClipboardId != 0)
        {
            loginClipboard = new(b => wire.Virtual(wire.ClipboardId, b), text => clipboard?.ReceiveText(text));
            loginClipboard.StartServer(true, prompt.Paste);
        }
        bool RequestPaste() => loginClipboard?.RequestLoginPaste() == true;
        Span<HostInput> inputs = stackalloc HostInput[255];
        while (prompt.State == InvitationState.Missing)
        {
            token.ThrowIfCancellationRequested();
            var (fast, first, frame) = wire.Read();
            if (fast)
            {
                int n = HostInput.Fast(first, frame, inputs);
                prompt.Input(inputs[..n], RequestPaste);
                picture.Frame(prompt.Draw(), false, token);
                continue;
            }
            if (frame.Length > 0 && (frame[0] & 0xfc) == 0x20) return InvitationState.Invalid;
            var data = HostRdpWire.ClientData(frame, out int channel);
            if (loginClipboard != null && channel == wire.ClipboardId)
            {
                CheckLoginChannel(wire, frame);
                picture.Frame(prompt.Draw(), false, token);
                continue;
            }
            if (channel != HostRdpWire.Global) continue;
            var source = new Reader(data);
            while (source.Left != 0)
            {
                var body = Data(ref source, out int type);
                if (type == 33) picture.Frame(prompt.Draw(), true, token);
                if (type != 28) continue;
                int n = HostInput.Slow(body.End(), inputs);
                prompt.Input(inputs[..n], RequestPaste);
                picture.Frame(prompt.Draw(), false, token);
            }
        }
        pastedDigest = prompt.PastedDigest;
        return prompt.State;
    }

    private void CheckLoginChannel(HostRdpWire wire, byte[] frame)
    {
        var data = HostRdpWire.ClientData(frame, out int channel);
        if (loginClipboard == null || channel != wire.ClipboardId) return;
        try
        {
            var header = new Reader(data);
            uint size = header.U32(), flags = header.U32();
            if (size > 65536)
            {
                if ((flags & 2) != 0) loginClipboard.Process([5, 0, 2, 0, 0, 0, 0, 0]);
            }
            else if (clipParts.Add(data) is { } message)
            {
                try { loginClipboard.Process(message); }
                finally { CryptographicOperations.ZeroMemory(message); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    private static byte[] TransportData(HostRdpWire wire, bool awaitConfirmation = false, Action<HostRdpWire, byte[]>? other = null)
    {
        for (int i = 0; i < (awaitConfirmation ? 1024 : 64); i++)
        {
            var (fast, _, frame) = wire.Read();
            if (fast) continue;
            var data = HostRdpWire.ClientData(frame, out int channel);
            if (channel != HostRdpWire.Global) { other?.Invoke(wire, frame); continue; }
            if (awaitConfirmation)
            {
                var header = new Reader(data); header.U16();
                if ((header.U16() & 15) == 7) continue;
            }
            return data.ToArray();
        }
        throw new InvalidDataException("RDP 客户端未发送会话数据。");
    }

    private static Reader Data(ref Reader source, out int kind)
    {
        var p = new Reader(source.Take(source.U16() - 2));
        int type = p.U16() & 15, user = p.U16();
        if (type != 7 || user != HostRdpWire.UserId || p.U32() != HostRdpWire.ShareId)
            throw new InvalidDataException("无效的 RDP 会话数据标识。");
        p.Take(4); kind = p.U8(); int compression = p.U8(); p.U16();
        if (compression != 0) throw new InvalidDataException("未协商 RDP 批量压缩。");
        return p;
    }

    private void ReadInputs(HostRdpWire wire, IHostDesktop desktop, CancellationToken token)
    {
        Span<HostInput> inputs = stackalloc HostInput[255];
        var driveParts = new ChannelFragments();
        var soundParts = new ChannelFragments();
        void Apply(ReadOnlySpan<HostInput> events)
        {
            if (Volatile.Read(ref desktopPaused) != 0 || desktop.IsPaused) return;
            if (clipboard == null) desktop.Input(events); else clipboard.Input(events);
            if (!events.IsEmpty) Interlocked.Exchange(ref inputPending, 1);
        }
        while (!token.IsCancellationRequested)
        {
            var (fast, first, frame) = wire.Read();
            token.ThrowIfCancellationRequested();
            if (fast)
            {
                int n = HostInput.Fast(first, frame, inputs);
                Apply(inputs[..n]); continue;
            }
            if (frame.Length > 0 && (frame[0] & 0xfc) == 0x20) return;
            var data = HostRdpWire.ClientData(frame, out int channel);
            if (channel != HostRdpWire.Global)
            {
                if (channel == wire.ClipboardId && clipboard != null && clipParts.Add(data) is { } clip) clipboard.Process(clip);
                if (channel == wire.SoundId && sound != null && soundParts.Add(data) is { } audio) sound.Process(audio);
                if (channel == wire.DriveId && drives != null && driveParts.Add(data) is { } io) drives.Process(io);
                continue;
            }
            var source = new Reader(data);
            while (source.Left > 0)
            {
                var payload = Data(ref source, out int kind);
                switch (kind)
                {
                    case 28:
                        int n = HostInput.Slow(payload.End(), inputs);
                        token.ThrowIfCancellationRequested(); Apply(inputs[..n]); break;
                    case 33: Interlocked.Exchange(ref fullFrame, 1); break;
                    case 35:
                        int enabled = payload.U8();
                        if (enabled is not (0 or 1)) throw new InvalidDataException("无效的 RDP 输出状态。");
                        Volatile.Write(ref suppressOutput, 1 - enabled);
                        if (enabled == 1) Interlocked.Exchange(ref fullFrame, 1);
                        break;
                    case 36: wire.Data(37, []); return;
                }
            }
        }
    }

    private void Publish(HostRdpWire wire, IHostDesktop desktop, int depth, bool planar, CancellationToken token)
    {
        using var images = new HostBitmaps(desktop.Width, desktop.Height, depth, planar, wire);
        long nextPoll = 0;
        int pollInterval = 67, captureFailures = 0;
        bool waitingShown = false;
        while (!token.IsCancellationRequested)
        {
            long started = Environment.TickCount64;
            desktop.CheckAccess();
            if (desktop.IsPaused)
            {
                if (Interlocked.Exchange(ref desktopPaused, 1) == 0)
                {
                    desktop.SuspendCapture();
                    clipboard?.PauseDesktop();
                    desktop.ReleaseInput();
                    report?.Invoke("Windows 桌面暂不可用，协助连接正在等待登录或解锁。");
                }
                if (Volatile.Read(ref suppressOutput) == 0)
                {
                    bool refresh = Interlocked.Exchange(ref fullFrame, 0) != 0;
                    if (!waitingShown || refresh)
                    {
                        images.Paused(token);
                        waitingShown = true;
                    }
                }
                if (token.WaitHandle.WaitOne(150)) break;
                continue;
            }
            if (Interlocked.Exchange(ref desktopPaused, 0) != 0)
            {
                waitingShown = false;
                captureFailures = 0;
                Interlocked.Exchange(ref fullFrame, 1);
                report?.Invoke("Windows 桌面已恢复，共享继续。");
            }
            clipboard?.Poll();
            if (Volatile.Read(ref suppressOutput) == 0)
            {
                bool full = Interlocked.Exchange(ref fullFrame, 0) != 0;
                bool input = Interlocked.Exchange(ref inputPending, 0) != 0;
                if (full || input || desktop.TracksDamage || started >= nextPoll)
                {
                    ReadOnlySpan<byte> pixels;
                    Area region;
                    try { pixels = desktop.Capture(full, out region); }
                    catch (IOException e) when (!token.IsCancellationRequested)
                    {
                        if (captureFailures == 5) { ReportDesktopError(wire, e); return; }
                        Interlocked.Exchange(ref fullFrame, 1);
                        if (token.WaitHandle.WaitOne(100 << captureFailures++)) return;
                        continue;
                    }
                    captureFailures = 0;
                    if (!pixels.IsEmpty)
                    {
                        bool changed;
                        try { changed = images.Frame(pixels, region, full, token); }
                        catch (Exception e) when (e is InvalidDataException or ArgumentException or ArithmeticException or IndexOutOfRangeException)
                        {
                            ReportDesktopError(wire, e);
                            return;
                        }
                        pollInterval = changed || input ? 67 : Math.Min(200, pollInterval + 33);
                        nextPoll = changed || input ? 0 : started + pollInterval;
                    }
                }
            }
            int wait = (int)Math.Max(0, 67 - (Environment.TickCount64 - started));
            if (token.WaitHandle.WaitOne(wait)) break;
        }
    }
}
