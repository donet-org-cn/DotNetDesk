using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
namespace Remote.Core;

internal sealed record ClipboardFileOffer(RemoteClipboardFiles Files,
    Func<int, long, int, bool, CancellationToken, Task<byte[]>> Read, Func<bool> IsCurrent, CancellationToken Lifetime);

// Call on the owner's STA. Explorer reads the IStreams independently of the RDP receive loop.
[SupportedOSPlatform("windows")]
internal sealed class WindowsFileClipboard : IDisposable
{
    private WindowsFileDataObject? current;
    private bool initialized;
    internal bool OwnsClipboard => current != null && OleIsCurrentClipboard(current) == 0;
    internal bool Publish(ClipboardFileOffer selection)
    {
        if (selection.Lifetime.IsCancellationRequested || !selection.IsCurrent()) return false;
        if (!initialized)
        {
            if (OleInitialize(0) < 0) return false;
            initialized = true;
        }
        var data = new WindowsFileDataObject(selection);
        if (OleSetClipboard(data) < 0) return false;
        current = data; return true;
    }
    public void Dispose()
    {
        if (OwnsClipboard) OleSetClipboard(null);
        current = null;
        if (initialized) { OleUninitialize(); initialized = false; }
    }
    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int OleSetClipboard(IDataObject? value);
    [DllImport("ole32.dll")] private static extern int OleIsCurrentClipboard(IDataObject value);
}

