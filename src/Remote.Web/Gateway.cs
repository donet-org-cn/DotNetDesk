using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Remote.Core;
using SimdSkia.Imaging;

namespace Remote.Web;

internal static class Gateway
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static bool IsLocalName(string name) => name.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(name.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
    internal static bool IsLocalRequest(HttpContext context) => context.Connection.RemoteIpAddress is { } address &&
        IPAddress.IsLoopback(address) && IsLocalName(context.Request.Host.Host);
    internal static bool SameOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin, UriKind.Absolute, out var origin) &&
        origin.Scheme == request.Scheme && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    internal static string WebSocketOrigin(HttpRequest request)
    {
        // Older WebKit does not consistently include WebSocket connections in CSP 'self'.
        var host = request.Host;
        if (host.Port is > 65535 or < 0 || Uri.CheckHostName(host.Host.Trim('[', ']')) is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return "";
        var origin = new UriBuilder(request.IsHttps ? "wss" : "ws", host.Host, host.Port ?? -1);
        return " " + origin.Uri.GetLeftPart(UriPartial.Authority);
    }
    internal static bool AllowsSession(HttpContext ctx, string? secret, string[] targets, IEnumerable<string> clientNetworks)
    {
        if (IsLocalRequest(ctx)) return true;
        if (!ctx.Request.IsHttps || targets.Length == 0) return false;
        if (!string.IsNullOrEmpty(secret)) return true; // Serve verifies the configured token before opening a target.
        if (ctx.Connection.RemoteIpAddress is not { } peer) return false;
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        return clientNetworks.Any(cidr => System.Net.IPNetwork.TryParse(cidr, out var network) && network.Contains(peer));
    }
    internal static IEnumerable<RemoteEndpoint> ConfiguredTargets(IEnumerable<string> entries)
    {
        foreach (string entry in entries)
            if (RemoteEndpoint.TryParse(entry, null, out var endpoint)) yield return endpoint;
    }
    internal static bool AllowsTarget(string[] entries, RemoteEndpoint endpoint) =>
        entries.Length == 0 || entries.Any(entry => entry?.Trim() == "*") || ConfiguredTargets(entries).Contains(endpoint);
    internal static void MapSessions(WebApplication app)
    {
        var slots = new SemaphoreSlim(8);
        app.MapMethods("/session", [HttpMethods.Get, HttpMethods.Connect], async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            if (!SameOrigin(ctx.Request)) { ctx.Response.StatusCode = 403; return; }
            string? secret = app.Configuration["Gateway:AccessToken"];
            var targets = app.Configuration.GetSection("Gateway:AllowedTargets").Get<string[]>() ?? [];
            var clientNetworks = app.Configuration.GetSection("Gateway:AllowedClientNetworks").Get<string[]>() ?? [];
            if (!AllowsSession(ctx, secret, targets, clientNetworks))
            { ctx.Response.StatusCode = 403; return; }
            if (!await slots.WaitAsync(0)) { ctx.Response.StatusCode = 429; return; }
            try
            {
                using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
                await Serve(socket, secret, targets, ctx.RequestAborted, app.Logger);
            }
            finally { slots.Release(); }
        });
    }
    private sealed record Command(string Type, string? Protocol, string? Host, int? Port, string? User, string? Password,
        string? Pin, string? Token, bool? Audio, bool? Tls, int? Width, int? Height, int X, int Y, int Button,
        bool Down, string? Code, string? Key, int Delta, string? Text, bool Motion,
        bool CertificatePrompt, string? RememberedPin, string? ApprovedPin, bool LegacyPrompt, string? LegacyCredSspPin,
        bool Files, string[]? FileIds);
    internal sealed class TokenException(string code, string message) : UnauthorizedAccessException(message)
    { internal string Code { get; } = code; }
    internal static void CheckAccessToken(string? secret, string? received)
    {
        if (string.IsNullOrEmpty(secret)) return;
        // A copied token may include whitespace or a BOM. Preserve deliberately configured spaces.
        if (secret == secret.Trim() && secret[0] != '\uFEFF') received = received?.Trim().TrimStart('\uFEFF').TrimStart();
        if (string.IsNullOrEmpty(received)) throw new TokenException("gateway_token_required", "请填写此网关配置的访问令牌。");
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(secret)), SHA256.HashData(Encoding.UTF8.GetBytes(received))))
            throw new TokenException("gateway_token_invalid", "网关访问令牌不正确，请核对后重新填写。");
    }
    private sealed class Flow { public long AwaitingSince; }
    private static async Task<Command?> Read(WebSocket ws, int limit, CancellationToken ct)
    {
        var pool = ArrayPool<byte>.Shared;
        byte[] bytes = pool.Rent(1024);
        int length = 0;
        try
        {
            while (true)
            {
                var part = await ws.ReceiveAsync(bytes.AsMemory(length, Math.Min(bytes.Length, limit) - length), ct);
                length += part.Count;
                if (part.MessageType == WebSocketMessageType.Close) return null;
                if (part.MessageType != WebSocketMessageType.Text)
                    throw new InvalidDataException("网页请求类型无效。");
                if (part.EndOfMessage)
                    return JsonSerializer.Deserialize<Command>(bytes.AsSpan(0, length), Json)
                        ?? throw new InvalidDataException("网页请求为空。");
                if (length == limit) throw new InvalidDataException("网页请求长度超出限制。");
                if (length < bytes.Length) continue;
                byte[] larger = pool.Rent(Math.Min(limit, bytes.Length * 2));
                bytes.AsSpan(0, length).CopyTo(larger);
                CryptographicOperations.ZeroMemory(bytes.AsSpan(0, length));
                pool.Return(bytes); bytes = larger;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes.AsSpan(0, length));
            pool.Return(bytes);
        }
    }
    internal static async Task Serve(WebSocket ws, string? secret, string[] targets, CancellationToken aborted, ILogger? logger = null)
    {
        SessionTransfer? transfer = null;
        using var life = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        using var stopOutput = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        Task? run = null, input = null, output = null;
        RemoteSession? session = null;
        string? failure = null, failureCode = null;
        CertificateWarning? warning = null;
        LegacyCredSspException? legacy = null;
        bool prompt = false, legacyPrompt = false;
        try
        {
            using var start = CancellationTokenSource.CreateLinkedTokenSource(life.Token); start.CancelAfter(TimeSpan.FromSeconds(12));
            var c = await Read(ws, 16 * 1024, start.Token);
            if (c == null) return;
            if (c.Type != "connect") throw new InvalidDataException("首条消息应为连接请求。");
            CheckAccessToken(secret, c.Token);
            var protocol = c.Protocol switch { "rdp" => DesktopProtocol.Rdp, "vnc" => DesktopProtocol.Vnc, _ => throw new InvalidDataException("协议无效。") };
            if (!RemoteEndpoint.TryParse(c.Host, c.Port ?? (protocol == DesktopProtocol.Rdp ? 3389 : 5900), out var endpoint))
            {
                failureCode = "invalid_target";
                throw new InvalidDataException("目标地址格式无效。可填写主机名、IP、主机:端口或 [IPv6]:端口，端口范围为 1 到 65535。");
            }
            if (!AllowsTarget(targets, endpoint))
            {
                failureCode = "target_not_allowed";
                throw new UnauthorizedAccessException($"网关未配置目标 {endpoint}。请核对主机和端口，或由管理员将此地址加入 Gateway:AllowedTargets。");
            }
            if (c.Files) transfer = new SessionTransfer(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var opts = new ConnectionOptions
            {
                Protocol = protocol,
                Host = endpoint.Host,
                Port = endpoint.Port,
                User = c.User ?? "",
                Password = c.Password ?? "",
                CertificateSha256 = c.Pin,
                RequireVncTls = c.Tls ?? false,
                Width = c.Width ?? 1280,
                Height = c.Height ?? 800,
                Audio = c.Audio ?? true, SharedDirectory = protocol == DesktopProtocol.Rdp ? transfer?.Share : null
            };
            prompt = c.CertificatePrompt;
            legacyPrompt = c.LegacyPrompt && string.IsNullOrEmpty(c.LegacyCredSspPin);
            session = RemoteSession.Create(opts, new CertificateTrust(c.RememberedPin, c.ApprovedPin, c.LegacyCredSspPin));
            run = session.RunAsync(life.Token);
            var flow = new Flow(); input = Inputs(ws, session, flow, transfer, life.Token);
            if (prompt && !string.IsNullOrEmpty(c.ApprovedPin))
            {
                if (await Task.WhenAny(session.VerifiedCertificate, input) == input) { await input; return; }
                if (await session.VerifiedCertificate is { } fingerprint)
                    await JsonMessage(ws, new { type = "certificateVerified", fingerprint }, life.Token);
            }
            if (await Task.WhenAny(session.Ready, input, run) == input) { await input; return; }
            await session.Ready;
            await JsonMessage(ws, new { type = "ready", transfer = transfer?.Attach(session,opts.Audio) }, life.Token);
            output = Output(ws, session, flow, transfer, c.Motion, stopOutput.Token, life.Token);
            await await Task.WhenAny(run, input, output);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (TokenException ex) { failureCode = ex.Code; failure = ex.Message; }
        catch (LegacyCredSspException ex) when (legacyPrompt) { legacy = ex; }
        catch (Exception ex) when (prompt && ex.GetBaseException() is CertificateTrustException)
        { warning = ((CertificateTrustException)ex.GetBaseException()).Certificate; }
        catch (Exception ex) { failure = RemoteSession.FailureMessage(ex); }
        finally
        {
            session?.Stop();
            await stopOutput.CancelAsync();
            if (output != null)
            {
                try { await output; }
                catch (OperationCanceledException) when (stopOutput.IsCancellationRequested) { }
                catch (Exception ex) { failure ??= RemoteSession.FailureMessage(ex); }
            }
            if ((warning != null || legacy != null || failure != null) && ws.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    if (warning != null) await JsonMessage(ws, new { type = "certificate", certificate = warning }, timeout.Token);
                    else if (legacy != null) await JsonMessage(ws, new { type = "legacyCredSsp", legacy.Version, legacy.Fingerprint, message = legacy.Message }, timeout.Token);
                    else await JsonMessage(ws, new { type = "error", message = failure, code = failureCode }, timeout.Token);
                }
                catch { }
            }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    var status = failure == null ? WebSocketCloseStatus.NormalClosure :
                        failureCode != null ? WebSocketCloseStatus.PolicyViolation : WebSocketCloseStatus.InternalServerError;
                    string reason = failure == null ? "会话结束" : failureCode != null ? "网关拒绝连接请求" : "远程连接中断";
                    if (input == null || input.IsCompleted)
                        await ws.CloseAsync(status, reason, timeout.Token);
                    else
                    {
                        // Leave the sole pending reader alive to receive the browser's acknowledgement.
                        await ws.CloseOutputAsync(status, reason, timeout.Token);
                        if (ws.State == WebSocketState.CloseSent) await input.WaitAsync(timeout.Token);
                    }
                }
                catch { }
            }
            await life.CancelAsync();
            foreach (var task in new[] { run, input, output }) if (task != null) { try { await task; } catch { } }
            try { if (session != null) await session.DisposeAsync(); }
            finally { if (transfer != null) await transfer.DisposeAsync(); }
        }
    }
    private static async Task Inputs(WebSocket ws, RemoteSession s, Flow flow, SessionTransfer? transfer, CancellationToken ct)
    {
        while (await Read(ws, RemoteSession.MaxClipboardChars * 6 + 1024, ct) is { } c)
        {
            switch (c.Type)
            {
                case "close": return;
                case "ack": Interlocked.Exchange(ref flow.AwaitingSince, 0); break;
                case "move": s.Send(new(InputKind.Move, c.X, c.Y)); break;
                case "button" when c.Button is >= 0 and <= 2: s.Send(new(InputKind.Button, c.X, c.Y, c.Button, c.Down)); break;
                case "wheel": s.Send(new(InputKind.Wheel, c.X, c.Y, Math.Clamp(c.Delta, -255, 255))); break;
                case "key": s.Send(Keyboard.Key(c.Code ?? "", c.Key, c.Down)); break;
                case "clipboard": s.Send(new(InputKind.Clipboard, Text: c.Text ?? "")); break;
                case "paste": s.Send(new(InputKind.Paste, Text: c.Text ?? "")); break;
                case "copy": s.Send(new(InputKind.Copy)); break;
                case "cut": s.Send(new(InputKind.Cut)); break;
                case "pasteFiles":
                    if (c.FileIds is { } ids && transfer?.Outgoing(ids) is { } files)
                        s.Send(new(InputKind.PasteFiles,Files:files));
                    break;
                default: throw new InvalidDataException("网页输入类型无效。");
            }
        }
    }
    private static async Task JsonMessage(WebSocket ws, object payload, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload, Json).AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
    }
    private static async Task Output(WebSocket ws, RemoteSession s, Flow flow, SessionTransfer? transfer, bool motion, CancellationToken ticks, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        RemoteClipboardFiles? previousFiles = null;
        int incomingVersion = 0;
        while (await timer.WaitForNextTickAsync(ticks))
        {
            if (s.TakePointer() is { } pointer)
            {
                byte[] h = new byte[10]; h[0] = 5; h[1] = (byte)pointer.Style;
                BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(2), (ushort)pointer.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(4), (ushort)pointer.Height);
                BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(6), (ushort)pointer.HotX);
                BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(8), (ushort)pointer.HotY);
                await Binary(ws, h, pointer.Rgba, ct);
            }
            if (s.TakeClipboard() is { } text) await JsonMessage(ws, new { type = "clipboard", text }, ct);
            if (s.TakeClipboardNotice() is { } message) await JsonMessage(ws, new { type = "clipboardStatus", message }, ct);
            if (transfer != null && transfer.IncomingVersion != incomingVersion)
            {
                incomingVersion = transfer.IncomingVersion; await JsonMessage(ws,new { type = "transferChanged" },ct);
            }
            if (transfer != null && s.RemoteFiles is { } selection && !ReferenceEquals(previousFiles,selection))
            {
                if (selection.Items.Count > 0) await JsonMessage(ws,new { type = "remoteFiles", count = selection.Items.Count },ct);
                else if (previousFiles?.Items.Count > 0) await JsonMessage(ws,new { type = "remoteFiles", count = 0 },ct);
                previousFiles = selection;
            }
            bool shared = transfer?.PeerAudio == true;
            if (shared) for (int i = 0; i < 12 && s.TryReadAudio(out _); i++) { }
            for (int i = 0; i < 12; i++)
            {
                AudioBlock? block;
                if (!(shared ? transfer!.TryReadAudio(out block) : s.TryReadAudio(out block))) break;
                var h = new byte[7]; h[0] = 2; BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(1), block!.Rate);
                h[5] = (byte)block.Channels; h[6] = (byte)block.Bits; await Binary(ws, h, block.Data, ct);
            }
            long since = Interlocked.Read(ref flow.AwaitingSince);
            if (since != 0)
            {
                if (Environment.TickCount64 - since > 60000) throw new TimeoutException("浏览器未确认画面。");
                continue;
            }
            using var frame = s.Screen.TakePatch();
            if (frame == null) continue;
            int area = frame.Area.Width * frame.Area.Height;
            byte type = area <= 256 ? (byte)3 : motion && area >= 131072 ? (byte)4 : (byte)1;
            var header = new PacketHeader(frame, type);
            byte[] pixels = type switch
            {
                3 => frame.Pixels.CopyBytes(),
                4 => JpegCodec.Encode(frame.Pixels, 88),
                _ => PngCodec.Encode(frame.Pixels, CompressionLevel.Fastest)
            };
            Interlocked.Exchange(ref flow.AwaitingSince, Environment.TickCount64);
            await Binary(ws, header.Bytes, pixels, ct);
        }
    }
    private readonly struct PacketHeader
    {
        public readonly byte[] Bytes = new byte[13];
        public PacketHeader(FramePatch f, byte type)
        {
            Bytes[0] = type; int offset = 1;
            foreach (var n in new[] { f.DesktopWidth, f.DesktopHeight, f.Area.X, f.Area.Y, f.Area.Width, f.Area.Height })
            { BinaryPrimitives.WriteUInt16LittleEndian(Bytes.AsSpan(offset), (ushort)n); offset += 2; }
        }
    }
    private static async Task Binary(WebSocket ws, byte[] header, byte[] content, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(12));
        await ws.SendAsync(header.AsMemory(), WebSocketMessageType.Binary, false, deadline.Token);
        await ws.SendAsync(content.AsMemory(), WebSocketMessageType.Binary, true, deadline.Token);
    }
}
