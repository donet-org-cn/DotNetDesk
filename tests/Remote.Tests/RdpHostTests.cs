using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Remote.Core;
using Remote.Host;
using Remote.Web;
using SimdSkia.Imaging;
using Xunit;

namespace Remote.Tests;

public partial class RdpHostTests
{
    private const string Invitation = "ABCDEF0123456789ABCD";

    private sealed class Desktop : IHostDesktop
    {
        private byte[] frame = new byte[320 * 240 * 4];
        internal ConcurrentQueue<HostInput> Events { get; } = new();
        internal bool Released { get; private set; }
        internal TestClipboard Text { get; } = new();
        public IHostClipboard Clipboard => Text;
        internal ConcurrentQueue<byte[]> Samples { get; } = new();
        internal int AudioOpens;
        internal volatile bool Paused;
        public bool IsPaused => Paused;
        internal Func<bool, Exception?>? CaptureFault;
        public IHostAudio OpenAudio(int rate)
        { Assert.Equal(44100, rate); Interlocked.Increment(ref AudioOpens); return new TestAudio(Samples); }
        internal string? Pasted;
        public int Width => 320;
        public int Height => 240;
        public ReadOnlySpan<byte> Capture(bool force, out Area region)
        {
            if (CaptureFault?.Invoke(force) is { } error) throw error;
            region = new(0, 0, Width, Height);
            return Volatile.Read(ref frame);
        }
        public void Input(ReadOnlySpan<HostInput> events)
        {
            foreach (var input in events)
            {
                Events.Enqueue(input);
                if (input is { Type: HostInput.ScanCode, Flags: 0, A: 0x2f }) Pasted = Text.Value;
            }
        }
        public void ReleaseInput() => Released = true;
        public void Dispose() { }
        internal void Color(int x, int y, uint bgra)
        {
            var next = (byte[])frame.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(next.AsSpan(4 * (y * Width + x)), bgra);
            Volatile.Write(ref frame, next);
        }
    }

