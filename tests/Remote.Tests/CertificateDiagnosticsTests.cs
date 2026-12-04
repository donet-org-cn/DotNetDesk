using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Remote.Core;
using Xunit;

namespace Remote.Tests;

public class CertificateDiagnosticsTests
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void NameAndChainHaveIndependentResults(bool matches, bool trusted, bool useSan)
    {
        const string dns = "desk.example.test";
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={dns}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        if (useSan)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dns);
            san.AddIpAddress(IPAddress.Parse("192.0.2.7"));
            request.CertificateExtensions.Add(san.Build());
        }
        using var leaf = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        if (trusted) chain.ChainPolicy.CustomTrustStore.Add(leaf);
        string host = matches ? dns : "127.0.0.1";
        if (matches && trusted)
        {
            TlsConnection.VerifyNameAndChain(leaf, host, chain);
            return;
        }
        var error = Assert.Throws<CertificateTrustException>(() => TlsConnection.VerifyNameAndChain(leaf, host, chain));
        Assert.Contains(host, error.Message);
        Assert.Contains(leaf.GetCertHashString(HashAlgorithmName.SHA256), error.Message);
        Assert.Equal(!matches, error.Message.Contains("不匹配", StringComparison.Ordinal));
        Assert.Equal(!trusted, error.Message.Contains("证书链验证失败", StringComparison.Ordinal));
        if (!matches) Assert.Contains(dns, error.Message);
        if (useSan) Assert.Contains("192.0.2.7", error.Message);
        if (!trusted)
            Assert.All(chain.ChainStatus, status => Assert.Contains(status.Status.ToString(), error.Message));
        Assert.Null(error.Certificate.PreviousFingerprint);
        Assert.Contains(dns, error.Certificate.Name);
        Assert.Equal(leaf.GetCertHashString(HashAlgorithmName.SHA256), error.Certificate.Fingerprint);
        TlsConnection.VerifyNameAndChain(leaf, host, chain, new(ApprovedSha256: error.Certificate.Fingerprint));
        TlsConnection.VerifyNameAndChain(leaf, host, chain, new(RememberedSha256: error.Certificate.Fingerprint.ToLowerInvariant()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangedCertificateRequiresANewDecisionEvenWhenSystemTrusted(bool systemTrusted)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (systemTrusted) chain.ChainPolicy.CustomTrustStore.Add(cert);
        string old = new('1', 64), actual = cert.GetCertHashString(HashAlgorithmName.SHA256);
        var warning = Assert.Throws<CertificateTrustException>(() => TlsConnection.VerifyNameAndChain(cert, "localhost", chain, new(old)));
        Assert.Equal(old, warning.Certificate.PreviousFingerprint);
        Assert.Equal(actual, warning.Certificate.Fingerprint);
        TlsConnection.VerifyNameAndChain(cert, "localhost", chain, new(old, actual));
        Assert.Throws<AuthenticationException>(() => TlsConnection.VerifyNameAndChain(cert, "localhost", chain, new(actual, old)));
    }

    [Fact]
    public void ExpiredCertificateCannotBeAcceptedThroughDialogOrRememberedTrust()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.Add(cert);
        string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (var trust in new CertificateTrust[] { new(), new(pin), new(null, pin) })
        {
            var error = Assert.Throws<AuthenticationException>(() => TlsConnection.VerifyNameAndChain(cert, "localhost", chain, trust));
            Assert.Contains("NotTimeValid", error.Message);
        }
    }

    [Fact]
    public void DesktopRemembersOnlyTheChosenProtocolHostAndPort()
    {
        var directory = Directory.CreateTempSubdirectory("remote-certificate-test-");
        try
        {
            var store = new Remote.Desktop.CertificateStore(directory.FullName);
            ConnectionOptions Endpoint(string host, int port = 3389, DesktopProtocol protocol = DesktopProtocol.Rdp)
                => new() { Host = host, Port = port, Protocol = protocol };
            string first = new('A', 64), second = new('B', 64);
            var original = Endpoint("Desktop.example.");
            Assert.Null(store.Read(original));
            store.Remember(original, first);
            Assert.Equal(first, new Remote.Desktop.CertificateStore(directory.FullName).Read(Endpoint("desktop.EXAMPLE")));
            Assert.Null(store.Read(Endpoint("another.example")));
            Assert.Null(store.Read(Endpoint("desktop.example", 3390)));
            Assert.Null(store.Read(Endpoint("desktop.example", 3389, DesktopProtocol.Vnc)));
            store.Remember(original, second);
            Assert.Equal(second, store.Read(original));
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(true); }
    }
}
