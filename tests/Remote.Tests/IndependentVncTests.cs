using System.Net;
using System.Net.Sockets;
using Remote.Core;
using RemoteViewing.Vnc;
using RemoteViewing.Vnc.Server;
using Xunit;

namespace Remote.Tests;

public class IndependentVncTests
{
    private sealed class TestDesktop : IVncFramebufferSource
    {
        private readonly VncFramebuffer image = new("Fixture", 64, 48);
        public TestDesktop() { image.SetPixel(0, 0, 0xcd5a31); }
        public VncFramebuffer Capture() => image;
    }

    [Fact]
    public async Task RemoteViewingPasswordPixelsAndBidirectionalClipboard()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        await using var client = RemoteSession.Create(new()
        {
            Protocol = DesktopProtocol.Vnc,
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Password = "viewtest",
            Audio = false
        });
        var connection = client.RunAsync(ct);
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        var server = new VncServerSession();
        var click = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clip = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.SetFramebufferSource(new TestDesktop());
        server.PasswordProvided += (_, e) => e.Accept("viewtest".ToCharArray());
        server.PointerChanged += (_, e) => { if (e.PressedButtons != 0) click.TrySetResult((e.X, e.Y)); };
        server.KeyChanged += (_, e) => { if (e.Pressed) key.TrySetResult(e.Keysym); };
        server.RemoteClipboardChanged += (_, e) => clip.TrySetResult(e.Contents);
        try
        {
            server.Connect(tcp.GetStream(), new VncServerSessionOptions { AuthenticationMethod = AuthenticationMethod.Password });
            await client.Ready.WaitAsync(ct);
            while (true)
            {
                using var p = client.Screen.TakePatch();
                if (p?.Area is { X: 0, Y: 0 } && p.Pixels.GetRowSpan(0)[0] == 0xcd)
                {
                    Assert.Equal(new byte[] { 0xcd, 0x5a, 0x31, 255 }, p.Pixels.GetRowSpan(0)[..4].ToArray());
                    break;
                }
                if (connection.IsCompleted) await connection;
                await Task.Delay(8, ct);
            }
            client.Send(new(InputKind.Button, 12, 15, 0, true));
            client.Send(Keyboard.Key("KeyQ", "q", true));
            client.Send(new(InputKind.Clipboard, Text: "from-client"));
            Assert.Equal((12, 15), await click.Task.WaitAsync(ct));
            Assert.Equal('q', await key.Task.WaitAsync(ct));
            Assert.Equal("from-client", await clip.Task.WaitAsync(ct));
            server.SendLocalClipboardChange("from-server");
            string? remote;
            while ((remote = client.TakeClipboard()) == null) await Task.Delay(8, ct);
            Assert.Equal("from-server", remote);
        }
        finally { client.Stop(); server.Close(); }
        await connection.WaitAsync(ct);
    }
}
