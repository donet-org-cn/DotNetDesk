using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Remote.Core;
using Remote.Host;
using Xunit;

namespace Remote.Tests;

public partial class RdpHostTests
{
    private const string Fixed = "大小写 aA+#1!";

    private static RemoteSession Connect(AssistanceServer server, string password) => RemoteSession.Create(new()
    {
        Host = "127.0.0.1", Port = server.Endpoint.Port, Width = 320, Height = 240, Audio = false,
        CertificateSha256 = server.Fingerprint, User = "share", Password = password
    });

    [Fact]
    public void HandoffRequiresAnUnlockedRemoteSessionAndTheSameVacantConsole()
    {
        var active = new WindowsConsoleHandoff.Snapshot(7, 2, 0, true, true, true, true);
        var disconnected = active with { State = 4, Remote = false };
        Assert.Null(WindowsConsoleHandoff.Unavailable(active));
        Assert.Null(WindowsConsoleHandoff.Unavailable(active, 2));
        Assert.Null(WindowsConsoleHandoff.Unavailable(disconnected, 2, afterDisconnect: true));
        Assert.NotNull(WindowsConsoleHandoff.Unavailable(disconnected, afterDisconnect: true));
        Assert.NotNull(WindowsConsoleHandoff.Unavailable(active, 2, afterDisconnect: true));
        Assert.NotNull(WindowsConsoleHandoff.Unavailable(disconnected));
        Assert.NotNull(WindowsConsoleHandoff.Unavailable(active with { Remote = false }));
        foreach (var changed in new[] { active with { Console = 3 }, active with { Console = 7 },
            active with { Source = 0 }, active with { Console = uint.MaxValue }, active with { EmptyConsole = false },
            active with { Unlocked = false }, active with { InputDesktop = false } })
        {
            Assert.NotNull(WindowsConsoleHandoff.Unavailable(changed, 2));
            Assert.NotNull(WindowsConsoleHandoff.Unavailable(changed with { State = 4 }, 2, afterDisconnect: true));
        }
    }

    [Fact]
    public void OuterDisconnectOnlyTriggersOnceAndAnInterveningLockCancelsTheRequest()
    {
        var request = new ConsoleHandoffRequest(2);
        Assert.False(request.OnSessionChange(15)); // Desktop ready.
        Assert.True(request.OnSessionChange(4));
        Assert.False(request.OnSessionChange(4));
        Assert.False(request.Canceled);
        foreach (int reason in new[] { 1, 2, 3, 5, 6, 7, 11 })
        {
            var canceled = new ConsoleHandoffRequest(2);
            Assert.False(canceled.OnSessionChange(reason));
            Assert.False(canceled.OnSessionChange(4));
            Assert.True(canceled.Canceled);
        }
        Assert.False(request.OnSessionChange(7));
        Assert.False(request.OnSessionChange(8)); // Unlock cannot restore a revoked authorization.
        Assert.True(request.Canceled);
    }

