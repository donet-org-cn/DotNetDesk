using System.Security.Cryptography;
using Remote.Web;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{ Args = args, WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot") });
if (string.IsNullOrEmpty(builder.Configuration["urls"])) builder.WebHost.UseUrls("http://*:5080");
var app = builder.Build();
var assets = app.Environment.WebRootFileProvider;
string AssetVersion(string file)
{
    using var input = assets.GetFileInfo(file).CreateReadStream();
    return Convert.ToHexString(SHA256.HashData(input))[..16];
}
string page = File.ReadAllText(Path.Combine(app.Environment.WebRootPath, "index.html"))
    .Replace("{js-version}", AssetVersion("desk.js")).Replace("{clipboard-version}", AssetVersion("clipboard.js"))
    .Replace("{transfer-version}", AssetVersion("transfer.js")).Replace("{css-version}", AssetVersion("desk.css"));
app.Use(async (context, next) =>
{
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    string wsOrigin = Gateway.WebSocketOrigin(context.Request);
    context.Response.Headers["Content-Security-Policy"] = $"default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'{wsOrigin}; img-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    await next();
});
app.UseWhen(ctx => !ctx.Request.IsHttps && !Gateway.IsLocalRequest(ctx), lan =>
{
    lan.UseHttpsRedirection();
    lan.Run(async ctx =>
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync("局域网访问需要 HTTPS。请使用网关的 HTTPS 地址。");
    });
});
foreach (string path in new[] { "/", "/index.html" })
    app.MapMethods(path, [HttpMethods.Get, HttpMethods.Head], (HttpContext ctx) =>
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Content(page, "text/html; charset=utf-8");
    });
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = x => x.Context.Response.Headers.CacheControl = "no-cache" });
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
app.MapGet("/gateway-info", (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    var secret = app.Configuration["Gateway:AccessToken"];
    var entries = app.Configuration.GetSection("Gateway:AllowedTargets").Get<string[]>() ?? [];
    bool allowed = Gateway.AllowsSession(ctx, secret, entries, app.Configuration.GetSection("Gateway:AllowedClientNetworks").Get<string[]>() ?? []);
    bool requiresToken = !string.IsNullOrEmpty(secret);
    var targets = allowed && !requiresToken ? Gateway.ConfiguredTargets(entries).Distinct().Select(t => t.ToString()).ToArray() : [];
    return Results.Json(new { requiresToken, allowed, targets });
});
Gateway.MapSessions(app);
SessionTransfer.Map(app);
app.Run();
