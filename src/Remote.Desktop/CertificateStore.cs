using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Remote.Core;

namespace Remote.Desktop;

internal sealed class CertificateStore(string? directory)
{
    internal static CertificateStore ForCurrentUser()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return new(Path.IsPathFullyQualified(root) ? Path.Combine(root, "RemoteDesk", "TrustedCertificates") : null);
    }

    private string PathFor(ConnectionOptions endpoint)
    {
        if (directory == null) throw new IOException("当前用户没有可用的应用数据目录。");
        string host = endpoint.Host.TrimEnd('.');
        host = IPAddress.TryParse(host, out var ip) ? ip.ToString() : new IdnMapping().GetAscii(host).ToLowerInvariant();
        string key = FormattableString.Invariant($"{endpoint.Protocol}\n{host}\n{endpoint.Port}");
        return Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".sha256");
    }

    internal string? Read(ConnectionOptions endpoint)
    {
        if (directory == null) return null;
        try
        {
            string fingerprint = File.ReadAllText(PathFor(endpoint));
            if (fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit))
                throw new InvalidDataException("本机保存的服务器指纹格式无效。");
            return fingerprint;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal void Remember(ConnectionOptions endpoint, string verifiedFingerprint)
    {
        string path = PathFor(endpoint);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, verifiedFingerprint);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}