    [Fact]
    public async Task FixedPasswordListenerServesTheSameEndpointWhenTheDesktopReturns()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = new HostSettings { UseFixedPassword = true, Password = SavedPassword.Create(Fixed), AutoAccept = true };
        int available = 0, opened = 0;
        var desktop = new Desktop();
        desktop.Color(0, 0, 0x00e15522);
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback), settings, _ =>
        {
            Interlocked.Increment(ref opened);
            if (Volatile.Read(ref available) == 0) throw new UnauthorizedAccessException("outer session disconnected");
            return desktop;
        });
        var host = server.Run((_, _) => throw new InvalidOperationException(), _ => { }, _ => { }, stop.Token);
        try
        {
            await using (var disconnected = Connect(server, Fixed))
            {
                var error = await Assert.ThrowsAsync<IOException>(() => disconnected.RunAsync(stop.Token));
                Assert.Contains("0x00000009", error.Message);
                Assert.Null(disconnected.Screen.TakePatch());
            }
            Volatile.Write(ref available, 1);
            await using (var invalid = Connect(server, "incorrect"))
                await Assert.ThrowsAsync<IOException>(() => invalid.RunAsync(stop.Token));
            Assert.Equal(1, opened);
            await using var reconnected = Connect(server, Fixed);
            var run = reconnected.RunAsync(stop.Token);
            await reconnected.Ready.WaitAsync(stop.Token);
            while (true)
            {
                using var patch = reconnected.Screen.TakePatch();
                if (patch?.Area is { X: 0, Y: 0 } && patch.Pixels.GetRowSpan(0)[0] == 0xe1) break;
                await Task.Delay(10, stop.Token);
            }
            reconnected.Send(new(InputKind.Move, 22, 17));
            while (desktop.Events.IsEmpty) await Task.Delay(10, stop.Token);
            Assert.Equal(2, opened);
            reconnected.Stop(); await run.WaitAsync(stop.Token);
        }
        finally { stop.Cancel(); await host; }
    }

    [Fact]
    public void FixedPasswordAndPreferencesSurviveRestartWithoutSavingPlaintext()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        try
        {
            var defaults = HostSettings.Load(path);
            Assert.False(defaults.AutoAccept); Assert.False(defaults.UseFixedPassword); Assert.False(defaults.AutoConsoleHandoff);
            var options = defaults with { Password = SavedPassword.Create(Fixed), UseFixedPassword = true,
                AutoAccept = true, AutoConsoleHandoff = true, MaxConnections = 3 };
            options.Save(path);
            var restored = HostSettings.Load(path);
            Assert.True(restored.AutoAccept && restored.UseFixedPassword && restored.AutoConsoleHandoff);
            Assert.Equal(3, restored.MaxConnections);
            Assert.True(restored.Password!.Matches(Encoding.Unicode.GetBytes(Fixed)));
            Assert.False(restored.Password.Matches(Encoding.Unicode.GetBytes(Fixed.ToLowerInvariant())));
            Assert.DoesNotContain("aA+#1!", File.ReadAllText(path));
            (options with { Password = SavedPassword.Create("changed!") }).Save(path);
            Assert.False(HostSettings.Load(path).Password!.Matches(Encoding.Unicode.GetBytes(Fixed)));
            Assert.True(HostSettings.Load(path).AutoConsoleHandoff);
            (restored with { AutoConsoleHandoff = false }).Save(path);
            Assert.False(HostSettings.Load(path).AutoConsoleHandoff);
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }

    [Fact]
    public async Task FixedPasswordAllowsConcurrentControlRejectsExcessAndReusesFreedSlot()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var ct = stop.Token;
        var settings = new HostSettings { UseFixedPassword = true, Password = SavedPassword.Create(Fixed), AutoAccept = true, MaxConnections = 2 };
        var desktops = new ConcurrentQueue<Desktop>(); var changes = new ConcurrentQueue<HostActivity>();
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback), settings,
            _ => { var desktop = new Desktop(); desktops.Enqueue(desktop); return desktop; });
        int asked = 0;
        Task host = server.Run((_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(false); }, changes.Enqueue, _ => { }, ct);
        await using var first = Connect(server, Fixed); await using var second = Connect(server, Fixed);
        try
        {
            await using (var wrong = Connect(server, Fixed.ToLowerInvariant()))
                await Assert.ThrowsAsync<IOException>(() => wrong.RunAsync(ct));
            Assert.Empty(desktops);
            using var stalled = new TcpClient();
            await stalled.ConnectAsync(server.Endpoint, ct);
            var a = first.RunAsync(ct); var b = second.RunAsync(ct);
            await Task.WhenAll(first.Ready, second.Ready).WaitAsync(ct);
            first.Send(new(InputKind.Move, 42, 47)); second.Send(new(InputKind.Move, 51, 52));
            while (desktops.Count(x => !x.Events.IsEmpty) != 2) await Task.Delay(10, ct);
            Assert.Contains(changes, x => x.Connected == 2);
            await using (var excess = Connect(server, Fixed))
                await Assert.ThrowsAsync<IOException>(() => excess.RunAsync(ct));
            Assert.Equal(2, desktops.Count); Assert.False(b.IsCompleted);
            first.Stop(); await a.WaitAsync(ct);
            while (changes.Last().Connected != 1) await Task.Delay(10, ct);
            await using var next = Connect(server, Fixed);
            var c = next.RunAsync(ct); await next.Ready.WaitAsync(ct);
            second.Send(new(InputKind.Move, 70, 70));
            while (!desktops.Any(d => d.Events.Any(e => e.A == 70))) await Task.Delay(10, ct);
            Assert.Equal(3, desktops.Count); Assert.Equal(0, asked);
            stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(5));
            try { await Task.WhenAll(b, c); } catch (IOException) { }
            Assert.All(desktops, d => Assert.True(d.Released)); Assert.Equal(0, changes.Last().Connected);
        }
        finally { stop.Cancel(); await host; }
    }

    [Fact]
    public async Task ManualRequestsCanBeDecidedIndependentlyIncludingFromTheSameIp()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25)); var ct = stop.Token;
        var decisions = Channel.CreateUnbounded<(IPEndPoint End, TaskCompletionSource<bool> Choice)>();
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback),
            new() { UseFixedPassword = true, Password = SavedPassword.Create(Fixed) }, _ => new Desktop());
        Task host = server.Run(async (source, token) =>
        {
            var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await decisions.Writer.WriteAsync((source, choice), token); return await choice.Task.WaitAsync(token);
        }, _ => { }, _ => { }, ct);
        await using var first = Connect(server, Fixed); await using var second = Connect(server, Fixed);
        try
        {
            var a = first.RunAsync(ct); var one = await decisions.Reader.ReadAsync(ct);
            var b = second.RunAsync(ct); var two = await decisions.Reader.ReadAsync(ct);
            Assert.NotEqual(one.End.Port, two.End.Port);
            two.Choice.SetResult(true); await second.Ready.WaitAsync(ct); Assert.False(first.Ready.IsCompleted);
            one.Choice.SetResult(false); await Assert.ThrowsAsync<IOException>(() => a);
            Assert.False(b.IsCompleted); second.Stop(); await b.WaitAsync(ct);
        }
        finally { stop.Cancel(); await host; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PasteSignsInThroughClipboardWithoutWritingThePasswordToTheApprovedDesktop(bool fixedMode)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25)); var ct = stop.Token;
        var changes = new ConcurrentQueue<HostActivity>(); var desktop = new Desktop();
        var approved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback),
            new() { UseFixedPassword = fixedMode, Password = fixedMode ? SavedPassword.Create(Fixed) : null },
            _ => { Interlocked.Increment(ref opens); return desktop; });
        var host = server.Run((_, token) => { approved.TrySetResult(); return release.Task.WaitAsync(token); }, changes.Enqueue, _ => { }, ct);
        string password = fixedMode ? Fixed : changes.Last().Code!;
        await using var client = Connect(server, "");
        try
        {
            var run = client.RunAsync(ct); await client.Ready.WaitAsync(ct);
            client.Send(new(InputKind.Clipboard, Text: "unrelated selection"));
            client.Send(new(InputKind.Paste, Text: password)); client.Send(Keyboard.Key("Enter", null, true));
            await approved.Task.WaitAsync(ct);
            Assert.Equal(0, opens); Assert.Null(desktop.Text.Value); Assert.Empty(desktop.Events);
            release.SetResult(true);
            while (!changes.Any(x => x.Connected == 1)) await Task.Delay(10, ct);
            client.Send(new(InputKind.Clipboard, Text: password));
            client.Send(new(InputKind.Paste, Text: "已登录之后的剪贴板"));
            while (desktop.Pasted == null) await Task.Delay(10, ct);
            Assert.Equal("已登录之后的剪贴板", desktop.Pasted); Assert.DoesNotContain(password, desktop.Text.Writes);
            if (!fixedMode)
            {
                Assert.NotEqual(password, changes.Last().Code);
                await using var replay = Connect(server, password);
                await Assert.ThrowsAsync<IOException>(() => replay.RunAsync(ct));
            }
            client.Stop(); await run.WaitAsync(ct);
        }
        finally { stop.Cancel(); await host; }
    }

    [Fact]
    public void LoginPasteWaitsForShortcutAndPreservesEnterWhileDataIsInFlight()
    {
        var messages = new List<byte[]>(); string? submitted = null;
        using var prompt = new InvitationPrompt(true, bytes => { submitted = Encoding.Unicode.GetString(bytes); return true; });
        var channel = new ClipboardChannel(messages.Add, _ => throw new InvalidOperationException());
        channel.StartServer(true, prompt.Paste);
        byte[] formatList = new byte[44]; formatList[0] = 2; formatList[4] = 36; formatList[8] = 13;
        channel.Process(formatList); Assert.DoesNotContain(messages, p => p[0] == 4);
        prompt.Input([new(4, 0, 0x2a, 0), new(4, 0x100, 0x52, 0), new(4, 0x8000, 0x2a, 0), new(4, 0, 28, 0)], channel.RequestLoginPaste);
        Assert.Single(messages, p => p[0] == 4); Assert.Null(submitted);
        byte[] payload = Encoding.Unicode.GetBytes(Fixed + "\0");
        byte[] response = new byte[8 + payload.Length]; response[0] = 5; response[2] = 1; response[4] = (byte)payload.Length;
        payload.CopyTo(response, 8); channel.Process(response);
        Assert.Equal(Fixed, submitted); Assert.Equal(InvitationState.Accepted, prompt.State);
    }

    [Fact]
    public void DisconnectReleasesOnlyKeysAndButtonsNoOtherControllerHolds()
    {
        var shared = new SharedHostInput(); var inject = new List<HostInput>();
        bool Send(HostInput e) { inject.Add(e); return true; }
        var a = new SharedHostInput.Session(shared, Send); var b = new SharedHostInput.Session(shared, Send);
        HostInput ctrl = new(4, 0, 0x1d, 0), button = new(HostInput.Mouse, 0x9000, 50, 60);
        a.Input([ctrl, button]); b.Input([ctrl, button]); a.Release(true);
        Assert.Single(inject, e => e == ctrl); Assert.Single(inject, e => e.Flags == 0x9000);
        Assert.DoesNotContain(inject, e => e.Flags is 0x8000 or 0x1000);
        b.Release(true);
        Assert.Contains(ctrl with { Flags = 0x8000 }, inject);
        Assert.Contains(new HostInput(HostInput.Mouse, 0x1000, -1, -1), inject);
    }

    [Fact]
    public async Task InvitationExpiryClosesPendingHandshakesAndKeepsApprovedSession()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var ct = stop.Token;
        var activity = new ConcurrentQueue<HostActivity>();
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback),
            new() { AutoAccept = true }, _ => new Desktop());
        var host = server.Run((_, _) => throw new InvalidOperationException(), activity.Enqueue, _ => { }, ct, TimeSpan.FromSeconds(3));
        using var unused = new TcpClient(); await unused.ConnectAsync(server.Endpoint, ct);
        await using var client = Connect(server, activity.Last().Code!);
        try
        {
            var run = client.RunAsync(ct); await client.Ready.WaitAsync(ct);
            while (activity.Last().Accepting) await Task.Delay(25, ct);
            Assert.Null(activity.Last().Code); Assert.Equal(1, activity.Last().Connected);
            Assert.Equal(0, await unused.GetStream().ReadAsync(new byte[1], ct));
            Assert.False(run.IsCompleted); client.Stop(); await run.WaitAsync(ct); await host.WaitAsync(ct);
        }
        finally { stop.Cancel(); await host; }
    }

    [Fact]
    public void FailedPasteCanBeReplacedWithTypedCaseSensitiveScanCodes()
    {
        using var prompt = new InvitationPrompt(true, bytes => Encoding.Unicode.GetString(bytes) == "aB#!");
        prompt.Input([new(4, 0, 0x1d, 0), new(4, 0, 0x2f, 0), new(4, 0x8000, 0x1d, 0), new(4, 0, 28, 0)], () => false);
        Assert.Equal(InvitationState.Missing, prompt.State);
        prompt.Input([new(4, 0, 0x1e, 0), new(4, 0, 0x2a, 0), new(4, 0, 0x30, 0),
            new(4, 0, 4, 0), new(4, 0, 2, 0), new(4, 0x8000, 0x2a, 0), new(4, 0, 28, 0)]);
        Assert.Equal(InvitationState.Accepted, prompt.State);
    }
}
