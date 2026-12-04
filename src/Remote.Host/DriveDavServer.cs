using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Xml;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using BadHttpRequestException = Microsoft.AspNetCore.Http.BadHttpRequestException;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Remote.Core;

namespace Remote.Host;

// WebClient is the local filesystem consumer. The remote leg continues to use the approved RDP session.
internal sealed class DriveDavServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, DavShare> shares = new(StringComparer.OrdinalIgnoreCase);
    internal Uri Address { get; private set; } = null!;

    private readonly bool mountAtShare;
    private DriveDavServer(WebApplication app, bool mountAtShare) { this.app = app; this.mountAtShare = mountAtShare; }

    internal static Task<DriveDavServer> Start() => Start(false);
    internal static async Task<DriveDavServer> Start(bool mountAtShare)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            { Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders(); // The private mount address must not appear in HTTP access logs.
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 128;
            server.Limits.MaxRequestBodySize = null;
            server.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
            server.Listen(IPAddress.Loopback, 0, e => e.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build(); var dav = new DriveDavServer(app, mountAtShare); app.Run(dav.Handle);
        try
        {
            await app.StartAsync().ConfigureAwait(false);
            dav.Address = new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            return dav;
        }
        catch { await app.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal DavShare Add(SharedDrive drive)
    {
        var share = new DavShare(drive, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)), Address);
        if (!shares.TryAdd(share.Key, share)) throw new IOException("无法分配共享盘地址。");
        return share;
    }

    internal void Remove(DavShare share)
    {
        if (shares.TryRemove(share.Key, out var removed)) removed.Revoke();
    }

    private async Task Handle(HttpContext http)
    {
        var req = http.Request; var res = http.Response;
        if (!string.Equals(req.Host.Host, "127.0.0.1", StringComparison.Ordinal) ||
            req.Host.Port != http.Connection.LocalPort || req.Headers.ContainsKey("Origin") || req.Headers.ContainsKey("Sec-Fetch-Mode"))
        { res.StatusCode = 403; return; }
        res.Headers.CacheControl = "no-store";
        try
        {
            var raw = http.Features.Get<IHttpRequestFeature>()!.RawTarget;
            string[] parts = DecodePath(raw);
            // GVfs walks up until it encounters the first parent outside the DAV share.
            if (mountAtShare && parts.Length < 2) { res.StatusCode = 404; return; }
            DavShare? share = null;
            if (parts.Length != 0 && !shares.TryGetValue(parts[0], out share)) { res.StatusCode = 404; return; }
            if (parts.Length >= 2 && !string.Equals(parts[1], share!.Label, StringComparison.OrdinalIgnoreCase))
            { res.StatusCode = 404; return; }
            if (req.Method == "OPTIONS")
            {
                res.Headers["DAV"] = "1, 2";
                res.Headers["MS-Author-Via"] = "DAV";
                res.Headers.Allow = "OPTIONS, PROPFIND, PROPPATCH, HEAD, GET, PUT, MKCOL, DELETE, COPY, MOVE, LOCK, UNLOCK";
                res.ContentLength = 0; return;
            }
            if (req.Method is "PROPFIND" or "PROPPATCH" or "LOCK" or "MKCOL")
            {
                var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit != null) limit.MaxRequestBodySize = 64 * 1024;
            }
            if (parts.Length < 2)
            {
                if (req.Method == "PROPFIND") await DavProperties.Discovery(http, share).ConfigureAwait(false);
                else res.StatusCode = req.Method == "HEAD" ? 200 : 403;
                return;
            }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, share!.Lifetime);
            string path = parts.Length > 2 ? "\\" + string.Join('\\', parts, 2, parts.Length - 2) : "";
            await share.Handle(http, path, cancel.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DriveStatus or IOException or InvalidDataException or OperationCanceledException or XmlException
            or UnauthorizedAccessException or ArgumentException or OverflowException or BadHttpRequestException or DavError)
        {
            if (res.HasStarted) { http.Abort(); return; }
            res.Clear(); res.ContentLength = 0;
            res.StatusCode = ex switch
            {
                DavError d => d.Status, BadHttpRequestException bad => bad.StatusCode,
                DriveStatus d => d.Status switch
                {
                    0xc000000f or 0xc0000034 => 404, 0xc000003a => req.Method is "MKCOL" or "PUT" ? 409 : 404,
                    0xc0000022 or 0xc00000a2 => 403, 0xc0000035 => 412, 0xc0000043 => 423,
                    0xc000007f => 507, 0xc0000101 or 0xc0000103 or 0xc000000d => 409, _ => 502
                },
                UnauthorizedAccessException => 403, XmlException or ArgumentException or OverflowException => 400,
                _ => 503
            };
        }
    }

    internal static string[] DecodePath(string raw)
    {
        // Use the original target so normalization cannot turn a rejected segment into a different file.
        if (!raw.StartsWith('/') || raw.Contains('?') || raw.Contains('#') || raw.Contains("//", StringComparison.Ordinal))
            throw new DavError(400);
        string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = Uri.UnescapeDataString(parts[i]);
            if (!DriveChannel.SafeName(parts[i])) throw new DavError(400);
        }
        return parts;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var share in shares.Values) Remove(share);
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class DavError(int status) : Exception { internal int Status => status; }
