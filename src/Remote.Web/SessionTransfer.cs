using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Remote.Core;

namespace Remote.Web;

internal sealed class SessionTransfer : IAsyncDisposable
{
    internal const long MaxFile = 512L * 1024 * 1024, MaxSession = 2 * MaxFile;
    private const int MaxFiles = 128;
    private static readonly ConcurrentDictionary<string, SessionTransfer> sessions = new();
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly string viewerKey = Secret(), peerKey = Secret();
    private readonly DirectoryInfo root;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim upload = new(1,1);
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Entry> entries = [];
    private readonly Channel<AudioBlock> peerSamples = Channel.CreateBounded<AudioBlock>(new BoundedChannelOptions(8)
        { FullMode = BoundedChannelFullMode.DropOldest });
    private int clients, sharingAudio;
    private int incomingVersion;
    internal int IncomingVersion => Volatile.Read(ref incomingVersion);
    private bool closing, audioAllowed;
    private long stored;
    private RemoteSession? session;
    internal string Share { get; }
    internal bool PeerAudio => Volatile.Read(ref sharingAudio) != 0;
    internal bool TryReadAudio(out AudioBlock? block) => peerSamples.Reader.TryRead(out block);
    private sealed record Entry(string Id, LocalClipboardFile File, bool FromViewer);
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal SessionTransfer(ILogger logger)
    {
        this.logger = logger;
        // System temp roots on macOS commonly have a /var -> /private/var ancestor.
        var created = Directory.CreateTempSubdirectory("remote-desk-transfer-");
        root = PhysicalDirectory(created);
        Share = root.CreateSubdirectory("share").FullName;
        root.CreateSubdirectory("inbox");
    }
    private static DirectoryInfo PhysicalDirectory(DirectoryInfo dir)
    {
        if (dir.Parent is not { } parent) return dir;
        var item = new DirectoryInfo(Path.Combine(PhysicalDirectory(parent).FullName,dir.Name));
        return item.ResolveLinkTarget(true) as DirectoryInfo ?? item;
    }
    internal object Attach(RemoteSession active, bool audio)
    {
        session = active; audioAllowed = audio;
        if (!sessions.TryAdd(id,this)) throw new InvalidOperationException();
        return new { id, viewerKey, peerKey, maxFile = MaxFile };
    }
    internal IReadOnlyList<LocalClipboardFile>? Outgoing(string[] ids)
    {
        if (ids.Length is < 1 or > MaxFiles) return null;
        lock (gate)
        {
            var result = new List<LocalClipboardFile>(ids.Length);
            foreach (var key in ids.Distinct())
            {
                var item = entries.Find(e => e.FromViewer && e.Id == key);
                if (item == null) return null;
                result.Add(item.File);
            }
            return result;
        }
    }
    internal static void Map(WebApplication app)
    {
        app.MapGet("/transfer/{id}/peer/", (string id, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return sessions.ContainsKey(id) ? Results.File(Path.Combine(app.Environment.WebRootPath,"peer.html"),"text/html; charset=utf-8") : Results.NotFound();
        });
        app.MapMethods("/transfer/{id}/{side}/{action}/{file?}", ["GET","POST","CONNECT"], Handle);
    }
    private static async Task Handle(HttpContext ctx)
    {
        var route = ctx.Request.RouteValues;
        string id = route["id"] as string ?? "", role = route["side"] as string ?? "", action = route["action"] as string ?? "";
        bool viewer = role == "viewer";
        if ((!viewer && role != "peer") || !sessions.TryGetValue(id,out var transfer))
        { ctx.Response.StatusCode = 404; return; }
        string expected = viewer ? transfer.viewerKey : transfer.peerKey;
        bool post = HttpMethods.IsPost(ctx.Request.Method);
        bool sameSite = Gateway.SameOrigin(ctx.Request);
        ctx.Response.Headers.CacheControl = "no-store";
        if ((post || ctx.WebSockets.IsWebSocketRequest) && !sameSite) { ctx.Response.StatusCode = 403; return; }
        if (post && action == "join")
        {
            if (!Matches(expected,ctx.Request.Headers["X-Transfer-Key"])) { ctx.Response.StatusCode = 403; return; }
            ctx.Response.Cookies.Append("desk-transfer",expected,new CookieOptions {
                Path = $"/transfer/{id}/{role}", HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Strict, IsEssential = true });
            ctx.Response.StatusCode = 204; return;
        }
        if (!Matches(expected,ctx.Request.Cookies["desk-transfer"])) { ctx.Response.StatusCode = 403; return; }
        lock (transfer.gate)
        {
            if (transfer.closing || transfer.clients >= 16) { ctx.Response.StatusCode = 429; return; }
            transfer.clients++;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(transfer.stop.Token, ctx.RequestAborted);
            if (!post && action == "list") await ctx.Response.WriteAsJsonAsync(transfer.List(viewer),linked.Token);
            else if (post && action == "upload") await transfer.Upload(ctx,viewer,linked.Token);
            else if (post && viewer && action == "native" && transfer.session?.CanUploadToDirectory == true)
            {
                var files = transfer.Outgoing([route["file"] as string ?? ""]);
                if (files == null) { ctx.Response.StatusCode = 404; return; }
                string directory = Uri.UnescapeDataString(ctx.Request.Headers["X-Remote-Directory"].ToString());
                try { await transfer.session.UploadToDirectory(files[0],directory,linked.Token); ctx.Response.StatusCode = 204; }
                catch (IOException ex) { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsync(ex.Message,linked.Token); }
            }
            else if (!post && action == "get") await transfer.Download(ctx,viewer,route["file"] as string,linked.Token);
            else if (!viewer && action == "audio" && ctx.WebSockets.IsWebSocketRequest && transfer.audioAllowed)
                await transfer.ReceiveAudio(ctx,linked.Token);
            else ctx.Response.StatusCode = 404;
        }
        catch (OperationCanceledException) { if (ctx.Response.HasStarted) ctx.Abort(); else ctx.Response.StatusCode = 410; }
        catch (InvalidDataException) { if (ctx.Response.HasStarted) ctx.Abort(); else ctx.Response.StatusCode = 400; }
        catch (Exception e) when (e is IOException or TimeoutException or BadHttpRequestException or UnauthorizedAccessException)
        {
            if (ctx.Response.HasStarted) ctx.Abort();
            else { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsync("传输中断，文件可能已更换或临时存储不可用。"); }
        }
        finally { lock (transfer.gate) if (--transfer.clients == 0 && transfer.closing) transfer.drained.TrySetResult(); }
    }
    private static bool Matches(string expected,string? value) => value?.Length == 64 &&
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(expected),System.Text.Encoding.ASCII.GetBytes(value));
    private object List(bool viewer)
    {
        var remote = viewer ? session?.RemoteFiles : null;
        lock (gate)
        {
            var files = entries.Where(e => e.FromViewer != viewer).Select(e => new { id = e.Id, name = e.File.Name, size = e.File.Size }).ToList();
            if (remote != null) files.AddRange(remote.Items.Select(f => new { id = $"clip-{remote.Revision}-{f.Index}", name = f.Name, size = f.Size }));
            return new { files, drive = session?.DriveReady == true, paste = session?.CanPasteFiles == true, native = session?.CanUploadToDirectory == true,
                audio = PeerAudio ? "正在接收远端浏览器共享的声音" : session?.AudioStatus, audioAllowed };
        }
    }
    private async Task Upload(HttpContext ctx, bool viewer, CancellationToken ct)
    {
        string name = Uri.UnescapeDataString(ctx.Request.Headers["X-File-Name"].ToString());
        if (!LocalClipboardFile.ValidName(name)) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsync("文件名无效。",ct); return; }
        if (!long.TryParse(ctx.Request.Headers["X-File-Size"],out long size) || size < 0 || size > MaxFile ||
            (ctx.Request.ContentLength is long declared && size != declared))
        { ctx.Response.StatusCode = 413; await ctx.Response.WriteAsync("单个文件上限为 512 MiB，文件大小必须一致。",ct); return; }
        var limit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxFile;
        await upload.WaitAsync(ct);
        string temp = Path.Combine(root.FullName,Guid.NewGuid().ToString("N") + ".part");
        try
        {
            if (entries.Count >= MaxFiles || size > MaxSession - stored)
            { ctx.Response.StatusCode = 413; await ctx.Response.WriteAsync("已达到本次会话的 128 个文件或 1 GiB 总量上限。",ct); return; }
            await using (var f = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    int n; long total = 0;
                    while ((n = await ctx.Request.Body.ReadAsync(buffer.AsMemory(0,65536),ct)) > 0)
                    {
                        if ((total += n) > size) throw new InvalidDataException("文件长度不符。");
                        await f.WriteAsync(buffer.AsMemory(0,n),ct);
                    }
                    if (total != size) throw new InvalidDataException("文件未接收完整。");
                }
                finally { ArrayPool<byte>.Shared.Return(buffer,clearArray:true); }
            }
            ct.ThrowIfCancellationRequested();
            string dir = viewer ? Share : Path.Combine(root.FullName,"inbox"), final = name;
            for (int copy = 2; entries.Any(e => e.FromViewer == viewer && e.File.Name.Equals(final,StringComparison.OrdinalIgnoreCase)); copy++)
            {
                string suffix = $" ({copy})" + Path.GetExtension(name);
                if (suffix.Length >= 255) { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsync("同名文件的扩展名过长。",ct); return; }
                string stem = Path.GetFileNameWithoutExtension(name); final = stem[..Math.Min(stem.Length,255 - suffix.Length)] + suffix;
            }
            string path = Path.Combine(dir,final); File.Move(temp,path);
            var entry = new Entry(Guid.NewGuid().ToString("N"),LocalClipboardFile.FromFile(path),viewer);
            lock (gate) { entries.Add(entry); stored += size; }
            if (!viewer) Interlocked.Increment(ref incomingVersion);
            await ctx.Response.WriteAsJsonAsync(new { entry.Id, name = final, size },ct);
        }
        finally { try { File.Delete(temp); } finally { upload.Release(); } }
    }
    private async Task Download(HttpContext ctx,bool viewer,string? key,CancellationToken ct)
    {
        Entry? entry;
        lock (gate) entry = entries.Find(e => e.FromViewer != viewer && e.Id == key);
        if (entry != null)
        {
            await using var stream = new FileStream(entry.File.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            SetAttachment(ctx,entry.File.Name,stream.Length); await stream.CopyToAsync(ctx.Response.Body,ct); return;
        }
        var selection = viewer ? session?.RemoteFiles : null;
        var file = selection?.Items.FirstOrDefault(f => $"clip-{selection.Revision}-{f.Index}" == key);
        if (file == null || selection == null || session == null) { ctx.Response.StatusCode = 404; return; }
        long size = file.Size >= 0 ? file.Size : BinaryPrimitives.ReadInt64LittleEndian(await session.ReadRemoteFile(selection.Revision,file.Index,0,8,true,ct));
        if (size < 0 || size > MaxFile) { ctx.Response.StatusCode = 413; return; }
        SetAttachment(ctx,file.Name,size);
        for (long offset = 0; offset < size;)
        {
            var bytes = await session.ReadRemoteFile(selection.Revision,file.Index,offset,(int)Math.Min(256*1024,size - offset),false,ct);
            if (bytes.Length == 0) throw new EndOfStreamException();
            await ctx.Response.Body.WriteAsync(bytes,ct); offset += bytes.Length;
        }
    }
    private static void SetAttachment(HttpContext ctx,string name,long length)
    {
        ctx.Response.ContentType = "application/octet-stream"; ctx.Response.ContentLength = length;
        ctx.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "download", FileNameStar = name }.ToString();
    }
    private async Task ReceiveAudio(HttpContext ctx,CancellationToken ct)
    {
        if (!int.TryParse(ctx.Request.Query["rate"],out int rate) || rate is < 8000 or > 192000) { ctx.Response.StatusCode = 400; return; }
        if (Interlocked.CompareExchange(ref sharingAudio,1,0) != 0) { ctx.Response.StatusCode = 409; return; }
        try
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var abort = ct.Register(ws.Abort);
            byte[] bytes = new byte[16 * 1024]; int used = 0;
            while (!ct.IsCancellationRequested)
            {
                var part = await ws.ReceiveAsync(bytes.AsMemory(used),ct);
                if (part.MessageType == WebSocketMessageType.Close) { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",ct); break; }
                used += part.Count;
                if (part.MessageType != WebSocketMessageType.Binary || (!part.EndOfMessage && used == bytes.Length)) break;
                if (!part.EndOfMessage) continue;
                if (used == 0 || used % 4 != 0) break;
                peerSamples.Writer.TryWrite(new(rate,2,16,bytes[..used])); used = 0;
            }
        }
        catch (WebSocketException) { }
        finally { while (peerSamples.Reader.TryRead(out _)) { } Volatile.Write(ref sharingAudio,0); }
    }
    public async ValueTask DisposeAsync()
    {
        sessions.TryRemove(id,out _);
        lock (gate) { closing = true; if (clients == 0) drained.TrySetResult(); }
        await stop.CancelAsync(); await drained.Task;
        upload.Dispose(); stop.Dispose();
        for (int attempt = 0; ; attempt++)
        {
            try { root.Delete(true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2) { logger.LogWarning(e,"无法清理本次会话的临时文件。"); return; }
                await Task.Delay(100 * (attempt + 1));
            }
        }
    }
}
