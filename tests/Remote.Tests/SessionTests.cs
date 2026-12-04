using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.IO.Compression;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using CertificateRequest = System.Security.Cryptography.X509Certificates.CertificateRequest;
using Remote.Core;
using Xunit;

namespace Remote.Tests;

public class SessionTests
{
    private static async Task<byte[]> Read(Stream stream, int length, CancellationToken token)
    { var bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, token); return bytes; }
    private static async Task Until(Func<bool> check, CancellationToken token)
    { while (!check()) await Task.Delay(8, token); }
    [Theory]
    [InlineData("Too many security failures", "认证失败次数过多")]
    [InlineData("Server maintenance", "Server maintenance")]
    public async Task VncShowsServerRefusalBeforeCredentials(string reason, string message)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var session = RemoteSession.Create(new() { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Protocol = DesktopProtocol.Vnc });
        var run = session.RunAsync(deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var wire = peer.GetStream(); wire.Write("RFB 003.008\n"u8);
        await Read(wire, 12, deadline.Token);
        byte[] text = Encoding.UTF8.GetBytes(reason);
        var refused = new Packet(); refused.U8(0); VncSession.Be32(refused, (uint)text.Length); refused.Bytes(text);
        wire.Write(refused.Array());
        var error = await Assert.ThrowsAsync<System.Security.Authentication.AuthenticationException>(() => run);
        Assert.Contains(message, RemoteSession.FailureMessage(error));
    }
    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task LiveRfbPixelInputClipboardAndQemuAudio(int version)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var session = RemoteSession.Create(new() { Host = "127.0.0.1", Port = port, Protocol = DesktopProtocol.Vnc });
        var life = session.RunAsync(ct);
        using var peer = await listener.AcceptTcpClientAsync(ct); var s = peer.GetStream();
        var banner = Encoding.ASCII.GetBytes($"RFB 003.00{version}\n");
        await s.WriteAsync(banner, ct); Assert.Equal(banner, await Read(s, 12, ct));
        if (version == 3) await s.WriteAsync(new byte[] { 0, 0, 0, 1 }, ct);
        else
        {
            await s.WriteAsync(new byte[] { 1, 1 }, ct); Assert.Equal(1, (await Read(s, 1, ct))[0]);
            if (version == 8) await s.WriteAsync(new byte[4], ct);
        }
        Assert.Equal(1, (await Read(s, 1, ct))[0]);
        var init = new Packet(); init.Be16(3); init.Be16(2); init.Zero(16); VncSession.Be32(init, 4); init.Bytes("peer"u8);
        await s.WriteAsync(init.Array(), ct); Assert.Equal(0, (await Read(s, 20, ct))[0]);
        var enc = await Read(s, 4, ct); int count = BinaryPrimitives.ReadUInt16BigEndian(enc.AsSpan(2)); await Read(s, count * 4, ct);
        Assert.Equal(3, (await Read(s, 10, ct))[0]); await session.Ready.WaitAsync(ct);
        session.Screen.TakePatch()?.Dispose();
        var update = new Packet(); update.U16(0); update.Be16(2);
        update.Be16(1); update.Be16(1); update.Be16(2); update.Be16(1); VncSession.Be32(update, 0);
        update.Bytes([11, 22, 33, 0, 44, 55, 66, 0]); update.Zero(8); VncSession.Be32(update, unchecked((uint)-259));
        await s.WriteAsync(update.Array(), ct);
        Assert.Equal(new byte[] { 255, 1, 0, 2, 3, 2, 0, 0, 0xbb, 0x80, 255, 1, 0, 0 }, await Read(s, 14, ct));
        await Read(s, 10, ct);
        using var frame = session.Screen.TakePatch()!; Assert.Equal(new Area(1, 1, 2, 1), frame.Area);
        Assert.Equal(new byte[] { 11, 22, 33, 255, 44, 55, 66, 255 }, frame.Pixels.CopyBytes());
        await s.WriteAsync(new byte[] { 255, 1, 0, 2, 0, 0, 0, 4, 1, 2, 3, 4, 3, 0, 0, 0, 0, 0, 0, 2, 111, 107 }, ct);
        AudioBlock? block = null; await Until(() => session.TryReadAudio(out block), ct);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, block!.Data); string? clip = null;
        await Until(() => (clip = session.TakeClipboard()) != null, ct); Assert.Equal("ok", clip);
        session.Send(new(InputKind.Button, 2, 1, 2, true)); Assert.Equal(new byte[] { 5, 4, 0, 2, 0, 1 }, await Read(s, 6, ct));
        session.Send(Keyboard.Key("KeyQ", "q", true)); Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0, 113 }, await Read(s, 8, ct));
        session.Send(new(InputKind.Clipboard, Text: "local")); Assert.Equal(6, (await Read(s, 8, ct))[0]); Assert.Equal("local"u8.ToArray(), await Read(s, 5, ct));
        session.Send(new(InputKind.Paste, Text: "中文"));
        string? limitation = null;
        await Until(() => (limitation = session.TakeClipboardNotice()) != null, ct); Assert.Contains("Latin-1", limitation);
        session.Send(new(InputKind.Paste, Text: "café")); Assert.Equal(6, (await Read(s, 8, ct))[0]);
        Assert.Equal("café", Encoding.Latin1.GetString(await Read(s, 4, ct)));
        foreach (var (symbol, down) in new[] { (0xffe3,true), (118,true), (118,false), (0xffe3,false) })
        {
            var key = await Read(s, 8, ct); Assert.Equal(4, key[0]); Assert.Equal(down, key[1] == 1);
            Assert.Equal(symbol, BinaryPrimitives.ReadInt32BigEndian(key.AsSpan(4)));
        }
        if (version == 8)
        {
            var cursor = new Packet(); cursor.U16(0); cursor.Be16(1); cursor.Be16(1); cursor.Be16(0);
            cursor.Be16(2); cursor.Be16(1); VncSession.Be32(cursor, unchecked((uint)-239));
            cursor.Bytes([1, 2, 3, 0, 4, 5, 6, 0, 128]); await s.WriteAsync(cursor.Array(), ct);
            await Read(s, 10, ct); var pointer = session.TakePointer();
            Assert.Equal(new byte[] { 1, 2, 3, 255, 4, 5, 6, 0 }, pointer!.Rgba); Assert.Equal(1, pointer.HotX);
            async Task ServerCut(byte[] body)
            {
                var p = new Packet(); p.U8(3); p.Zero(3); VncSession.Be32(p, unchecked((uint)-body.Length)); p.Bytes(body);
                await s.WriteAsync(p.Array(), ct);
            }
            async Task<byte[]> ClientCut()
            {
                var h = await Read(s, 8, ct); Assert.Equal(6, h[0]);
                return await Read(s, -BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(4)), ct);
            }
            await ServerCut([31, 0, 0, 1, 0, 0, 0, 0]);
            Assert.Equal(new byte[] { 31, 0, 0, 1, 0, 0, 0, 0 }, await ClientCut());
            session.Send(new(InputKind.Clipboard, Text: "中文\n🌍"));
            Assert.Equal(new byte[] { 8, 0, 0, 1 }, await ClientCut());
            await ServerCut([2, 0, 0, 1]); var body = await ClientCut();
            Assert.Equal(new byte[] { 16, 0, 0, 1 }, body[..4]);
            using var inflate = new ZLibStream(new MemoryStream(body[4..]), CompressionMode.Decompress);
            int bytes = BinaryPrimitives.ReadInt32BigEndian(await Read(inflate, 4, ct));
            Assert.Equal("中文\r\n🌍\0", Encoding.UTF8.GetString(await Read(inflate, bytes, ct)));
            await ServerCut(body);
            await Until(() => (clip = session.TakeClipboard()) != null, ct); Assert.Equal("中文\r\n🌍", clip);
        }
        session.Stop(); await life.WaitAsync(ct);
    }
    private sealed class AnonymousServer() : DefaultTlsServer(new BcTlsCrypto())
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv12];
        protected override int[] GetSupportedCipherSuites() => [CipherSuite.TLS_DH_anon_WITH_AES_128_GCM_SHA256];
    }
    [Theory]
    [InlineData(257, false, "manual")]
    [InlineData(257, true, "manual")]
    [InlineData(262, true, "manual")]
    [InlineData(257, false, "remembered")]
    [InlineData(257, false, "approved")]
    [InlineData(262, false, "remembered")]
    [InlineData(262, false, "approved")]
    public async Task VeNCryptHonorsCertificatePolicyAndTransfersPixels(int subtype, bool requireVerified, string policy)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        string fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var session = RemoteSession.Create(new()
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Protocol = DesktopProtocol.Vnc,
            User = "fixture",
            Password = "sample",
            RequireVncTls = requireVerified,
            CertificateSha256 = subtype == 262 && policy == "manual" ? fingerprint : null
        }, new(policy == "remembered" ? fingerprint : null, policy == "approved" ? fingerprint : null));
        var run = session.RunAsync(ct);
        using var tcp = await listener.AcceptTcpClientAsync(ct); var s = tcp.GetStream();
        using var abort = ct.Register(tcp.Dispose);
        await s.WriteAsync("RFB 003.008\n"u8.ToArray(), ct); await Read(s, 12, ct);
        await s.WriteAsync(new byte[] { 1, 19 }, ct); Assert.Equal(19, (await Read(s, 1, ct))[0]);
        await s.WriteAsync(new byte[] { 0, 2 }, ct); Assert.Equal(new byte[] { 0, 2 }, await Read(s, 2, ct));
        await s.WriteAsync(new byte[] { 0, 1, 0, 0, 1, (byte)(subtype - 256) }, ct);
        if (subtype == 257 && (requireVerified || policy != "manual"))
        {
            await Assert.ThrowsAsync<System.Security.Authentication.AuthenticationException>(() => run);
            Assert.Null(await session.VerifiedCertificate.WaitAsync(ct));
            return;
        }
        Assert.Equal(subtype, BinaryPrimitives.ReadInt32BigEndian(await Read(s, 4, ct)));
        await s.WriteAsync(new byte[] { 1 }, ct);
        Stream secured;
        if (subtype == 262)
        {
            var tls = new SslStream(s); await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
            secured = tls;
            Assert.Equal(fingerprint, await session.VerifiedCertificate.WaitAsync(ct));
            var sizes = await Read(tls, 8, ct); Assert.Equal(7, BinaryPrimitives.ReadInt32BigEndian(sizes));
            Assert.Equal(6, BinaryPrimitives.ReadInt32BigEndian(sizes.AsSpan(4)));
            Assert.Equal("fixturesample", Encoding.UTF8.GetString(await Read(tls, 13, ct)));
        }
        else
        {
            var tls = new TlsServerProtocol(s); tls.Accept(new AnonymousServer()); secured = tls.Stream;
        }
        using (secured)
        {
            secured.Write(new byte[4]); Assert.Equal(1, (await Read(secured, 1, ct))[0]);
            var p = new Packet(); p.Be16(1); p.Be16(1); p.Zero(20); secured.Write(p.Array());
            await Read(secured, 20, ct); var enc = await Read(secured, 4, ct); await Read(secured, 4 * BinaryPrimitives.ReadUInt16BigEndian(enc.AsSpan(2)), ct);
            await Read(secured, 10, ct); await session.Ready.WaitAsync(ct); session.Screen.TakePatch()?.Dispose();
            secured.Write(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 14, 23, 37, 0 });
            await Read(secured, 10, ct);
            using var patch = session.Screen.TakePatch();
            Assert.Equal(new byte[] { 14, 23, 37, 255 }, patch!.Pixels.CopyBytes());
            session.Stop(); await run.WaitAsync(ct);
        }
    }
    [Fact]
    public async Task MotionFloodPreservesButtonOrderingAndLatestPosition()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var s = new PausedInputSession(new() { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        var run = s.RunAsync(ct); using var peer = await listener.AcceptTcpClientAsync(ct);
        await s.Ready.WaitAsync(ct); s.Send(new(InputKind.Key, Code: 20, Down: true));
        await s.Started.Task.WaitAsync(ct);
        for (int i = 0; i < 2500; i++) s.Send(new(InputKind.Move, i, 1));
        s.Send(new(InputKind.Button, 2499, 1, 0, true));
        for (int i = 0; i < 2500; i++) s.Send(new(InputKind.Move, i, 2));
        s.Send(new(InputKind.Button, 2499, 2)); s.Release.TrySetResult();
        await s.Finished.Task.WaitAsync(ct);
        Assert.Equal(new RemoteInput[]{new(InputKind.Key,Code:20,Down:true), new(InputKind.Move,2499,1),
            new(InputKind.Button,2499,1,0,true), new(InputKind.Move,2499,2), new(InputKind.Button,2499,2)}, s.Seen);
        s.Stop(); await run.WaitAsync(ct);
        await Task.WhenAll(s.DisposeAsync().AsTask(), s.DisposeAsync().AsTask());
    }
    private sealed class PausedInputSession(ConnectionOptions o) : RemoteSession(o)
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<RemoteInput> Seen = [];
        protected override void Handshake() => Activated();
        protected override void Receive() { if (Wire.ReadByte() < 0) throw new EndOfStreamException(); }
        protected override void SendInput(RemoteInput input)
        {
            if (Started.TrySetResult()) Release.Task.Wait(TimeSpan.FromSeconds(4));
            Seen.Add(input); if (Seen.Count == 5) Finished.TrySetResult();
        }
    }
    [Fact]
    public async Task AppleDesktopAuthenticatesWithDiffieHellmanAndUtf8Fields()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var session = RemoteSession.Create(new()
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Protocol = DesktopProtocol.Vnc, User = "测试", Password = "fixture-✓"
        });
        var run = session.RunAsync(ct);
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        var s = tcp.GetStream();
        await s.WriteAsync("RFB 003.889\n"u8.ToArray(), ct);
        Assert.Equal("RFB 003.008\n"u8.ToArray(), await Read(s, 12, ct));
        await s.WriteAsync(new byte[] { 1, 30 }, ct);
        Assert.Equal(30, (await Read(s, 1, ct))[0]);
        var group = Org.BouncyCastle.Crypto.Agreement.DHStandardGroups.rfc3526_2048;
        var secret = Org.BouncyCastle.Math.BigInteger.ValueOf(151943);
        byte[] prime = group.P.ToByteArrayUnsigned();
        byte[] Pad(Org.BouncyCastle.Math.BigInteger n)
        {
            byte[] b = n.ToByteArrayUnsigned(), padded = new byte[prime.Length];
            b.CopyTo(padded, padded.Length - b.Length); return padded;
        }
        var challenge = new Packet(); challenge.Be16(group.G.IntValue); challenge.Be16(prime.Length);
        challenge.Bytes(prime); challenge.Bytes(Pad(group.G.ModPow(secret, group.P)));
        await s.WriteAsync(challenge.Array(), ct);
        byte[] cipher = await Read(s, 128, ct), pub = await Read(s, prime.Length, ct);
        var key = new Org.BouncyCastle.Math.BigInteger(1, pub).ModPow(secret, group.P);
        using var aes = Aes.Create(); aes.Key = MD5.HashData(Pad(key));
        var credentials = aes.DecryptEcb(cipher, PaddingMode.None);
        string Field(int offset) => Encoding.UTF8.GetString(credentials, offset, Array.IndexOf(credentials, (byte)0, offset, 64) - offset);
        Assert.Equal("测试", Field(0)); Assert.Equal("fixture-✓", Field(64));
        await s.WriteAsync(new byte[4], ct); Assert.Equal(1, (await Read(s, 1, ct))[0]);
        var init = new Packet(); init.Be16(1); init.Be16(1); init.Zero(20); await s.WriteAsync(init.Array(), ct);
        await session.Ready.WaitAsync(ct);
        session.Stop(); await run.WaitAsync(ct);
    }
    [Fact]
    public async Task DisposeInterruptsAnUnresponsiveHandshake()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var s = RemoteSession.Create(new() { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Protocol = DesktopProtocol.Vnc });
        var task = s.RunAsync(); using var peer = await listener.AcceptTcpClientAsync();
        s.Stop(); await task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.True(s.Ready.IsCanceled);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BouncyCastleVerifiesCertificateBeforeApplicationData(bool correctPin)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel cannot use an ephemeral CNG certificate key on some Windows builds.
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            using var tls = new SslStream(peer.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, deadline.Token);
                var application = await Read(tls, 4, deadline.Token);
                Assert.True(correctPin); Assert.Equal("PING"u8.ToArray(), application);
                await tls.WriteAsync("PONG"u8.ToArray(), deadline.Token);
            }
            catch (Exception ex) when (!correctPin && ex is IOException or System.Security.Authentication.AuthenticationException) { }
        });
        using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        var bc = new TlsConnection(new() { Host = "localhost", CertificateSha256 = correctPin ? cert.GetCertHashString(HashAlgorithmName.SHA256) : new string('0', 64) });
        if (correctPin)
        {
            Stream secureStream;
            try { secureStream = bc.Open(tcp.GetStream()); }
            catch { tcp.Dispose(); await server.WaitAsync(deadline.Token); throw; }
            using var secure = secureStream; secure.Write("PING"u8);
            Assert.Equal("PONG"u8.ToArray(), await Read(secure, 4, deadline.Token)); Assert.Equal(cert.GetPublicKey(), bc.PublicKey);
        }
        else { Assert.ThrowsAny<Exception>(() => bc.Open(tcp.GetStream())); tcp.Dispose(); }
        await server.WaitAsync(deadline.Token);
    }
}
