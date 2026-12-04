using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;
using Remote.Core;
using Remote.Host;
using Xunit;

namespace Remote.Tests;

public partial class RdpHostTests
{
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class WindowsWebClientFactAttribute : FactAttribute
    {
        public WindowsWebClientFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("DOTNETDESK_TEST_EXPLORER") != "1")
                Skip = "Requires a Windows desktop with WebClient. Set DOTNETDESK_TEST_EXPLORER=1 to run.";
        }
    }

    [WindowsWebClientFact]
    public async Task SharedDrivesAppearInExplorerReadWriteAndDisappearOnDisconnect()
    {
        string root = Directory.CreateTempSubdirectory("dotnetdesk-explorer-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2)); var ct = stop.Token;
        var changes = Channel.CreateUnbounded<(SharedDrive Drive, bool Added, Task Ready)>();
        await using var mounts = new ExplorerDrives(() => { });
        var server = new AssistanceServer(new(IPAddress.Loopback, 0), new(IPAddress.Loopback),
            new() { UseFixedPassword = true, Password = SavedPassword.Create(Fixed), AutoAccept = true }, _ => new Desktop(),
            (drive, added) => changes.Writer.TryWrite((drive, added, added ? mounts.Add(drive) : mounts.Remove(drive))));
        Task host = server.Run((_, _) => throw new InvalidOperationException(), _ => { }, _ => { }, ct);
        RemoteSession Client(string name, bool writable)
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(directory, "来源.txt"), name);
            return RemoteSession.Create(new() { Host = "127.0.0.1", Port = server.Endpoint.Port, User = "share", Password = Fixed,
                CertificateSha256 = server.Fingerprint, SharedDirectory = directory, ShareWritable = writable, Audio = false, Width = 320, Height = 240 });
        }
        async Task<string> NextMount()
        {
            var item = await changes.Reader.ReadAsync(ct); Assert.True(item.Added);
            await item.Ready.WaitAsync(ct); var state = mounts.State(item.Drive); Assert.NotNull(state);
            Assert.True(state.Location != null, state.Error);
            return state.Location;
        }
        await using var a = Client("first", true); await using var b = Client("second", false);
        try
        {
            Task runA = a.RunAsync(ct); string disk = await NextMount();
            Task runB = b.RunAsync(ct); string readOnly = await NextMount();
            Assert.NotEqual(disk, readOnly); Assert.Equal(DriveType.Network, new DriveInfo(disk).DriveType);
            if (OperatingSystem.IsWindows()) Assert.True(await ShellSees(disk, "来源.txt").WaitAsync(ct),
                "Explorer's This PC namespace must contain the drive and enumerate its files.");
            Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(disk, "来源.txt"), ct));
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(readOnly, "来源.txt"), ct));
            var denied = await Record.ExceptionAsync(() => File.WriteAllTextAsync(Path.Combine(readOnly, "denied.txt"), "no", ct));
            Assert.True(denied is UnauthorizedAccessException or IOException);
            Assert.False(File.Exists(Path.Combine(root, "second", "denied.txt")));
            string sub = Directory.CreateDirectory(Path.Combine(disk, "测试 文件夹")).FullName;
            var bytes = RandomNumberGenerator.GetBytes(380_031); string original = Path.Combine(sub, "写入.bin");
            await File.WriteAllBytesAsync(original, bytes, ct);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(root, "first", "测试 文件夹", "写入.bin"), ct));
            File.Move(original, Path.Combine(sub, "改名.bin"));
            string replaced = Path.Combine(sub, "改名.bin");
            await File.WriteAllBytesAsync(replaced, [4, 2], ct);
            Assert.Equal(new byte[] { 4, 2 }, await File.ReadAllBytesAsync(Path.Combine(root, "first", "测试 文件夹", "改名.bin"), ct));
            File.Copy(replaced, Path.Combine(sub, "副本.bin")); File.Delete(replaced);
            Directory.Move(sub, Path.Combine(disk, "已改名")); Directory.Delete(Path.Combine(disk, "已改名"), true);
            Assert.False(Directory.Exists(Path.Combine(root, "first", "已改名")));
            a.Stop(); await runA;
            var removed = await changes.Reader.ReadAsync(ct); Assert.False(removed.Added); await removed.Ready.WaitAsync(ct);
            Assert.DoesNotContain(disk, Environment.GetLogicalDrives());
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(readOnly, "来源.txt"), ct));
            b.Stop(); await runB;
            removed = await changes.Reader.ReadAsync(ct); await removed.Ready.WaitAsync(ct);
            Assert.DoesNotContain(readOnly, Environment.GetLogicalDrives());
        }
        finally { a.Stop(); b.Stop(); stop.Cancel(); await host; Directory.Delete(root, true); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Task<bool> ShellSees(string disk, string expected)
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
                dynamic computer = shell.NameSpace(17); // ssfDRIVES ("This PC")
                dynamic folder = shell.NameSpace(disk);
                try
                {
                    bool found = false;
                    foreach (dynamic item in computer.Items())
                        if (string.Equals((string)item.Path, disk, StringComparison.OrdinalIgnoreCase)) found = true;
                    bool containsFile = false;
                    if (folder is not null)
                        foreach (dynamic item in folder.Items())
                            if (string.Equals((string)item.Path, Path.Combine(disk, expected), StringComparison.OrdinalIgnoreCase))
                                containsFile = true;
                    ready.SetResult(found && containsFile);
                }
                finally { if (folder != null) Marshal.ReleaseComObject(folder); Marshal.ReleaseComObject(computer); Marshal.ReleaseComObject(shell); }
            }
            catch (Exception e) { ready.TrySetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start(); return ready.Task;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplorerDavStreamsFilesAndRevokesOnlyTheDisconnectedShare(bool writable)
    {
        string root = Directory.CreateTempSubdirectory("dotnetdesk-dav-").FullName;
        try
        {
            var bytes = RandomNumberGenerator.GetBytes(381209);
            await File.WriteAllBytesAsync(Path.Combine(root, "中文 %.bin"), bytes);
            SharedDrive? drive = null; DriveChannel? client = null;
            using var host = new HostDriveChannel(new(IPAddress.Loopback, 1123), data => client!.Process(data), (d, added) => { if (added) drive = d; });
            using var local = new DriveChannel(root, writable, host.Process); client = local; host.Start();
            await using var server = await DriveDavServer.Start();
            var a = server.Add(drive!); var b = server.Add(drive!);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = server.Address };
            async Task<HttpResponseMessage> Request(string method, string path, string? body = null, params (string Key, string Value)[] headers)
            {
                using var req = new HttpRequestMessage(new(method), path);
                if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/xml");
                foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
                return await http.SendAsync(req);
            }
            async Task<int> Code(string method, string path, string? body = null, params (string, string)[] headers)
            { using var response = await Request(method, path, body, headers); return (int)response.StatusCode; }
            string listing = a.Href("", true), file = a.Href(@"\中文 %.bin", false), put = a.Href(@"\写入.txt", false);
            using var discovery = await Request("PROPFIND", "/", null, ("Depth", "1"));
            Assert.DoesNotContain(a.Key, await discovery.Content.ReadAsStringAsync());
            Assert.Equal(403, await Code("GET", file, null, ("Origin", "https://example.org")));
            using var dir = await Request("PROPFIND", listing, null, ("Depth", "1"));
            Assert.Equal(207, (int)dir.StatusCode);
            XNamespace d = "DAV:"; var doc = XDocument.Parse(await dir.Content.ReadAsStringAsync());
            Assert.Contains(doc.Descendants(d + "href"), x => x.Value == file);
            using var head = await Request("HEAD", file);
            Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
            Assert.NotNull(head.Headers.ETag);
            Assert.Equal(304, await Code("GET", file, null, ("If-None-Match", head.Headers.ETag!.Tag)));
            using var range = await Request("GET", file, null, ("Range", "bytes=128000-269999"));
            Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
            Assert.Equal(bytes[128000..270000], await range.Content.ReadAsByteArrayAsync());
            Assert.Equal(416, await Code("GET", file, null, ("Range", "bytes=500000-")));
            if (writable)
            {
                Assert.Equal(201, await Code("PUT", put, "before", ("If-None-Match", "*")));
                Assert.Equal(412, await Code("PUT", put, "wrong", ("If-None-Match", "*")));
                const string requestLock = "<lockinfo xmlns='DAV:'><lockscope><exclusive/></lockscope><locktype><write/></locktype></lockinfo>";
                using var locked = await Request("LOCK", put, requestLock);
                Assert.Equal(200, (int)locked.StatusCode); string token = locked.Headers.GetValues("Lock-Token").Single();
                Assert.Equal(423, await Code("PUT", put, "blocked"));
                Assert.Equal(204, await Code("PUT", put, "after", ("If", "(" + token + ")")));
                Assert.Equal(204, await Code("UNLOCK", put, null, ("Lock-Token", token)));
                Assert.Equal("after", File.ReadAllText(Path.Combine(root, "写入.txt")));
                var sub = a.Href(@"\目录", true); Assert.Equal(201, await Code("MKCOL", sub));
                string copy = a.Href(@"\目录\copy.txt", false), moved = a.Href(@"\目录\renamed.txt", false);
                Assert.Equal(403, await Code("MOVE", put, null, ("Destination", b.Href(@"\escape.txt", false))));
                Assert.Equal(201, await Code("COPY", put, null, ("Destination", copy)));
                Assert.Equal(201, await Code("MOVE", copy, null, ("Destination", new Uri(server.Address, moved).AbsoluteUri)));
                Assert.Equal("after", File.ReadAllText(Path.Combine(root, "目录", "renamed.txt")));
                string copied = a.Href(@"\文件夹副本", true);
                Assert.Equal(201, await Code("COPY", sub, null, ("Destination", copied)));
                Assert.Equal("after", File.ReadAllText(Path.Combine(root, "文件夹副本", "renamed.txt")));
                Assert.Equal(403, await Code("COPY", sub, null, ("Destination", sub + "recursive/")));
                Assert.Equal(204, await Code("DELETE", copied));
                Assert.Equal(204, await Code("DELETE", sub)); Assert.False(Directory.Exists(Path.Combine(root, "目录")));
            }
            else
            {
                Assert.Equal(403, await Code("PUT", put, "forbidden")); Assert.Equal(403, await Code("DELETE", file));
                Assert.False(File.Exists(Path.Combine(root, "写入.txt")));
            }
            Assert.Equal(400, await Code("GET", listing + "a%5Cescape"));
            Assert.Empty(Directory.GetFiles(root, "*.part"));
            server.Remove(a); Assert.Equal(404, await Code("GET", file));
            Assert.Equal(bytes, await http.GetByteArrayAsync(b.Href(@"\中文 %.bin", false)));
        }
        finally { Directory.Delete(root, true); }
    }
}