// Explorer requests descriptors and an IStream per file. Only requested ranges cross the network.
[SupportedOSPlatform("windows"), ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class WindowsFileDataObject(ClipboardFileOffer source) : IDataObject
{
    private static readonly short Descriptors = Format("FileGroupDescriptorW"), Contents = Format("FileContents"),
        DropEffect = Format("Preferred DropEffect");
    private const int InvalidFormat = unchecked((int)0x80040064), NotImplemented = unchecked((int)0x80004001);
    private static short Format(string name) => unchecked((short)RegisterClipboardFormatW(name));
    private static FORMATETC Entry(short format, TYMED medium, int index = -1) => new()
        { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, tymed = medium, lindex = index };
    public int QueryGetData(ref FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT) return InvalidFormat;
        if (format.cfFormat == Contents && (format.tymed & TYMED.TYMED_ISTREAM) != 0 &&
            (format.lindex == -1 || (uint)format.lindex < source.Files.Items.Count)) return 0;
        return (format.cfFormat == Descriptors || format.cfFormat == DropEffect) &&
            (format.tymed & TYMED.TYMED_HGLOBAL) != 0 && format.lindex == -1 ? 0 : InvalidFormat;
    }
    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        if (QueryGetData(ref format) != 0 || source.Lifetime.IsCancellationRequested || !source.IsCurrent())
            throw new COMException("文件选区已更换。", InvalidFormat);
        if (format.cfFormat == Contents)
        {
            int index = format.lindex;
            if (index == -1 && source.Files.Items.Count == 1) index = 0;
            if ((uint)index >= source.Files.Items.Count) throw new COMException(null, unchecked((int)0x80040068));
            var stream = new RemoteFileStream(source, source.Files.Items[index]);
            medium = new() { tymed = TYMED.TYMED_ISTREAM, unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream)) };
            return;
        }
        byte[] bytes = format.cfFormat == DropEffect ? [1, 0, 0, 0] : Describe();
        nint handle = GlobalAlloc(0x42, (nuint)bytes.Length);
        if (handle == 0) throw new OutOfMemoryException();
        nint address = GlobalLock(handle);
        if (address == 0) { GlobalFree(handle); throw new OutOfMemoryException(); }
        try { Marshal.Copy(bytes, 0, address, bytes.Length); }
        finally { GlobalUnlock(handle); }
        medium = new() { tymed = TYMED.TYMED_HGLOBAL, unionmember = handle };
    }
    private byte[] Describe()
    {
        byte[] data = new byte[4 + 592 * source.Files.Items.Count];
        BinaryPrimitives.WriteInt32LittleEndian(data, source.Files.Items.Count);
        for (int i = 0; i < source.Files.Items.Count; i++)
        {
            var f = source.Files.Items[i];
            var record = data.AsSpan(4 + 592 * i, 592);
            BinaryPrimitives.WriteUInt32LittleEndian(record, f.Size >= 0 ? 0x44u : 4u);
            BinaryPrimitives.WriteUInt32LittleEndian(record[36..], 0x80);
            if (f.Size >= 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record[64..], (uint)(f.Size >> 32));
                BinaryPrimitives.WriteUInt32LittleEndian(record[68..], unchecked((uint)f.Size));
            }
            Encoding.Unicode.GetBytes(f.Name, record[72..]);
        }
        return data;
    }
    public IEnumFORMATETC EnumFormatEtc(DATADIR direction) => direction == DATADIR.DATADIR_GET
        ? new FormatList([Entry(Descriptors, TYMED.TYMED_HGLOBAL), Entry(Contents, TYMED.TYMED_ISTREAM), Entry(DropEffect, TYMED.TYMED_HGLOBAL)])
        : throw new COMException(null, NotImplemented);
    public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output) { output = input; output.ptd = 0; return 0x40130; }
    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException(null, NotImplemented);
    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw new COMException(null, NotImplemented);
    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection) { connection = 0; return unchecked((int)0x80040003); }
    public void DUnadvise(int connection) => throw new COMException(null, unchecked((int)0x80040003));
    public int EnumDAdvise(out IEnumSTATDATA? result) { result = null; return unchecked((int)0x80040003); }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class FormatList(FORMATETC[] formats, int start = 0) : IEnumFORMATETC
    {
        private int at = start;
        public int Next(int count, FORMATETC[] items, int[]? fetched)
        {
            int n = Math.Min(count, formats.Length - at); Array.Copy(formats, at, items, 0, n); at += n;
            if (fetched is { Length: > 0 }) fetched[0] = n; return n == count ? 0 : 1;
        }
        public int Skip(int count) { int n = Math.Min(count, formats.Length - at); at += n; return count == n ? 0 : 1; }
        public int Reset() { at = 0; return 0; }
        public void Clone(out IEnumFORMATETC clone) => clone = new FormatList(formats, at);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class RemoteFileStream(ClipboardFileOffer source, RemoteClipboardFile file, long initial = 0) : IStream
{
    private long offset = initial, length = file.Size;
    private const int Chunk = 256 * 1024;
    private static COMException Denied() => new(null, unchecked((int)0x80030005));
    private long Length()
    {
        if (length < 0)
        {
            var response = source.Read(file.Index, 0, 8, true, source.Lifetime).GetAwaiter().GetResult();
            length = BinaryPrimitives.ReadInt64LittleEndian(response);
            if (length < 0) throw new InvalidDataException("远端文件大小无效。");
        }
        return length;
    }
    private int ReadInto(byte[] target, int count)
    {
        source.Lifetime.ThrowIfCancellationRequested();
        if (!source.IsCurrent()) throw new IOException("文件选区已更换。");
        int total = 0;
        while (total < count && offset < Length())
        {
            int n = (int)Math.Min(Math.Min(count - total, Chunk), length - offset);
            var block = source.Read(file.Index, offset, n, false, source.Lifetime).GetAwaiter().GetResult();
            if (block.Length == 0 || block.Length > n) throw new EndOfStreamException("远端文件数据不完整。");
            block.CopyTo(target, total); offset += block.Length; total += block.Length;
        }
        return total;
    }
    public void Read(byte[] pv, int cb, nint pcbRead)
    {
        int n = ReadInto(pv, Math.Min(cb, pv.Length));
        if (pcbRead != 0) Marshal.WriteInt32(pcbRead, n);
    }
    public void Seek(long move, int origin, nint position)
    {
        long next = checked(move + (origin switch { 0 => 0, 1 => offset, 2 => Length(), _ => throw Denied() }));
        if (next < 0) throw Denied();
        offset = next; if (position != 0) Marshal.WriteInt64(position, offset);
    }
    public void Stat(out STATSTG stat, int flags) =>
        stat = new() { type = 2, cbSize = Length(), pwcsName = (flags & 1) == 0 ? file.Name : null! };
    public void CopyTo(IStream stream, long count, nint read, nint written)
    {
        byte[] buffer = new byte[(int)Math.Clamp(count, 1, Chunk)];
        long total = 0;
        nint put = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            while (total < count)
            {
                int n = ReadInto(buffer, (int)Math.Min(count - total, buffer.Length));
                if (n == 0) break;
                Marshal.WriteInt32(put, 0); stream.Write(buffer, n, put);
                if (Marshal.ReadInt32(put) != n) throw new IOException("文件写入不完整。");
                total += n;
            }
        }
        finally { Marshal.FreeCoTaskMem(put); }
        if (read != 0) Marshal.WriteInt64(read, total);
        if (written != 0) Marshal.WriteInt64(written, total);
    }
    public void Clone(out IStream clone) => clone = new RemoteFileStream(source, file, offset);
    public void Commit(int flags) { }
    public void Write(byte[] data, int count, nint written) => throw Denied();
    public void SetSize(long size) => throw Denied();
    public void Revert() => throw Denied();
    public void LockRegion(long at, long count, int type) => throw Denied();
    public void UnlockRegion(long at, long count, int type) => throw Denied();
}
