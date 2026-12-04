using System.Buffers.Binary;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Encodings;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Remote.Core;

// RFB security types 5 and 129 protect the entire session with authenticated AES-EAX records.
internal static class VncRsaAes
{
    internal static Stream Open(Stream transport, ConnectionOptions options, bool aes256,
        Action<string, int> checkIdentity, Action<string> verified)
    {
        Span<byte> length = stackalloc byte[4];
        transport.ReadExactly(length);
        uint bits = BinaryPrimitives.ReadUInt32BigEndian(length);
        if (bits is < 1024 or > 8192) throw new AuthenticationException("VNC RSA 公钥长度不在 1024–8192 位范围内。");
        int width = (int)((bits + 7) / 8);
        var serverKey = new byte[4 + 2 * width];
        length.CopyTo(serverKey);
        transport.ReadExactly(serverKey.AsSpan(4));
        var modulus = new BigInteger(1, serverKey, 4, width);
        var exponent = new BigInteger(1, serverKey, 4 + width, width);
        if (modulus.BitLength != bits || exponent.CompareTo(BigInteger.One) <= 0 || exponent.CompareTo(modulus) >= 0)
            throw new AuthenticationException("VNC 服务器 RSA 公钥无效。");
        var server = new RsaKeyParameters(false, modulus, exponent);
        string fingerprint = Convert.ToHexString(SHA256.HashData(serverKey));
        checkIdentity(fingerprint, (int)bits);

        var random = new SecureRandom();
        var generator = new RsaKeyPairGenerator();
        generator.Init(new KeyGenerationParameters(random, 2048));
        var pair = generator.GenerateKeyPair();
        var client = (RsaKeyParameters)pair.Public;
        int clientWidth = (client.Modulus.BitLength + 7) / 8;
        var clientKey = new byte[4 + 2 * clientWidth];
        BinaryPrimitives.WriteInt32BigEndian(clientKey, client.Modulus.BitLength);
        client.Modulus.ToByteArrayUnsigned().CopyTo(clientKey, 4);
        byte[] e = client.Exponent.ToByteArrayUnsigned();
        e.CopyTo(clientKey, clientKey.Length - e.Length);
        transport.Write(clientKey);

        int keySize = aes256 ? 32 : 16;
        byte[] local = RandomNumberGenerator.GetBytes(keySize);
        byte[] remote = [], readKey = [], writeKey = [];
        VncEaxStream channel;
        try
        {
            var encrypt = new Pkcs1Encoding(new RsaEngine());
            encrypt.Init(true, new ParametersWithRandom(server, random));
            var encrypted = encrypt.ProcessBlock(local, 0, local.Length);
            BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)encrypted.Length));
            transport.Write(length[..2]); transport.Write(encrypted);
            transport.ReadExactly(length[..2]);
            if (BinaryPrimitives.ReadUInt16BigEndian(length) != clientWidth) throw new AuthenticationException("VNC RSA 密钥交换长度无效。");
            var ciphertext = new byte[clientWidth]; transport.ReadExactly(ciphertext);
            // A random implicit rejection secret avoids exposing PKCS#1 padding failures to the peer.
            var decrypt = new Pkcs1Encoding(new RsaBlindedEngine(), keySize);
            decrypt.Init(false, new ParametersWithRandom(pair.Private, random));
            remote = decrypt.ProcessBlock(ciphertext, 0, ciphertext.Length);
            readKey = Digest(aes256, local, remote);
            writeKey = Digest(aes256, remote, local);
            channel = new VncEaxStream(transport, readKey.AsSpan(0, keySize), writeKey.AsSpan(0, keySize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(local); CryptographicOperations.ZeroMemory(remote);
            CryptographicOperations.ZeroMemory(readKey); CryptographicOperations.ZeroMemory(writeKey);
        }
        try
        {
            channel.Write(Digest(aes256, clientKey, serverKey));
            var expected = Digest(aes256, serverKey, clientKey);
            var response = new byte[expected.Length]; channel.ReadExactly(response);
            if (!CryptographicOperations.FixedTimeEquals(response, expected)) throw new AuthenticationException("VNC 服务器公钥绑定验证失败。");
            verified(fingerprint);
            int subtype = channel.ReadByte();
            if (subtype is not (1 or 2)) throw new AuthenticationException($"VNC RSA-AES 认证子类型无效（{subtype}）。");
            if (subtype == 1 && options.User.Length == 0) throw new AuthenticationException("此 VNC 服务器要求账户和密码。");
            if (options.Password.Length == 0) throw new AuthenticationException("此 VNC 服务器要求密码。");
            string user = subtype == 1 ? options.User : "";
            int u = Encoding.UTF8.GetByteCount(user), p = Encoding.UTF8.GetByteCount(options.Password);
            if (u > 255 || p > 255) throw new AuthenticationException("VNC RSA-AES 的账户和密码各限 255 个 UTF-8 字节。");
            var credentials = new byte[u + p + 2];
            try
            {
                credentials[0] = (byte)u; Encoding.UTF8.GetBytes(user, credentials.AsSpan(1, u));
                credentials[1 + u] = (byte)p; Encoding.UTF8.GetBytes(options.Password, credentials.AsSpan(2 + u));
                channel.Write(credentials);
            }
            finally { CryptographicOperations.ZeroMemory(credentials); }
            return channel;
        }
        catch { channel.Dispose(); throw; }
    }

    private static byte[] Digest(bool aes256, byte[] first, byte[] second)
    {
        using var hash = IncrementalHash.CreateHash(aes256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        hash.AppendData(first); hash.AppendData(second); return hash.GetHashAndReset();
    }
}

