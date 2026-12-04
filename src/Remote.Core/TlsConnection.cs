using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Operators.Utilities;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace Remote.Core;

// Certificate-free TLSNone and TLSVnc are separate VeNCrypt security types.
// Only VNC sessions that allow unverified peers can select these suites.
internal sealed class AnonymousVncTls() : DefaultTlsClient(new BcTlsCrypto())
{
    protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv12];
    protected override int[] GetSupportedCipherSuites() =>
        [CipherSuite.TLS_DH_anon_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_DH_anon_WITH_AES_256_GCM_SHA384,
         CipherSuite.TLS_DH_anon_WITH_AES_128_CBC_SHA256, CipherSuite.TLS_DH_anon_WITH_AES_256_CBC_SHA256,
         CipherSuite.TLS_DH_anon_WITH_AES_128_CBC_SHA, CipherSuite.TLS_DH_anon_WITH_AES_256_CBC_SHA,
         CipherSuite.TLS_ECDH_anon_WITH_AES_128_CBC_SHA, CipherSuite.TLS_ECDH_anon_WITH_AES_256_CBC_SHA];
    public override TlsAuthentication GetAuthentication() => throw new AuthenticationException("匿名 VNC TLS 模式中出现意外的证书请求。");
    internal static Stream Open(Stream transport)
    {
        var protocol = new TlsClientProtocol(transport);
        protocol.Connect(new AnonymousVncTls());
        return protocol.Stream;
    }
}

internal sealed class RsaKeyExchangeRequired(string fingerprint) : AuthenticationException("服务器证书只允许密钥加密，当前 TLS 套件需要数字签名。")
{
    internal string Fingerprint { get; } = fingerprint;
}

internal sealed class Tls12HelloRequired() : AuthenticationException("服务器在选择 TLS 版本前返回 internal_error(80)。");

