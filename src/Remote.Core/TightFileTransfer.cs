using System.Buffers.Binary;
using System.Text;

namespace Remote.Core;

internal sealed class TightFileTransfer(Action<byte[]> write)
{
    internal const uint Failure = 0xfc000119;
    private const uint Start = 0xfc000106, Data = 0xfc000108, End = 0xfc00010a, Remove = 0xfc000113, Rename = 0xfc000115;
    private readonly SemaphoreSlim uploads = new(1,1);
    private readonly object gate = new();
    private TaskCompletionSource<string?>? reply;
    private uint expected;
    private volatile bool enabled;
    internal bool Enabled => enabled;
    internal void Negotiate(HashSet<(uint,string)> server, HashSet<(uint,string)> client)
    {
        enabled = server.Contains((Start+1,"TGHTFTSFURLY")) && client.Contains((Start,"TGHTFTCFURST")) &&
            server.Contains((Data+1,"TGHTFTSUDRLY")) && client.Contains((Data,"TGHTFTCUDRST")) &&
            server.Contains((End+1,"TGHTFTSUERLY")) && client.Contains((End,"TGHTFTCUERST")) &&
            server.Contains((Rename+1,"TGHTFTSFMRLY")) && client.Contains((Rename,"TGHTFTCFMRST")) &&
            server.Contains((Remove+1,"TGHTFTSFTRLY")) && client.Contains((Remove,"TGHTFTCFRRST")) &&
            server.Contains((Failure,"TGHTFTLRFRLY"));
    }
    internal void Reply(uint type,string? failure)
    {
        lock (gate)
        {
            if (reply == null) return;
            if (type != expected && type != Failure) { Disconnect(); return; }
            reply.TrySetResult(failure); reply = null;
        }
    }
    internal void Disconnect()
    {
        lock (gate) { enabled = false; reply?.TrySetResult("VNC 文件通道已关闭。"); reply = null; }
    }
    private static void Text(Packet packet,string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value); VncSession.Be32(packet,(uint)bytes.Length+1); packet.Bytes(bytes); packet.U8(0);
    }
    private static void Be64(Packet p,long value)
    { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(bytes,value); p.Bytes(bytes); }
    private async Task Request(uint type,Action<Packet> body,CancellationToken ct)
    {
        var p = new Packet(); VncSession.Be32(p,type); body(p);
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!enabled) throw new IOException("VNC 文件扩展不可用。");
            expected = type+1; reply = completion;
        }
        try
        {
            write(p.Array());
            string? failure;
            try { failure = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20),ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Finish an in-flight chunk before closing and removing our staging file.
                failure = await completion.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            if (failure != null) throw new IOException("VNC 文件传输失败 · " + failure);
        }
        finally
        {
            // Replies carry no ID. A timed-out request must never acknowledge a later file.
            lock (gate) if (ReferenceEquals(reply,completion)) Disconnect();
        }
    }
    internal async Task Upload(LocalClipboardFile file,string directory,CancellationToken ct)
    {
        string dir = directory.Trim().Replace('\\','/');
        if (dir.Length >= 2 && char.IsAsciiLetter(dir[0]) && dir[1] == ':')
        {
            if (dir.Length > 2 && dir[2] != '/') throw new IOException("请填写包含盘符和目录分隔符的绝对路径。");
            dir = "/" + dir;
        }
        if (!dir.StartsWith('/') || dir.StartsWith("//") || dir.Length > 2048 || dir.Any(char.IsControl) ||
            dir.Split('/').Any(s => s is "." or "..") || !LocalClipboardFile.ValidName(file.Name))
            throw new IOException("请填写远端的绝对目录，例如 C:\\Users\\Public\\Downloads 或 /home/user/Downloads。");
        dir = dir.TrimEnd('/') + "/";
        string temp = dir + ".remote-" + Guid.NewGuid().ToString("N") + ".part";
        await uploads.WaitAsync(ct).ConfigureAwait(false);
        bool created = false, closed = false;
        try
        {
            DriveChannel.CheckLinks(file.Path);
            await using var stream = new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            if (stream.Length != file.Size || File.GetLastWriteTimeUtc(file.Path) != file.Modified) throw new IOException("本机文件已更换。");
            await Request(Start,p => { Text(p,temp); p.U8(0); Be64(p,0); },ct).ConfigureAwait(false);
            created = true; byte[] buffer = new byte[65536]; int n;
            while ((n = await stream.ReadAsync(buffer,ct).ConfigureAwait(false)) > 0)
                await Request(Data,p => { p.U8(0); VncSession.Be32(p,(uint)n); VncSession.Be32(p,(uint)n); p.Bytes(buffer.AsSpan(0,n)); },ct).ConfigureAwait(false);
            if (stream.Position != file.Size || File.GetLastWriteTimeUtc(file.Path) != file.Modified) throw new IOException("传输期间本机文件已更换。");
            await Request(End,p => { p.Be16(0); Be64(p,new DateTimeOffset(file.Modified).ToUnixTimeMilliseconds()); },ct).ConfigureAwait(false);
            closed = true;
            await Request(Rename,p => { Text(p,temp); Text(p,dir+file.Name); },ct).ConfigureAwait(false);
            created = false;
        }
        finally
        {
            try
            {
                if (created && enabled)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    if (!closed) await Request(End,p => {p.Be16(0); Be64(p,0);},cleanup.Token).ConfigureAwait(false);
                    await Request(Remove,p => Text(p,temp),cleanup.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException) { }
            finally { uploads.Release(); }
        }
    }
}
