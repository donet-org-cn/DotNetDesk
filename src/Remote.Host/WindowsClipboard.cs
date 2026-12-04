using System.Runtime.InteropServices;
using Avalonia.Threading;
using Remote.Core;

namespace Remote.Host;

internal sealed unsafe class WindowsClipboard(nint owner, Func<bool> desktopAvailable) : IHostClipboard, IDisposable
{
    private const uint UnicodeText = 13;
    private uint sequence = GetClipboardSequenceNumber();
    private readonly object gate = new();
    private nint lastWriter;
    private WindowsFileClipboard? fileClipboard;
    private Task<bool>? installing;
    private ClipboardFileOffer? scheduled;
    private volatile bool disposed;
    public bool SupportsFiles => OperatingSystem.IsWindows();

    public bool TryReadChange(out string? text, out IReadOnlyList<LocalClipboardFile>? files)
    {
        lock (gate)
        {
            text = null; files = null;
            if (!desktopAvailable() || sequence == GetClipboardSequenceNumber() || !OpenClipboard(owner)) return false;
            try
            {
                if (lastWriter != 0 && GetClipboardOwner() == lastWriter)
                { sequence = GetClipboardSequenceNumber(); return false; }
                lastWriter = 0;
                if (IsClipboardFormatAvailable(15))
                {
                    nint drop = GetClipboardData(15);
                    if (drop == 0) return false;
                    uint count = DragQueryFileW(drop, uint.MaxValue, null, 0);
                    if (count is > 0 and <= 128)
                    {
                        var paths = new List<LocalClipboardFile>((int)count);
                        for (uint i = 0; i < count; i++)
                        {
                            uint size = DragQueryFileW(drop, i, null, 0);
                            if (size is 0 or > 32767) continue;
                            char[] path = new char[size + 1];
                            fixed (char* p = path)
                                if (DragQueryFileW(drop, i, p, size + 1) != size) continue;
                            var name = new string(path, 0, (int)size);
                            if (!Path.IsPathFullyQualified(name) || name.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                            try { paths.Add(LocalClipboardFile.FromFile(name)); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                        }
                        files = paths;
                    }
                }
                else if (IsClipboardFormatAvailable(UnicodeText))
                {
                    nint value = GetClipboardData(UnicodeText);
                    if (value == 0) return false;
                    nuint size = GlobalSize(value);
                    nint address = size >= 2 ? GlobalLock(value) : 0;
                    if (address != 0)
                    {
                        try
                        {
                            var chars = new ReadOnlySpan<char>((void*)address,
                                (int)Math.Min(size / 2, (nuint)RemoteSession.MaxClipboardChars + 1));
                            int end = chars.IndexOf('\0');
                            if (end >= 0) text = new string(chars[..end]);
                        }
                        finally { GlobalUnlock(value); }
                    }
                }
                sequence = GetClipboardSequenceNumber();
                return true;
            }
            finally { CloseClipboard(); }
        }
    }

    public bool TryWriteFiles(ClipboardFileOffer selection)
    {
        if (!OperatingSystem.IsWindows() || disposed || !desktopAvailable()) return false;
        lock (gate)
        {
            if (scheduled == selection && installing is { IsCompletedSuccessfully: true })
            {
                bool success = installing.Result;
                if (!success) scheduled = null;
                return success;
            }
            if (scheduled == selection && installing?.IsCompleted != true) return false;
            scheduled = selection;
            // OLE clipboard ownership belongs to the STA. The network reader must stay free to
            // answer FileContents requests while Explorer copies a virtual file.
            installing = Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!OperatingSystem.IsWindows() || disposed || !desktopAvailable() || !selection.IsCurrent()) return false;
                fileClipboard ??= new();
                if (!fileClipboard.Publish(selection)) return false;
                lock (gate) { lastWriter = GetClipboardOwner(); sequence = GetClipboardSequenceNumber(); }
                return true;
            }).GetTask();
            return false;
        }
    }

    public void Dispose()
    {
        disposed = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (OperatingSystem.IsWindows()) { fileClipboard?.Dispose(); fileClipboard = null; }
        });
    }

    public bool TryWrite(string text)
    {
        if (!desktopAvailable() || text.Length > RemoteSession.MaxClipboardChars || text.Contains('\0')) return false;
        lock (gate)
        {
            if (!OpenClipboard(owner)) return false;
            nint value = 0;
            try
            {
                value = GlobalAlloc(0x42, (nuint)(text.Length + 1) * 2);
                if (value == 0) return false;
                nint address = GlobalLock(value);
                if (address == 0) return false;
                try { text.AsSpan().CopyTo(new Span<char>((void*)address, text.Length)); }
                finally { GlobalUnlock(value); }
                if (!EmptyClipboard() || SetClipboardData(UnicodeText, value) == 0) return false;
                value = 0; // Windows owns the handle from here.
                // Text from another session can have the same window owner. The sequence identifies our own write.
                lastWriter = 0;
                sequence = GetClipboardSequenceNumber();
                return true;
            }
            finally
            {
                if (value != 0) GlobalFree(value);
                CloseClipboard();
            }
        }
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint value);
    [DllImport("shell32.dll", ExactSpelling = true)] private static extern uint DragQueryFileW(nint drop, uint index, char* path, uint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
}
