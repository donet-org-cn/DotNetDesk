using System.IO.Enumeration;
using System.Text;

namespace Remote.Core;

internal sealed class DriveChannel : IDisposable
{
    private const uint Device = 1, Denied = 0xc0000022, Unsupported = 0xc00000bb, Invalid = 0xc000000d;
    private const uint WriteMask = 0x50010116;
    private readonly string root;
    private readonly bool writable;
    private readonly Action<byte[]> send;
    private readonly Dictionary<uint, Handle> handles = [];
    private uint next = 1;
    private bool announced, deferAnnounce;
    private volatile bool accepted;
    internal bool Accepted => accepted;
    private sealed class Handle(string path, bool directory, uint access, FileStream? stream) : IDisposable
    {
        internal string Path = path;
        internal readonly bool Directory = directory;
        internal readonly uint Access = access;
        internal readonly FileStream? Stream = stream;
        internal IEnumerator<string>? Entries;
        internal bool Delete;
        public void Dispose() { Entries?.Dispose(); Stream?.Dispose(); }
    }
    private sealed class Status(uint code) : Exception { internal uint Code => code; }
    internal DriveChannel(string path, bool writable, Action<byte[]> send)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("共享目录不存在。");
        this.writable = writable; this.send = send;
        CheckLinks(root);
    }
    private void Message(int id, Packet body)
    {
        var p = new Packet(); p.U16(0x4472); p.U16(id); p.Bytes(body.Array()); send(p.Array());
    }
    internal void Process(byte[] bytes)
    {
        var r = new Reader(bytes);
        if (r.U16() != 0x4472) return;
        switch (r.U16())
        {
            case 0x496e:
                int major = r.U16(), minor = r.U16(); uint client = r.U32();
                var announce = new Packet(); announce.U16(major); announce.U16(Math.Min(minor, 12)); announce.U32(client);
                Message(0x4343, announce);
                var name = new Packet(); name.U32(1); name.U32(0); name.U32(22); name.Wide("DotNetDesk\0"); Message(0x434e, name);
                break;
            case 0x5350:
                int count = r.U16(); r.U16();
                for (int i = 0; i < count; i++)
                {
                    int type = r.U16(); var cap = new Reader(r.Take(r.U16() - 4));
                    if (type == 1 && cap.Left >= 32) { cap.Take(24); deferAnnounce = (cap.U32() & 4) != 0; }
                }
                var caps = new Packet(); caps.U16(2); caps.U16(0);
                var general = new Packet(); general.U32(2); general.U32(0); general.U32(0); general.U16(1); general.U16(12);
                general.U32(0xffff); general.U32(0); general.U32(deferAnnounce ? 4u : 0); general.U32(0); general.U32(0); general.U32(0);
                caps.Block(1, general); var drv = new Packet(); drv.U32(2); caps.Block(4, drv); Message(0x4350, caps);
                break;
            case 0x4343: if (!deferAnnounce) Announce(); break;
            case 0x554c: Announce(); break;
            case 0x6472: if (r.U32() == Device) accepted = r.U32() == 0; break;
            case 0x4952: Io(ref r); break;
        }
    }
    private void Announce()
    {
        if (announced) return;
        announced = true;
        var p = new Packet(); p.U32(1); p.U32(8); p.U32(Device);
        p.Bytes("Share\0\0\0"u8); p.U32(12); p.Wide("Share\0"); Message(0x4441, p);
    }
    private void Io(ref Reader r)
    {
        uint device = r.U32(), id = r.U32(), completion = r.U32(), op = r.U32(), minor = r.U32();
        uint status = 0; var output = new Packet();
        try
        {
            if (device != Device) throw new Status(0xc000000e);
            if (op == 0) Create(ref r, output);
            else if (!handles.TryGetValue(id, out var h)) throw new Status(0xc0000008);
            else switch (op)
                {
                    case 2:
                        handles.Remove(id); CloseHandle(h);
                        output.Zero(5); break;
                    case 3:
                        int length = IoLength(r.U32()); long offset = r.I64();
                        if (h.Stream == null || !h.Stream.CanRead) throw new Status(Denied);
                        if (offset < 0) throw new Status(Invalid);
                        var data = new byte[length]; int read = RandomAccess.Read(h.Stream.SafeFileHandle, data, offset);
                        output.U32((uint)read); output.Bytes(data.AsSpan(0, read)); break;
                    case 4:
                        int n = IoLength(r.U32()); long pos = r.I64(); r.Take(20);
                        if (!writable || h.Stream == null || !h.Stream.CanWrite) throw new Status(Denied);
                        if (pos < 0) throw new Status(Invalid);
                        RandomAccess.Write(h.Stream.SafeFileHandle, r.Take(n), pos); output.U32((uint)n); output.U8(0); break;
                    case 5: Sized(output, QueryFile(h, r.U32())); break;
                    case 6: SetInfo(h, ref r, output); break;
                    case 10: Sized(output, Volume(r.U32())); break;
                    case 12 when minor == 1: Sized(output, DirectoryEntry(h, ref r)); break;
                    default: throw new Status(Unsupported);
                }
        }
        catch (Exception ex) when (ex is Status or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            status = ex switch
            {
                Status s => s.Code,
                UnauthorizedAccessException => Denied,
                FileNotFoundException => 0xc0000034,
                DirectoryNotFoundException => 0xc000003a,
                IOException io when (io.HResult & 0xffff) is 32 or 33 => 0xc0000043,
                _ => Invalid
            };
            output = new Packet(); output.U32(0);
            if (op is 0 or 2 or 4 or 12) output.U8(0);
        }
        var reply = new Packet(); reply.U32(device); reply.U32(completion); reply.U32(status);
        reply.Bytes(output.Array()); Message(0x4943, reply);
    }
    private static int IoLength(uint n) => n <= 4 * 1024 * 1024 ? (int)n : throw new Status(Invalid);
    private static void Sized(Packet output, Packet data) { output.U32((uint)data.Length); output.Bytes(data.Array()); }
    private static readonly char[] Forbidden = ['\0', ':', '*', '?', '"', '<', '>', '|'];
    internal string Resolve(string remote)
    {
        if (remote.StartsWith(@"\\") || remote.StartsWith("//") || remote.Length > 32767) throw new UnauthorizedAccessException();
        string path = root;
        foreach (var part in remote.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.IndexOfAny(Forbidden) >= 0 || part.Any(char.IsControl) ||
                part.EndsWith('.') || part.EndsWith(' ') || Reserved(part)) throw new UnauthorizedAccessException();
            path = Path.Combine(path, part);
        }
        CheckLinks(path);
        return path;
    }
    private static bool Reserved(string name)
    {
        string n = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return n is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
            (n.Length == 4 && (n.StartsWith("COM") || n.StartsWith("LPT")) && "0123456789¹²³".Contains(n[3]));
    }
    internal static bool SafeName(string name) => name.Length is > 0 and <= 255 && name is not ("." or "..") &&
        name.IndexOfAny(Forbidden) < 0 && !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl) &&
        !name.EndsWith('.') && !name.EndsWith(' ') && !Reserved(name);
    internal static void CheckLinks(string path)
    {
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
        {
            try { if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("共享目录包含链接。"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    private void Create(ref Reader r, Packet o)
    {
        uint access = r.U32(); r.I64(); r.U32(); uint share = r.U32(), disposition = r.U32(), flags = r.U32();
        string path = Resolve(r.Wide(checked((int)r.U32())));
        if (handles.Count >= 512) throw new Status(0xc000011f);
        bool isDir = Directory.Exists(path), exists = isDir || File.Exists(path);
        bool directory = (flags & 1) != 0 || isDir;
        bool delete = (flags & 0x1000) != 0;
        if (disposition > 5 || (isDir && (flags & 0x40) != 0)) throw new Status(Invalid);
        if ((!writable && ((access & WriteMask) != 0 || delete || disposition is 0 or 2 or 4 or 5 ||
            (disposition == 3 && !exists))) || (path == root && (delete || disposition is 0 or 2 or 4 or 5)))
            throw new Status(Denied);
        if (exists && disposition == 2) throw new Status(0xc0000035);
        if (!exists && disposition is 1 or 4) throw new FileNotFoundException();
        FileStream? stream = null;
        if (directory)
        {
            if (!isDir && exists) throw new Status(0xc0000103);
            if (!exists)
            {
                if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException();
                Directory.CreateDirectory(path);
            }
        }
        else
        {
            var mode = disposition switch
            {
                0 or 5 => FileMode.Create,
                1 => FileMode.Open,
                2 => FileMode.CreateNew,
                3 => exists ? FileMode.Open : FileMode.OpenOrCreate,
                4 => FileMode.Truncate,
                _ => throw new Status(Invalid)
            };
            bool write = writable && ((access & 0x50000006) != 0 || mode != FileMode.Open);
            bool read = (access & 0x90000001) != 0 || !write;
            var fa = write ? (read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read;
            stream = new FileStream(path, mode, fa, (FileShare)(share & 7), 1, FileOptions.RandomAccess);
        }
        var h = new Handle(path, directory, access, stream) { Delete = delete };
        uint id = next++; handles.Add(id, h); o.U32(id); o.U8(!exists ? 2 : disposition is 0 or 4 or 5 ? 3 : 1);
    }
    private static FileSystemInfo Metadata(Handle h)
    {
        CheckLinks(h.Path);
        return h.Directory ? new DirectoryInfo(h.Path) : new FileInfo(h.Path);
    }
    private static void Times(Packet o, FileSystemInfo f)
    {
        o.I64(f.CreationTimeUtc.ToFileTimeUtc()); o.I64(f.LastAccessTimeUtc.ToFileTimeUtc());
        o.I64(f.LastWriteTimeUtc.ToFileTimeUtc()); o.I64(f.LastWriteTimeUtc.ToFileTimeUtc());
    }
    private static uint Attributes(FileSystemInfo f)
    {
        uint attributes = (uint)f.Attributes & 0x37u;
        return attributes == 0 ? 0x80u : attributes;
    }
    private static Packet QueryFile(Handle h, uint kind)
    {
        var p = new Packet(); var f = Metadata(h); long size = f is FileInfo file ? file.Length : 0;
        switch (kind)
        {
            case 4: Times(p, f); p.U32(Attributes(f)); break;
            case 5: p.I64((size + 4095) & ~4095L); p.I64(size); p.U32(1); p.U8(h.Delete ? 1 : 0); p.U8(h.Directory ? 1 : 0); break;
            case 35: p.U32(Attributes(f)); p.U32(0); break;
            default: throw new Status(Unsupported);
        }
        return p;
    }
    private Packet Volume(uint kind)
    {
        var info = new DriveInfo(Path.GetPathRoot(root)!); var o = new Packet();
        switch (kind)
        {
            case 1: o.I64(0); o.U32(1); o.U32(10); o.U8(0); o.Wide("Share"); break;
            case 3:
            case 7:
                o.I64(info.TotalSize / 4096); o.I64(info.AvailableFreeSpace / 4096);
                if (kind == 7) o.I64(info.TotalFreeSpace / 4096);
                o.U32(8); o.U32(512); break;
            case 4: o.U32(7); o.U32(0x20); break;
            case 5: o.U32(writable ? 6u : 0x80006); o.U32(255); o.U32(12); o.Wide("DOTNET"); break;
            default: throw new Status(Unsupported);
        }
        return o;
    }
    private Packet DirectoryEntry(Handle h, ref Reader r)
    {
        if (!h.Directory) throw new Status(0xc0000103);
        CheckLinks(h.Path);
        uint kind = r.U32(); bool first = r.U8() != 0; int length = checked((int)r.U32()); r.Take(23);
        if (first)
        {
            string pattern = r.Wide(length).Replace('\\', '/').Split('/')[^1];
            if (pattern is "" or "*.*") pattern = "*";
            h.Entries?.Dispose();
            h.Entries = Directory.EnumerateFileSystemEntries(h.Path)
                .Where(path => FileSystemName.MatchesWin32Expression(pattern, Path.GetFileName(path), true) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0).GetEnumerator();
        }
        if (h.Entries == null || !h.Entries.MoveNext()) throw new Status(first ? 0xc000000f : 0x80000006);
        string path = h.Entries.Current; CheckLinks(path);
        FileSystemInfo f = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        var o = new Packet(); o.U32(0); o.U32(0);
        if (kind != 12)
        {
            if (kind is not (1 or 2 or 3)) throw new Status(Unsupported);
            Times(o, f); long size = f is FileInfo fi ? fi.Length : 0;
            o.I64(size); o.I64((size + 4095) & ~4095L); o.U32(Attributes(f));
        }
        o.U32((uint)f.Name.Length * 2);
        if (kind is 2 or 3) o.U32(0);
        if (kind == 3) { o.U8(0); o.Zero(24); }
        o.Wide(f.Name); return o;
    }
    private void SetInfo(Handle h, ref Reader r, Packet o)
    {
        if (!writable || h.Path == root) throw new Status(Denied);
        uint kind = r.U32(); int length = checked((int)r.U32()); r.Take(24);
        var b = new Reader(r.Take(length)); CheckLinks(h.Path);
        switch (kind)
        {
            case 4:
                if ((h.Access & 0x50000100) == 0) throw new Status(Denied);
                var f = Metadata(h);
                long ct = b.I64(), at = b.I64(), wt = b.I64(); b.I64(); uint attr = b.U32();
                if (ct > 0) f.CreationTimeUtc = DateTime.FromFileTimeUtc(ct);
                if (at > 0) f.LastAccessTimeUtc = DateTime.FromFileTimeUtc(at);
                if (wt > 0) f.LastWriteTimeUtc = DateTime.FromFileTimeUtc(wt);
                if (attr != 0) f.Attributes = (FileAttributes)(attr & 0x27);
                break;
            case 10:
                if ((h.Access & 0x10010000) == 0) throw new Status(Denied);
                bool replace = b.U8() != 0; b.U8(); string to = Resolve(b.Wide(checked((int)b.U32())));
                if (to == root) throw new Status(Denied);
                if (h.Directory) Directory.Move(h.Path, to); else File.Move(h.Path, to, replace);
                string old = h.Path;
                foreach (var entry in handles.Values)
                    if (entry.Path == old) entry.Path = to;
                    else if (entry.Path.StartsWith(old + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        entry.Path = to + entry.Path[old.Length..];
                break;
            case 13:
                if ((h.Access & 0x10010000) == 0) throw new Status(Denied);
                h.Delete = b.Left == 0 || b.U8() != 0; break;
            case 19:
            case 20:
                if (h.Stream?.CanWrite != true) throw new Status(Denied);
                long size = b.I64(); if (size < 0) throw new Status(Invalid);
                if (kind == 20 || size < h.Stream.Length) h.Stream.SetLength(size);
                break;
            default: throw new Status(Unsupported);
        }
        o.U32((uint)length);
    }
    private static void CloseHandle(Handle h)
    {
        h.Dispose();
        if (h.Delete) { CheckLinks(h.Path); if (h.Directory) Directory.Delete(h.Path); else File.Delete(h.Path); }
    }
    public void Dispose()
    {
        foreach (var h in handles.Values)
            try { CloseHandle(h); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        handles.Clear();
    }
}
