using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Remote.Core;

namespace Remote.Host;

// X11 file managers request a URI list. Serve it on a separate X connection so a slow RDP
// file read never blocks the UI dispatcher or the session thread that receives its response.
internal sealed class X11FileSelection : IDisposable
{
    private static X11FileSelection? active;
    internal static bool Publishing => Volatile.Read(ref active) != null;
    private readonly ClipboardFileOffer offer;
    private readonly CancellationTokenSource stop;
    private readonly Task worker;
    private readonly nint connection;
    private readonly uint window, clipboard, targets, uris, gnomeFiles, kdeCut;
    private string? directory;
    private Task<string[]>? downloading;
    private int disposed;

    internal X11FileSelection(ClipboardFileOffer offer)
    {
        this.offer = offer;
        stop = CancellationTokenSource.CreateLinkedTokenSource(offer.Lifetime);
        connection = xcb_connect(0, out int screen);
        try
        {
            if (connection == 0 || xcb_connection_has_error(connection) != 0) throw new IOException("无法打开 X11 文件剪贴板。");
            var roots = xcb_setup_roots_iterator(xcb_get_setup(connection));
            while (screen-- > 0 && roots.Remaining > 0) xcb_screen_next(ref roots);
            if (roots.Remaining <= 0) throw new IOException("找不到 X11 文件剪贴板屏幕。");
            uint root = (uint)Marshal.ReadInt32(roots.Data);
            clipboard = Atom("CLIPBOARD"); targets = Atom("TARGETS"); uris = Atom("text/uri-list");
            gnomeFiles = Atom("x-special/gnome-copied-files"); kdeCut = Atom("application/x-kde-cutselection");
            window = xcb_generate_id(connection);
            Check(xcb_create_window_checked(connection, 0, window, root, 0, 0, 1, 1, 0, 2, 0, 0, 0));
            Check(xcb_set_selection_owner_checked(connection, window, clipboard, 0));
            nint reply = xcb_get_selection_owner_reply(connection, xcb_get_selection_owner(connection, clipboard), 0);
            try { if (reply == 0 || (uint)Marshal.ReadInt32(reply, 8) != window) throw new IOException("系统剪贴板选区已改变。"); }
            finally { Marshal.FreeHGlobal(reply); }
            Volatile.Write(ref active, this);
            worker = Task.Factory.StartNew(Serve, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            Interlocked.CompareExchange(ref active, null, this);
            if (connection != 0) xcb_disconnect(connection);
            stop.Dispose(); throw;
        }
    }
    private uint Atom(string name)
    {
        uint sequence = xcb_intern_atom(connection, 0, checked((ushort)name.Length), name);
        nint reply = xcb_intern_atom_reply(connection, sequence, 0);
        try { return reply != 0 ? (uint)Marshal.ReadInt32(reply, 8) : throw new IOException("无法注册 X11 剪贴板格式。"); }
        finally { Marshal.FreeHGlobal(reply); }
    }
    private void Check(uint sequence)
    {
        nint error = xcb_request_check(connection, sequence);
        if (error == 0) return;
        Marshal.FreeHGlobal(error); throw new IOException("X11 文件剪贴板选区不可用。");
    }
    private void Serve()
    {
        var pending = new List<Request>();
        var socket = new PollFd { Fd = xcb_get_file_descriptor(connection), Events = 1 };
        byte[]? uriList = null, gnomeList = null;
        try
        {
            while (!stop.IsCancellationRequested && xcb_connection_has_error(connection) == 0)
            {
                for (int i = 0; i < 32; i++)
                {
                    nint evt = xcb_poll_for_event(connection);
                    if (evt == 0) break;
                    try
                    {
                        int type = Marshal.ReadByte(evt) & 127;
                        if (type == 29) return; // SelectionClear
                        if (type != 30) continue;
                        var req = Marshal.PtrToStructure<Request>(evt);
                        if (req.Owner != window || req.Selection != clipboard) continue;
                        if (req.Target == targets)
                        {
                            uint[] formats = [targets, uris, gnomeFiles, kdeCut];
                            Reply(req, 4, 32, MemoryMarshal.AsBytes(formats.AsSpan())); // XA_ATOM
                        }
                        else if (req.Target == kdeCut) Reply(req, kdeCut, 8, "0"u8);
                        else if ((req.Target == uris || req.Target == gnomeFiles) && pending.Count < 16 && offer.IsCurrent())
                        {
                            downloading ??= Task.Run(Materialize);
                            pending.Add(req);
                        }
                        else Reply(req, 0, 0, []);
                    }
                    finally { Marshal.FreeHGlobal(evt); }
                }
                if (pending.Count > 0 && downloading is { IsCompleted: true })
                {
                    if (downloading.IsCompletedSuccessfully && uriList == null)
                    {
                        string[] paths = downloading.Result;
                        uriList = Encoding.UTF8.GetBytes(string.Join("\r\n", paths) + "\r\n");
                        gnomeList = Encoding.UTF8.GetBytes("copy\n" + string.Join('\n', paths));
                    }
                    foreach (var req in pending)
                    {
                        if (uriList == null || !offer.IsCurrent()) Reply(req, 0, 0, []);
                        else Reply(req, req.Target, 8, req.Target == uris ? uriList : gnomeList);
                    }
                    pending.Clear();
                }
                xcb_flush(connection);
                poll(ref socket, 1, 50);
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref active, null, this);
            stop.Cancel();
            foreach (var request in pending) Reply(request, 0, 0, []);
            xcb_flush(connection); xcb_disconnect(connection);
        }
    }
    private unsafe void Reply(Request request, uint type, byte format, ReadOnlySpan<byte> bytes)
    {
        uint property = request.Property == 0 ? request.Target : request.Property;
        if (type != 0)
        {
            fixed (byte* data = bytes)
                xcb_change_property(connection, 0, request.Requestor, property, type, format, (uint)(bytes.Length / (format / 8)), (nint)data);
        }
        var notification = new Notice { Type = 31, Time = request.Time, Requestor = request.Requestor,
            Selection = request.Selection, Target = request.Target, Property = type == 0 ? 0 : property };
        xcb_send_event(connection, 0, request.Requestor, 0, ref notification);
    }
    private async Task<string[]> Materialize()
    {
        var files = offer.Files.Items;
        if (files.Count is 0 or > 128) throw new IOException("剪贴板文件数量无效。");
        string root = Directory.CreateTempSubdirectory("dotnetdesk-clipboard-").FullName;
        directory = root;
        var uriList = new string[files.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions
        { MaxDegreeOfParallelism = 2, CancellationToken = stop.Token }, async (i, ct) =>
        {
            var file = files[i];
            if (!LocalClipboardFile.ValidName(file.Name)) throw new IOException("剪贴板文件名无效。");
            long size = file.Size;
            if (size < 0) size = BinaryPrimitives.ReadInt64LittleEndian(await offer.Read(file.Index, 0, 8, true, ct).ConfigureAwait(false));
            if (size < 0 || size > new DriveInfo(root).AvailableFreeSpace) throw new IOException("本机临时目录空间不足。");
            string folder = Directory.CreateDirectory(Path.Combine(root, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
            string path = Path.Combine(folder, file.Name);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            for (long at = 0; at < size;)
            {
                ct.ThrowIfCancellationRequested();
                if (!offer.IsCurrent()) throw new IOException("剪贴板文件已改变。");
                int count = (int)Math.Min(256 * 1024, size - at);
                byte[] bytes = await offer.Read(file.Index, at, count, false, ct).ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > count) throw new IOException("剪贴板文件数据长度无效。");
                await output.WriteAsync(bytes, ct).ConfigureAwait(false); at += bytes.Length;
            }
            uriList[i] = new Uri(path).AbsoluteUri;
        }).ConfigureAwait(false);
        return uriList;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel(); _ = Cleanup();
    }
    private async Task Cleanup()
    {
        try { await worker.ConfigureAwait(false); if (downloading != null) await downloading.ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        finally
        {
            try { if (directory != null) Directory.Delete(directory, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            stop.Dispose();
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Roots { public nint Data; public int Remaining, Index; }
    [StructLayout(LayoutKind.Sequential)] private struct PollFd { public int Fd; public short Events, Returned; }
    [StructLayout(LayoutKind.Sequential, Size = 32)] private struct Request
    { public byte Type, Pad; public ushort Sequence; public uint Time, Owner, Requestor, Selection, Target, Property; }
    [StructLayout(LayoutKind.Sequential, Size = 32)] private struct Notice
    { public byte Type, Pad; public ushort Sequence; public uint Time, Requestor, Selection, Target, Property; }
    private const string Xcb = "libxcb.so.1";
    [DllImport("libc")] private static extern int poll(ref PollFd fds, nuint count, int timeout);
    [DllImport(Xcb)] private static extern nint xcb_connect(nint name, out int screen);
    [DllImport(Xcb)] private static extern int xcb_connection_has_error(nint c);
    [DllImport(Xcb)] private static extern nint xcb_get_setup(nint c);
    [DllImport(Xcb)] private static extern Roots xcb_setup_roots_iterator(nint setup);
    [DllImport(Xcb)] private static extern void xcb_screen_next(ref Roots roots);
    [DllImport(Xcb)] private static extern uint xcb_intern_atom(nint c, byte only, ushort length, string name);
    [DllImport(Xcb)] private static extern nint xcb_intern_atom_reply(nint c, uint sequence, nint error);
    [DllImport(Xcb)] private static extern uint xcb_generate_id(nint c);
    [DllImport(Xcb)] private static extern uint xcb_create_window_checked(nint c, byte depth, uint id, uint parent, short x, short y, ushort w, ushort h, ushort border, ushort kind, uint visual, uint mask, nint values);
    [DllImport(Xcb)] private static extern uint xcb_set_selection_owner_checked(nint c, uint owner, uint selection, uint time);
    [DllImport(Xcb)] private static extern uint xcb_get_selection_owner(nint c, uint selection);
    [DllImport(Xcb)] private static extern nint xcb_get_selection_owner_reply(nint c, uint seq, nint error);
    [DllImport(Xcb)] private static extern nint xcb_request_check(nint c, uint seq);
    [DllImport(Xcb)] private static extern nint xcb_poll_for_event(nint c);
    [DllImport(Xcb)] private static extern int xcb_get_file_descriptor(nint c);
    [DllImport(Xcb)] private static extern uint xcb_change_property(nint c, byte mode, uint window, uint property, uint type, byte format, uint length, nint buffer);
    [DllImport(Xcb)] private static extern uint xcb_send_event(nint c, byte propagate, uint destination, uint mask, ref Notice e);
    [DllImport(Xcb)] private static extern int xcb_flush(nint c);
    [DllImport(Xcb)] private static extern void xcb_disconnect(nint c);
}
