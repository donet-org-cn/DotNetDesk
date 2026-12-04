using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using Org.BouncyCastle.Tls;

namespace Remote.Core;

public enum InputKind { Move, Button, Wheel, Key, Text, Clipboard, Paste, Copy, Cut, ClipboardFiles, PasteFiles }
// Button numbers follow the browser convention (left=0, middle=1, right=2).
// Keys carry both a PC set-1 scan code (bit 8 = E0) and an X11 keysym.
public readonly record struct RemoteInput(InputKind Kind, int X = 0, int Y = 0, int Code = 0,
    bool Down = false, uint Keysym = 0, string? Text = null, IReadOnlyList<LocalClipboardFile>? Files = null);
public sealed record AudioBlock(int Rate, int Channels, int Bits, byte[] Data);

public abstract class RemoteSession : IAsyncDisposable
{
    protected readonly ConnectionOptions Options;
    protected Stream Wire = Stream.Null;
    private readonly CancellationTokenSource stop = new();
    private sealed class QueuedInput(RemoteInput value) { internal RemoteInput Value = value; }
    private readonly Channel<QueuedInput> inputs = Channel.CreateBounded<QueuedInput>(
        new BoundedChannelOptions(256) { SingleReader = true });
    private readonly object inputGate = new();
    private QueuedInput? lastMotion;
    private readonly Channel<AudioBlock> audio = Channel.CreateBounded<AudioBlock>(
        new BoundedChannelOptions(12) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string?> verifiedCertificate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CertificateTrust? certificateTrust;
    private string? rsaFingerprint;
    private bool tls12Hello;
    private string? tlsVersion;
    private protected string ConnectionStage { get; set; } = "建立连接";
    private protected virtual string UnexpectedDisconnect() => "连接中断，对端未返回协议错误码";
    private uint? tlsSecurityMode;
    private readonly object lifecycleGate = new();
    private string? remoteText;
    private string? clipboardNotice;
    private string audioStatus = "等待服务端声音通道";
    public string AudioStatus => Options.Audio ? Volatile.Read(ref audioStatus) : "连接时已关闭声音";
    protected void SetAudioStatus(string value) => Volatile.Write(ref audioStatus, value);
    public virtual bool CanPasteFiles => false;
    public virtual bool DriveReady => false;
    public virtual bool CanUploadToDirectory => false;
    public virtual Task UploadToDirectory(LocalClipboardFile file,string directory,CancellationToken ct) =>
        Task.FromException(new IOException("服务端未提供原生文件上传。"));
    public virtual RemoteClipboardFiles? RemoteFiles => null;
    public virtual Task<byte[]> ReadRemoteFile(long revision, int index, long offset, int size, bool querySize, CancellationToken ct) =>
        Task.FromException<byte[]>(new IOException("此会话未协商文件剪贴板。"));
    private PointerImage? pointer;
    private Task? running, closing;
    protected RemoteSession(ConnectionOptions options) { options.Validate(); Options = options; }
    public FrameBuffer Screen { get; } = new();
    public Task Ready => ready.Task;
    // Reports the verified TLS certificate or RFB RSA key after the peer proves possession, otherwise null.
    public Task<string?> VerifiedCertificate => verifiedCertificate.Task;
    public string? TakeClipboard() => Interlocked.Exchange(ref remoteText, null);
    public string? TakeClipboardNotice() => Interlocked.Exchange(ref clipboardNotice, null);
    protected void ClipboardUnavailable(string reason) => Interlocked.Exchange(ref clipboardNotice, reason);
    public PointerImage? TakePointer() => Interlocked.Exchange(ref pointer, null);
    protected void PointerChanged(PointerImage image) => Interlocked.Exchange(ref pointer, image);
    protected System.Net.IPAddress LocalAddress { get; private set; } = System.Net.IPAddress.None;
    public bool TryReadAudio(out AudioBlock? block) => audio.Reader.TryRead(out block);
    public const int MaxClipboardChars = 512 * 1024;
    protected void ClipboardReceived(string text)
    {
        if (text.Length > MaxClipboardChars) throw new InvalidDataException("剪贴板内容过大。");
        Interlocked.Exchange(ref remoteText, text);
    }
    protected void AudioReceived(AudioBlock block)
    {
        if (Options.Audio && block.Data.Length > 0 && block.Data.Length <= 1024 * 1024)
        { SetAudioStatus("正在接收远端声音"); audio.Writer.TryWrite(block); }
    }
    protected void Activated() => ready.TrySetResult();
    public static RemoteSession Create(ConnectionOptions options) => Create(options, null);
    public static RemoteSession Create(ConnectionOptions options, CertificateTrust? trust)
    {
        CertificateTrust.ValidatePin(trust?.RememberedSha256);
        CertificateTrust.ValidatePin(trust?.ApprovedSha256);
        CertificateTrust.ValidatePin(trust?.LegacyCredSspSha256);
        RemoteSession session = options.Protocol switch
        {
            DesktopProtocol.Rdp => new RdpSession(options),
            DesktopProtocol.Vnc => new VncSession(options),
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };
        session.certificateTrust = trust;
        return session;
    }
    private protected bool RequiresVerifiedCertificate => Options.RequireVncTls || !string.IsNullOrEmpty(Options.CertificateSha256)
        || !string.IsNullOrEmpty(certificateTrust?.RememberedSha256) || !string.IsNullOrEmpty(certificateTrust?.ApprovedSha256)
        || rsaFingerprint != null || tls12Hello;
    private protected bool RequiresVeNCrypt => Options.RequireVncTls || tls12Hello || rsaFingerprint != null;
    private protected void CheckVncPublicKey(string fingerprint, int bits)
    {
        var pin = Options.CertificateSha256;
        if (string.IsNullOrEmpty(pin)) pin = certificateTrust?.ApprovedSha256;
        if (!string.IsNullOrEmpty(pin))
        {
            if (!fingerprint.Equals(pin, StringComparison.OrdinalIgnoreCase))
                throw new AuthenticationException("VNC 服务器公钥与指定 SHA-256 指纹不符。");
            return;
        }
        string? remembered = certificateTrust?.RememberedSha256;
        if (fingerprint.Equals(remembered, StringComparison.OrdinalIgnoreCase)) return;
        string reason = string.IsNullOrEmpty(remembered) ? "请核对 VNC 服务器的 RSA 公钥指纹。" : "VNC 服务器的身份指纹与上次记录不同，请重新核对。";
        throw new CertificateTrustException(new($"RSA {bits} 位", fingerprint, reason, remembered, true));
    }
    private protected void VncPublicKeyVerified(string fingerprint) => verifiedCertificate.TrySetResult(fingerprint);
    private protected TlsConnection OpenCertificateTls(uint securityMode)
    {
        if (tlsSecurityMode.HasValue && tlsSecurityMode != securityMode)
            throw new System.Security.Authentication.AuthenticationException("服务器在 TLS 重连时改变了身份验证方式，连接已停止。");
        tlsSecurityMode = securityMode;
        ConnectionStage = rsaFingerprint != null ? "TLS 1.2 RSA/AES-GCM 证书兼容握手" :
            tls12Hello ? "TLS 1.2 兼容握手" : "TLS 握手";
        var tls = new TlsConnection(Options, certificateTrust, rsaFingerprint, tls12Hello);
        Wire = tls.Open(Wire);
        tlsVersion = tls.VersionName;
        verifiedCertificate.TrySetResult(tls.Fingerprint);
        return tls;
    }
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        lock (lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(closing != null, this);
            if (running != null) throw new InvalidOperationException("会话已启动。");
            return running = RunConnection(cancellationToken);
        }
    }
    private async Task RunConnection(CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        using var deadline = new CancellationTokenSource(Options.ConnectTimeout);
        Task? sender = null;
        async Task RunTransport()
        {
            using var client = new TcpClient { NoDelay = true, SendTimeout = 15000 };
            using var abort = lifetime.Token.Register(client.Dispose);
            using var timeout = deadline.Token.Register(client.Dispose);
            ConnectionStage = "建立 TCP 连接";
            await client.ConnectAsync(Options.Host, Options.Port, lifetime.Token).ConfigureAwait(false);
            LocalAddress = ((System.Net.IPEndPoint)client.Client.LocalEndPoint!).Address;
            Wire = client.GetStream();
            var reader = Task.Factory.StartNew(() =>
            {
                Handshake();
                while (!lifetime.IsCancellationRequested) Receive();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                if (await Task.WhenAny(reader, ready.Task).ConfigureAwait(false) == reader)
                    await reader.ConfigureAwait(false);
                await ready.Task.ConfigureAwait(false);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                sender = Task.Run(async () =>
                {
                    await foreach (var queued in inputs.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
                    {
                        RemoteInput input;
                        lock (inputGate)
                        {
                            if (ReferenceEquals(lastMotion, queued)) lastMotion = null;
                            input = queued.Value;
                        }
                        if (input.Kind is InputKind.Paste or InputKind.PasteFiles)
                            await Paste(input, lifetime.Token).ConfigureAwait(false);
                        else if (input.Kind is InputKind.Copy or InputKind.Cut)
                            ClipboardShortcut(input.Kind == InputKind.Copy ? "c" : "x");
                        else SendInput(input);
                    }
                });
                if (await Task.WhenAny(reader, sender).ConfigureAwait(false) == sender)
                    await sender.ConfigureAwait(false);
                await reader.ConfigureAwait(false);
            }
            finally
            {
                client.Dispose();
                try { await reader.ConfigureAwait(false); } catch { /* observed by the owner above */ }
            }
        }
        try
        {
            while (true)
            {
                try { await RunTransport().ConfigureAwait(false); break; }
                catch (Tls12HelloRequired) when (!tls12Hello && !lifetime.IsCancellationRequested && !deadline.IsCancellationRequested)
                { tls12Hello = true; }
                catch (Exception ex) when (rsaFingerprint == null && ex.GetBaseException() is RsaKeyExchangeRequired retry &&
                    !lifetime.IsCancellationRequested && !deadline.IsCancellationRequested)
                { rsaFingerprint = retry.Fingerprint; }
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { ready.TrySetCanceled(lifetime.Token); }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            var failure = new TimeoutException($"{Options.Host}:{Options.Port} 在「{ConnectionStage}」阶段超时。", ex);
            ready.TrySetException(failure);
            throw failure;
        }
        catch (Exception ex) when (ex.GetBaseException() is TlsFatalAlertReceived peerAlert)
        {
            var failure = AlertFailure(true, peerAlert.AlertDescription);
            ready.TrySetException(failure);
            throw failure;
        }
        catch (Exception ex) when (ex.GetBaseException() is TlsFatalAlert localAlert)
        {
            var failure = AlertFailure(false, localAlert.AlertDescription);
            ready.TrySetException(failure);
            throw failure;
        }
        catch (Exception ex) when (ex.GetBaseException() is EndOfStreamException or TlsNoCloseNotifyException or
            SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.ConnectionRefused })
        {
            string detail = ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                ? "目标端口拒绝了 TCP 连接" : UnexpectedDisconnect();
            var failure = new TransportFailure($"{Options.Host}:{Options.Port} 在「{ConnectionStage}」阶段{detail}。", ex);
            ready.TrySetException(failure);
            throw failure;
        }
        catch (Exception ex) { ready.TrySetException(ex); throw; }
        finally
        {
            verifiedCertificate.TrySetResult(null);
            inputs.Writer.TryComplete();
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (sender != null) { try { await sender.ConfigureAwait(false); } catch { } }
            try { Wire.Dispose(); } catch (IOException) { }
            ReleaseProtocol();
            audio.Writer.TryComplete();
        }
    }
    private sealed class TransportFailure(string message, Exception cause) : IOException(message, cause);
    public static string FailureMessage(Exception error) => error is TransportFailure or TimeoutException
        ? error.Message : error.GetBaseException().Message;
    private AuthenticationException AlertFailure(bool peer, short alert)
    {
        string origin = peer ? "远端服务返回" : "本机 TLS 组件报告";
        string version = tlsVersion == null ? "" : $"，已协商 {tlsVersion}";
        string detail = peer && alert == AlertDescription.internal_error ? "。对端未提供具体原因" +
            (Options.Protocol == DesktopProtocol.Rdp ? "，可按连接时间核对远端 Schannel 和远程桌面事件日志" : "，可按连接时间核对 VNC 服务端日志") : "";
        return new AuthenticationException($"{Options.Host}:{Options.Port} 在「{ConnectionStage}」阶段{origin} TLS 告警 {AlertDescription.GetText(alert)}{version}{detail}。");
    }
    public void Send(RemoteInput input)
    {
        if (!ready.Task.IsCompletedSuccessfully || stop.IsCancellationRequested) return;
        if (input.Text?.Length > MaxClipboardChars) throw new ArgumentException("文本过长。");
        lock (inputGate)
        {
            if (input.Kind == InputKind.Move && lastMotion != null)
            {
                lastMotion.Value = input;
                return;
            }
            var queued = new QueuedInput(input);
            lastMotion = null;
            if (inputs.Writer.TryWrite(queued))
            {
                if (input.Kind == InputKind.Move) lastMotion = queued;
                return;
            }
            if (input.Kind == InputKind.Move) return;
        }
        Stop();
        throw new IOException("输入队列已满，连接已关闭。");
    }
    public void Stop() { lock (lifecycleGate) { if (closing == null) stop.Cancel(); } }
    protected abstract void Handshake();
    protected abstract void Receive();
    protected abstract void SendInput(RemoteInput input);
    protected virtual ValueTask<string?> PreparePaste(string text, CancellationToken token)
    {
        SendInput(new(InputKind.Clipboard, Text: text));
        return ValueTask.FromResult<string?>(null);
    }
    protected virtual ValueTask<string?> PrepareFilePaste(IReadOnlyList<LocalClipboardFile> files, CancellationToken token) =>
        ValueTask.FromResult<string?>("此会话未协商文件剪贴板。");
    private async ValueTask Paste(RemoteInput input, CancellationToken token)
    {
        string? failure = input.Kind == InputKind.PasteFiles
            ? await PrepareFilePaste(input.Files ?? [], token).ConfigureAwait(false)
            : await PreparePaste(input.Text ?? "", token).ConfigureAwait(false);
        if (failure != null) { ClipboardUnavailable(failure); return; }
        token.ThrowIfCancellationRequested();
        ClipboardShortcut("v");
    }
    protected virtual bool UsesCommandKey => false;
    internal string ClipboardModifier => UsesCommandKey ? "MetaLeft" : "ControlLeft";
    private void ClipboardShortcut(string letter)
    {
        var modifier = Keyboard.Key(ClipboardModifier, null, true);
        var key = Keyboard.Key("Key" + letter.ToUpperInvariant(), letter, true);
        SendInput(modifier); SendInput(key);
        SendInput(key with { Down = false }); SendInput(modifier with { Down = false });
    }
    protected virtual void ReleaseProtocol() { }
    public ValueTask DisposeAsync()
    {
        lock (lifecycleGate) return new(closing ??= Close());
    }
    private async Task Close()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        if (running != null) { try { await running.ConfigureAwait(false); } catch { } }
        ready.TrySetCanceled();
        verifiedCertificate.TrySetResult(null);
        if (ready.Task.IsFaulted) _ = ready.Task.Exception;
        Screen.Dispose();
        stop.Dispose();
    }
}