internal sealed class TlsConnection(ConnectionOptions options, CertificateTrust? trust = null, string? rsaFingerprint = null, bool tls12Hello = false)
    : DefaultTlsClient(new BcTlsCrypto()), TlsAuthentication
{
    public byte[] PublicKey { get; private set; } = [];
    internal string Fingerprint { get; private set; } = "";
    private TlsCertificate? peerLeaf;
    private bool serverHelloReceived;
    internal string VersionName => m_context.ServerVersion.ToString();
    public byte[] EndPointBinding
    {
        get
        {
            if (m_context.ExportChannelBinding(Org.BouncyCastle.Tls.ChannelBinding.tls_server_end_point) is { Length: > 0 } hash) return hash;
            // Negotiate's endpoint CBT is the RFC 5929 certificate digest. BC does not export it for TLS 1.3.
            var cert = peerLeaf ?? throw new AuthenticationException("NLA 通道绑定缺少服务器证书。");
            var signature = new AlgorithmIdentifier(new DerObjectIdentifier(cert.SigAlgOid), cert.GetSigAlgParams());
            var digest = DefaultDigestAlgorithmFinder.Instance.Find(signature)?.Algorithm;
            if (digest == null) throw new AuthenticationException("无法确定服务器证书签名使用的摘要算法，NLA 通道绑定已停止。");
            if (digest.Id is "1.2.840.113549.2.5" or "1.3.14.3.2.26") return SHA256.HashData(cert.GetEncoded());
            return DigestUtilities.CalculateDigest(digest, cert.GetEncoded());
        }
    }
    internal void RequireLegacyConsent(int version)
    {
        if (string.IsNullOrEmpty(trust?.LegacyCredSspSha256)) throw new LegacyCredSspException(version, Fingerprint);
        if (!Fingerprint.Equals(trust.LegacyCredSspSha256, StringComparison.OrdinalIgnoreCase))
            throw new AuthenticationException("服务器证书与本次旧版 CredSSP 登录确认的指纹不同，连接已停止。");
    }
    public Stream Open(Stream transport)
    {
        var protocol = new TlsClientProtocol(transport);
        try { protocol.Connect(this); }
        catch (TlsFatalAlertReceived ex) when (ex.AlertDescription == AlertDescription.internal_error &&
            !serverHelloReceived && rsaFingerprint == null && !tls12Hello)
        { throw new Tls12HelloRequired(); }
        catch (TlsFatalAlertReceived ex) when (rsaFingerprint != null && ex.AlertDescription is
            AlertDescription.handshake_failure or AlertDescription.insufficient_security or AlertDescription.protocol_version)
        {
            throw new AuthenticationException($"服务器未接受 TLS 1.2 RSA/AES-GCM 兼容握手（{ex.Message}）。请为远端服务绑定允许数字签名的服务器证书。");
        }
        catch (IOException ex) when (rsaFingerprint != null && ex is EndOfStreamException or TlsNoCloseNotifyException)
        {
            throw new AuthenticationException("服务器在 TLS 1.2 RSA/AES-GCM 兼容握手完成前断开。请检查远端服务是否支持此套件，或绑定允许数字签名的服务器证书。");
        }
        return protocol.Stream;
    }
    public override void NotifyServerVersion(ProtocolVersion serverVersion)
    {
        serverHelloReceived = true;
        base.NotifyServerVersion(serverVersion);
    }
    public override bool IsFallback() => tls12Hello;
    protected override ProtocolVersion[] GetSupportedVersions() =>
        rsaFingerprint == null && !tls12Hello ? [ProtocolVersion.TLSv13, ProtocolVersion.TLSv12] : [ProtocolVersion.TLSv12];
    protected override int[] GetSupportedCipherSuites() => rsaFingerprint == null ? base.GetSupportedCipherSuites() :
        [CipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384];
    protected override IList<ServerName>? GetSniServerNames() =>
        IPAddress.TryParse(options.Host, out _) ? null :
        [new ServerName(NameType.host_name, Encoding.ASCII.GetBytes(new System.Globalization.IdnMapping().GetAscii(options.Host)))];
    public override TlsAuthentication GetAuthentication() => this;
    public TlsCredentials? GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest certificateRequest) => null;
    public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
    {
        var certs = serverCertificate.Certificate;
        if (certs.IsEmpty) throw new AuthenticationException("服务器未提供 TLS 证书。");
        var certLeaf = certs.GetCertificateAt(0);
        using var leaf = X509CertificateLoader.LoadCertificate(certLeaf.GetEncoded());
        string fingerprint = leaf.GetCertHashString(HashAlgorithmName.SHA256);
        if (DateTime.UtcNow < leaf.NotBefore.ToUniversalTime() || DateTime.UtcNow > leaf.NotAfter.ToUniversalTime())
            throw new AuthenticationException("远端证书不在有效期内。");
        if (rsaFingerprint != null && !fingerprint.Equals(rsaFingerprint, StringComparison.Ordinal))
            throw new AuthenticationException("服务器在 TLS 兼容握手时更换了证书，连接已停止。");
        if (!string.IsNullOrEmpty(trust?.LegacyCredSspSha256) && !fingerprint.Equals(trust.LegacyCredSspSha256, StringComparison.OrdinalIgnoreCase))
            throw new AuthenticationException("服务器证书与本次旧版 CredSSP 登录确认的指纹不同，连接已停止。");
        if (!string.IsNullOrEmpty(options.CertificateSha256))
        {
            if (!CryptographicOperations.FixedTimeEquals(leaf.GetCertHash(HashAlgorithmName.SHA256), Convert.FromHexString(options.CertificateSha256)))
                throw new AuthenticationException("远端证书与指定 SHA-256 指纹不符。");
        }
        else
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(4);
            var extras = new List<X509Certificate2>();
            try
            {
                for (int i = 1; i < certs.Length; i++)
                {
                    var cert = X509CertificateLoader.LoadCertificate(certs.GetCertificateAt(i).GetEncoded());
                    extras.Add(cert);
                    chain.ChainPolicy.ExtraStore.Add(cert);
                }
                VerifyNameAndChain(leaf, options.Host, chain, trust);
            }
            finally { foreach (var cert in extras) cert.Dispose(); }
        }
        CheckKeyUsage(leaf, m_context.SecurityParameters.CipherSuite, fingerprint);
        PublicKey = leaf.GetPublicKey();
        peerLeaf = certLeaf;
        Fingerprint = fingerprint;
    }

    internal static void CheckKeyUsage(X509Certificate2 leaf, int cipherSuite, string fingerprint)
    {
        if (leaf.Extensions["2.5.29.15"] is not X509KeyUsageExtension usage) return;
        int exchange = TlsUtilities.GetKeyExchangeAlgorithm(cipherSuite);
        if (exchange == KeyExchangeAlgorithm.RSA)
        {
            if ((usage.KeyUsages & X509KeyUsageFlags.KeyEncipherment) == 0)
                throw new AuthenticationException("服务器的 RSA 证书不允许 TLS 密钥加密。请检查服务器证书用途。");
            return;
        }
        // TLS 1.3 has no key-exchange algorithm in its cipher suite (NULL).
        if (exchange is not (KeyExchangeAlgorithm.NULL or KeyExchangeAlgorithm.DHE_RSA or KeyExchangeAlgorithm.DHE_DSS
            or KeyExchangeAlgorithm.ECDHE_RSA or KeyExchangeAlgorithm.ECDHE_ECDSA)) return;
        if ((usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) != 0) return;
        if (leaf.PublicKey.Oid.Value == "1.2.840.113549.1.1.1" && (usage.KeyUsages & X509KeyUsageFlags.KeyEncipherment) != 0)
            throw new RsaKeyExchangeRequired(fingerprint);
        throw new AuthenticationException("当前 TLS 套件要求数字签名，但服务器证书没有该用途。请为远端服务绑定允许数字签名的服务器证书。");
    }

    internal static void VerifyNameAndChain(X509Certificate2 leaf, string host, X509Chain chain, CertificateTrust? trust = null)
    {
        string fingerprint = leaf.GetCertHashString(HashAlgorithmName.SHA256);
        bool approved = !string.IsNullOrEmpty(trust?.ApprovedSha256);
        if (approved && !fingerprint.Equals(trust!.ApprovedSha256, StringComparison.OrdinalIgnoreCase))
            throw new AuthenticationException("服务器证书在确认后再次变化，连接已停止。请重新连接并核对证书。");
        string? remembered = trust?.RememberedSha256;
        bool changed = !string.IsNullOrEmpty(remembered) && !fingerprint.Equals(remembered, StringComparison.OrdinalIgnoreCase);
        bool matches = leaf.MatchesHostname(host);
        bool trusted = chain.Build(leaf);
        if (matches && trusted && !changed) return;

        var message = new StringBuilder();
        if (changed) message.Append("服务器证书与上次记住的证书不同。");
        string name = GetCertificateName(leaf);
        if (!matches)
            message.Append($"连接地址「{host}」与证书名称「{name}」不匹配。");
        if (!trusted)
        {
            var reasons = chain.ChainStatus.Select(status =>
            {
                string detail = status.Status switch
                {
                    X509ChainStatusFlags.UntrustedRoot => "根证书未受信任",
                    X509ChainStatusFlags.PartialChain => "找不到完整的颁发证书链",
                    X509ChainStatusFlags.Revoked => "证书已被吊销",
                    X509ChainStatusFlags.OfflineRevocation => "无法访问吊销服务",
                    X509ChainStatusFlags.RevocationStatusUnknown => "无法确认吊销状态",
                    X509ChainStatusFlags.NotTimeValid => "证书链中存在过期或尚未生效的证书",
                    X509ChainStatusFlags.NotValidForUsage => "证书用途不符",
                    X509ChainStatusFlags.ExplicitDistrust => "证书已被明确列为不受信任",
                    _ => status.StatusInformation.Trim()
                };
                return $"{detail}（{status.Status}）";
            });
            message.Append($"「{host}」的证书链验证失败，{string.Join("、", reasons.DefaultIfEmpty("系统未返回详细原因"))}。");
            const X509ChainStatusFlags overridable = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain |
                X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;
            if (chain.ChainStatus.Length == 0 || chain.ChainStatus.Any(s => (s.Status & ~overridable) != 0))
                throw new AuthenticationException($"{message}服务器证书 SHA-256 {fingerprint}。");
        }
        if (approved || (!changed && !string.IsNullOrEmpty(remembered))) return;
        throw new CertificateTrustException(new(name, fingerprint, message.ToString(), changed ? remembered : null));
    }

    private static string GetCertificateName(X509Certificate2 leaf)
    {
        if (leaf.Extensions["2.5.29.17"] is { } extension)
        {
            var san = new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical);
            var names = san.EnumerateDnsNames().Concat(san.EnumerateIPAddresses().Select(ip => ip.ToString())).Take(6).ToArray();
            if (names.Length > 0) return string.Join("、", names);
        }
        string name = leaf.GetNameInfo(X509NameType.DnsName, false);
        return name.Length == 0 ? "未提供" : name;
    }
}
