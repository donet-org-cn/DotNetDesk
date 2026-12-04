using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using Remote.Core;

namespace Remote.Host;

internal sealed record SharedFile(string Name, bool Directory, long Size)
{
    internal long Created { get; init; }
    internal long Modified { get; init; }
    internal uint Attributes { get; init; }
    internal string ETag => $"\"{Modified:x}-{Size:x}\"";
    public override string ToString() => Directory ? $"[目录]  {Name}" : $"{Name}　{Size:N0} B";
}

internal sealed class SharedDrive(HostDriveChannel channel, IPEndPoint source, uint id, string name)
{
    private const int Block = 128 * 1024;
    internal uint Id => id;
    internal string DisplayName => $"{name.TrimEnd(':')} on {source.Address}-{source.Port}";
    public override string ToString() => $"{name}　·　{source}";
    internal static string Child(string directory, string file)
    {
        if (!DriveChannel.SafeName(file) || directory.Length + file.Length >= 32766) throw new IOException("文件名或路径无效。");
        return directory + "\\" + file;
    }
    private Task<byte[]> Request(uint file, uint op, Packet p, CancellationToken ct, uint minor = 0) =>
        channel.Request(this, file, op, minor, p, ct);
    private async Task<uint> Open(string path, uint access, uint disposition, uint options, CancellationToken ct)
    {
        if (path.Length == 0) path = "\\";
        var p = new Packet(); p.U32(access); p.I64(0); p.U32(0); p.U32(7);
        p.U32(disposition); p.U32(options);
        p.U32((uint)(path.Length + 1) * 2); p.Wide(path); p.U16(0);
        var r = new Reader(await Request(0, 0, p, ct).ConfigureAwait(false)); return r.U32();
    }
    private Task Close(uint handle)
    {
        var p = new Packet(); p.Zero(32); return Request(handle, 2, p, CancellationToken.None);
    }

    internal async IAsyncEnumerable<SharedFile> Entries(string directory, [EnumeratorCancellation] CancellationToken ct)
    {
        uint handle = await Open(directory, 0x00100081, 1, 0x21, ct).ConfigureAwait(false);
        try
        {
            bool first = true;
            while (true)
            {
                string pattern = first ? directory + "\\*" : "";
                var p = new Packet(); p.U32(1); p.U8(first ? 1 : 0); p.U32((uint)(pattern.Length + 1) * 2);
                p.Zero(23); p.Wide(pattern); p.U16(0);
                byte[] reply;
                try { reply = await Request(handle, 12, p, ct, 1).ConfigureAwait(false); }
                catch (DriveStatus e) when (e.Status is 0x80000006 or 0xc000000f) { break; }
                first = false;
                var entries = DirectoryPage(reply);
                foreach (var entry in entries) yield return entry;
            }
        }
        finally { await Close(handle).ConfigureAwait(false); }
    }
    private static List<SharedFile> DirectoryPage(byte[] reply)
    {
        var r = new Reader(reply); var page = r.Take(checked((int)r.U32()));
        if (page.IsEmpty) throw new InvalidDataException("客户端返回了空的目录记录。");
        var result = new List<SharedFile>();
        while (!page.IsEmpty)
        {
            var entry = new Reader(page); int next = checked((int)entry.U32()); entry.U32();
            long created = entry.I64(); entry.I64(); long modified = entry.I64(); entry.I64();
            long size = entry.I64(); entry.I64(); uint attr = entry.U32(); int length = checked((int)entry.U32());
            if ((length & 1) != 0) throw new InvalidDataException("客户端文件名长度无效。");
            string file = entry.Wide(length);
            if ((attr & 0x400) == 0 && DriveChannel.SafeName(file) && size >= 0)
                result.Add(new(file, (attr & 16) != 0, size) { Created = created, Modified = modified, Attributes = attr });
            if (next == 0) break;
            if (next < 64 + length || next > page.Length) throw new InvalidDataException("客户端目录记录边界无效。");
            page = page[next..];
        }
        return result;
    }

    private async Task<byte[]> Query(uint handle, uint kind, CancellationToken ct, uint operation = 5)
    {
        var query = new Packet(); query.U32(kind); query.U32(0); query.Zero(24);
        var info = new Reader(await Request(handle, operation, query, ct).ConfigureAwait(false));
        return info.Take(checked((int)info.U32())).ToArray();
    }

    internal async Task<bool> IsReadOnly(CancellationToken ct)
    {
        uint handle = await Open("", 0x00100080, 1, 0x21, ct).ConfigureAwait(false);
        try
        {
            var volume = new Reader(await Query(handle, 5, ct, 10).ConfigureAwait(false));
            return (volume.U32() & 0x80000) != 0;
        }
        finally { await Close(handle).ConfigureAwait(false); }
    }

    internal async Task<SharedFile> Stat(string path, CancellationToken ct)
    {
        uint handle = await Open(path, 0x00100080, 1, 0x20, ct).ConfigureAwait(false);
        try
        {
            var basic = new Reader(await Query(handle, 4, ct).ConfigureAwait(false));
            long created = basic.I64(); basic.I64(); long modified = basic.I64(); basic.I64(); uint attr = basic.U32();
            if ((attr & 0x400) != 0) throw new DriveStatus(0xc0000022);
            bool dir = (attr & 16) != 0;
            long size = dir ? 0 : await FileSize(handle, ct).ConfigureAwait(false);
            return new(path[(path.LastIndexOf('\\') + 1)..], dir, size) { Created = created, Modified = modified, Attributes = attr };
        }
        finally { await Close(handle).ConfigureAwait(false); }
    }

