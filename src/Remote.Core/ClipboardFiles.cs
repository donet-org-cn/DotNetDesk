using System.Buffers.Binary;
using System.Text;

namespace Remote.Core;

public sealed record LocalClipboardFile(string Path, string Name, long Size, DateTime Modified)
{
    public static bool ValidName(string name) => DriveChannel.SafeName(name);
    public static LocalClipboardFile FromFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || !DriveChannel.SafeName(info.Name)) throw new IOException("文件不存在或文件名无法重定向。");
        DriveChannel.CheckLinks(info.FullName);
        return new(info.FullName, info.Name, info.Length, info.LastWriteTimeUtc);
    }
}
public sealed record RemoteClipboardFile(int Index, string Name, long Size);
public sealed record RemoteClipboardFiles(long Revision, IReadOnlyList<RemoteClipboardFile> Items);

internal sealed partial class ClipboardChannel
{
    private const uint FileFormat = 0xc001;
    private const string DescriptorName = "FileGroupDescriptorW";
    private const int DescriptorBytes = 592, RangeLimit = 4 * 1024 * 1024;
    private bool fileStreaming, lockSupported;
    private IReadOnlyList<LocalClipboardFile> ownFiles = [];
    private readonly Dictionary<uint,IReadOnlyList<LocalClipboardFile>> lockedFiles = [];
    private long revision;
    private RemoteClipboardFiles remoteFiles = new(0, []);
    private uint nextStream;
    private readonly Dictionary<uint, TaskCompletionSource<byte[]>> requests = [];
    internal bool CanPasteFiles { get { lock (gate) return ready && fileStreaming; } }
    internal RemoteClipboardFiles RemoteFiles { get { lock (gate) return remoteFiles; } }
    internal void OfferFiles(IReadOnlyList<LocalClipboardFile> files)
    {
        lock (gate)
        {
            if (files.Count is 0 or > 128) throw new ArgumentException("每次可传送 1 至 128 个文件。");
            ReplacingRemoteSelection();
            ownFiles = files.ToArray(); hasText = false; ownText = ""; if (ready) Advertise();
        }
    }
    private void ReplacingRemoteSelection()
    {
        if (pending) { replaced = true; nextFormat = 0; }
        if (remoteFiles.Items.Count > 0 || requests.Count > 0) InvalidateFiles();
    }
    private void InvalidateFiles()
    {
        remoteFiles = new(++revision, []);
        foreach (var completion in requests.Values) completion.TrySetException(new IOException("远端剪贴板已更换。"));
        requests.Clear();
    }
    private void FileDescriptors()
    {
        var p = new Packet(); p.U32((uint)ownFiles.Count);
        foreach (var f in ownFiles)
        {
            p.U32(0x64); p.Zero(32); p.U32(0x80); p.Zero(16); p.I64(f.Modified.ToFileTimeUtc());
            p.U32((uint)(f.Size >> 32)); p.U32(unchecked((uint)f.Size));
            p.Wide(f.Name); p.Zero(520 - f.Name.Length * 2);
        }
        Message(5,1,p.Array());
    }
    private void ReadDescriptors(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4) return;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(body);
        if (count > 2048 || body.Length != 4 + (long)count * DescriptorBytes) return;
        var files = new List<RemoteClipboardFile>();
        for (int i = 0; i < count; i++)
        {
            var d = body.Slice(4 + i * DescriptorBytes, DescriptorBytes);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(d);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(d[36..]) & 0x10) != 0) continue;
            string name = Encoding.Unicode.GetString(d[72..]).Split('\0',2)[0].Replace('\\','/').Split('/')[^1];
            if (!DriveChannel.SafeName(name)) continue;
            long size = (flags & 0x40) == 0 ? -1 : ((long)BinaryPrimitives.ReadUInt32LittleEndian(d[64..]) << 32) |
                BinaryPrimitives.ReadUInt32LittleEndian(d[68..]);
            files.Add(new(i,name,size));
        }
        remoteFiles = new(revision,files.AsReadOnly());
    }
    private void SendFileRange(ref Reader r)
    {
        uint stream = r.U32(); var p = new Packet(); p.U32(stream);
        int index = unchecked((int)r.U32()); uint op = r.U32(); long offset = r.I64(); uint length = r.U32();
        try
        {
            IReadOnlyList<LocalClipboardFile> files = ownFiles;
            if (r.Left == 4 && lockSupported)
            {
                if (!lockedFiles.TryGetValue(r.U32(), out var snapshot)) throw new IOException();
                files = snapshot;
            }
            if (!fileStreaming || (uint)index >= files.Count || r.Left != 0) throw new IOException();
            var f = files[index];
            if (op == 1) p.I64(f.Size);
            else
            {
                if (op != 2 || offset < 0 || offset > f.Size || Math.Min(length,f.Size - offset) > RangeLimit) throw new IOException();
                DriveChannel.CheckLinks(f.Path);
                using var file = new FileStream(f.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
                if (file.Length != f.Size || File.GetLastWriteTimeUtc(f.Path) != f.Modified) throw new IOException();
                file.Position = offset;
                byte[] bytes = new byte[(int)Math.Min(length,f.Size - offset)]; file.ReadExactly(bytes); p.Bytes(bytes);
            }
            Message(9,1,p.Array());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { var failed = new Packet(); failed.U32(stream); Message(9,2,failed.Array()); }
    }
    internal async Task<byte[]> FetchRange(long generation, int index, long offset, int count, bool size, CancellationToken ct)
    {
        uint stream;
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!fileStreaming || generation != revision || !remoteFiles.Items.Any(f => f.Index == index))
                throw new IOException("远端文件选区已更换。");
            if (requests.Count >= 8 || count is < 0 or > RangeLimit || offset < 0) throw new IOException("文件读取请求超出范围。");
            stream = ++nextStream; requests.Add(stream,completion);
            try
            {
                var p = new Packet(); p.U32(stream); p.U32((uint)index); p.U32(size ? 1u : 2u); p.I64(offset);
                p.U32(size ? 8u : (uint)count); Message(8,0,p.Array());
            }
            catch { requests.Remove(stream); throw; }
        }
        try
        {
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15),ct).ConfigureAwait(false);
            if (size ? result.Length != 8 : result.Length > count) throw new IOException("远端返回的文件块长度无效。");
            return result;
        }
        finally { lock (gate) requests.Remove(stream); }
    }
}
