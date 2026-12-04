using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Remote.Core;
using Remote.Web;
using Xunit;

namespace Remote.Tests;

public class GatewayTests
{
    [Theory]
    [InlineData(" 192.0.2.10:3389 ", 5900, "192.0.2.10:3389")]
    [InlineData("192.0.2.10：5900", 3389, "192.0.2.10:5900")]
    [InlineData("Desktop.Example.", 3389, "desktop.example:3389")]
    [InlineData("bücher.example:3391", null, "xn--bcher-kva.example:3391")]
    [InlineData("[2001:0db8::1]:5900", 3389, "[2001:db8::1]:5900")]
    [InlineData("2001:db8::1", 5900, "[2001:db8::1]:5900")]
    [InlineData("[::1]", 3389, "[::1]:3389")]
    public void ComparesAndConnectsUsingTheSameEndpoint(string value, int? port, string expected)
    {
        Assert.True(RemoteEndpoint.TryParse(value, port, out var parsed));
        Assert.Equal(expected, parsed.ToString());
        Assert.Contains(parsed, Gateway.ConfiguredTargets([expected]));
        Assert.DoesNotContain(parsed, Gateway.ConfiguredTargets(["invalid entry", expected + "0"]));
    }
    [Theory]
    [InlineData("host:0", 3389)]
    [InlineData("host:65536", 3389)]
    [InlineData("host", null)]
    [InlineData("[host]:3389", 3389)]
    [InlineData("[::1]:oops", 3389)]
    [InlineData("192.0.2.10:abc", 3389)]
    [InlineData("desktop.example/path", 3389)]
    [InlineData("rdp://name@desktop.example:3389/", 3389)]
    [InlineData("127.1", 3389)]
    public void RejectsMalformedOrAmbiguousEndpoints(string address, int? port) =>
        Assert.False(RemoteEndpoint.TryParse(address, port, out _));
    [Theory]
    [InlineData("192.0.2.17:3390")]
    [InlineData("vnc.example:5907")]
    [InlineData("[2001:db8::12]:3311")]
    public void WildcardAllowsUnlistedEndpointsAndKeepsConcreteSuggestions(string address)
    {
        const string suggested = "desktop.example:3389";
        Assert.True(RemoteEndpoint.TryParse(address, null, out var target));
        Assert.True(RemoteEndpoint.TryParse(suggested, null, out var known));
        string[] open = [suggested, " * "];
        Assert.True(Gateway.AllowsTarget(open, target));
        Assert.Equal(known, Assert.Single(Gateway.ConfiguredTargets(open)));
        Assert.False(Gateway.AllowsTarget([suggested, "*.example:5907"], target));
        Assert.True(Gateway.AllowsTarget([suggested], known));
    }
    [Theory]
    [InlineData("https", "192.0.2.1:5443", " wss://192.0.2.1:5443")]
    [InlineData("https", "[::1]:5443", " wss://[::1]:5443")]
    [InlineData("http", "localhost:5081", " ws://localhost:5081")]
    [InlineData("https", "host.invalid;other", "")]
    public void MobileWebSocketPolicyNamesOnlyTheServingOrigin(string scheme, string host, string expected)
    {
        var request = new DefaultHttpContext().Request; request.Scheme = scheme; request.Host = new HostString(host);
        Assert.Equal(expected, Gateway.WebSocketOrigin(request));
    }
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WebSocketUpgradeAndExtendedConnectBothReachGatewayAuthentication(int major)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12)); var ct = deadline.Token;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(san.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration["Gateway:AccessToken"] = "fixture-token";
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint =>
        { endpoint.Protocols = HttpProtocols.Http1AndHttp2; endpoint.UseHttps(cert); }));
        await using var app = builder.Build();
        app.UseWebSockets();
        Gateway.MapSessions(app);
        await app.StartAsync(ct);
        try
        {
            var uri = new Uri(app.Urls.Single());
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", uri.GetLeftPart(UriPartial.Authority));
            socket.Options.HttpVersion = major == 1 ? HttpVersion.Version11 : HttpVersion.Version20;
            socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            using var http = new HttpMessageInvoker(new SocketsHttpHandler { UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, leaf, _, _) =>
                    leaf != null && leaf.GetCertHashString(HashAlgorithmName.SHA256) == cert.GetCertHashString(HashAlgorithmName.SHA256) } });
            await socket.ConnectAsync(new UriBuilder(uri) { Scheme = "wss", Path = "/session" }.Uri, http, ct);
            await socket.SendAsync("{\"type\":\"connect\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
            var buffer = new byte[4096];
            var part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            using var message = JsonDocument.Parse(buffer.AsMemory(0, part.Count));
            Assert.Equal("gateway_token_required", message.RootElement.GetProperty("code").GetString());
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);
        }
        finally { await app.StopAsync(ct); }
    }
    [Fact]
    public void OptionalTokenAcceptsClipboardWhitespaceAndPreservesConfiguredSecrets()
    {
        Gateway.CheckAccessToken(null, null);
        Gateway.CheckAccessToken("fixture-token", "\uFEFF  fixture-token\r\n");
        Gateway.CheckAccessToken(" fixture-token ", " fixture-token ");
        Assert.Equal("gateway_token_required", Assert.Throws<Gateway.TokenException>(() => Gateway.CheckAccessToken("fixture-token", "\uFEFF\r\n")).Code);
        Assert.Equal("gateway_token_invalid", Assert.Throws<Gateway.TokenException>(() => Gateway.CheckAccessToken(" fixture-token ", "fixture-token")).Code);
        Assert.Equal("gateway_token_invalid", Assert.Throws<Gateway.TokenException>(() => Gateway.CheckAccessToken("fixture-token", "FIXTURE-TOKEN")).Code);
    }

    [Theory]
    [InlineData("::ffff:192.0.2.42", "https", "desktop.example:3389", true)]
    [InlineData("2001:db8:1::20", "https", "desktop.example:3389", true)]
    [InlineData("198.51.100.42", "https", "desktop.example:3389", false)]
    [InlineData("192.0.2.42", "http", "desktop.example:3389", false)]
    [InlineData("192.0.2.42", "https", null, false)]
    [InlineData("192.0.2.42", "https", "*", true)]
    [InlineData("198.51.100.42", "https", "*", false)]
    [InlineData("192.0.2.42", "http", "*", false)]
    public void TokenlessLanRequiresAnAuthorizedHttpsPeerAndConfiguredTargets(string peer, string scheme, string? entry, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("gateway.example", 5443);
        context.Request.Scheme = scheme;
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Headers["X-Forwarded-For"] = "192.0.2.42";
        string[] targets = entry == null ? [] : [entry];
        Assert.Equal(expected, Gateway.AllowsSession(context, null, targets, ["192.0.2.0/24", "2001:db8:1::/64"]));
        Assert.False(Gateway.AllowsSession(context, null, targets, []));
        Assert.False(Gateway.AllowsSession(context, null, targets, ["invalid"]));
    }

    [Fact]
    public void LoopbackHttpRequiresBothALocalPeerAndALocalHost()
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("localhost", 5081);
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        Assert.True(Gateway.IsLocalRequest(context));
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.8");
        Assert.False(Gateway.IsLocalRequest(context));
        context.Request.Host = new HostString("192.0.2.8", 5081);
        context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        Assert.False(Gateway.IsLocalRequest(context));
    }

    [Fact]
    public void WebSocketOriginMustMatchSchemeHostAndPort()
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = "https"; request.Host = new HostString("desk.example", 5443);
        request.Headers.Origin = "https://desk.example:5443"; Assert.True(Gateway.SameOrigin(request));
        request.Headers.Origin = "http://desk.example:5443"; Assert.False(Gateway.SameOrigin(request));
        request.Headers.Origin = "https://desk.example"; Assert.False(Gateway.SameOrigin(request));
        request.Headers.Origin = "https://other.example:5443"; Assert.False(Gateway.SameOrigin(request));
        Assert.False(Gateway.IsLocalName("localhost.example")); Assert.True(Gateway.IsLocalName("[::1]"));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task UntrustedRdpCertificateReachesBrowserBeforeAuthentication(bool interactive, bool pasted, bool anyTarget)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=desk.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        using var target = new TcpListener(IPAddress.Loopback, 0); target.Start();
        using var frontend = new TcpListener(IPAddress.Loopback, 0); frontend.Start();
        using var browserTcp = new TcpClient();
        await browserTcp.ConnectAsync((IPEndPoint)frontend.LocalEndpoint, token);
        using var gatewayTcp = await frontend.AcceptTcpClientAsync(token);
        using var browser = WebSocket.CreateFromStream(browserTcp.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        using var gateway = WebSocket.CreateFromStream(gatewayTcp.GetStream(), true, null, Timeout.InfiniteTimeSpan);
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        string entry = $"127.0.0.1:{targetPort}";
        var serve = Gateway.Serve(gateway, null, anyTarget ? ["*", "desktop.example:3389"] : [entry], token);
        var connect = JsonSerializer.SerializeToUtf8Bytes(new { type = "connect", protocol = "rdp", host = pasted ? entry : "127.0.0.1",
            port = pasted ? 3389 : targetPort, certificatePrompt = interactive });
        await browser.SendAsync(connect.AsMemory(), WebSocketMessageType.Text, true, token);
        using var peer = await target.AcceptTcpClientAsync(token);
        var transport = peer.GetStream();
        await transport.ReadExactlyAsync(new byte[19], token);
        await transport.WriteAsync(Convert.FromHexString("030000130ED000000000000200080002000000"), token);
        using var tls = new SslStream(transport);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            Assert.Equal(0, await tls.ReadAsync(new byte[1], token));
        }
        catch (Exception e) when (e is AuthenticationException or IOException) { }
        byte[] bytes = new byte[8192];
        var frame = await browser.ReceiveAsync(bytes.AsMemory(), token);
        Assert.True(frame.EndOfMessage); Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
        using var json = JsonDocument.Parse(bytes.AsMemory(0, frame.Count));
        var message = json.RootElement;
        string actual = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (interactive)
        {
            Assert.Equal("certificate", message.GetProperty("type").GetString());
            var warning = message.GetProperty("certificate");
            Assert.Equal("desk.test", warning.GetProperty("name").GetString());
            Assert.Equal(actual, warning.GetProperty("fingerprint").GetString());
            Assert.Contains("不匹配", warning.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, warning.GetProperty("previousFingerprint").ValueKind);
        }
        else
        {
            Assert.Equal("error", message.GetProperty("type").GetString());
            Assert.Contains(actual, message.GetProperty("message").GetString());
        }
        var close = await browser.ReceiveAsync(bytes.AsMemory(), token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        await serve.WaitAsync(token);
    }
}
