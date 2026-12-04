using System.Net;

namespace Remote.Core;

public enum DesktopProtocol { Rdp, Vnc }

public sealed class ConnectionOptions
{
    public DesktopProtocol Protocol { get; init; }
    public bool Audio { get; init; } = true;
    public bool RequireVncTls { get; init; }
    public required string Host { get; init; }
    public int Port { get; init; } = 3389;
    public string User { get; init; } = "";
    public string Domain { get; init; } = "";
    public string Password { get; init; } = "";
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 800;
    public string? CertificateSha256 { get; init; }
    public string? SharedDirectory { get; init; }
    public bool ShareWritable { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(35);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown)
            throw new ArgumentException("请输入 DNS 主机名或 IP 地址。");
        if (Port is < 1 or > 65535 || Width is < 200 or > 4096 || Height is < 200 or > 2160)
            throw new ArgumentOutOfRangeException(nameof(Port), "端口或桌面尺寸超出范围。");
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
        if (User.Length > 512 || Domain.Length > 256 || Password.Length > 1024 ||
            User.Contains('\0') || Domain.Contains('\0') || Password.Contains('\0'))
            throw new ArgumentException("凭据超出协议长度或包含空字符。");
        CertificateTrust.ValidatePin(CertificateSha256);
    }

    internal NetworkCredential Credential()
    {
        int split = User.IndexOf('\\');
        if (split < 0) return new NetworkCredential(User, Password, Domain);
        string qualifier = User[..split], name = User[(split + 1)..];
        if (name.Length == 0 || name.Contains('\\'))
            throw new ArgumentException(@"账户格式无效，请使用计算机名\用户名或域\用户名。");
        if (Domain.Length > 0 && qualifier.Length > 0 && !string.Equals(Domain, qualifier, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("账户前缀与单独指定的域不一致，请核对账户所属的计算机或域。");
        return new NetworkCredential(name, Password, Domain.Length == 0 ? qualifier : Domain);
    }
}
