using System.Buffers;
using System.Net.Http.Headers;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace Remote.Host;

internal sealed class DavShare(SharedDrive drive, string key, Uri address)
{
    internal string Key => key;
    internal string Label { get; } = "RDP " + new string(drive.DisplayName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ' ' ? c : '_').ToArray());
    internal string Unc => $@"\\127.0.0.1@{address.Port}\DavWWWRoot\{Key}\{Label}";
    internal string DavUri => "dav://" + address.Authority + Href("", true);
    internal string Href(string path, bool directory) => "/" + Key + "/" + Uri.EscapeDataString(Label) +
        string.Concat(path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(p => "/" + Uri.EscapeDataString(p))) +
        (directory ? "/" : "");
    private readonly CancellationTokenSource lifetime = new();
    internal CancellationToken Lifetime => lifetime.Token;
    internal void Revoke() => lifetime.Cancel();

    private readonly SemaphoreSlim changes = new(1);
    // Mutations are serialized while HTTP readers can inspect the lock table concurrently.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FileLock> locks = new(StringComparer.OrdinalIgnoreCase);
    private bool? readOnly;
    internal sealed record FileLock(string Token, string Path, bool Descendants, DateTimeOffset Expires);
    private const int LockSeconds = 300;
    private static string Parent(string path) => path[..path.LastIndexOf('\\')];
    private static string Name(string path) => path[(path.LastIndexOf('\\') + 1)..];
    private static bool Same(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);
    private static bool Below(string path, string directory) => path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase);
    private async Task<SharedFile?> Find(string path, CancellationToken ct)
    {
        try { return await drive.Stat(path, ct).ConfigureAwait(false); }
        catch (DriveStatus e) when (e.Status is 0xc000000f or 0xc0000034 or 0xc000003a) { return null; }
    }
    private async Task EnsureWritable(CancellationToken ct)
    {
        if (readOnly is null)
        {
            try { readOnly = await drive.IsReadOnly(ct).ConfigureAwait(false); }
            catch (DriveStatus e) when (e.Status is 0xc00000bb or 0xc0000002 or 0xc0000003 or 0xc000000d or 0xc0000010 or 0xc0000022)
            { readOnly = false; } // Some redirectors only report access on the individual file operation.
        }
        if (readOnly == true) throw new DavError(403);
    }
    internal IEnumerable<FileLock> ActiveLocks(string path, bool includeChildren = false) => locks.Values.Where(l =>
        l.Expires > DateTimeOffset.UtcNow && (Same(path, l.Path) || (l.Descendants && Below(path, l.Path)) || (includeChildren && Below(l.Path, path))));

    internal async Task Handle(HttpContext http, string path, CancellationToken ct)
    {
        var req = http.Request; var res = http.Response;
        switch (req.Method)
        {
            case "PROPFIND":
                await DavProperties.List(http, this, drive, path, ct).ConfigureAwait(false); return;
            case "HEAD":
            case "GET":
                await Read(http, path, ct).ConfigureAwait(false); return;
        }
        if (req.Method is not ("PUT" or "DELETE" or "MKCOL" or "COPY" or "MOVE" or "PROPPATCH" or "LOCK" or "UNLOCK"))
            throw new DavError(405);
        if (path.Length == 0) throw new DavError(403);
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureWritable(ct).ConfigureAwait(false);
            if (req.Method == "UNLOCK")
            {
                if (!locks.TryGetValue(path, out var held) || held.Expires <= DateTimeOffset.UtcNow ||
                    !Same(req.Headers["Lock-Token"].ToString().Trim(), "<" + held.Token + ">")) throw new DavError(409);
                locks.TryRemove(path, out _); res.StatusCode = 204; return;
            }
            var file = await Find(path, ct).ConfigureAwait(false);
            if (req.Method == "LOCK") { await Lock(http, path, file, ct).ConfigureAwait(false); return; }
            EnforceLocks(req, path, req.Method is "DELETE" or "MOVE");
            Preconditions(req, file);
            switch (req.Method)
            {
                case "PUT":
                    if (file?.Directory == true) throw new DavError(405);
                    if (req.Headers.ContainsKey("Content-Range")) throw new DavError(400);
                    await drive.Upload(Parent(path), Name(path), req.Body, ct, file != null).ConfigureAwait(false);
                    res.StatusCode = file == null ? 201 : 204; break;
                case "MKCOL":
                    if (file != null) throw new DavError(405);
                    if (req.ContentLength > 0) throw new DavError(415);
                    await drive.CreateDirectory(path, ct).ConfigureAwait(false); res.StatusCode = 201; break;
                case "DELETE":
                    if (file == null) throw new DavError(404);
                    await DeleteTree(path, file, ct).ConfigureAwait(false);
                    ForgetLocks(path); res.StatusCode = 204; break;
                case "MOVE":
                case "COPY":
                    if (file == null) throw new DavError(404);
                    string target = Destination(req.Headers["Destination"].ToString());
                    if (Same(path, target))
                    {
                        if (req.Method != "MOVE" || path == target) throw new DavError(403);
                        await drive.Move(path, target, false, ct).ConfigureAwait(false);
                        res.StatusCode = 204; break;
                    }
                    if (Below(target, path) || Below(path, target)) throw new DavError(403);
                    EnforceLocks(req, target, true);
                    var existing = await Find(target, ct).ConfigureAwait(false);
                    if (existing != null && req.Headers["Overwrite"] == "F") throw new DavError(412);
                    if (existing != null && (existing.Directory || file.Directory)) throw new DavError(409);
                    if (req.Method == "MOVE")
                    {
                        await drive.Move(path, target, existing != null, ct).ConfigureAwait(false);
                        ForgetLocks(path);
                    }
                    else if (file.Directory)
                        await CopyDirectory(path, target, file, req.Headers["Depth"] != "0", ct).ConfigureAwait(false);
                    else await CopyFile(path, target, existing != null, ct).ConfigureAwait(false);
                    res.StatusCode = existing == null ? 201 : 204; break;
                case "PROPPATCH":
                    if (file == null) throw new DavError(404);
                    await DavProperties.Update(http, this, drive, path, file, ct).ConfigureAwait(false); break;
            }
        }
        finally { changes.Release(); }
    }

    private static void Preconditions(HttpRequest req, SharedFile? file)
    {
        bool Matches(string raw) => file != null && raw.Split(',').Any(t => t.Trim() is "*" || t.Trim() == file.ETag);
        if (req.Headers.TryGetValue("If-Match", out var match) && !Matches(match.ToString())) throw new DavError(412);
        if (req.Headers.TryGetValue("If-None-Match", out var none) && Matches(none.ToString()))
            throw new DavError(req.Method is "GET" or "HEAD" ? 304 : 412);
    }

    private async Task Read(HttpContext http, string path, CancellationToken ct)
    {
        var file = await drive.Stat(path, ct).ConfigureAwait(false); var res = http.Response;
        res.Headers.ETag = file.ETag;
        if (file.Modified > 0) res.Headers.LastModified = DavProperties.Date(file.Modified).ToString("R");
        Preconditions(http.Request, file);
        if (file.Directory)
        {
            if (http.Request.Method != "HEAD") throw new DavError(405);
            res.ContentLength = 0; return;
        }
        res.ContentType = "application/octet-stream"; res.Headers.AcceptRanges = "bytes";
        if (http.Request.Method == "HEAD") { res.ContentLength = file.Size; return; }
        await using var source = await drive.OpenRead(path, ct).ConfigureAwait(false);
        long size = source.Length, start = 0, end = size - 1;
        var req = http.Request;
        if (req.Headers.TryGetValue("Range", out var range) &&
            (!req.Headers.TryGetValue("If-Range", out var cond) || cond == file.ETag || cond == res.Headers.LastModified))
        {
            if (!RangeHeaderValue.TryParse(range.ToString(), out var header) || !Same(header.Unit, "bytes") || header.Ranges.Count != 1)
                throw new DavError(400);
            var part = header.Ranges.First();
            start = part.From ?? Math.Max(0, size - part.To!.Value);
            end = part.From == null ? size - 1 : Math.Min(end, part.To ?? end);
            if (start > end) { res.StatusCode = 416; res.Headers.ContentRange = $"bytes */{size}"; res.ContentLength = 0; return; }
            res.StatusCode = 206; res.Headers.ContentRange = $"bytes {start}-{end}/{size}";
        }
        source.Position = start;
        long remaining = end - start + 1; res.ContentLength = remaining;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (remaining > 0)
            {
                int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                await res.Body.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false); remaining -= n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private string Destination(string header)
    {
        string raw = header;
        if (!raw.StartsWith('/'))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != address.Scheme ||
                uri.Host != address.Host || uri.Port != address.Port || uri.UserInfo.Length != 0) throw new DavError(502);
            int slash = raw.IndexOf('/', raw.IndexOf("://", StringComparison.Ordinal) + 3);
            if (slash < 0) throw new DavError(400);
            raw = raw[slash..];
        }
        string[] parts = DriveDavServer.DecodePath(raw);
        if (parts.Length < 3 || !Same(parts[0], Key) || !Same(parts[1], Label)) throw new DavError(403);
        return "\\" + string.Join("\\", parts, 2, parts.Length - 2);
    }

    private async Task DeleteTree(string path, SharedFile file, CancellationToken ct)
    {
        if (file.Directory)
            await foreach (var child in drive.Entries(path, ct).ConfigureAwait(false))
                await DeleteTree(SharedDrive.Child(path, child.Name), child, ct).ConfigureAwait(false);
        await drive.Delete(path, ct).ConfigureAwait(false);
    }
    private async Task CopyFile(string path, string target, bool replace, CancellationToken ct)
    {
        await using var source = await drive.OpenRead(path, ct).ConfigureAwait(false);
        await drive.Upload(Parent(target), Name(target), source, ct, replace).ConfigureAwait(false);
    }
    private async Task CopyChildren(string path, string target, CancellationToken ct)
    {
        await foreach (var child in drive.Entries(path, ct).ConfigureAwait(false))
        {
            string from = SharedDrive.Child(path, child.Name), to = SharedDrive.Child(target, child.Name);
            if (child.Directory)
            {
                await drive.CreateDirectory(to, ct).ConfigureAwait(false);
                await CopyChildren(from, to, ct).ConfigureAwait(false);
            }
            else await CopyFile(from, to, false, ct).ConfigureAwait(false);
        }
    }

    private async Task CopyDirectory(string path, string target, SharedFile file, bool descend, CancellationToken ct)
    {
        string temp = SharedDrive.Child(Parent(target), $".dotnetdesk-{Guid.NewGuid():N}.part");
        await drive.CreateDirectory(temp, ct).ConfigureAwait(false);
        bool published = false;
        try
        {
            if (descend) await CopyChildren(path, temp, ct).ConfigureAwait(false);
            await drive.Move(temp, target, false, ct).ConfigureAwait(false); published = true;
        }
        finally { if (!published) await DeleteTree(temp, file, Lifetime).ConfigureAwait(false); }
    }

    private static bool SuppliesToken(HttpRequest req, FileLock value)
    {
        string raw = req.Headers["If"].ToString();
        string token = "<" + value.Token + ">";
        int i = raw.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        return i >= 0 && !raw[..i].TrimEnd().EndsWith("Not", StringComparison.OrdinalIgnoreCase);
    }
    private void EnforceLocks(HttpRequest req, string path, bool children)
    {
        if (ActiveLocks(path, children).Any(l => !SuppliesToken(req, l))) throw new DavError(423);
    }
    private void ForgetLocks(string path)
    {
        foreach (var l in locks.Values.Where(l => Same(l.Path, path) || Below(l.Path, path))) locks.TryRemove(l.Path, out _);
    }
    private async Task Lock(HttpContext http, string path, SharedFile? file, CancellationToken ct)
    {
        var req = http.Request;
        var body = await DavProperties.Body(req, ct).ConfigureAwait(false);
        FileLock held;
        if (body == null)
        {
            if (!locks.TryGetValue(path, out var previous) || previous.Expires <= DateTimeOffset.UtcNow || !SuppliesToken(req, previous))
                throw new DavError(412);
            held = previous with { Expires = DateTimeOffset.UtcNow.AddSeconds(LockSeconds) };
        }
        else
        {
            XNamespace d = DavProperties.Dav;
            if (body.Name != d + "lockinfo" || body.Element(d + "lockscope")?.Element(d + "exclusive") == null ||
                body.Element(d + "locktype")?.Element(d + "write") == null) throw new DavError(400);
            bool descend = req.Headers["Depth"] != "0";
            if (ActiveLocks(path, descend).Any()) throw new DavError(423);
            foreach (var old in locks.Values.Where(l => l.Expires <= DateTimeOffset.UtcNow)) locks.TryRemove(old.Path, out _);
            if (locks.Count >= 1024) throw new DavError(507);
            if (file == null) await drive.Upload(Parent(path), Name(path), Stream.Null, ct).ConfigureAwait(false);
            held = new("opaquelocktoken:" + Guid.NewGuid(), path, descend, DateTimeOffset.UtcNow.AddSeconds(LockSeconds));
        }
        locks[path] = held;
        http.Response.StatusCode = file == null ? 201 : 200;
        http.Response.Headers["Lock-Token"] = "<" + held.Token + ">";
        await DavProperties.Xml(http, new XElement(DavProperties.Dav + "prop", DavProperties.LockDiscovery(this, path)), ct).ConfigureAwait(false);
    }
}