    private async Task<long> FileSize(uint handle, CancellationToken ct)
    {
        var info = new Reader(await Query(handle, 5, ct).ConfigureAwait(false)); info.I64(); long size = info.I64();
        return size >= 0 ? size : throw new InvalidDataException("共享文件长度无效。");
    }

    internal async Task<Stream> OpenRead(string path, CancellationToken ct)
    {
        uint handle = await Open(path, 0x00100081, 1, 0x60, ct).ConfigureAwait(false);
        try { return new RemoteReader(this, handle, await FileSize(handle, ct).ConfigureAwait(false)); }
        catch { await Close(handle).ConfigureAwait(false); throw; }
    }

    private sealed class RemoteReader(SharedDrive drive, uint handle, long length) : Stream
    {
        private long position;
        private int closed;
        public override long Length => length;
        public override bool CanRead => closed == 0;
        public override bool CanSeek => closed == 0;
        public override bool CanWrite => false;
        public override long Position { get => position; set => position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
        public override long Seek(long offset, SeekOrigin origin) => Position = checked(offset + (origin switch
        { SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => length, _ => throw new ArgumentOutOfRangeException(nameof(origin)) }));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(closed != 0, this);
            int want = (int)Math.Min(Math.Min(Block, buffer.Length), Math.Max(0, length - position));
            if (want == 0) return 0;
            var read = new Packet(); read.U32((uint)want); read.I64(position); read.Zero(20);
            byte[] data = await drive.Request(handle, 3, read, ct).ConfigureAwait(false);
            var response = new Reader(data); int n = checked((int)response.U32());
            if (n < 1 || n > want || n > response.Left) throw new IOException("读取期间共享文件的内容发生变化。");
            data.AsMemory(4, n).CopyTo(buffer); position += n; return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask DisposeAsync() => Interlocked.Exchange(ref closed, 1) == 0 ? new(drive.Close(handle)) : ValueTask.CompletedTask;
        protected override void Dispose(bool disposing) { if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult(); base.Dispose(disposing); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal async Task Download(string directory, string file, string destination, CancellationToken ct)
    {
        string path = Child(directory, file);
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, $".dotnetdesk-{Guid.NewGuid():N}.part");
        try
        {
            await using (var source = await OpenRead(path, ct).ConfigureAwait(false))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, Block, true))
                await source.CopyToAsync(output, Block, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
    }

    private Task Set(uint handle, uint kind, Packet data, CancellationToken token)
    {
        var p = new Packet(); p.U32(kind); p.U32((uint)data.Length); p.Zero(24); p.Bytes(data.Array());
        return Request(handle, 6, p, token);
    }

    private Task Rename(uint handle, string target, bool replace, CancellationToken ct)
    {
        var rename = new Packet(); rename.U8(replace ? 1 : 0); rename.U8(0);
        rename.U32((uint)(target.Length + 1) * 2); rename.Wide(target); rename.U16(0);
        return Set(handle, 10, rename, ct);
    }

    internal async Task CreateDirectory(string path, CancellationToken ct)
    {
        uint handle = await Open(path, 0x00100081, 2, 0x21, ct).ConfigureAwait(false);
        await Close(handle).ConfigureAwait(false);
    }

    internal async Task Move(string path, string target, bool replace, CancellationToken ct)
    {
        uint handle = await Open(path, 0x00110080, 1, 0x20, ct).ConfigureAwait(false);
        try { await Rename(handle, target, replace, ct).ConfigureAwait(false); }
        finally { await Close(handle).ConfigureAwait(false); }
    }

    internal async Task Delete(string path, CancellationToken ct)
    {
        uint handle = await Open(path, 0x00110080, 1, 0x20, ct).ConfigureAwait(false);
        try { await Set(handle, 13, new(), ct).ConfigureAwait(false); }
        finally { await Close(handle).ConfigureAwait(false); }
    }

    internal async Task SetTimes(string path, long created, long accessed, long modified, uint attributes, CancellationToken ct)
    {
        uint handle = await Open(path, 0x00100100, 1, 0x20, ct).ConfigureAwait(false);
        var data = new Packet(); data.I64(created); data.I64(accessed); data.I64(modified); data.I64(0); data.U32(attributes);
        try { await Set(handle, 4, data, ct).ConfigureAwait(false); }
        finally { await Close(handle).ConfigureAwait(false); }
    }

    internal async Task Upload(string directory, string file, Stream input, CancellationToken ct, bool replace = false)
    {
        string target = Child(directory, file), temp = Child(directory, $".dotnetdesk-{Guid.NewGuid():N}.part");
        uint handle = await Open(temp, 0x00110102, 2, 0x60, ct).ConfigureAwait(false);
        bool published = false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            long offset = 0;
            while (true)
            {
                // Coalesce short HTTP reads into one drive IRP per block on high-latency connections.
                int n = await input.ReadAtLeastAsync(buffer.AsMemory(0, Block), Block, false, ct).ConfigureAwait(false);
                if (n == 0) break;
                for (int done = 0; done < n;)
                {
                    var p = new Packet(); p.U32((uint)(n - done)); p.I64(offset); p.Zero(20); p.Bytes(buffer.AsSpan(done, n - done));
                    var r = new Reader(await Request(handle, 4, p, ct).ConfigureAwait(false)); int written = checked((int)r.U32());
                    if (written < 1 || written > n - done) throw new IOException("客户端未写入完整的数据块。");
                    done += written; offset += written;
                }
            }
            ct.ThrowIfCancellationRequested();
            await Rename(handle, target, replace, ct).ConfigureAwait(false); published = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // MS-RDPEFS encodes FileDispositionInformation with an empty buffer (delete pending).
            try { if (!published) await Set(handle, 13, new(), CancellationToken.None).ConfigureAwait(false); }
            finally { await Close(handle).ConfigureAwait(false); }
        }
    }
}
