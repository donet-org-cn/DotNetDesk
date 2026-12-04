using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using Remote.Core;
using Remote.Host;
using Xunit;

namespace Remote.Tests;

public partial class RdpHostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedDriveOverRdpListsDownloadsAndHonorsClientWriteAccess(bool writable)
    {
        string root = Directory.CreateTempSubdirectory("remote-host-drive-").FullName;
        string folder = Directory.CreateDirectory(Path.Combine(root, "共享")).FullName;
        string hostFolder = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(folder, "目录")).FullName;
        var bytes = RandomNumberGenerator.GetBytes(380_031);
        await File.WriteAllBytesAsync(Path.Combine(nested, "input.bin"), bytes);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25)); var ct = stop.Token;
        var devices = Channel.CreateUnbounded<(SharedDrive Drive, bool Added)>();
        var auth = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback),
            new() { UseFixedPassword = true, Password = SavedPassword.Create(Fixed) }, _ => new Desktop(),
            (d, added) => devices.Writer.TryWrite((d, added)));
        var host = server.Run((_, token) => { requested.TrySetResult(); return auth.Task.WaitAsync(token); }, _ => { }, _ => { }, ct);
        await using var client = RemoteSession.Create(new() { Host = "127.0.0.1", Port = server.Endpoint.Port, User = "share",
            Password = Fixed, CertificateSha256 = server.Fingerprint, SharedDirectory = folder, ShareWritable = writable, Width = 320, Height = 240 });
        try
        {
            var run = client.RunAsync(ct); await requested.Task.WaitAsync(ct);
            Assert.False(devices.Reader.TryRead(out _)); Assert.False(client.DriveReady);
            auth.SetResult(true); var announced = await devices.Reader.ReadAsync(ct); Assert.True(announced.Added);
            var d = announced.Drive;
            Assert.Contains("Share", d.ToString());
            var folders = new List<SharedFile>(); await foreach (var entry in d.Entries("", ct)) folders.Add(entry);
            var child = Assert.Single(folders);
            Assert.Equal(("目录", true, 0L), (child.Name, child.Directory, child.Size));
            Assert.True(child.Modified > 0);
            var files = new List<SharedFile>(); await foreach (var entry in d.Entries(@"\目录", ct)) files.Add(entry);
            var input = Assert.Single(files);
            Assert.Equal(("input.bin", false, (long)bytes.Length), (input.Name, input.Directory, input.Size));
            string saved = Path.Combine(hostFolder, "received.bin");
            await d.Download(@"\目录", "input.bin", saved, ct);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(saved, ct));
            async Task Put(string name, byte[] body) { using var stream = new MemoryStream(body); await d.Upload(@"\目录", name, stream, ct); }
            if (writable)
            {
                await Put("上传.bin", bytes);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(nested, "上传.bin"), ct));
                await Put("empty.bin", []); Assert.Equal(0, new FileInfo(Path.Combine(nested, "empty.bin")).Length);
                await Assert.ThrowsAsync<DriveStatus>(() => Put("input.bin", [1, 2, 3]));
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(nested, "input.bin"), ct));
                using var interrupted = new BrokenUpload();
                await Assert.ThrowsAsync<IOException>(() => d.Upload(@"\目录", "broken.bin", interrupted, ct));
                Assert.False(File.Exists(Path.Combine(nested, "broken.bin")));
            }
            else
            {
                var error = await Assert.ThrowsAsync<DriveStatus>(() => Put("上传.bin", bytes));
                Assert.Equal(0xc0000022u, error.Status);
            }
            Assert.Empty(Directory.GetFiles(nested, "*.part"));
            client.Stop(); await run; var removed = await devices.Reader.ReadAsync(ct);
            Assert.False(removed.Added); Assert.Same(d, removed.Drive);
            await Assert.ThrowsAsync<IOException>(() => d.Download(@"\目录", "input.bin", saved, ct));
        }
        finally { stop.Cancel(); await host; Directory.Delete(root, true); }
    }

    private sealed class BrokenUpload : MemoryStream
    {
        private bool sent;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent) throw new IOException("Simulated source failure");
            sent = true; buffer.Span[0] = 0x42; return ValueTask.FromResult(1);
        }
    }

    [Fact]
    public async Task DriveRequestsTerminateWirePathsAndUseEmptyDispositionBuffer()
    {
        // The managed client also accepts unterminated paths, so check the native wire layout explicitly.
        string root = Directory.CreateTempSubdirectory("remote-host-drive-wire-").FullName;
        try
        {
            SharedDrive? announced = null; DriveChannel? client = null;
            bool sawDirectory = false, sawDelete = false, sawRename = false; int opens = 0;
            using var host = new HostDriveChannel(new(IPAddress.Loopback, 1400), message =>
            {
                var r = new Reader(message); r.U16();
                if (r.U16() == 0x4952)
                {
                    r.Take(12); uint major = r.U32(); r.U32();
                    if (major == 0 || major == 12)
                    {
                        if (major == 0) { r.Take(28); opens++; } else { r.Take(5); sawDirectory = true; }
                        int length = (int)r.U32(); if (major == 12) r.Take(23);
                        byte[] path = r.Take(length).ToArray();
                        Assert.True(length >= 2 && path[^1] == 0 && path[^2] == 0);
                    }
                    else if (major == 6)
                    {
                        uint kind = r.U32(), length = r.U32(); r.Take(24);
                        if (kind == 13) { Assert.Equal(0u, length); Assert.Equal(0, r.Left); sawDelete = true; }
                        if (kind == 10)
                        {
                            Assert.Equal((int)length, r.Left); r.Take(2); int size = checked((int)r.U32());
                            byte[] destination = r.Take(size).ToArray();
                            Assert.True(size >= 2 && destination[^1] == 0 && destination[^2] == 0);
                            Assert.Equal(0, r.Left); sawRename = true;
                        }
                    }
                }
                client!.Process(message);
            }, (drive, added) => { if (added) announced = drive; });
            using var local = new DriveChannel(root, true, host.Process); client = local; host.Start();
            Assert.NotNull(announced);
            await foreach (var _ in announced.Entries("", CancellationToken.None)) Assert.Fail("Expected an empty directory");
            using var broken = new BrokenUpload();
            await Assert.ThrowsAsync<IOException>(() => announced.Upload("", "file.bin", broken, CancellationToken.None));
            Assert.Empty(Directory.GetFileSystemEntries(root));
            await announced.Upload("", "renamed.bin", Stream.Null, CancellationToken.None);
            Assert.True(opens >= 2 && sawDirectory && sawDelete && sawRename);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task TwoClientsThatBothAnnounceDeviceOneKeepSeparateSharedDirectories()
    {
        string root = Directory.CreateTempSubdirectory("remote-host-two-drives-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var ct = stop.Token;
        var added = Channel.CreateUnbounded<SharedDrive>();
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback),
            new() { UseFixedPassword = true, Password = SavedPassword.Create(Fixed), AutoAccept = true }, _ => new Desktop(),
            (drive, present) => { if (present) added.Writer.TryWrite(drive); });
        Task host = server.Run((_, _) => throw new InvalidOperationException(), _ => { }, _ => { }, ct);
        RemoteSession Mount(string name)
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "same.txt"), name);
            return RemoteSession.Create(new() { Host = "127.0.0.1", Port = server.Endpoint.Port, User = "share", Password = Fixed,
                CertificateSha256 = server.Fingerprint, SharedDirectory = folder, Width = 320, Height = 240, Audio = false });
        }
        await using var first = Mount("first"); await using var second = Mount("second");
        try
        {
            var a = first.RunAsync(ct); var da = await added.Reader.ReadAsync(ct);
            var b = second.RunAsync(ct); var db = await added.Reader.ReadAsync(ct);
            Assert.Equal(da.Id, db.Id); Assert.NotEqual(da.ToString(), db.ToString());
            string one = Path.Combine(root, "one.txt"), two = Path.Combine(root, "two.txt");
            await Task.WhenAll(da.Download("", "same.txt", one, ct), db.Download("", "same.txt", two, ct));
            Assert.Equal("first", await File.ReadAllTextAsync(one, ct)); Assert.Equal("second", await File.ReadAllTextAsync(two, ct));
            first.Stop(); await a;
            await db.Download("", "same.txt", two, ct); Assert.Equal("second", await File.ReadAllTextAsync(two, ct));
            second.Stop(); await b;
        }
        finally { stop.Cancel(); await host; Directory.Delete(root, true); }
    }
}
