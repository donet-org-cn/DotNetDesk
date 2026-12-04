using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace Remote.Core;

internal sealed class VncSession : RemoteSession
{
    private const int ExtendedClipboard = unchecked((int)0xc0a1e5ce);
    private readonly object writes = new();
    private Stream input = Stream.Null;
    private VncRectangles? decoder;
    private int minor, buttons;
    private bool tight, extended, audioStarted;
    private bool appleDesktop;
    private uint clipboardCapabilities, unsolicitedTextLimit;
    private TaskCompletionSource? pasteRead;
    private string localText = "";
    private readonly TightFileTransfer transfers;
    internal VncSession(ConnectionOptions options) : base(options) { transfers = new(bytes => Write(bytes)); }
    public override bool CanUploadToDirectory => transfers.Enabled;
    public override Task UploadToDirectory(LocalClipboardFile file,string directory,CancellationToken ct) => transfers.Upload(file,directory,ct);
    private void Write(ReadOnlySpan<byte> bytes) { lock (writes) Wire.Write(bytes); }
    internal static int Version(ReadOnlySpan<byte> banner)
    {
        if (banner.Length != 12 || !banner[..4].SequenceEqual("RFB "u8) || banner[7] != '.' || banner[11] != '\n' ||
            !int.TryParse(banner.Slice(4, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(banner.Slice(8, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int minor) ||
            major < 3 || (major == 3 && minor < 3)) throw new InvalidDataException("服务器返回了无效的 RFB 协议版本。");
        return major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
    }
    private byte[] Bytes(int n) { var data = GC.AllocateUninitializedArray<byte>(n); input.ReadExactly(data); return data; }
    private int U8() => input.ReadByte() is int n and >= 0 ? n : throw new EndOfStreamException();
    private int U16() { Span<byte> b = stackalloc byte[2]; input.ReadExactly(b); return BinaryPrimitives.ReadUInt16BigEndian(b); }
    private uint U32() { Span<byte> b = stackalloc byte[4]; input.ReadExactly(b); return BinaryPrimitives.ReadUInt32BigEndian(b); }
    private static int Limit(uint size, int max) => size <= max ? (int)size : throw new InvalidDataException("RFB 消息超过大小限制。");
    private string Reason()
    {
        string reason = Encoding.UTF8.GetString(Bytes(Limit(U32(), 64 * 1024)));
        return reason.Trim().Equals("Too many security failures", StringComparison.OrdinalIgnoreCase)
            ? "VNC 服务器因认证失败次数过多而暂时拒绝连接（Too many security failures）。" : reason;
    }
    protected override void Handshake()
    {
        ConnectionStage = "VNC 版本协商";
        input = Wire;
        var banner = Bytes(12);
        appleDesktop = banner.AsSpan().SequenceEqual("RFB 003.889\n"u8);
        minor = Version(banner); Write(Encoding.ASCII.GetBytes($"RFB 003.00{minor}\n"));
        ConnectionStage = "VNC 安全协商与身份验证";
        bool requireTls = RequiresVerifiedCertificate;
        int security;
        if (minor == 3) security = (int)U32();
        else
        {
            int count = U8();
            if (count == 0) throw new AuthenticationException(Reason());
            var types = Bytes(count);
            int[] preferred = RequiresVeNCrypt ? [19] : requireTls ? [19, 129, 5] :
                Options.User.Length > 0 ? [19, 129, 5, 30, 16, 2, 1] : [19, 129, 5, 16, 2, 1];
            security = preferred.FirstOrDefault(t => types.Contains((byte)t));
            if (security == 0) throw new AuthenticationException("服务器未提供可用的 VNC 安全类型（" + string.Join(", ", types) + "）。");
            Write([(byte)security]);
        }
        if (security == 0) throw new AuthenticationException(Reason());
        if (requireTls && security != 19 && (RequiresVeNCrypt || security is not (129 or 5)))
            throw new AuthenticationException("此连接要求验证 VNC 服务器身份并加密会话。");
        if (security == 16) { tight = true; security = TightSecurity(); }
        switch (security)
        {
            case 1: break;
            case 2: Challenge(); break;
            case 5: case 129:
                Wire = input = VncRsaAes.Open(Wire, Options, security == 129, CheckVncPublicKey, VncPublicKeyVerified);
                break;
            case 19: VeNCrypt(); break;
            case 30: appleDesktop = true; AppleDesktop(); break;
            default: throw new AuthenticationException($"未支持的 VNC 安全类型 {security}。");
        }
        if (security != 1 || minor >= 8)
            if (U32() != 0) throw new AuthenticationException(minor >= 8 ? Reason() : "VNC 密码验证失败。");
        ConnectionStage = "VNC 桌面初始化";
        Write([1]); // A shared session preserves other connected viewers.
        input = new BufferedStream(Wire, 64 * 1024);
        int w = U16(), h = U16(); Screen.Resize(w, h);
        Bytes(16); Bytes(Limit(U32(), 1024 * 1024));
        if (tight)
        {
            int server = U16(), client = U16(), encodingCount = U16(); U16();
            HashSet<(uint,string)> ReadCaps(int count)
            {
                if (count > 1024) throw new InvalidDataException("VNC 能力列表过长。");
                HashSet<(uint,string)> caps = [];
                for (int i = 0; i < count; i++) caps.Add((U32(),Encoding.ASCII.GetString(Bytes(12))));
                return caps;
            }
            transfers.Negotiate(ReadCaps(server),ReadCaps(client)); ReadCaps(encodingCount);
        }
        Write([0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 0, 8, 16, 0, 0, 0]);
        var encodings = new List<int> { 1, 7, 16, 5, 6, 2, 4, 0, -25, -254, -223, -224, -239, ExtendedClipboard };
        if (Options.Audio) encodings.Add(-259);
        var enc = new Packet(); enc.U8(2); enc.U8(0); enc.Be16(encodings.Count);
        foreach (int code in encodings) Be32(enc, unchecked((uint)code));
        Write(enc.Array());
        decoder = new(input, Screen);
        if (Options.Audio) SetAudioStatus("VNC 服务端尚未提供 QEMU 声音扩展");
        RequestUpdate(false); ConnectionStage = "远程会话传输"; Activated();
    }
    private int TightSecurity()
    {
        var tunnels = Capabilities();
        if (tunnels.Length > 0)
        {
            if (!tunnels.Contains(0u)) throw new AuthenticationException("VNC 隧道类型不受支持。");
            Write([0, 0, 0, 0]);
        }
        var auth = Capabilities();
        if (auth.Length == 0) return 1;
        int choice = auth.Contains(2u) ? 2 : auth.Contains(1u) ? 1 : 0;
        if (choice == 0) throw new AuthenticationException("没有兼容的 TightVNC 验证机制。");
        Write([0, 0, 0, (byte)choice]); return choice;
    }
    private uint[] Capabilities()
    {
        var values = new uint[Limit(U32(), 256)];
        for (int i = 0; i < values.Length; i++) { values[i] = U32(); Bytes(12); }
        return values;
    }
    private void Challenge()
    {
        var challenge = Bytes(16); var key = new byte[8];
        for (int i = 0; i < Math.Min(8, Options.Password.Length); i++)
        {
            int c = Options.Password[i] & 255;
            for (int bit = 0; bit < 8; bit++) key[i] |= (byte)(((c >> bit) & 1) << (7 - bit));
        }
        try
        {
            var engine = new DesEngine(); engine.Init(true, new KeyParameter(key));
            engine.ProcessBlock(challenge, 0, challenge, 0); engine.ProcessBlock(challenge, 8, challenge, 8); Write(challenge);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(challenge); }
    }
    private void VeNCrypt()
    {
        int major = U8(), version = U8();
        if (major != 0 || version < 2) throw new AuthenticationException("需要 VeNCrypt 0.2 或兼容版本。");
        Write([0, 2]);
        if (U8() != 0) throw new AuthenticationException("VeNCrypt 版本被拒绝。");
        var subtypes = new uint[U8()];
        for (int i = 0; i < subtypes.Length; i++) subtypes[i] = U32();
        uint[] priority = Options.User.Length > 0 ? [262, 261, 260, 258, 257] : [261, 260, 262, 258, 257];
        if (RequiresVerifiedCertificate) priority = priority[..3];
        uint subtype = priority.FirstOrDefault(subtypes.Contains);
        if (subtype == 0) throw new AuthenticationException("VeNCrypt 服务器未提供与连接选项匹配的安全子类型。");
        var p = new Packet(); Be32(p, subtype); Write(p.Array());
        if (U8() != 1) throw new AuthenticationException("VeNCrypt 安全子类型被拒绝。");
        ConnectionStage = "VeNCrypt TLS 握手";
        if (subtype is 257 or 258) Wire = AnonymousVncTls.Open(Wire);
        else OpenCertificateTls(subtype);
        ConnectionStage = "VeNCrypt 身份验证";
        input = Wire;
        if (subtype is 258 or 261) Challenge();
        if (subtype == 262)
        {
            byte[] user = Encoding.UTF8.GetBytes(Options.User), pass = Encoding.UTF8.GetBytes(Options.Password);
            var sizes = new Packet(); Be32(sizes, (uint)user.Length); Be32(sizes, (uint)pass.Length);
            try { Write(sizes.Array()); Write(user); Write(pass); } finally { CryptographicOperations.ZeroMemory(pass); }
        }
    }
    private void AppleDesktop()
    {
        int generator = U16(), length = U16();
        if (length is < 64 or > 512 || generator < 2) throw new AuthenticationException("ARD DH 参数无效。");
        var prime = new BigInteger(Bytes(length), true, true);
        var peer = new BigInteger(Bytes(length), true, true);
        if (prime.IsEven || prime.GetBitLength() < length * 8 - 1 || peer <= 1 || peer >= prime - 1)
            throw new AuthenticationException("ARD DH 公钥无效。");
        byte[] privateBytes = RandomNumberGenerator.GetBytes(32);
        byte[] plain = RandomNumberGenerator.GetBytes(128);
        byte[] shared = new byte[length];
        try
        {
            var secret = new BigInteger(privateBytes, true, true);
            byte[] publicKey = BigInteger.ModPow(generator, secret, prime).ToByteArray(true, true);
            byte[] derived = BigInteger.ModPow(peer, secret, prime).ToByteArray(true, true);
            derived.CopyTo(shared, length - derived.Length); CryptographicOperations.ZeroMemory(derived);
            void Field(string value, int offset)
            {
                int size = Encoding.UTF8.GetByteCount(value);
                if (size > 63) throw new AuthenticationException("ARD 账户和密码的 UTF-8 长度上限为 63 字节。");
                Encoding.UTF8.GetBytes(value, plain.AsSpan(offset, 63)); plain[offset + size] = 0;
            }
            Field(Options.User, 0); Field(Options.Password, 64);
            using var aes = Aes.Create(); aes.Key = MD5.HashData(shared);
            var p = new Packet(); p.Bytes(aes.EncryptEcb(plain, PaddingMode.None)); p.Zero(length - publicKey.Length); p.Bytes(publicKey);
            Write(p.Array());
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(shared); CryptographicOperations.ZeroMemory(privateBytes); }
    }
    internal static void Be32(Packet p, uint value)
    { Span<byte> n = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(n, value); p.Bytes(n); }
    private void RequestUpdate(bool incremental)
    {
        var (w, h) = Screen.Size; var p = new Packet(); p.U8(3); p.U8(incremental ? 1 : 0);
        p.Be16(0); p.Be16(0); p.Be16(w); p.Be16(h); Write(p.Array());
    }
    protected override void Receive()
    {
        switch (U8())
        {
            case 0:
                U8(); int count = U16(); bool resized = false;
                for (int i = 0; i < count; i++)
                {
                    var a = new Area(U16(), U16(), U16(), U16()); int code = unchecked((int)U32());
                    if (code == -224) break;
                    if (code == -223) { Screen.Resize(a.Width, a.Height); resized = true; }
                    else if (code == -239) RichPointer(a);
                    else if (code == -259)
                    {
                        if (Options.Audio && !audioStarted)
                        { Write([255, 1, 0, 2, 3, 2, 0, 0, 0xbb, 0x80, 255, 1, 0, 0]); audioStarted = true; SetAudioStatus("QEMU 声音已连接，等待远端播放"); }
                    }
                    else decoder!.Draw(a, code);
                }
                RequestUpdate(!resized); break;
            case 1: U8(); U16(); Bytes(U16() * 6); break;
            case 2: break; // Bell
            case 3:
                Bytes(3); int length = unchecked((int)U32());
                if (length >= 0) ClipboardReceived(Encoding.Latin1.GetString(Bytes(Limit((uint)length, MaxClipboardChars))));
                else ExtendedText(Bytes(Limit((uint)-(long)length, MaxClipboardChars * 4 + 128)));
                break;
            case 252:
                uint reply = 0xfc000000u | ((uint)U8() << 16) | (uint)U16();
                if (reply == TightFileTransfer.Failure) transfers.Reply(reply,Encoding.UTF8.GetString(Bytes(Limit(U32(),65536))).TrimEnd('\0'));
                else if (reply is 0xfc000107 or 0xfc000109 or 0xfc00010b or 0xfc000114 or 0xfc000116) transfers.Reply(reply,null);
                else throw new InvalidDataException("未协商的 VNC 文件传输消息。");
                break;
            case 255:
                if (U8() != 1 || !audioStarted) throw new InvalidDataException("未知的 QEMU 消息。");
                int op = U16();
                if (op == 2)
                {
                    var samples = Bytes(Limit(U32(), 1024 * 1024));
                    if (samples.Length % 4 != 0) throw new InvalidDataException("QEMU PCM 未对齐。");
                    AudioReceived(new(48000, 2, 16, samples));
                }
                else if (op > 2) throw new InvalidDataException("未知的 QEMU 声音操作。");
                break;
            default: throw new InvalidDataException("服务器发送了未协商的 RFB 消息。");
        }
    }
    private void RichPointer(Area a)
    {
        if (a.Width == 0 || a.Height == 0) { PointerChanged(PointerImage.Hidden); return; }
        if (a.Width > 256 || a.Height > 256) throw new InvalidDataException("VNC 指针图像过大。");
        var rgba = Bytes(a.Width * a.Height * 4);
        int stride = (a.Width + 7) / 8; var mask = Bytes(stride * a.Height);
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
                rgba[(y * a.Width + x) * 4 + 3] = (mask[y * stride + x / 8] & (128 >> (x % 8))) != 0 ? (byte)255 : (byte)0;
        PointerChanged(new(PointerStyle.Image, a.Width, a.Height, Math.Min(a.X, a.Width - 1), Math.Min(a.Y, a.Height - 1), rgba));
    }
    private void Cut(byte[] body, bool ext)
    {
        var p = new Packet(); p.U8(6); p.Zero(3);
        Be32(p, unchecked((uint)(ext ? -body.Length : body.Length))); p.Bytes(body); Write(p.Array());
    }
    private void ExtendedText(byte[] data)
    {
        if (data.Length < 4) throw new InvalidDataException("扩展剪贴板头不完整。");
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(data), action = flags >> 24;
        lock (writes)
        {
            if ((action & 1) != 0)
            {
                clipboardCapabilities = flags;
                unsolicitedTextLimit = (flags & 1) != 0 && data.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)) : 0;
                extended = true;
                var cap = new Packet(); Be32(cap, 0x1f000001); Be32(cap, 0); Cut(cap.Array(), true); return;
            }
            if (action == 4) { NotifyText(); return; }
            if ((flags & 1) == 0) return;
            if (action == 8) { Cut([2, 0, 0, 1], true); return; }
            if (action == 2)
            {
                ProvideText(localText.ReplaceLineEndings("\r\n")); pasteRead?.TrySetResult(); return;
            }
            if (action == 16)
            {
                using var z = new ZLibStream(new MemoryStream(data, 4, data.Length - 4), CompressionMode.Decompress);
                Span<byte> n = stackalloc byte[4]; z.ReadExactly(n);
                var text = new byte[Limit(BinaryPrimitives.ReadUInt32BigEndian(n), MaxClipboardChars * 4 + 1)];
                z.ReadExactly(text); ClipboardReceived(Encoding.UTF8.GetString(text).TrimEnd('\0'));
            }
        }
    }
    private void NotifyText() => Cut([8, 0, 0, 1], true);
    private void ProvideText(string normalized)
    {
        byte[] text = Encoding.UTF8.GetBytes(normalized + "\0");
        using var ms = new MemoryStream(); ms.Write([16, 0, 0, 1]);
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
        {
            Span<byte> n = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(n, (uint)text.Length); z.Write(n); z.Write(text);
        }
        Cut(ms.ToArray(), true);
    }
    protected override bool UsesCommandKey => appleDesktop;
    protected override async ValueTask<string?> PreparePaste(string text, CancellationToken token)
    {
        Task? previous;
        lock (writes) previous = pasteRead?.Task;
        if (previous != null && !previous.IsCompleted)
        {
            try { await previous.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false); }
            catch (TimeoutException) { /* Some applications never request the selection. */ }
        }
        lock (writes)
        {
            token.ThrowIfCancellationRequested();
            pasteRead = extended ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            string? failure = OfferClipboard(text);
            if (failure != null) pasteRead = null;
            return failure;
        }
    }
    private string? OfferClipboard(string text)
    {
        if (!extended)
        {
            if (text.AsSpan().ContainsAnyExceptInRange('\0', '\u00ff'))
                return "此 VNC 服务器的标准剪贴板仅支持 Latin-1。粘贴中文等文字需要服务端启用扩展剪贴板。";
            localText = text;
            Cut(Encoding.Latin1.GetBytes(text.ReplaceLineEndings("\n")), false); return null;
        }
        if ((clipboardCapabilities & 0x10000001) != 0x10000001) return "此 VNC 服务器未启用接收文本剪贴板。";
        if (unsolicitedTextLimit != 0)
        {
            string normalized = text.ReplaceLineEndings("\r\n");
            if ((uint)Encoding.UTF8.GetByteCount(normalized) + 1 <= unsolicitedTextLimit)
            {
                localText = text; ProvideText(normalized); pasteRead?.TrySetResult(); return null;
            }
        }
        if ((clipboardCapabilities & 0x08000000) == 0) return "文本超过此 VNC 服务器可接收的剪贴板大小。";
        localText = text; NotifyText(); return null;
    }
    protected override void SendInput(RemoteInput i)
    {
        lock (writes)
        {
            if (i.Kind == InputKind.Clipboard)
            {
                if (OfferClipboard(i.Text ?? "") is { } failure) ClipboardUnavailable(failure);
                return;
            }
            if (i.Kind == InputKind.Key) { if (i.Keysym != 0) Key(i.Keysym, i.Down); return; }
            if (i.Kind == InputKind.Text)
            {
                foreach (var rune in (i.Text ?? "").EnumerateRunes())
                { uint key = (uint)rune.Value; if (key > 255) key |= 0x01000000; Key(key, true); Key(key, false); }
                return;
            }
            if (i.Kind == InputKind.Button && i.Code is >= 0 and <= 2)
            { int mask = 1 << i.Code; buttons = i.Down ? buttons | mask : buttons & ~mask; }
            if (i.Kind == InputKind.Wheel && i.Code != 0) Pointer(i, buttons | (i.Code > 0 ? 8 : 16));
            Pointer(i, buttons);
        }
    }
    private void Key(uint code, bool down)
    { var p = new Packet(); p.U8(4); p.U8(down ? 1 : 0); p.U16(0); Be32(p, code); Write(p.Array()); }
    private void Pointer(RemoteInput i, int mask)
    {
        var (w, h) = Screen.Size; var p = new Packet(); p.U8(5); p.U8(mask);
        p.Be16(Math.Clamp(i.X, 0, w - 1)); p.Be16(Math.Clamp(i.Y, 0, h - 1)); Write(p.Array());
    }
    protected override void ReleaseProtocol() { transfers.Disconnect(); if (!ReferenceEquals(input, Wire)) input.Dispose(); }
}
