using System.Buffers;
using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Cryptography;
using System.Text;
using TlsFatalAlertReceived = Org.BouncyCastle.Tls.TlsFatalAlertReceived;
using AlertDescription = Org.BouncyCastle.Tls.AlertDescription;

namespace Remote.Core;

internal static class CredSsp
{
    private const string RejectedCredentials = "登录失败，可能是用户名或密码错误。请核对账户所属的计算机或域";
    private static Asn1Tag Tag(int n) => new(TagClass.ContextSpecific, n, true);
    private const int ClientVersion = 6;
    internal static void Login(Stream stream, ConnectionOptions options, TlsConnection tls, Action<string> stage)
    {
        if (options.User.Length == 0) throw new AuthenticationException("此 RDP 服务器要求 NLA，请填写账户。");
        using var binding = new EndpointBinding(tls.EndPointBinding);
        var cred = options.Credential();
        using var auth = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "TERMSRV/" + options.Host,
            Credential = cred,
            RequiredProtectionLevel = ProtectionLevel.EncryptAndSign,
            Binding = binding.IsInvalid ? null : binding
        });
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        byte[]? outgoing = auth.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out var status);
        int? version = null;
        for (int round = 0; round < 12; round++)
        {
            if (status is not (NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded))
                throw NegotiationFailure(status);
            bool complete = status == NegotiateAuthenticationStatusCode.Completed;
            // The version field advertises our capability. The negotiated version selects the binding format.
            bool sendProof = complete && version.HasValue;
            byte[]? proof = sendProof ? Seal(auth, BindingValue(version!.Value, false, nonce, tls.PublicKey)) : null;
            stage(sendProof ? $"NLA 账户与公钥验证（CredSSP {version}）" : "NLA 身份验证协商");
            stream.Write(Request(ClientVersion, outgoing, proof, sendProof && version >= 5 ? nonce : null));
            var reply = sendProof ? ReadProofReply(stream, options, version!.Value, tls.VersionName) : ReadReply(stream);
            version = SelectVersion(reply.Version, version);
            if (version < 5) tls.RequireLegacyConsent(version.Value);
            if (!sendProof)
            {
                if (complete)
                {
                    // The initial token completed the mechanism before the peer had advertised a binding format.
                    if (reply.Token is { Length: > 0 }) throw new AuthenticationException("NLA 在本机完成协商后收到意外的身份验证令牌。");
                    outgoing = null;
                }
                else
                {
                    var incoming = reply.Token ?? throw new AuthenticationException("缺少 NLA 协商令牌。");
                    outgoing = auth.GetOutgoingBlob(incoming, out status);
                }
                continue;
            }
            var clear = new ArrayBufferWriter<byte>();
            if (reply.Proof == null || auth.Unwrap(reply.Proof, clear, out bool encrypted) != NegotiateAuthenticationStatusCode.Completed ||
                !encrypted || !CryptographicOperations.FixedTimeEquals(clear.WrittenSpan, BindingValue(version.Value, true, nonce, tls.PublicKey)))
                throw new AuthenticationException("CredSSP 服务器公钥绑定验证失败。");
            var fields = new AsnWriter(AsnEncodingRules.DER);
            using (fields.PushSequence())
            {
                Octets(fields, 0, Encoding.Unicode.GetBytes(cred.Domain));
                Octets(fields, 1, Encoding.Unicode.GetBytes(cred.UserName));
                var password = Encoding.Unicode.GetBytes(cred.Password);
                try { Octets(fields, 2, password); } finally { CryptographicOperations.ZeroMemory(password); }
            }
            var credentials = new AsnWriter(AsnEncodingRules.DER);
            var encodedFields = fields.Encode();
            byte[] encoded;
            try
            {
                using (credentials.PushSequence()) { Integer(credentials, 0, 1); Octets(credentials, 1, encodedFields); }
                encoded = credentials.Encode();
            }
            finally { CryptographicOperations.ZeroMemory(encodedFields); fields.Reset(); credentials.Reset(); }
            stage($"NLA 凭据委派（CredSSP {version}）");
            try { stream.Write(Request(ClientVersion, authInfo: Seal(auth, encoded))); }
            finally { CryptographicOperations.ZeroMemory(encoded); }
            return;
        }
        throw new AuthenticationException("NLA 协商轮数超限。");
    }
    internal static int SelectVersion(int advertised, int? selected)
    {
        if (advertised < 2) throw new AuthenticationException($"服务器报告了无效的 CredSSP 版本 {advertised}。");
        int version = Math.Min(ClientVersion, advertised);
        if (selected.HasValue && selected != version)
            throw new AuthenticationException($"服务器在登录期间改变了 CredSSP 协商版本（{selected} → {version}），连接已停止。");
        return version;
    }
    internal static byte[] BindingValue(int version, bool fromServer, byte[] nonce, byte[] key)
    {
        if (key.Length == 0) throw new AuthenticationException("缺少 TLS 服务器公钥。");
        if (version >= 5) return Hash(fromServer ? "Server-To-Client" : "Client-To-Server", nonce, key);
        if (!fromServer) return key;
        var expected = (byte[])key.Clone();
        expected[0] = unchecked((byte)(expected[0] + 1));
        return expected;
    }
    internal static AuthenticationException NegotiationFailure(NegotiateAuthenticationStatusCode status)
    {
        string reason = status switch
        {
            NegotiateAuthenticationStatusCode.InvalidCredentials => RejectedCredentials,
            NegotiateAuthenticationStatusCode.UnknownCredentials => "身份验证组件找不到可用的账户凭据，请检查用户名、密码和账户所属的计算机或域",
            NegotiateAuthenticationStatusCode.CredentialsExpired => "登录凭据已过期",
            NegotiateAuthenticationStatusCode.BadBinding => "NLA 身份验证的 TLS 通道绑定不匹配",
            NegotiateAuthenticationStatusCode.TargetUnknown => "身份验证组件无法识别目标服务器，请核对服务器名称",
            NegotiateAuthenticationStatusCode.Unsupported => "本机身份验证组件不支持服务器要求的 NLA 协商方式",
            _ => "NLA 身份验证协商失败"
        };
        return new AuthenticationException($"{reason}（{status}）。");
    }
    private static AuthenticationException ServerLogonFailure(uint status)
    {
        string reason = status switch
        {
            0xC000006D or 0x8009030C => RejectedCredentials,
            0xC000006A => "密码错误，请重新输入密码",
            0xC0000064 => "用户名不存在，请核对账户名和所属的计算机或域",
            0xC0000234 => "账户已锁定，请联系管理员或等待解锁",
            0xC0000072 => "账户已被禁用",
            0xC0000071 => "账户密码已过期，请先更改密码",
            0xC0000224 => "此账户必须先更改密码才能登录",
            0xC0000193 => "账户已过期",
            0xC000015B => "账户没有所请求的登录权限，请核对远程桌面登录策略",
            0xC000006E => "服务器的账户限制阻止了登录",
            0xC000006F => "当前时间不在账户允许的登录时段内",
            0xC0000070 => "账户不允许从这台工作站登录",
            0xC000005E => "服务器找不到可用的域登录服务器",
            _ => "服务器拒绝登录"
        };
        return new AuthenticationException($"{reason}（0x{status:X8}）。");
    }
    private static byte[] Seal(NegotiateAuthentication auth, byte[] bytes)
    {
        var output = new ArrayBufferWriter<byte>();
        if (auth.Wrap(bytes, output, true, out bool encrypted) != NegotiateAuthenticationStatusCode.Completed || !encrypted)
            throw new AuthenticationException("无法加密 NLA 消息。");
        return output.WrittenSpan.ToArray();
    }
    internal static byte[] Hash(string direction, byte[] nonce, byte[] key)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(Encoding.ASCII.GetBytes("CredSSP " + direction + " Binding Hash\0"));
        h.AppendData(nonce);
        h.AppendData(key);
        return h.GetHashAndReset();
    }
    private static void Integer(AsnWriter w, int n, int value)
    { using (w.PushSequence(Tag(n))) w.WriteInteger(value); }
    private static void Octets(AsnWriter w, int n, byte[] bytes)
    { using (w.PushSequence(Tag(n))) w.WriteOctetString(bytes); }
    internal static byte[] Request(int version, byte[]? token = null, byte[]? proof = null,
        byte[]? nonce = null, byte[]? authInfo = null)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            Integer(w, 0, version);
            if (token is { Length: > 0 })
                using (w.PushSequence(Tag(1))) using (w.PushSequence()) using (w.PushSequence()) Octets(w, 0, token);
            if (authInfo != null) Octets(w, 2, authInfo);
            if (proof != null) Octets(w, 3, proof);
            if (nonce != null) Octets(w, 5, nonce);
        }
        return w.Encode();
    }
    internal static (int Version, byte[]? Token, byte[]? Proof) ReadReply(Stream s)
    {
        Span<byte> header = stackalloc byte[5];
        s.ReadExactly(header[..2]);
        if (header[0] != 0x30) throw new InvalidDataException("无效的 CredSSP 消息头。");
        int size = header[1], used = 2;
        if (size >= 128)
        {
            int n = size & 127;
            if (n is < 1 or > 3) throw new InvalidDataException("CredSSP 消息过大。");
            s.ReadExactly(header.Slice(2, n));
            size = 0;
            for (int i = 0; i < n; i++) size = (size << 8) | header[2 + i];
            used += n;
        }
        if (size > 1024 * 1024) throw new InvalidDataException("CredSSP 消息过大。");
        var bytes = new byte[used + size];
        header[..used].CopyTo(bytes);
        s.ReadExactly(bytes.AsSpan(used));
        var fields = new AsnReader(bytes, AsnEncodingRules.DER).ReadSequence();
        var versionField = fields.ReadSequence(Tag(0));
        if (!versionField.TryReadUInt32(out uint capability)) throw new InvalidDataException("CredSSP 的版本字段不是有效的无符号整数。");
        versionField.ThrowIfNotEmpty();
        int version = (int)Math.Min(capability, int.MaxValue);
        ReadOnlyMemory<byte> tokens = default, proofData = default;
        while (fields.HasData)
        {
            switch (fields.PeekTag().TagValue)
            {
                // An errorCode applies to the entire reply, including any accompanying negotiation token.
                case 1: tokens = fields.ReadEncodedValue(); break;
                case 3: proofData = fields.ReadEncodedValue(); break;
                case 4:
                    var error = fields.ReadSequence(Tag(4));
                    if (!error.TryReadUInt32(out uint status))
                    {
                        if (!error.TryReadInt32(out int signed)) throw new InvalidDataException("服务器返回的登录状态码超出了 32 位范围。");
                        status = unchecked((uint)signed);
                    }
                    error.ThrowIfNotEmpty();
                    if (status != 0) throw ServerLogonFailure(status);
                    break;
                default: fields.ReadEncodedValue(); break;
            }
        }
        byte[]? token = tokens.IsEmpty ? null : new AsnReader(tokens, AsnEncodingRules.DER)
            .ReadSequence(Tag(1)).ReadSequence().ReadSequence().ReadSequence(Tag(0)).ReadOctetString();
        byte[]? proof = proofData.IsEmpty ? null : new AsnReader(proofData, AsnEncodingRules.DER)
            .ReadSequence(Tag(3)).ReadOctetString();
        return (version, token, proof);
    }

    internal static (int Version, byte[]? Token, byte[]? Proof) ReadProofReply(Stream s, ConnectionOptions options, int version, string tlsVersion)
    {
        try { return ReadReply(s); }
        catch (TlsFatalAlertReceived alert) when (alert.AlertDescription == AlertDescription.internal_error)
        {
            var endpoint = new RemoteEndpoint(options.Host, options.Port);
            throw new AuthenticationException($"{endpoint} 已完成 {tlsVersion} 握手并发送 CredSSP {version} 账户与公钥证明。远端返回 TLS 告警 internal_error(80)，未返回 Windows 登录状态码。" +
                $"请在目标机按 {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC 核对安全事件 4625 的 Status、SubStatus 及 Schannel 日志。");
        }
    }

    private sealed class EndpointBinding : ChannelBinding
    {
        public override int Size { get; }
        public EndpointBinding(byte[] digest)
        {
            if (digest.Length == 0) return;
            byte[] prefix = "tls-server-end-point:"u8.ToArray();
            var bytes = new byte[32 + prefix.Length + digest.Length];
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), bytes.Length - 32);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 32);
            prefix.CopyTo(bytes, 32);
            digest.CopyTo(bytes, 32 + prefix.Length);
            Size = bytes.Length;
            SetHandle(Marshal.AllocHGlobal(Size));
            Marshal.Copy(bytes, 0, handle, Size);
        }
        protected override bool ReleaseHandle() { Marshal.FreeHGlobal(handle); return true; }
    }
}
