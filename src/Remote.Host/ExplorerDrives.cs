namespace Remote.Host;

internal sealed class ExplorerDrives(Action changed) : IAsyncDisposable
{
    internal sealed record Result(string? Location, string? Error);
    private sealed class Entry
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<Result> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DavShare? Share;
        internal DriveDavServer? Server;
        internal bool Finished;
        internal Task Worker = Task.CompletedTask;
    }
    private readonly object gate = new();
    private readonly Dictionary<SharedDrive, Entry> drives = [];
    private readonly HashSet<Task> workers = [];
    private Task<DriveDavServer>? listener;
    private bool disposed;

    internal Task<Result> Add(SharedDrive drive)
    {
        lock (gate)
        {
            if (disposed) return Task.FromResult(new Result(null, "协助已结束。"));
            if (drives.TryGetValue(drive, out var current)) return current.Ready.Task;
            return Start(drive);
        }
    }
    private Task<Result> Start(SharedDrive drive)
    {
        // GVfs can mount the origin as a whole. A distinct origin keeps ejecting one client independent of the others.
        Task<DriveDavServer> server;
        if (OperatingSystem.IsLinux()) server = Task.Run(() => DriveDavServer.Start(true));
        else
        {
            if (listener == null || listener.IsFaulted) listener = Task.Run(DriveDavServer.Start);
            server = listener;
        }
        var entry = new Entry(); drives.Add(drive, entry);
        entry.Worker = Task.Run(() => Run(drive, entry, server));
        workers.Add(entry.Worker);
        _ = entry.Worker.ContinueWith(done => { lock (gate) workers.Remove(done); }, TaskScheduler.Default);
        return entry.Ready.Task;
    }
    internal Result? State(SharedDrive drive)
    {
        lock (gate) return drives.TryGetValue(drive, out var e) && e.Ready.Task.IsCompletedSuccessfully ? e.Ready.Task.Result : null;
    }
    internal Task<Result> Retry(SharedDrive drive)
    {
        lock (gate)
        {
            if (!drives.TryGetValue(drive, out var e) || disposed) return Task.FromResult(new Result(null, "客户端共享已断开。"));
            if (!e.Ready.Task.IsCompletedSuccessfully || e.Ready.Task.Result.Error == null) return e.Ready.Task;
            drives.Remove(drive);
            return Start(drive);
        }
    }
    private async Task Run(SharedDrive drive, Entry entry, Task<DriveDavServer> listenerTask)
    {
        DriveDavServer? server = null;
        WindowsNetworkDrive? mapping = null;
        LinuxNetworkDrive? linux = null;
        CancellationToken ct = entry.Stop.Token;
        try
        {
            server = await listenerTask.ConfigureAwait(false);
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                entry.Server = server;
                entry.Share = server.Add(drive);
            }
            string location;
            if (OperatingSystem.IsLinux())
            {
                linux = await LinuxNetworkDrive.Connect(entry.Share.DavUri, ct).ConfigureAwait(false); location = linux.Location;
            }
            else { mapping = WindowsNetworkDrive.Connect(entry.Share.Unc, ct); location = mapping.Location; }
            ct.ThrowIfCancellationRequested();
            entry.Ready.TrySetResult(new(location, null)); changed();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (entry.Ready.TrySetResult(new(null, ct.IsCancellationRequested ? "客户端共享已断开。" : ex.Message))) changed();
        }
        finally
        {
            lock (gate)
            {
                if (entry.Share != null) server?.Remove(entry.Share);
                entry.Share = null; entry.Finished = true; entry.Stop.Dispose();
            }
            mapping?.Dispose();
            if (linux != null) await linux.Disconnect().ConfigureAwait(false);
            if (OperatingSystem.IsLinux() && server != null) await server.DisposeAsync().ConfigureAwait(false);
        }
    }
    private void Stop(Entry e)
    {
        if (e.Share != null) e.Server?.Remove(e.Share);
        if (!e.Finished) e.Stop.Cancel();
    }
    internal Task Remove(SharedDrive drive)
    {
        lock (gate)
        {
            if (!drives.Remove(drive, out var e)) return Task.CompletedTask;
            Stop(e); return e.Worker;
        }
    }
    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (gate)
        {
            disposed = true;
            foreach (var e in drives.Values) Stop(e);
            drives.Clear(); pending = workers.ToArray();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
        if (listener is { IsCompletedSuccessfully: true }) await listener.Result.DisposeAsync().ConfigureAwait(false);
    }
}
