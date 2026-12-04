using System.Security.Authentication;

namespace Remote.Core;

public sealed record CertificateTrust(string? RememberedSha256 = null, string? ApprovedSha256 = null, string? LegacyCredSspSha256 = null)
{
    internal static void ValidatePin(string? pin)
    {
        if (pin is { Length: > 0 } && (pin.Length != 64 || !pin.All(Uri.IsHexDigit)))
            throw new ArgumentException("证书指纹应为 64 位十六进制 SHA-256。");
    }
}

public sealed record CertificateWarning(string Name, string Fingerprint, string Reason, string? PreviousFingerprint, bool IsPublicKey = false);

public sealed class LegacyCredSspException : AuthenticationException
{
    public int Version { get; }
    public string Fingerprint { get; }
    internal LegacyCredSspException(int version, string fingerprint)
        : base($"服务器使用 CredSSP {version}，其公钥验证缺少新版的随机数保护。请独立核对证书指纹后决定是否仅对这台服务器使用旧版登录。")
    { Version = version; Fingerprint = fingerprint; }
}

public sealed class CertificateTrustException : AuthenticationException
{
    public CertificateWarning Certificate { get; }
    internal CertificateTrustException(CertificateWarning certificate)
        : base($"{certificate.Reason}服务器{(certificate.IsPublicKey ? "公钥" : "证书")} SHA-256 {certificate.Fingerprint}。") => Certificate = certificate;
}