    [Fact]
    public async Task LockedDesktopKeepsTheSessionAndDropsInputUntilAFullFrameResumes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)); var token = timeout.Token;
        var identity = new HostIdentity(IPAddress.Loopback);
        var reports = new ConcurrentQueue<string>();
        var frames = new ConcurrentQueue<bool>();
        var desktop = new Desktop { Paused = true };
        desktop.CaptureFault = full =>
        {
            frames.Enqueue(full);
            return desktop.Paused ? new InvalidOperationException("A paused desktop must not be captured.") : null;
        };
        var server = Server(listener, identity, (_, _) => Task.FromResult(true), _ => desktop, token, report: reports.Enqueue);
        await using var client = Client(listener, identity, Invitation, audio: true);
        var run = client.RunAsync(token);

        async Task WaitForPixel(int x, int y, byte red, byte green, byte blue)
        {
            while (true)
            {
                using var patch = client.Screen.TakePatch();
                if (patch != null && x >= patch.Area.X && y >= patch.Area.Y &&
                    x < patch.Area.X + patch.Area.Width && y < patch.Area.Y + patch.Area.Height)
                {
                    var rgb = patch.Pixels.GetRowSpan(y - patch.Area.Y)[(4 * (x - patch.Area.X))..];
                    if (rgb[0] == red && rgb[1] == green && rgb[2] == blue) return;
                }
                await Task.Delay(15, token);
            }
        }

        try
        {
            await client.Ready.WaitAsync(token);
            await WaitForPixel(2, 67, 105, 212, 203); // Static waiting card, no desktop pixels.
            client.Send(new(InputKind.Move, 11, 9));
            client.Send(new(InputKind.Clipboard, Text: "discard this while locked"));
            await Task.Delay(250, token);
            Assert.Empty(frames);
            Assert.Empty(desktop.Events);
            Assert.Empty(desktop.Text.Writes);
            Assert.Equal(0, desktop.AudioOpens);
            Assert.False(run.IsCompleted);

            desktop.Color(0, 0, 0x00449871);
            desktop.Paused = false;
            await WaitForPixel(0, 0, 0x44, 0x98, 0x71);
            Assert.True(frames.TryPeek(out bool full) && full);
            client.Send(new(InputKind.Move, 43, 25));
            while (desktop.Events.IsEmpty || desktop.AudioOpens == 0) await Task.Delay(15, token);
            Assert.DoesNotContain(desktop.Events, input => input.A == 11);
            Assert.Empty(desktop.Text.Writes);

            desktop.Paused = true;
            await WaitForPixel(2, 67, 105, 212, 203);
            Assert.True(desktop.Released);
            desktop.Color(0, 0, 0x00cc2255);
            desktop.Paused = false;
            await WaitForPixel(0, 0, 0xcc, 0x22, 0x55);
            Assert.Equal(2, reports.Count(x => x.Contains("正在等待登录或解锁")));
            Assert.Equal(2, reports.Count(x => x.Contains("桌面已恢复")));
        }
        finally { client.Stop(); }
        await run; await server.WaitAsync(token);
    }

    private sealed class TestAudio(ConcurrentQueue<byte[]> samples) : IHostAudio
    {
        public byte[]? ReadPacket() => samples.TryDequeue(out var b) ? b : null;
        public void Dispose() { }
    }

    private sealed class TestClipboard : IHostClipboard
    {
        internal string? Value, Changed;
        internal ConcurrentQueue<string> Writes { get; } = new();
        internal IReadOnlyList<LocalClipboardFile>? LocalFiles;
        internal ClipboardFileOffer? VirtualFiles;
        public bool SupportsFiles => true;
        internal bool Busy;
        public bool TryReadChange(out string? text, out IReadOnlyList<LocalClipboardFile>? files)
        { files = Interlocked.Exchange(ref LocalFiles, null); text = Interlocked.Exchange(ref Changed, null); return text != null || files != null; }
        public bool TryWrite(string text) { if (Volatile.Read(ref Busy)) return false; Writes.Enqueue(text); Volatile.Write(ref Value, text); return true; }
        public bool TryWriteFiles(ClipboardFileOffer files) { Volatile.Write(ref VirtualFiles, files); return true; }
    }

    private static RemoteSession Client(TcpListener listener, HostIdentity identity, string password, bool audio = false,
        int width = 320, int height = 240) =>
        RemoteSession.Create(new()
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Width = width, Height = height,
            CertificateSha256 = identity.Fingerprint, User = "share", Password = password, Audio = audio
        });

    private static Task<ShareResult> Server(
        TcpListener listener, HostIdentity identity, Func<IPAddress, CancellationToken, Task<bool>> approve,
        Func<ClientDesktop, IHostDesktop> open, CancellationToken token, Action<TcpClient>? accepted = null,
        Action<string>? report = null) => Task.Run(async () =>
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        accepted?.Invoke(peer);
        byte[] digest = SHA256.HashData(Encoding.Unicode.GetBytes(Invitation));
        return await new RdpShareSession(peer, identity, value => HostRdpWire.VerifyCode(value, digest), false,
            (source, ct) => approve(source.Address, ct), open, () => { }, report).Run(token);
    });

    [Fact]
    public async Task TemporaryCaptureFailureRetriesAFullFrameWithoutAnotherLogin()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new HostIdentity(IPAddress.Loopback);
        var attempts = new ConcurrentQueue<bool>();
        var desktop = new Desktop { CaptureFault = full =>
        {
            attempts.Enqueue(full);
            return attempts.Count <= 2 ? new IOException("temporary display failure") : null;
        }};
        desktop.Color(0, 0, 0x00e15522);
        int approvals = 0;
        var server = Server(listener, identity, (_, _) => { approvals++; return Task.FromResult(true); },
            _ => desktop, timeout.Token);
        await using var client = Client(listener, identity, Invitation);
        var run = client.RunAsync(timeout.Token);
        try
        {
            await client.Ready.WaitAsync(timeout.Token);
            while (true)
            {
                using var patch = client.Screen.TakePatch();
                if (patch?.Area is { X: 0, Y: 0 } && patch.Pixels.GetRowSpan(0)[0] == 0xe1) break;
                await Task.Delay(10, timeout.Token);
            }
            Assert.Equal(new[] { true, true, true }, attempts.Take(3));
            Assert.Equal(1, approvals);
        }
        finally { client.Stop(); }
        await run; await server.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData(false, "0x0000112F", 6)]
    [InlineData(true, "0x00000009", 1)]
    public async Task DisplayFailureReachesTheClientAndHostBeforeTeardown(bool accessRevoked, string code, int expectedAttempts)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new HostIdentity(IPAddress.Loopback);
        const string detail = "test display is unavailable";
        int attempts = 0;
        var desktop = new Desktop { CaptureFault = _ =>
        {
            Interlocked.Increment(ref attempts);
            return accessRevoked ? new UnauthorizedAccessException(detail) : new IOException(detail);
        }};
        var reports = new ConcurrentQueue<string>();
        var server = Server(listener, identity, (_, _) => Task.FromResult(true), _ => desktop, timeout.Token, report: reports.Enqueue);
        await using var client = Client(listener, identity, Invitation);
        var run = client.RunAsync(timeout.Token);
        await client.Ready.WaitAsync(timeout.Token);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => run);
        Assert.Contains(code, error.Message);
        Assert.Contains("等待首帧", error.Message);
        await server.WaitAsync(timeout.Token);
        Assert.Equal(expectedAttempts, attempts);
        Assert.Contains(reports, line => line.Contains(detail));
        Assert.True(desktop.Released);
    }

    [Fact]
    public async Task SharesOnlyAfterApprovalAndSendsIncrementalPixelsAndControls()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var token = timeout.Token;
        var identity = new HostIdentity(IPAddress.Loopback);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new Desktop(); desktop.Color(0, 0, 0x00e15522);
        bool opened = false;
        var server = Server(listener, identity, (address, ct) =>
        {
            Assert.True(IPAddress.IsLoopback(address));
            requested.TrySetResult(); return consent.Task.WaitAsync(ct);
        }, settings =>
        {
            Assert.Equal(new ClientDesktop(320, 240, 32, 1), settings);
            opened = true; return desktop;
        }, token);
        await using var client = Client(listener, identity, Invitation);
        var task = client.RunAsync(token);
        try
        {
            await requested.Task.WaitAsync(token);
            Assert.False(opened);
            Assert.False(client.Ready.IsCompleted);
            Assert.Null(client.Screen.TakePatch());
            consent.SetResult(true);
            await client.Ready.WaitAsync(token);
            Assert.Equal((320, 240), client.Screen.Size);

            async Task<Area> WaitPixel(int x, int y, uint expected)
            {
                while (true)
                {
                    using var patch = client.Screen.TakePatch();
                    if (patch != null && x >= patch.Area.X && x < patch.Area.X + patch.Area.Width &&
                        y >= patch.Area.Y && y < patch.Area.Y + patch.Area.Height &&
                        BinaryPrimitives.ReadUInt32LittleEndian(patch.Pixels.GetRowSpan(y - patch.Area.Y)[(4 * (x - patch.Area.X))..]) == expected)
                        return patch.Area;
                    await Task.Delay(10, token);
                }
            }
            await WaitPixel(0, 0, 0xff2255e1);
            desktop.Color(137, 67, 0x006638c0);
            var delta = await WaitPixel(137, 67, 0xffc03866);
            Assert.True(delta.Width <= 120 && delta.Height <= 32);

            client.Send(new(InputKind.Button, 95, 91, 0, true));
            client.Send(new(InputKind.Button, 95, 91, 0, false));
            client.Send(new(InputKind.Wheel, 95, 91, -120));
            client.Send(new(InputKind.Key, Code: 0x148, Down: true));
            client.Send(new(InputKind.Key, Code: 0x148, Down: false));
            client.Send(new(InputKind.Text, Text: "中"));
            while (desktop.Events.Count < 7) await Task.Delay(10, token);
            Assert.Equal(new HostInput[]
            {
                new(0x8001, 0x9000, 95, 91), new(0x8001, 0x1000, 95, 91), new(0x8001, 0x388, 95, 91),
                new(4, 0x100, 0x48, 0), new(4, 0x8100, 0x48, 0), new(5, 0, '中', 0), new(5, 0x8000, '中', 0)
            }, desktop.Events);
        }
        finally { client.Stop(); }
        await task;
        Assert.Equal(ShareResult.Disconnected, await server.WaitAsync(token));
        Assert.True(desktop.Released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidPasswordAndLocalRefusalCannotReachTheDesktop(bool validPassword)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)); var token = timeout.Token;
        var identity = new HostIdentity(IPAddress.Loopback);
        int asked = 0;
        var server = Server(listener, identity, (_, _) => { asked++; return Task.FromResult(false); },
            _ => throw new InvalidOperationException("Denied sessions must not create a screen capture."), token);
        await using var client = Client(listener, identity, validPassword ? Invitation : "incorrect");
        var task = client.RunAsync(token);
        var error = await Assert.ThrowsAsync<IOException>(() => client.Ready.WaitAsync(token));
        Assert.Contains("0x00000007", error.Message);
        await Assert.ThrowsAsync<IOException>(() => task);
        Assert.Equal(validPassword ? ShareResult.Declined : ShareResult.InvalidInvitation, await server.WaitAsync(token));
        Assert.Equal(validPassword ? 1 : 0, asked);
        Assert.Null(client.Screen.TakePatch());
    }

    [Fact]
    public async Task WebGatewayReceivesScreenAudioAndClipboardAndForwardsMouseAndPaste()
    {
        using var target = new TcpListener(IPAddress.Loopback, 0); target.Start();
        using var frontend = new TcpListener(IPAddress.Loopback, 0); frontend.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var token = deadline.Token;
        var identity = new HostIdentity(IPAddress.Loopback);
        var desktop = new Desktop(); desktop.Color(0, 0, 0x003c8af1);
        var host = Server(target, identity, (_, _) => Task.FromResult(true), _ => desktop, token);
        using var local = new TcpClient();
        await local.ConnectAsync((IPEndPoint)frontend.LocalEndpoint, token);
        using var accepted = await frontend.AcceptTcpClientAsync(token);
        using var browser = WebSocket.CreateFromStream(local.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        using var gateway = WebSocket.CreateFromStream(accepted.GetStream(), true, null, Timeout.InfiniteTimeSpan);
        int port = ((IPEndPoint)target.LocalEndpoint).Port;
        var serving = Gateway.Serve(gateway, null, [$"127.0.0.1:{port}"], token);
        byte[] connect = JsonSerializer.SerializeToUtf8Bytes(new { type = "connect", protocol = "rdp", host = "127.0.0.1", port,
            user = "share", password = Invitation, pin = identity.Fingerprint, audio = true, width = 320, height = 240 });
        await browser.SendAsync(connect.AsMemory(), WebSocketMessageType.Text, true, token);
        byte[] message = new byte[65536];
        var ready = await browser.ReceiveAsync(message.AsMemory(), token);
        Assert.Equal(WebSocketMessageType.Text, ready.MessageType);
        using (var json = JsonDocument.Parse(message.AsMemory(0, ready.Count))) Assert.Equal("ready", json.RootElement.GetProperty("type").GetString());
        while (true)
        {
            int count = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                part = await browser.ReceiveAsync(message.AsMemory(count), token);
                Assert.Equal(WebSocketMessageType.Binary, part.MessageType);
                count += part.Count;
            } while (!part.EndOfMessage);
            Assert.Equal(320, BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(1)));
            Assert.Equal(240, BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(3)));
            await browser.SendAsync("{\"type\":\"ack\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
            if (message[0] != 1 || BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(5)) != 0) continue;
            using var bitmap = PngCodec.Decode(message.AsSpan(13, count - 13));
            if (BinaryPrimitives.ReadUInt32LittleEndian(bitmap.GetRowSpan(0)) == 0xfff18a3c) break;
        }
        await browser.SendAsync("{\"type\":\"move\",\"x\":23,\"y\":17}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        while (desktop.Events.IsEmpty) await Task.Delay(10, token);
        Assert.Equal(new HostInput(0x8001, 0x800, 23, 17), Assert.Single(desktop.Events));
        byte[] paste = JsonSerializer.SerializeToUtf8Bytes(new { type = "paste", text = "来自网页\r\n🌟" });
        await browser.SendAsync(paste.AsMemory(), WebSocketMessageType.Text, true, token);
        while (Volatile.Read(ref desktop.Pasted) == null) await Task.Delay(5, token);
        Assert.Equal("来自网页\r\n🌟", desktop.Pasted);
        Volatile.Write(ref desktop.Text.Changed, "来自远端\r\n🔊");
        byte[] tone = Enumerable.Range(0, 3528).Select(i => (byte)(i % 251)).ToArray();
        desktop.Samples.Enqueue(tone);
        bool gotText = false, gotAudio = false;
        while (!gotText || !gotAudio)
        {
            int total = 0;
            ValueWebSocketReceiveResult part;
            do { part = await browser.ReceiveAsync(message.AsMemory(total), token); total += part.Count; } while (!part.EndOfMessage);
            if (part.MessageType == WebSocketMessageType.Text)
            {
                using var json = JsonDocument.Parse(message.AsMemory(0, total));
                if (json.RootElement.GetProperty("type").GetString() != "clipboard") continue;
                Assert.Equal("来自远端\r\n🔊", json.RootElement.GetProperty("text").GetString()); gotText = true;
            }
            else if (message[0] == 2)
            {
                Assert.Equal(44100, BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(1)));
                Assert.Equal(new byte[] { 2, 16 }, message[5..7]); Assert.Equal(tone, message[7..total]); gotAudio = true;
            }
            else await browser.SendAsync("{\"type\":\"ack\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        }
        await browser.SendAsync("{\"type\":\"close\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        var close = await browser.ReceiveAsync(message.AsMemory(), token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        await serving;
        Assert.Equal(ShareResult.Disconnected, await host);
    }

    [Theory]
    [InlineData(320, 240)]
    [InlineData(800, 600)]
    public async Task EmptyClientInfoPasswordOpensIsolatedPromptThenRequiresConsentBeforeDesktop(int width, int height)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var token = timeout.Token;
        var identity = new HostIdentity(IPAddress.Loopback);
        var consent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new Desktop();
        TcpClient? peer = null;
        var server = Server(listener, identity, (_, ct) => { asked.TrySetResult(); return consent.Task.WaitAsync(ct); },
            _ => { opened.TrySetResult(); return desktop; }, token, p => peer = p);
        await using var client = Client(listener, identity, "", true, width, height);
        var run = client.RunAsync(token);
        try
        {
            await client.Ready.WaitAsync(token);
            Assert.Equal((width, height), client.Screen.Size);
            client.Send(new(InputKind.Button, 5, 6, 0, true));
            client.Send(new(InputKind.Clipboard, Text: "should not reach the desktop"));
            Assert.False(asked.Task.IsCompleted);
            client.Send(new(InputKind.Text, Text: Invitation.ToLowerInvariant()));
            client.Send(Keyboard.Key("Enter", null, true));
            await asked.Task.WaitAsync(token);
            Assert.False(opened.Task.IsCompleted);
            Assert.Null(desktop.Text.Value);
            Assert.Equal(0, desktop.AudioOpens);
            Assert.Empty(desktop.Events);
            int queued = peer!.Available;
            client.Send(new(InputKind.Button, 19, 23, 0, true));
            client.Send(new(InputKind.Button, 19, 23, 0, false));
            client.Send(new(InputKind.Text, Text: new string('e', 100)));
            while (peer.Available < queued + 384) await Task.Delay(5, token);
            consent.SetResult(true);
            await opened.Task.WaitAsync(token);
            while (Volatile.Read(ref desktop.AudioOpens) == 0) await Task.Delay(5, token);
            Assert.Equal((desktop.Width, desktop.Height), client.Screen.Size);
            Assert.DoesNotContain(desktop.Events, e => e.Type == HostInput.Mouse && e.A == 19);
        }
        finally { client.Stop(); }
        await run;
        Assert.Equal(ShareResult.Disconnected, await server);
    }

    [Theory]
    [InlineData("")]
    [InlineData("00000000000000000000")]
    public void IncorrectInteractiveInvitationCannotRequestApproval(string entered)
    {
        var digest = SHA256.HashData(Encoding.Unicode.GetBytes(Invitation));
        using var prompt = new InvitationPrompt(false, value => HostRdpWire.VerifyCode(value, digest));
        var keys = entered.Select(c => new HostInput(HostInput.Unicode, 0, c, 0)).ToArray();
        prompt.Input(keys); Assert.Equal(InvitationState.Missing, prompt.State);
        prompt.Input([new(HostInput.ScanCode, 0, 28, 0)]); Assert.Equal(InvitationState.Invalid, prompt.State);
    }

    [Theory]
    [InlineData(5, 44100)]
    [InlineData(6, 44100)]
    [InlineData(8, 44100)]
    [InlineData(8, 48000)]
    [InlineData(6, 22050)]
    public void SoundNegotiationDeliversExactPcmInLegacyAndWave2Packets(int version, int rate)
    {
        var outgoing = new Queue<byte[]>();
        var server = new HostSoundChannel(outgoing.Enqueue);
        AudioBlock? played = null;
        var receiver = new SoundChannel(server.Process, samples => played = samples);
        server.Start();
        var formats = outgoing.Dequeue();
        // Restrict the receiver to the requested fallback, or reverse the advertised list
        // to verify the returned format number when all three rates are supported.
        var matched = Enumerable.Range(0, 3).Select(i => formats.AsSpan(24 + i * 18, 18).ToArray())
            .Where(f => rate == 44100 || BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(4)) == rate).Reverse().ToArray();
        formats = [.. formats.AsSpan(0, 24), .. matched.SelectMany(f => f)];
        BinaryPrimitives.WriteUInt16LittleEndian(formats.AsSpan(2), (ushort)(formats.Length - 4));
        BinaryPrimitives.WriteUInt16LittleEndian(formats.AsSpan(18), (ushort)matched.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(formats.AsSpan(21), (ushort)version);
        receiver.Process(formats);
        var training = outgoing.Dequeue();
        Assert.Equal(6, training[0]);
        receiver.Process(training);
        byte[] pcm = Enumerable.Range(0, rate / 50 * 4).Select(i => unchecked((byte)(i * 13))).ToArray();
        byte[] silence = new byte[pcm.Length];
        server.Wave(silence, rate);
        Assert.Empty(outgoing);
        server.Wave(pcm, rate);
        Assert.Equal(version < 8 ? 2 : 1, outgoing.Count);
        Assert.Equal(version < 8 ? 2 : 13, outgoing.Peek()[0]);
        while (outgoing.TryDequeue(out var packet)) receiver.Process(packet);
        Assert.NotNull(played);
        Assert.Equal(pcm, played.Data);
        Assert.Equal((rate, 2, 16), (played.Rate, played.Channels, played.Bits));
        for (int i = 0; i < 5; i++)
        {
            played = null;
            server.Wave(silence, rate);
            while (outgoing.TryDequeue(out var trailing)) receiver.Process(trailing);
            Assert.Equal(silence, played?.Data);
        }
        for (int i = 0; i < 200; i++) server.Wave(silence, rate);
        Assert.Empty(outgoing);
        byte[] quiet = new byte[pcm.Length];
        quiet[^2] = 1;
        server.Wave(quiet, rate);
        while (outgoing.TryDequeue(out var resumed)) receiver.Process(resumed);
        Assert.Equal(quiet, played?.Data);
    }

    [Fact]
    public async Task ClipboardAndSoundTravelBothWaysThroughNegotiatedChannels()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)); var token = timeout.Token;
        var identity = new HostIdentity(IPAddress.Loopback); var desktop = new Desktop();
        var server = Server(listener, identity, (_, _) => Task.FromResult(true), _ => desktop, token);
        await using var client = Client(listener, identity, Invitation, true);
        var run = client.RunAsync(token);
        try
        {
            await client.Ready.WaitAsync(token);
            string text = "中文 🌏\r\n" + new string('字', 4200);
            Volatile.Write(ref desktop.Text.Busy, true);
            client.Send(new(InputKind.Paste, Text: text));
            // The host can receive Ctrl before its clipboard can be opened. V must wait for the actual contents.
            while (desktop.Events.IsEmpty) await Task.Delay(5, token);
            Assert.Null(desktop.Pasted);
            Volatile.Write(ref desktop.Text.Busy, false);
            while (Volatile.Read(ref desktop.Pasted) == null) await Task.Delay(5, token);
            Assert.Equal(text, desktop.Pasted);
            Volatile.Write(ref desktop.Text.Changed, "主屏复制\r\n😀" + text);
            string? copied;
            while ((copied = client.TakeClipboard()) == null) await Task.Delay(5, token);
            Assert.Equal("主屏复制\r\n😀" + text, copied);
            var samples = Enumerable.Range(0, 3528).Select(i => unchecked((byte)(i * 37))).ToArray();
            desktop.Samples.Enqueue(samples);
            AudioBlock? result;
            while (!client.TryReadAudio(out result)) await Task.Delay(5, token);
            Assert.Equal((44100, 2, 16), (result!.Rate, result.Channels, result.Bits));
            Assert.Equal(samples, result.Data);
        }
        finally { client.Stop(); }
        await run;
        Assert.Equal(ShareResult.Disconnected, await server);
    }

    [Theory]
    [InlineData(2560, 1600, 2560, 1600, 2560, 1600)]
    [InlineData(1366, 768, 3840, 2160, 1366, 768)]
    [InlineData(2560, 1600, 1280, 800, 1280, 800)]
    [InlineData(3840, 2160, 1920, 1200, 1920, 1080)]
    public void CapturePreservesNativePixelsAndReducedAspect(int w, int h, int rw, int rh, int targetW, int targetH)
    {
        Assert.Equal((targetW, targetH), new ClientDesktop(rw, rh, 32, 1).Fit(w, h));
        Assert.Equal((rw, rh), Remote.Desktop.SessionWindow.DisplayRequest(new(rw, rh)));
    }

    [Fact]
    public async Task VirtualClipboardFilesUseTheOfferedFileAndPermitSeekInBothDirections()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)); var token = timeout.Token;
        var identity = new HostIdentity(IPAddress.Loopback); var desktop = new Desktop();
        var server = Server(listener, identity, (_, _) => Task.FromResult(true), _ => desktop, token);
        await using var client = Client(listener, identity, Invitation);
        var run = client.RunAsync(token);
        var dir = Directory.CreateTempSubdirectory("dotnetdesk-files-");
        string path = Path.Combine(dir.FullName, "双向文件.bin");
        try
        {
            byte[] content = new byte[300013]; new Random(127).NextBytes(content); await File.WriteAllBytesAsync(path, content, token);
            var file = LocalClipboardFile.FromFile(path);
            await client.Ready.WaitAsync(token);
            while (!client.CanPasteFiles) await Task.Delay(5, token);
            client.Send(new(InputKind.PasteFiles, Files: [file]));
            while (Volatile.Read(ref desktop.Text.VirtualFiles) == null) await Task.Delay(5, token);
            var selection = desktop.Text.VirtualFiles!;
            Assert.Equal(file.Name, Assert.Single(selection.Files.Items).Name);
            var stream = new RemoteFileStream(selection, selection.Files.Items[0]);
            stream.Seek(-250003, 2, 0);
            var tail = new byte[250003]; stream.Read(tail, tail.Length, 0);
            Assert.Equal(content[^tail.Length..], tail);
            if (OperatingSystem.IsWindows())
            {
                var ole = new WindowsFileDataObject(selection);
                var formats = new FORMATETC[3];
                Assert.Equal(0, ole.EnumFormatEtc(DATADIR.DATADIR_GET).Next(3, formats, new int[1]));
                Assert.Equal(0, ole.QueryGetData(ref formats[1]));
                formats[1].lindex = 0;
                ole.GetData(ref formats[1], out var medium);
                try
                {
                    var native = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                    native.Stat(out var stat, 0); Assert.Equal(file.Name, stat.pwcsName); Assert.Equal(content.LongLength, stat.cbSize);
                    var first = new byte[content.Length]; native.Read(first, first.Length, 0);
                    Assert.Equal(content, first);
                }
                finally { Marshal.Release(medium.unionmember); }
            }
            Volatile.Write(ref desktop.Text.LocalFiles, [file]);
            while (client.RemoteFiles?.Items.Count != 1) await Task.Delay(5, token);
            var remote = client.RemoteFiles!;
            Assert.Equal(file.Name, remote.Items[0].Name);
            Assert.Equal(content, await client.ReadRemoteFile(remote.Revision, remote.Items[0].Index, 0, content.Length, false, token));
            Assert.False(selection.IsCurrent());
        }
        finally { client.Stop(); await run; await server; File.Delete(path); dir.Delete(); }
    }

    [Fact]
    public void PlanarEncodingPreservesOpaqueColorsAndFallsBackWhenOutputIsTooSmall()
    {
        const int width = 120, height = 17;
        byte[] source = new byte[width * height * 4], encoded = new byte[source.Length];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var pixel = source.AsSpan((y * width + x) * 4);
                pixel[0] = (byte)(210 - y * 13); pixel[1] = (byte)(x < 45 ? 240 - y * 9 : 25 + y);
                pixel[2] = (byte)(20 + y * 11);
            }
        int size = HostBitmaps.EncodePlanar(source, width, 0, 0, width, height, encoded);
        Assert.InRange(size, 1, source.Length / 4);
        var rgba = new uint[width * height];
        RdpPlanar.Decode(encoded.AsSpan(0, size), width, height, rgba);
        for (int i = 0; i < rgba.Length; i++)
        {
            int p = i * 4;
            Assert.Equal(0xff000000u | (uint)source[p] << 16 | (uint)source[p + 1] << 8 | source[p + 2], rgba[i]);
        }
        Assert.Equal(0, HostBitmaps.EncodePlanar(source, width, 0, 0, width, height, encoded.AsSpan(0, 2)));
    }

    [Fact]
    public void HighDpiSinglePixelStrokesSurviveEveryNativeBitmapUpdate()
    {
        const int width = 2560, height = 1440;
        var image = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                image[i] = (byte)((x & 1) * 255); image[i + 1] = (byte)((y & 1) * 255); image[i + 2] = (byte)(x ^ y);
            }
        using var memory = new MemoryStream();
        using var tiles = new HostBitmaps(width, height, 32, true, new HostRdpWire(memory));
        tiles.Frame(image, true, CancellationToken.None);
        long bytes = memory.Length;
        tiles.Frame(image, false, CancellationToken.None);
        Assert.Equal(bytes, memory.Length);
        using var output = new FrameBuffer(); output.Resize(width,height);
        var decoder = new RdpBitmap(output);
        memory.Position = 0;
        while (memory.Position < bytes)
        {
            var r = new Reader(Transport.ReadMcs(memory)); r.Take(6);
            var pdu = new Reader(r.Take(r.PerLength()));
            int total = pdu.U16(); pdu.Take(10); Assert.Equal(total, pdu.U16());
            Assert.Equal(2, pdu.U8()); pdu.Take(3); Assert.Equal(1, pdu.U16());
            var count = pdu; Assert.Equal(1, count.U16());
            decoder.Update(ref pdu); Assert.Equal(0,pdu.Left);
        }
        using var patch = output.TakePatch()!;
        Assert.Equal(new Area(0,0,width,height),patch.Area);
        for (int y = 0; y < height; y++)
        {
            var row = patch.Pixels.GetRowSpan(y);
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4, p = x * 4;
                if (row[p] != image[i + 2] || row[p + 1] != image[i + 1] || row[p + 2] != image[i] || row[p + 3] != 255)
                    Assert.Fail($"Pixel mismatch at ({x}, {y}).");
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CroppedBitmapsUpdateOnlyTheirDesktopAreaAndIgnorePadding(bool planar)
    {
        const int width = 109, height = 67;
        using var wire = new MemoryStream();
        using var tiles = new HostBitmaps(width, height, 32, planar, new HostRdpWire(wire));
        var frame = new byte[width * height * 4];
        tiles.Frame(frame, true, default);
        long initial = wire.Length;
        for (int at = 3; at < frame.Length; at += 4) frame[at] = 255;
        tiles.Frame(frame, false, default);
        Assert.Equal(initial, wire.Length);
        var region = new Area(32, 27, 77, 40);
        byte[] patch = new byte[region.Width * region.Height * 4];
        for (int i = 0; i < patch.Length; i += 4)
        {
            patch[i] = (byte)(1 + i % 251);
            patch[i + 2] = (byte)(i / 4);
        }
        tiles.Frame(patch, region, false, default);
        long end = wire.Length;
        Assert.True(end > initial);
        tiles.Frame(patch, region, false, default);
        for (int row = 0; row < region.Height; row++)
            patch.AsSpan(row * region.Width * 4, region.Width * 4).CopyTo(frame.AsSpan(4 * ((region.Y + row) * width + region.X)));
        tiles.Frame(frame, false, default);
        Assert.Equal(end, wire.Length);
        tiles.Frame(frame, true, default);
        Assert.True(wire.Length > end);
        using var decoded = new FrameBuffer();
        decoded.Resize(width, height);
        decoded.TakePatch()?.Dispose();
        var decoder = new RdpBitmap(decoded);
        wire.Position = initial;
        while (wire.Position < end)
        {
            var envelope = new Reader(Transport.ReadMcs(wire)); envelope.Take(6);
            var pdu = new Reader(envelope.Take(envelope.PerLength())); pdu.Take(18);
            Assert.Equal(1, pdu.U16()); decoder.Update(ref pdu);
        }
        using var changed = decoded.TakePatch()!;
        Assert.Equal(region, changed.Area);
        for (int y = 0; y < region.Height; y++)
        {
            var row = changed.Pixels.GetRowSpan(y);
            for (int x = 0; x < region.Width; x++)
            {
                int at = (y * region.Width + x) * 4;
                Assert.Equal(patch[at + 2], row[x * 4]);
                Assert.Equal(patch[at], row[x * 4 + 2]);
            }
        }
    }

    [Theory]
    [InlineData(41, 133)]
    [InlineData(133, 41)]
    [InlineData(197, 13)]
    [InlineData(1, 64)]
    public void ScaledDamageIncludesBothBilinearNeighbors(int source, int target)
    {
        int[] positions = Enumerable.Range(0, target).Select(i =>
            (int)(Math.Clamp((2L * i + 1) * source * 128 / target - 128, 0, (source - 1L) * 256) >> 8)).ToArray();
        for (int x = 0; x < source; x++)
        {
            var (start, end) = X11FrameSource.OutputRange(positions, x, x + 1);
            for (int i = 0; i < target; i++)
                Assert.Equal(positions[i] <= x && Math.Min(source - 1, positions[i] + 1) >= x, i >= start && i < end);
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void OneChangedPixelHasOnePixelOnTheWire(int depth)
    {
        const int w = 71, h = 37, x = 62, y = 30;
        using var wire = new MemoryStream();
        using var tiles = new HostBitmaps(w, h, depth, true, new HostRdpWire(wire));
        var pixels = new byte[w * h * 4];
        tiles.Frame(pixels, true, default);
        long baseline = wire.Position;
        if (depth == 16)
        {
            for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 7; pixels[i + 1] = 3; pixels[i + 2] = 7; }
            tiles.Frame(pixels, false, default);
            Assert.Equal(baseline, wire.Position);
        }
        pixels[4 * (y * w + x)] = 0xf8;
        tiles.Frame(pixels, false, default);
        wire.Position = baseline;
        var mcs = new Reader(Transport.ReadMcs(wire)); mcs.Take(6);
        var pdu = new Reader(mcs.Take(mcs.PerLength())); pdu.Take(18);
        Assert.Equal(1, pdu.U16()); Assert.Equal(1, pdu.U16());
        Assert.Equal(x, pdu.U16()); Assert.Equal(y, pdu.U16());
        Assert.Equal(x, pdu.U16()); Assert.Equal(y, pdu.U16());
        Assert.Equal(1, pdu.U16()); Assert.Equal(1, pdu.U16());
        Assert.Equal(wire.Length, wire.Position);
    }

    [Fact]
    public void FastInputPreservesExtendedKeysUnicodeAndCoordinates()
    {
        Span<HostInput> events = stackalloc HostInput[4];
        Assert.Equal(4, HostInput.Fast(16, [2, 72, 3, 72, 0x20, 0, 8, 4, 0, 5, 0, 0x81, 0x2d, 0x4e], events));
        Assert.Equal(new HostInput(4, 0x100, 72, 0), events[0]);
        Assert.Equal(new HostInput(4, 0x8100, 72, 0), events[1]);
        Assert.Equal(new HostInput(0x8001, 0x800, 4, 5), events[2]);
        Assert.Equal(new HostInput(5, 0x8000, '中', 0), events[3]);
    }
}
