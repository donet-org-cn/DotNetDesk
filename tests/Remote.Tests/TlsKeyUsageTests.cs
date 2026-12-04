using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Remote.Core;
using Xunit;
using CertificateRequest = System.Security.Cryptography.X509Certificates.CertificateRequest;

namespace Remote.Tests;

public class TlsKeyUsageTests
{
    private static X509Certificate2 CertificateFor(RSA key, X509KeyUsageFlags usage)
    {
        var request = new CertificateRequest("CN=rdp.fixture.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
    }

    [Fact]
    public void OnlyRsaKeyEnciphermentCanRetryASigningHandshake()
    {
        using var key = RSA.Create(2048);
        using var encrypt = CertificateFor(key, X509KeyUsageFlags.KeyEncipherment);
        string pin = encrypt.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (int suite in new[] { CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_AES_128_GCM_SHA256 })
            Assert.Equal(pin, Assert.Throws<RsaKeyExchangeRequired>(() => TlsConnection.CheckKeyUsage(encrypt, suite, pin)).Fingerprint);
        TlsConnection.CheckKeyUsage(encrypt, CipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256, pin);
        using var sign = CertificateFor(key, X509KeyUsageFlags.DigitalSignature);
        TlsConnection.CheckKeyUsage(sign, CipherSuite.TLS_AES_128_GCM_SHA256, "");
        Assert.Throws<AuthenticationException>(() => TlsConnection.CheckKeyUsage(sign, CipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256, ""));
        using var dataOnly = CertificateFor(key, X509KeyUsageFlags.DataEncipherment);
        Assert.Throws<AuthenticationException>(() => TlsConnection.CheckKeyUsage(dataOnly, CipherSuite.TLS_AES_128_GCM_SHA256, ""));
    }

    private sealed class Server(BcTlsCrypto crypto, X509Certificate2 leaf, RSA rsa, int suite) : DefaultTlsServer(crypto)
    {
        private readonly Org.BouncyCastle.Tls.Certificate chain = new(new[] {crypto.CreateCertificate(leaf.RawData)});
        private readonly Org.BouncyCastle.Crypto.AsymmetricKeyParameter key = PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey());
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv12];
        protected override int[] GetSupportedCipherSuites() => [suite];
        protected override TlsCredentialedSigner GetRsaSignerCredentials() =>
            new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(m_context), (BcTlsCrypto)Crypto, key, chain,
                new SignatureAndHashAlgorithm(Org.BouncyCastle.Tls.HashAlgorithm.sha256, SignatureAlgorithm.rsa));
        protected override TlsCredentialedDecryptor GetRsaEncryptionCredentials() =>
            new BcDefaultTlsCredentialedDecryptor((BcTlsCrypto)Crypto, chain, key);
    }

    private sealed class AlertProtocol(Stream s) : TlsServerProtocol(s)
    { internal void InternalError() => RaiseAlertFatal(AlertDescription.internal_error, "fixture", null); }

    [Theory]
    [InlineData("compatible", "请填写账户")]
    [InlineData("twice", "TLS 1.2 兼容握手")]
    [InlineData("late", "NLA 身份验证协商")]
    public async Task InternalErrorRetryEndsAtServerHelloAndNeverResubmitsAuthentication(string scenario, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var rsa = RSA.Create(2048);
        using var leaf = CertificateFor(rsa, X509KeyUsageFlags.DigitalSignature);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var session = RemoteSession.Create(new() { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            CertificateSha256 = leaf.GetCertHashString(HashAlgorithmName.SHA256), User = scenario == "late" ? "fixture" : "",
            Password = "synthetic-only", Audio = false });
        var run = session.RunAsync(ct);
        for (int i = 0; i < (scenario == "late" ? 1 : 2); i++)
        {
            using var peer = await listener.AcceptTcpClientAsync(ct);
            using var abort = ct.Register(peer.Dispose);
            var wire = peer.GetStream();
            await wire.ReadExactlyAsync(new byte[19], ct);
            await wire.WriteAsync(Convert.FromHexString("030000130ED000000000000200080008000000"), ct);
            if (scenario == "twice" || (i == 0 && scenario == "compatible"))
            {
                byte[] header = new byte[5]; await wire.ReadExactlyAsync(header, ct);
                byte[] hello = new byte[(header[3] << 8) | header[4]]; await wire.ReadExactlyAsync(hello, ct);
                await wire.WriteAsync(Convert.FromHexString("15030300020250"), ct);
            }
            else
            {
                var tls = new AlertProtocol(wire);
                tls.Accept(new Server(new BcTlsCrypto(), leaf, rsa, CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256));
                if (scenario == "late") { CredSsp.ReadReply(tls.Stream); tls.InternalError(); }
            }
        }
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(ct));
        Assert.Contains(expected, failure.GetBaseException().Message);
        if (scenario != "compatible") Assert.Contains("internal_error(80)", failure.Message);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData("same", "请填写账户")]
    [InlineData("replaced", "更换了证书")]
    [InlineData("security", "改变了身份验证方式")]
    [InlineData("no-rsa", "未接受 TLS 1.2 RSA")]
    public async Task RdpRetriesOnceBeforeNlaWithTheSameCertificateAndSecurityMode(string scenario, string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        using var key = RSA.Create(2048);
        using var leaf = CertificateFor(key, X509KeyUsageFlags.KeyEncipherment);
        using var other = CertificateFor(key, X509KeyUsageFlags.KeyEncipherment);
        string fingerprint = leaf.GetCertHashString(HashAlgorithmName.SHA256);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var session = RemoteSession.Create(new() { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            CertificateSha256 = fingerprint, Audio = false });
        var run = session.RunAsync(ct);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var peer = await listener.AcceptTcpClientAsync(ct);
            using var abort = ct.Register(peer.Dispose);
            var stream = peer.GetStream();
            await stream.ReadExactlyAsync(new byte[19], ct);
            var confirm = Convert.FromHexString("030000130ED000000000000200080008000000");
            if (attempt == 1 && scenario == "security") confirm[^4] = 1;
            await stream.WriteAsync(confirm, ct);
            var offered = attempt == 0 || scenario == "no-rsa" ? CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 : CipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256;
            var tls = new TlsServerProtocol(stream);
            try { tls.Accept(new Server(new BcTlsCrypto(), attempt == 1 && scenario == "replaced" ? other : leaf, key, offered)); }
            catch (IOException) when (attempt == 0 || scenario != "same") { }
        }
        var error = await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(ct));
        Assert.Contains(expected, error.GetBaseException().Message);
        Assert.Equal(scenario == "same" ? fingerprint : null, await session.VerifiedCertificate.WaitAsync(ct));
        Assert.False(listener.Pending());
    }
}
