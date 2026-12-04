using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Remote.Core;
using Remote.Host;
using Xunit;

namespace Remote.Tests;

public class RdpSessionTests
{
    private static readonly byte[] X224 = [2, 0xf0, 0x80];
    [Theory]
    [InlineData(DesktopProtocol.Rdp, "RDP 安全协议协商")]
    [InlineData(DesktopProtocol.Vnc, "VNC 版本协商")]
    public async Task EndOfStreamBeforeNegotiationReportsTheProtocolStage(DesktopProtocol protocol, string stage)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await using var session = RemoteSession.Create(new() { Protocol = protocol, Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
        var run = session.RunAsync(deadline.Token);
        using (var peer = await listener.AcceptTcpClientAsync(deadline.Token))
        {
            if (protocol == DesktopProtocol.Rdp) Frame(peer.GetStream(), false);
            peer.Client.Shutdown(SocketShutdown.Both);
        }
        var error = await Assert.ThrowsAnyAsync<IOException>(() => run);
        Assert.Contains(stage, RemoteSession.FailureMessage(error));
        Assert.Contains("未返回协议错误码", RemoteSession.FailureMessage(error));
    }
    private static void Frame(Stream s, byte[] payload, bool data = true)
    {
        int n = payload.Length + (data ? 7 : 4);
        s.Write([3, 0, (byte)(n >> 8), (byte)n]); if (data) s.Write(X224); s.Write(payload);
    }
    private static byte[] Frame(Stream s, bool data = true)
    {
        Span<byte> h = stackalloc byte[4]; s.ReadExactly(h); Assert.Equal(3, h[0]);
        var bytes = new byte[BinaryPrimitives.ReadUInt16BigEndian(h[2..]) - 4]; s.ReadExactly(bytes);
        if (!data) return bytes;
        Assert.Equal(X224, bytes[..3]); return bytes[3..];
    }
    private static byte[] Response(bool allChannels = false)
    {
        // GCC ConferenceCreateResponse with one optional static channel. The server can decline its join.
        byte[] gcc = Convert.FromHexString("000500147C00012A14760A01010001C0004D63446E18010C0C000400080003000000030C0C00EB030100EC030000");
        if (allChannels)
            gcc = Convert.FromHexString("000500147C00012A14760A01010001C0004D63446E1C010C0C000400080003000000030C1000EB030300EC03ED03EF030000");
        var asn = new AsnWriter(AsnEncodingRules.BER);
        using (asn.PushSequence(new Asn1Tag(TagClass.Application, 102, true)))
        {
            asn.WriteEncodedValue([10, 1, 0]); asn.WriteInteger(0);
            using (asn.PushSequence())
                foreach (int v in new[] { 34, 2, 0, 1, 0, 1, 65535, 2 }) asn.WriteInteger(v);
            asn.WriteOctetString(gcc);
        }
        return asn.Encode();
    }
    private static void Indication(Stream s, byte[] payload, int channel = 1003)
    {
        var p = new Packet(); p.U8(0x68); p.Be16(1); p.Be16(channel); p.U8(0x70); p.PerLength(payload.Length); p.Bytes(payload);
        Frame(s, p.Array());
    }
    private static byte[] Share(int type, byte[] body)
    { var w = new Packet(); w.U16(body.Length + 6); w.U16(16 | type); w.U16(1002); w.Bytes(body); return w.Array(); }
    private static byte[] Data(int kind, byte[] body)
    {
        var w = new Packet(); w.U32(0x103ea); w.U16(256); w.U16(body.Length); w.U8(kind); w.Zero(3); w.Bytes(body);
        return Share(7, w.Array());
    }
    private static void CheckConfirmActive(byte[] frame, bool modern)
    {
        var mcs = new Reader(frame);
        Assert.Equal(0x64, mcs.U8()); mcs.Take(5);
        var share = new Reader(mcs.Take(mcs.PerLength())); Assert.Equal(0, mcs.Left);
        Assert.Equal(share.Left, share.U16()); Assert.Equal(0x13, share.U16()); share.U16();
        Assert.Equal(0x103eau, share.U32()); Assert.Equal(1002, share.U16());
        int nameSize = share.U16(), combinedSize = share.U16(); share.Take(nameSize);
        Assert.Equal(combinedSize, share.Left);
        int count = share.U16(); share.U16();
        Dictionary<int, int> lengths = new() { [1]=24, [2]=28, [3]=88, [modern ? 19 : 4]=40,
            [5]=12, [7]=12, [8]=10, [9]=8, [10]=8, [12]=8, [13]=88, [14]=8, [15]=8, [16]=52, [20]=12 };
        if (modern) lengths[26] = 8;
        Assert.Equal(lengths.Count, count);
        for (int i = 0; i < count; i++)
        {
            int type = share.U16(), size = share.U16();
            Assert.True(lengths.Remove(type, out int expected)); Assert.Equal(expected, size);
            var body = share.Take(size - 4);
            if (type == 3)
            {
                Assert.Equal(0x0a, BinaryPrimitives.ReadUInt16LittleEndian(body[30..]) & 0x0a);
                Assert.True(body.Slice(32, 32).IndexOfAnyExcept((byte)0) < 0);
            }
            if (type is 4 or 19 or 16) Assert.True(body.IndexOfAnyExcept((byte)0) < 0);
            if (type == 26) Assert.Equal(8u * 1024 * 1024, BinaryPrimitives.ReadUInt32LittleEndian(body));
        }
        Assert.Empty(lengths); Assert.Equal(0, share.Left);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ReportsWhetherThePeerConfirmedLogonAndSentAnyDesktopPixels(bool logon, bool bitmap)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var identity = new HostIdentity(IPAddress.Loopback);
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            using var abort = timeout.Token.Register(peer.Dispose);
            using var network = peer.GetStream();
            uint offered = HostRdpWire.SelectTls(network);
            using var tls = identity.Accept(network);
            var wire = new HostRdpWire(tls);
            wire.Exchange(offered);
            Assert.Equal(InvitationState.Accepted, wire.Authenticate(_ => true));
            wire.License(); wire.Demand(320, 240, 32);
            CheckConfirmActive(wire.Read().Body, false);
            for (int i = 0; i < 4; i++) wire.Read();
            wire.Data(40, [0, 0, 0, 0, 3, 0, 4, 0]);
            if (logon) wire.Logon();
            if (bitmap)
            {
                var tile = new Packet();
                foreach (int n in new[] { 1, 1, 0, 0, 0, 0, 1, 1, 32, 0, 4 }) tile.U16(n);
                tile.U32(0x00112233); wire.Data(2, tile.Array());
            }
        });
        await using var client = RemoteSession.Create(new()
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Width = 320, Height = 240,
            CertificateSha256 = identity.Fingerprint, User = "share", Password = "test", Audio = false
        });
        var run = client.RunAsync(timeout.Token);
        await server.WaitAsync(timeout.Token);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => run);
        Assert.Contains(bitmap ? "远程会话传输" : "等待首帧", error.Message);
        Assert.Equal(logon && !bitmap, error.Message.Contains("已确认登录"));
        Assert.Equal(logon && !bitmap, error.Message.Contains("外层 mstsc"));
    }
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, true)]
    public async Task ActivatesAndHandlesNegotiatedCapabilitiesAndChannels(bool useCertificateDecision, bool modern, bool rejectCapabilities, bool allowClipboard)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var ct = deadline.Token;
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        string fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var directory = allowClipboard ? Directory.CreateTempSubdirectory("rdp-media-share-") : null;
        await using var session = RemoteSession.Create(new()
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Width = 640,
            Height = 480,
            Audio = allowClipboard,
            SharedDirectory = directory?.FullName,
            CertificateSha256 = useCertificateDecision ? null : fingerprint
        }, useCertificateDecision ? new(ApprovedSha256: fingerprint) : null);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboardReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filesReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] content = "远程传输校验🌙"u8.ToArray();
        if (directory != null) File.WriteAllBytes(Path.Combine(directory.FullName,"fixture.bin"),content);
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(ct); client.ReceiveTimeout = 6000;
            using var abort = ct.Register(client.Dispose); var tcp = client.GetStream();
            Assert.Equal(11, Frame(tcp, false)[^4]); Frame(tcp, Convert.FromHexString("0ED000000000000200080001000000"), false);
            using var tls = new SslStream(tcp);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, ct);
            var initial = Frame(tls); Assert.True(initial.AsSpan().IndexOf("cliprdr"u8) >= 0);
            Assert.Equal(allowClipboard,initial.AsSpan().IndexOf("rdpdr"u8) >= 0); Frame(tls, Response(allowClipboard));
            Assert.Equal(4, Frame(tls)[0]); Assert.Equal(0x28, Frame(tls)[0]); Frame(tls, [0x2e, 0, 0, 5]);
            foreach (int id in allowClipboard ? new[] {1006,1003,1004,1005,1007} : new[] {1006,1003,1004})
            {
                var join = Frame(tls); Assert.Equal(id, BinaryPrimitives.ReadUInt16BigEndian(join.AsSpan(3)));
                if (id == 1004 && !allowClipboard) Frame(tls, [0x3c, 1, 0, 5, join[3], join[4]]);
                else Frame(tls, [0x3e, 0, 0, 5, join[3], join[4], join[3], join[4]]);
            }
            var info = Frame(tls); Assert.Equal(0x64, info[0]);
            Indication(tls, Convert.FromHexString("80000000FF031000070000000200000004000000"));
            // Zero server dimensions are observed with remote stacks that accept the client-selected size.
            var demanded = new Packet(); demanded.U32(0x103ea); demanded.U16(0); demanded.U16(modern ? 48 : 32); demanded.U16(modern ? 3 : 1); demanded.U16(0);
            demanded.U16(2); demanded.U16(28); demanded.U16(16); demanded.Zero(22);
            if (modern)
            {
                demanded.U16(18); demanded.U16(8); demanded.U32(1);
                demanded.U16(26); demanded.U16(8); demanded.U32(0x10000);
            }
            Indication(tls, Share(1, demanded.Array()));
            CheckConfirmActive(Frame(tls), modern);
            for (int i = 0; i < 4; i++) Assert.Equal(0x64, Frame(tls)[0]);
            if (rejectCapabilities) { Indication(tls, Data(47, [0xea, 0x10, 0, 0])); return; }
            Indication(tls, Data(40, [0, 0, 0, 0, 3, 0, 4, 0]));
            var bitmap = new Packet(); foreach (int n in new[] { 1, 1, 3, 4, 3, 4, 1, 1, 16, 0, 4, 0xf800, 0 }) bitmap.U16(n);
            Indication(tls, Data(2, bitmap.Array()));
            var another = bitmap.Array(); another[4] = 4; another[8] = 4; another[^4] = 0xe0; another[^3] = 7;
            var fast = new Packet(); fast.U8(0); fast.U8(5 + another.Length); fast.U8(1); fast.U16(another.Length); fast.Bytes(another); tls.Write(fast.Array());
            written.TrySetResult();
            var mouse = Frame(tls); Assert.Equal(new byte[] { 1, 128, 0, 144, 7, 0, 9, 0 }, mouse[^8..]);
            if (allowClipboard)
            {
                void SendClip(int type, int flags, byte[] body)
                {
                    var p = new Packet(); p.U32((uint)(8 + body.Length)); p.U32(3); p.U16(type); p.U16(flags);
                    p.U32((uint)body.Length); p.Bytes(body); Indication(tls, p.Array(), 1004);
                }
                byte[] ReadClip(int type)
                {
                    var r = new Reader(Frame(tls)); r.Take(3); Assert.Equal(1004, r.Be16()); r.U8(); r.PerLength();
                    r.Take(8); Assert.Equal(type, r.U16()); r.U16(); return r.Take((int)r.U32()).ToArray();
                }
                SendClip(7,0,[1,0,0,0,1,0,12,0,2,0,0,0,4,0,0,0]);
                SendClip(1,0,[]); ReadClip(7); Assert.Empty(ReadClip(2)); SendClip(3,1,[]);
                var formats = new byte[36]; formats[0] = 13; SendClip(2,0,formats);
                ReadClip(3); ReadClip(4); SendClip(5,1,Encoding.Unicode.GetBytes("远端\r\n🌎\0"));
                clipboardReady.SetResult();
                Assert.Equal(13, ReadClip(2)[0]); SendClip(3,1,[]);
                foreach (var (scan, flags) in new[] { (29,0), (47,0), (47,0x8000), (29,0x8000) })
                {
                    var key = Frame(tls); Assert.Equal(4, BinaryPrimitives.ReadUInt16LittleEndian(key.AsSpan(key.Length - 8)));
                    Assert.Equal(scan, key[^4]); Assert.Equal(flags, BinaryPrimitives.ReadUInt16LittleEndian(key.AsSpan(key.Length - 6)));
                }
                SendClip(4,0,[13,0,0,0]); Assert.Equal("本机\r\n🌏\0", Encoding.Unicode.GetString(ReadClip(5)));
                void SendChannel(byte[] msg,int id)
                { var p = new Packet(); p.U32((uint)msg.Length); p.U32(3); p.Bytes(msg); Indication(tls,p.Array(),id); }
                byte[] ReadChannel(int id)
                {
                    var r = new Reader(Frame(tls)); r.Take(3); Assert.Equal(id,r.Be16()); r.U8(); r.PerLength(); r.Take(8); return r.End().ToArray();
                }
                void Sound(byte[] msg) => SendChannel(msg,1007);
                byte[] ReadSound() => ReadChannel(1007);
                SendChannel([0x72,0x44,0x6e,0x49,1,0,12,0,9,0,0,0],1005);
                Assert.Equal(0x43,ReadChannel(1005)[2]); Assert.Equal(0x4e,ReadChannel(1005)[2]);
                SendChannel([0x72,0x44,0x43,0x43,1,0,12,0,9,0,0,0],1005);
                Assert.Equal(0x41,ReadChannel(1005)[2]); SendChannel([0x72,0x44,0x72,0x64,1,0,0,0,0,0,0,0],1005);
                byte[] DriveIo(uint handle,uint operation,Packet body)
                {
                    var p = new Packet(); p.U16(0x4472); p.U16(0x4952); p.U32(1); p.U32(handle); p.U32(9); p.U32(operation); p.U32(0); p.Bytes(body.Array());
                    SendChannel(p.Array(),1005); var reply = ReadChannel(1005);
                    Assert.Equal(0u,BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(12))); return reply[16..];
                }
                var open = new Packet(); open.U32(0x80000000); open.I64(0); open.U32(0); open.U32(7); open.U32(1); open.U32(0);
                const string filename = @"\fixture.bin"; open.U32((uint)filename.Length*2); open.Wide(filename);
                uint fileHandle = BinaryPrimitives.ReadUInt32LittleEndian(DriveIo(0,0,open));
                var read = new Packet(); read.U32(65536); read.I64(0); read.Zero(20);
                Assert.Equal(content,DriveIo(fileHandle,3,read)[4..]); DriveIo(fileHandle,2,new Packet());
                var af = new Packet(); af.U8(7); af.U8(0); af.U16(38); af.Zero(14); af.U16(1); af.U8(0); af.U16(8); af.U8(0);
                af.U16(7); af.U16(1); af.U32(8000); af.U32(8000); af.U16(1); af.U16(8); af.U16(0); Sound(af.Array());
                Assert.Equal(7,ReadSound()[0]); Assert.Equal(12,ReadSound()[0]);
                Sound([13,0,15,0,1,0,0,0,4,0,0,0,0,0,0,0,255,128,0]); Assert.Equal(5,ReadSound()[0]);
                filesReady.SetResult();
                byte[] ad = ReadClip(2); uint format = BinaryPrimitives.ReadUInt32LittleEndian(ad);
                Assert.Equal("FileGroupDescriptorW",Encoding.ASCII.GetString(ad[4..]).TrimEnd('\0')); SendClip(3,1,[]);
                for (int i = 0; i < 4; i++) Assert.Equal(4,Frame(tls)[^8]);
                var ask = new Packet(); ask.U32(format); SendClip(4,0,ask.Array()); var descriptor = ReadClip(5);
                Assert.Equal(content.Length,BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(72)));
                var range = new Packet(); range.U32(99); range.U32(0); range.U32(2); range.I64(0); range.U32(65536);
                SendClip(8,0,range.Array()); Assert.Equal(content,ReadClip(9)[4..]);
            }
            input.TrySetResult(); await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        });
        var run = session.RunAsync(ct);
        try
        {
            if (rejectCapabilities)
            {
                var error = await Assert.ThrowsAsync<IOException>(() => session.Ready.WaitAsync(ct));
                Assert.Contains("0x000010EA", error.Message); Assert.Contains("Confirm Active", error.Message);
                await Assert.ThrowsAsync<IOException>(() => run); return;
            }
            await session.Ready.WaitAsync(ct); await written.Task.WaitAsync(ct);
            Assert.Equal(fingerprint, await session.VerifiedCertificate.WaitAsync(ct));
            bool red = false, green = false;
            while (!red || !green)
            {
                using var p = session.Screen.TakePatch();
                if (p != null)
                {
                    Assert.Equal(640, p.DesktopWidth); Assert.Equal(480, p.DesktopHeight);
                    uint Color(int x)
                    {
                        if (x < p.Area.X || x >= p.Area.X + p.Area.Width || 4 < p.Area.Y || 4 >= p.Area.Y + p.Area.Height) return 0;
                        return BinaryPrimitives.ReadUInt32LittleEndian(p.Pixels.GetRowSpan(4 - p.Area.Y)[((x - p.Area.X) * 4)..]);
                    }
                    red |= Color(3) == 0xff0000ff; green |= Color(4) == 0xff00ff00;
                }
                if (!red || !green) await Task.Delay(5, ct);
            }
            if (!allowClipboard)
            {
                session.Send(new(InputKind.Paste, Text:"fixture"));
                string? notice; while ((notice = session.TakeClipboardNotice()) == null) await Task.Delay(5,ct);
                Assert.Contains("未启用", notice);
            }
            session.Send(new(InputKind.Button, 7, 9, 0, true));
            if (allowClipboard)
            {
                await clipboardReady.Task.WaitAsync(ct);
                string? copied; while ((copied = session.TakeClipboard()) == null) await Task.Delay(5,ct);
                Assert.Equal("远端\r\n🌎",copied);
                session.Send(new(InputKind.Paste, Text:"本机\n🌏"));
                await filesReady.Task.WaitAsync(ct);
                Assert.True(session.DriveReady);
                Assert.True(session.TryReadAudio(out var block)); Assert.Equal(new byte[]{0,0,124,125,132,130},block!.Data);
                var fixtureFile = LocalClipboardFile.FromFile(Path.Combine(directory!.FullName,"fixture.bin"));
                session.Send(new(InputKind.PasteFiles,Files:[fixtureFile]));
            }
            await input.Task.WaitAsync(ct);
        }
        finally
        {
            session.Stop(); await deadline.CancelAsync();
            try { try { if (!rejectCapabilities) await run; } finally { await server; } }
            finally { directory?.Delete(true); }
        }
    }
}
