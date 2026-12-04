using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using CertificateRequest = System.Security.Cryptography.X509Certificates.CertificateRequest;
using TlsCertificateChain = Org.BouncyCastle.Tls.Certificate;

namespace Remote.Host;

internal sealed class HostIdentity
{
    private readonly byte[] certificate;
    private readonly AsymmetricKeyParameter privateKey;
    internal string Fingerprint { get; }

    internal HostIdentity(IPAddress address) : this(CreateCertificate(address, false)) { }

    internal static HostIdentity ForListener(IPAddress address, bool persistent)
    {
        if (!persistent) return new(address);
        if (OperatingSystem.IsLinux()) return LinuxIdentity(address);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // A private, current-user store preserves the pinned identity across host restarts.
        using var mutex = new Mutex(false, @"Local\DotNetDesk.Host.Certificate." + Convert.ToHexString(address.GetAddressBytes()));
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new IOException("另一被控端正在保存证书，请重试。"); }
        catch (AbandonedMutexException) { }
        try
        {
            using var store = new X509Store("DotNetDeskHost", StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            string subject = "CN=DotNetDesk assistance " + address;
            X509Certificate2? found = null;
            foreach (var candidate in store.Certificates)
            {
                if (found == null && candidate.Subject == subject && candidate.HasPrivateKey &&
                    candidate.NotBefore <= DateTime.Now && candidate.NotAfter > DateTime.Now) found = candidate;
                else candidate.Dispose();
            }
            if (found != null) return new(found);
            using var leaf = CreateCertificate(address, true);
            byte[] pfx = leaf.Export(X509ContentType.Pfx);
            try
            {
                using var saved = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet |
                    X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
                store.Add(saved);
                return new(new X509Certificate2(saved));
            }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static HostIdentity LinuxIdentity(IPAddress address)
    {
        string path = Path.Combine(Path.GetDirectoryName(HostSettings.LocalPath())!,
            "cert-" + Convert.ToHexString(address.GetAddressBytes()) + ".pfx");
        string key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)));
        using var mutex = new Mutex(false, "DotNetDesk.Host." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new IOException("另一被控端正在保存证书，请重试。"); }
        catch (AbandonedMutexException) { }
        try
        {
            if (File.Exists(path))
            {
                using var saved = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                if (saved.HasPrivateKey && saved.NotBefore <= DateTime.Now && saved.NotAfter > DateTime.Now)
                    return new(new X509Certificate2(saved));
            }
            using var leaf = CreateCertificate(address, true);
            byte[] bytes = leaf.Export(X509ContentType.Pfx);
            try { HostSettings.WritePrivate(path, bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return new(new X509Certificate2(leaf));
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static X509Certificate2 CreateCertificate(IPAddress address, bool persistent)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=DotNetDesk assistance " + address, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        if (IPAddress.IsLoopback(address)) names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
            persistent ? DateTimeOffset.UtcNow.AddYears(3) : DateTimeOffset.UtcNow.AddDays(1));
    }

    private HostIdentity(X509Certificate2 leaf)
    {
        using (leaf)
        using (var rsa = leaf.GetRSAPrivateKey() ?? throw new CryptographicException("无法读取被控端证书私钥。"))
        {
            certificate = leaf.RawData;
            Fingerprint = Convert.ToHexString(SHA256.HashData(certificate));
            byte[] key = rsa.ExportPkcs8PrivateKey();
            try { privateKey = PrivateKeyFactory.CreateKey(key); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    internal Stream Accept(Stream transport)
    {
        var protocol = new TlsServerProtocol(transport);
        protocol.Accept(new Server(new BcTlsCrypto(), certificate, privateKey));
        return protocol.Stream;
    }

    private sealed class Server(BcTlsCrypto crypto, byte[] certificate, AsymmetricKeyParameter key) : DefaultTlsServer(crypto)
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv12];

        protected override int[] GetSupportedCipherSuites() =>
            [CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384];

        protected override TlsCredentialedSigner GetRsaSignerCredentials() => new BcDefaultTlsCredentialedSigner(
            new TlsCryptoParameters(m_context), crypto, key, new TlsCertificateChain([crypto.CreateCertificate(certificate)]),
            TlsUtilities.ChooseSignatureAndHashAlgorithm(m_context, m_context.SecurityParameters.ClientSigAlgs, SignatureAlgorithm.rsa));
    }
}
