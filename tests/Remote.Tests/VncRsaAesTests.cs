using System.Security.Authentication;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Remote.Core;
using Xunit;

namespace Remote.Tests;

public class VncRsaAesTests
{
    [Theory]
    [InlineData(5, "password")]
    [InlineData(129, "account")]
    [InlineData(129, "wrong-pin")]
    [InlineData(5, "untrusted")]
    [InlineData(129, "bad-binding")]
    public async Task RealVncBannerNegotiatesAnAuthenticatedEncryptedSession(int security, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var rsa = RSA.Create(2048);
        var pub = rsa.ExportParameters(false);
        var serverKey = new byte[516]; BinaryPrimitives.WriteUInt32BigEndian(serverKey, 2048);
        pub.Modulus!.CopyTo(serverKey, 4); pub.Exponent!.CopyTo(serverKey, serverKey.Length - pub.Exponent.Length);
        string fingerprint = Convert.ToHexString(SHA256.HashData(serverKey));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var session = RemoteSession.Create(new() { Protocol = DesktopProtocol.Vnc, Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port, User = "测试", Password = " mock#中 ",
            CertificateSha256 = scenario switch { "wrong-pin" => new string('0', 64), "untrusted" => null, _ => fingerprint } });
        var run = session.RunAsync(ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        using var abort = ct.Register(peer.Dispose);
        var wire = peer.GetStream();
        static byte[] Read(Stream s, int n) { var bytes = new byte[n]; s.ReadExactly(bytes); return bytes; }
        wire.Write("RFB 004.001\n"u8);
        Assert.Equal("RFB 003.008\n"u8.ToArray(), Read(wire, 12));
        wire.Write(security == 129 ? [2, 5, 129] : [1, 5]);
        Assert.Equal(security, wire.ReadByte());
        wire.Write(serverKey);
        if (scenario is "wrong-pin" or "untrusted")
        {
            var error = await Assert.ThrowsAnyAsync<AuthenticationException>(() => run.WaitAsync(ct));
            if (scenario == "untrusted") Assert.True(Assert.IsType<CertificateTrustException>(error).Certificate.IsPublicKey);
            else Assert.Contains("指纹不符", error.Message);
            Assert.Null(await session.VerifiedCertificate);
            Assert.Equal(-1, wire.ReadByte());
            return;
        }
        var size = Read(wire, 4); int width = (BinaryPrimitives.ReadInt32BigEndian(size) + 7) / 8;
        var modulus = Read(wire, width); var exponent = Read(wire, width);
        byte[] clientKey = [.. size, .. modulus, .. exponent];
        using var client = RSA.Create(new RSAParameters { Modulus = modulus, Exponent = exponent.SkipWhile(b => b == 0).ToArray() });
        int n = security == 5 ? 16 : 32;
        var remote = RandomNumberGenerator.GetBytes(n);
        var encrypted = client.Encrypt(remote, RSAEncryptionPadding.Pkcs1);
        BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)encrypted.Length); wire.Write(size.AsSpan(0, 2)); wire.Write(encrypted);
        var local = rsa.Decrypt(Read(wire, BinaryPrimitives.ReadUInt16BigEndian(Read(wire, 2))), RSAEncryptionPadding.Pkcs1);
        Assert.Equal(n, local.Length);
        byte[] Digest(byte[] a, byte[] b) => security == 5 ? SHA1.HashData([.. a, .. b]) : SHA256.HashData([.. a, .. b]);
        using var channel = new VncEaxStream(wire, Digest(remote, local).AsSpan(0, n), Digest(local, remote).AsSpan(0, n));
        var hash = Digest(serverKey, clientKey);
        if (scenario == "bad-binding") hash[0] ^= 1;
        channel.Write(hash); Assert.Equal(Digest(clientKey, serverKey), Read(channel, hash.Length));
        if (scenario == "bad-binding")
        {
            var failure = await Assert.ThrowsAsync<AuthenticationException>(() => run.WaitAsync(ct));
            Assert.Contains("公钥绑定验证失败", failure.Message);
            Assert.Null(await session.VerifiedCertificate);
            Assert.Equal(-1, wire.ReadByte());
            return;
        }
        channel.WriteByte((byte)(scenario == "account" ? 1 : 2));
        Assert.Equal(scenario == "account" ? "测试" : "", Encoding.UTF8.GetString(Read(channel, channel.ReadByte())));
        Assert.Equal(" mock#中 ", Encoding.UTF8.GetString(Read(channel, channel.ReadByte())));
        Assert.Equal(fingerprint, await session.VerifiedCertificate);
        channel.Write(new byte[4]); Assert.Equal(1, channel.ReadByte());
        byte[] desktop = new byte[24]; desktop[1] = 32; desktop[3] = 16; channel.Write(desktop);
        await session.Ready.WaitAsync(ct);
        Assert.Equal((32, 16), session.Screen.Size);
        session.Stop(); await run.WaitAsync(ct);
    }

    [Theory]
    [InlineData(16, "00051ef5342cbcddf7c7b155a2b062f7e19cb8d075a45700069361f38ee1b6d412082cea29428ab5d683bab8ea0733")]
    [InlineData(32, "0005b33497d6d0beb83cec9e4923b9f222f3d4797eb7b500065221d77c993b8f84f2943ea5f98d6183ca9d14d61adc")]
    public void EaxRecordsMatchIndependentVectorsInBothDirections(int length, string vector)
    {
        byte[] key = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        var bytes = Convert.FromHexString(vector);
        using var wire = new MemoryStream();
        using var stream = new VncEaxStream(wire, key, key);
        stream.Write("first"u8); stream.Write("second"u8);
        Assert.Equal(bytes, wire.ToArray());
        wire.Position = 0;
        byte[] clear = new byte[11]; stream.ReadExactly(clear);
        Assert.Equal("firstsecond"u8.ToArray(), clear);
        bytes[10] ^= 1;
        using var corrupt = new VncEaxStream(new MemoryStream(bytes), key, key);
        Array.Fill(clear, (byte)0xee);
        Assert.Throws<AuthenticationException>(() => corrupt.ReadExactly(clear));
        Assert.All(clear, b => Assert.Equal(0xee, b));
    }

    [Fact]
    public void SplitsLargeUpdatesAndAuthenticatesEachRecordBeforeReading()
    {
        var key = new byte[32];
        byte[] pixels = new byte[175000]; new Random(352).NextBytes(pixels);
        using var wire = new MemoryStream();
        using var stream = new VncEaxStream(wire, key, key);
        stream.Write(pixels);
        Assert.Equal(pixels.Length + 3 * 18, wire.Length);
        wire.Position = 0;
        byte[] actual = new byte[pixels.Length]; stream.ReadExactly(actual);
        Assert.Equal(pixels, actual);
    }
}
