using System.Net;
using System.Security.Cryptography;
using System.Text;
using Remote.Core;

namespace Remote.Host;

internal sealed class DriveStatus(uint status) : IOException(status switch
{
    0xc0000022 or 0xc00000a2 => "客户端拒绝写入或访问。请检查共享目录的读写权限。",
    0xc0000035 => "客户端已有同名文件，请更换文件名。",
    0xc0000034 or 0xc000003a => "客户端的文件或目录已不存在。",
    0xc000007f => "客户端磁盘空间不足。",
    _ => $"客户端文件操作失败（0x{status:X8}）。"
})
{
    internal uint Status => status;
}

internal sealed class HostDriveChannel(IPEndPoint source, Action<byte[]> send, Action<SharedDrive, bool>? changed) : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<uint, SharedDrive> drives = [];
    private readonly Dictionary<uint, (SharedDrive Drive, TaskCompletionSource<byte[]> Reply)> pending = [];
    private readonly uint clientId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private uint next;
    private int minor = 12;
    private bool negotiated, disposed;

    private void Message(int id, Packet body)
    {
        var p = new Packet(); p.U16(0x4472); p.U16(id); p.Bytes(body.Array()); send(p.Array());
    }
    private void Identify(int id)
    {
        var p = new Packet(); p.U16(1); p.U16(minor); p.U32(clientId); Message(id, p);
    }
    internal void Start() => Identify(0x496e);

    internal void Process(byte[] message)
    {
        var r = new Reader(message);
        if (r.U16() != 0x4472) return;
        switch (r.U16())
        {
            case 0x4343:
                if (r.U16() != 1) return;
                minor = Math.Min(12, (int)r.U16()); break;
            case 0x434e when !negotiated:
                negotiated = true;
                var caps = new Packet(); caps.U16(2); caps.U16(0);
                var general = new Packet(); general.U32(2); general.Zero(8); general.U16(1); general.U16(minor);
                general.U32(0xffff); general.U32(0); general.U32(5); general.Zero(12);
                caps.Block(1, general); var drive = new Packet(); drive.U32(2); caps.Block(4, drive);
                Message(0x5350, caps); Identify(0x4343); break;
            case 0x4350 when negotiated:
                int count = r.U16(); r.U16();
                for (int i = 0; i < count; i++)
                {
                    int type = r.U16(); var cap = new Reader(r.Take(r.U16() - 4));
                    if (type == 1 && cap.Left >= 28) { cap.Take(24); if ((cap.U32() & 4) != 0) Message(0x554c, new()); }
                }
                break;
            case 0x4441 when negotiated:
                uint devices = r.U32(); if (devices > 1024) throw new InvalidDataException("共享设备数量无效。");
                for (int i = 0; i < devices; i++)
                {
                    uint type = r.U32(), id = r.U32();
                    string name = Encoding.ASCII.GetString(r.Take(8)).Split('\0')[0].Trim();
                    r.Take(checked((int)r.U32()));
                    SharedDrive? added = null;
                    lock (gate)
                        if (!disposed && type == 8 && drives.Count < 64 && !drives.ContainsKey(id))
                        {
                            if (name.Length == 0 || name.Any(char.IsControl)) name = $"Drive {id}";
                            added = new(this, source, id, name); drives.Add(id, added);
                        }
                    var reply = new Packet(); reply.U32(id); reply.U32(added == null ? 0xc00000bbu : 0u); Message(0x6472, reply);
                    if (added != null) changed?.Invoke(added, true);
                }
                break;
            case 0x444d:
                uint removed = r.U32(); if (removed > 1024) throw new InvalidDataException("共享设备数量无效。");
                for (int i = 0; i < removed; i++) Remove(r.U32());
                break;
            case 0x4943:
                uint device = r.U32(), completion = r.U32(), status = r.U32();
                lock (gate)
                {
                    if (!pending.TryGetValue(completion, out var call) || call.Drive.Id != device) break;
                    pending.Remove(completion);
                    if (status == 0) call.Reply.TrySetResult(r.End().ToArray());
                    else call.Reply.TrySetException(new DriveStatus(status));
                }
                break;
        }
    }

    internal async Task<byte[]> Request(SharedDrive drive, uint file, uint op, uint minorOp, Packet body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint completion;
        lock (gate)
        {
            if (disposed || drives.GetValueOrDefault(drive.Id) != drive) throw new IOException("客户端共享已断开。");
            if (pending.Count >= 64) throw new IOException("此连接已有多个文件请求正在处理。");
            do { completion = ++next; } while (pending.ContainsKey(completion));
            pending.Add(completion, (drive, reply));
        }
        try
        {
            var p = new Packet(); p.U32(drive.Id); p.U32(file); p.U32(completion); p.U32(op); p.U32(minorOp); p.Bytes(body.Array());
            Message(0x4952, p);
            // Once an IRP is on the wire, finish it before closing or reusing its file handle.
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }
        catch (TimeoutException e) { throw new IOException("客户端共享文件请求超时。", e); }
        finally { lock (gate) pending.Remove(completion); }
    }

    private void Remove(uint id)
    {
        SharedDrive? removed;
        lock (gate)
        {
            if (!drives.Remove(id, out removed)) return;
            foreach (var (key, call) in pending.Where(p => p.Value.Drive == removed).ToArray())
            { pending.Remove(key); call.Reply.TrySetException(new IOException("客户端共享已断开。")); }
        }
        changed?.Invoke(removed, false);
    }
    public void Dispose()
    {
        uint[] ids;
        lock (gate) { disposed = true; ids = drives.Keys.ToArray(); }
        foreach (uint id in ids) Remove(id);
    }
}
