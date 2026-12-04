using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace Remote.Core;

// MS-RDPELE licensing runs inside the authenticated TLS transport.
internal sealed class RdpLicensing(ConnectionOptions options, Action<byte[]> send) : IDisposable
{
    private const uint Platform = 0x04010000;
    private byte[] macKey = [], cipherKey = [], hardware = [];
    private string? cacheFile;
    private byte[]? lastReply;
    internal void Process(ReadOnlySpan<byte> packet)
    {
        var header = new Reader(packet); int type = header.U8(); header.U8();
        var r = new Reader(header.Take(header.U16() - 4));
        switch (type)
        {
            case 1: Request(ref r); break;
            case 2:
                r.U32(); var challenge = DecryptVerified(ref r);
                var response = new Packet(); response.U16(0x100); response.U16(0xff00); response.U16(3);
                response.U16(challenge.Length); response.Bytes(challenge);
                var answer = new Packet(); Blob(answer, 9, Crypt(response.Array())); Blob(answer, 9, Crypt(hardware));
                answer.Bytes(Mac([.. response.Array(), .. hardware])); Reply(0x15, answer); break;
            case 3:
            case 4:
                var issued = new Reader(DecryptVerified(ref r)); issued.U32();
                for (int i = 0; i < 3; i++) issued.Take(checked((int)issued.U32()));
                var license = issued.Take(checked((int)issued.U32()));
                if (license.Length == 0 || cacheFile == null) throw new InvalidDataException("服务器签发了空许可证。");
                SaveLicense(cacheFile, license); break;
            case 0xff:
                uint code = r.U32(), transition = r.U32();
                if (code == 7) break;
                if (transition == 4 && lastReply != null) { send(lastReply); break; }
                if (transition == 3) { lastReply = null; break; }
                throw new IOException($"RDS 许可证服务器拒绝请求（0x{code:X8}）。");
            default: throw new InvalidDataException("未知的 RDS 许可证消息。");
        }
    }
    private void Request(ref Reader r)
    {
        byte[] serverRandom = r.Take(32).ToArray(), clientRandom = RandomNumberGenerator.GetBytes(32);
        r.U32(); var company = r.Take(checked((int)r.U32())).ToArray(); var product = r.Take(checked((int)r.U32())).ToArray();
        ReadBlob(ref r); var cert = ReadBlob(ref r);
        var (modulus, exponent) = PublicKey(cert);
        byte[] secret = RandomNumberGenerator.GetBytes(48);
        byte[] encrypted;
        try
        {
            var master = Derive(secret, clientRandom, serverRandom);
            var session = Derive(master, serverRandom, clientRandom);
            macKey = session[..16]; cipherKey = MD5.HashData([.. session.AsSpan(16, 16), .. clientRandom, .. serverRandom]);
            CryptographicOperations.ZeroMemory(master); CryptographicOperations.ZeroMemory(session);
            var rsa = BigInteger.ModPow(new BigInteger(secret, true), exponent, modulus).ToByteArray(true);
            encrypted = new byte[modulus.GetByteCount(true) + 8]; rsa.CopyTo(encrypted, 0);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
        string machine = Environment.MachineName;
        hardware = new byte[20]; BinaryPrimitives.WriteUInt32LittleEndian(hardware, Platform);
        MD5.HashData(Encoding.Unicode.GetBytes(machine)).CopyTo(hardware, 4);
        var identity = SHA256.HashData([.. Encoding.UTF8.GetBytes(options.Host.ToUpperInvariant() + "\0" + options.Port + "\0" + options.User), .. company, .. product, .. cert]);
        cacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteDesk", "Licenses", Convert.ToHexString(identity) + ".cal");
        var p = new Packet(); p.U32(1); p.U32(Platform); p.Bytes(clientRandom); Blob(p, 2, encrypted);
        if (new FileInfo(cacheFile) is { Exists: true, Length: > 0 and < 24000 })
        {
            Blob(p, 1, File.ReadAllBytes(cacheFile)); Blob(p, 9, Crypt(hardware)); p.Bytes(Mac(hardware)); Reply(0x12, p);
        }
        else
        {
            Blob(p, 15, Encoding.UTF8.GetBytes(options.Credential().UserName + "\0"));
            Blob(p, 16, Encoding.UTF8.GetBytes(machine + "\0")); Reply(0x13, p);
        }
    }
    private static void SaveLicense(string path, ReadOnlySpan<byte> data)
    {
        var parent = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
        else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string tmp = path + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(tmp, data); File.Move(tmp, path, true); }
        finally { File.Delete(tmp); }
    }
    private static (BigInteger Modulus, BigInteger Exponent) PublicKey(ReadOnlySpan<byte> cert)
    {
        var r = new Reader(cert);
        switch (r.U32() & 0x7fffffff)
        {
            case 1:
                r.Take(8); var key = new Reader(ReadBlob(ref r));
                if (key.U32() != 0x31415352) throw new InvalidDataException("RDS 许可证 RSA 公钥无效。");
                int bytes = checked((int)key.U32()) - 8; key.Take(8); uint exponent = key.U32();
                if (bytes is < 64 or > 1024 || exponent < 3) throw new InvalidDataException("RDS RSA 公钥长度无效。");
                return (new BigInteger(key.Take(bytes), true), exponent);
            case 2:
                int n = checked((int)r.U32());
                if (n is < 1 or > 32) throw new InvalidDataException("RDS 许可证证书链无效。");
                byte[] leaf = [];
                for (int i = 0; i < n; i++) leaf = r.Take(checked((int)r.U32())).ToArray();
                using (var x509 = X509CertificateLoader.LoadCertificate(leaf))
                using (var rsa = x509.GetRSAPublicKey() ?? throw new InvalidDataException("许可证需要 RSA 公钥。"))
                {
                    var pk = rsa.ExportParameters(false);
                    return (new BigInteger(pk.Modulus!, true, true), new BigInteger(pk.Exponent!, true, true));
                }
            default: throw new InvalidDataException("未知的 RDS 许可证证书格式。");
        }
    }
    private static byte[] Derive(byte[] secret, byte[] a, byte[] b)
    {
        var result = new byte[48];
        for (int i = 0; i < 3; i++)
        {
            byte[] label = Encoding.ASCII.GetBytes(new string((char)('A' + i), i + 1));
            byte[] sha = SHA1.HashData([.. label, .. secret, .. a, .. b]);
            MD5.HashData([.. secret, .. sha]).CopyTo(result, i * 16);
        }
        return result;
    }
    private byte[] Mac(byte[] data)
    {
        byte[] size = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
        var p1 = new byte[40]; Array.Fill(p1, (byte)0x36); var p2 = new byte[48]; Array.Fill(p2, (byte)0x5c);
        return MD5.HashData([.. macKey, .. p2, .. SHA1.HashData([.. macKey, .. p1, .. size, .. data])]);
    }
    private byte[] Crypt(ReadOnlySpan<byte> input)
    {
        if (cipherKey.Length == 0) throw new InvalidDataException("许可证消息顺序无效。");
        var rc4 = new RC4Engine(); rc4.Init(true, new KeyParameter(cipherKey));
        byte[] result = new byte[input.Length]; rc4.ProcessBytes(input, result); return result;
    }
    private byte[] DecryptVerified(ref Reader r)
    {
        byte[] plain = Crypt(ReadBlob(ref r));
        if (!CryptographicOperations.FixedTimeEquals(Mac(plain), r.Take(16))) throw new InvalidDataException("RDS 许可证 MAC 验证失败。");
        return plain;
    }
    private static ReadOnlySpan<byte> ReadBlob(ref Reader r) { r.U16(); return r.Take(r.U16()); }
    private static void Blob(Packet w, int type, byte[] data) { w.U16(type); w.U16(data.Length); w.Bytes(data); }
    private void Reply(int type, Packet body)
    {
        var w = new Packet(); w.U32(0x80); w.U8(type); w.U8(0x83); w.U16(4 + body.Length); w.Bytes(body.Array());
        lastReply = w.Array(); send(lastReply);
    }
    public void Dispose() { CryptographicOperations.ZeroMemory(macKey); CryptographicOperations.ZeroMemory(cipherKey); }
}