internal sealed class VncEaxStream : Stream
{
    private readonly Stream transport;
    private readonly Records reader, writer;
    private int offset, count;
    private bool disposed;

    internal VncEaxStream(Stream transport, ReadOnlySpan<byte> readKey, ReadOnlySpan<byte> writeKey)
    {
        this.transport = transport;
        reader = new(readKey);
        writer = new(writeKey);
    }

    private sealed class Records(ReadOnlySpan<byte> key)
    {
        internal readonly byte[] Buffer = new byte[ushort.MaxValue + 18];
        private readonly EaxBlockCipher cipher = new(AesUtilities.CreateEngine());
        private readonly KeyParameter secret = new(key);
        private readonly byte[] nonce = new byte[16];

        internal int Transform(bool encrypt, ReadOnlySpan<byte> input, Span<byte> output)
        {
            cipher.Init(encrypt, new AeadParameters(secret, 128, nonce));
            cipher.ProcessAadBytes(Buffer.AsSpan(0, 2));
            int n = cipher.ProcessBytes(input, output);
            try { n += cipher.DoFinal(output[n..]); }
            catch (InvalidCipherTextException) { throw new AuthenticationException("VNC AES-EAX 消息完整性验证失败。"); }
            for (int i = 0; i < nonce.Length; i++) if (++nonce[i] != 0) return n;
            throw new AuthenticationException("VNC AES-EAX 消息计数已耗尽。");
        }
    }

    private readonly byte[] clear = new byte[ushort.MaxValue];
    public override int Read(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (destination.IsEmpty) return 0;
        while (count == 0)
        {
            var buffer = reader.Buffer;
            if (transport.Read(buffer.AsSpan(0, 1)) == 0) return 0;
            transport.ReadExactly(buffer.AsSpan(1, 1));
            int n = BinaryPrimitives.ReadUInt16BigEndian(buffer);
            transport.ReadExactly(buffer.AsSpan(2, n + 16));
            count = reader.Transform(false, buffer.AsSpan(2, n + 16), clear);
            offset = 0;
        }
        int copied = Math.Min(count, destination.Length);
        clear.AsSpan(offset, copied).CopyTo(destination);
        offset += copied; count -= copied;
        return copied;
    }
    public override void Write(ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        while (!source.IsEmpty)
        {
            int n = Math.Min(source.Length, ushort.MaxValue);
            var buffer = writer.Buffer;
            BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)n);
            int written = writer.Transform(true, source[..n], buffer.AsSpan(2));
            transport.Write(buffer.AsSpan(0, written + 2)); source = source[n..];
        }
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override bool CanRead => !disposed;
    public override bool CanWrite => !disposed;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => transport.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (!disposed && disposing)
        {
            disposed = true;
            CryptographicOperations.ZeroMemory(clear);
            transport.Dispose();
        }
        base.Dispose(disposing);
    }
}
