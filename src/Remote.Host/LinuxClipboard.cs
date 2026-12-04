using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Remote.Core;

namespace Remote.Host;

internal sealed class LinuxClipboard(IClipboard board) : IHostClipboard, IDisposable
{
    private sealed record Snapshot(string? Text, IReadOnlyList<LocalClipboardFile>? Files, string? Signature);
    private Task<Snapshot?>? reading;
    private Task<bool>? writing;
    private string? requestedText, lastText, lastFiles;
    private bool initialized;
    private volatile bool closed;
    private long nextRead;
    private X11FileSelection? published;
    public bool SupportsFiles => true;

    public bool TryReadChange(out string? text, out IReadOnlyList<LocalClipboardFile>? files)
    {
        text = null; files = null;
        if (closed || X11FileSelection.Publishing) return false;
        if (writing is { IsCompleted: false }) return false;
        if (reading == null)
        {
            if (Environment.TickCount64 < nextRead) return false;
            reading = Dispatcher.UIThread.InvokeAsync(Read);
        }
        if (!reading.IsCompleted) return false;
        var snapshot = reading.GetAwaiter().GetResult();
        reading = null; nextRead = Environment.TickCount64 + 300;
        if (snapshot == null) return false;
        bool changed = initialized && (snapshot.Text != lastText || snapshot.Signature != lastFiles);
        initialized = true; lastText = snapshot.Text; lastFiles = snapshot.Signature;
        text = snapshot.Text; files = snapshot.Files; return changed;
    }
    private async Task<Snapshot?> Read()
    {
        try
        {
            if (closed || X11FileSelection.Publishing) return null;
            using var data = await board.TryGetDataAsync();
            if (data == null) return new(null, null, null);
            if (data.Formats.Contains(DataFormat.File) && await data.TryGetFilesAsync() is { Length: > 0 and <= 128 } items)
            {
                var files = new List<LocalClipboardFile>();
                foreach (var item in items.OfType<IStorageFile>())
                {
                    if (item.TryGetLocalPath() is not { } path) continue;
                    try { files.Add(LocalClipboardFile.FromFile(path)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
                if (files.Count != 0) return new(null, files, string.Join('\0', files.Select(f => $"{f.Path}\n{f.Size}\n{f.Modified.Ticks}")));
            }
            string? value = data.Formats.Contains(DataFormat.Text) ? await data.TryGetTextAsync() : null;
            return value is { Length: > RemoteSession.MaxClipboardChars } ? null : new(value, null, null);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public bool TryWrite(string text)
    {
        if (closed) return false;
        if (writing == null)
        {
            requestedText = text; reading = null;
            writing = Dispatcher.UIThread.InvokeAsync(async () =>
            {
                try
                {
                    if (closed) return false;
                    var persistence = board.SetTextAsync(text);
                    // X11 has already acquired the selection; a clipboard manager may save it asynchronously.
                    if (!persistence.IsCompleted && await board.TryGetInProcessDataAsync() != null)
                        _ = persistence.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    else await persistence;
                    return true;
                }
                catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            });
        }
        if (!writing.IsCompleted) return false;
        bool success = writing.GetAwaiter().GetResult(); writing = null;
        if (requestedText != text) return false;
        if (success) { lastText = text; lastFiles = null; initialized = true; }
        return success;
    }

    public bool TryWriteFiles(ClipboardFileOffer files)
    {
        if (closed || !files.IsCurrent() || files.Lifetime.IsCancellationRequested) return false;
        X11FileSelection next;
        try { next = new(files); } catch (IOException) { return false; }
        Interlocked.Exchange(ref published, next)?.Dispose();
        if (closed) { Interlocked.Exchange(ref published, null)?.Dispose(); return false; }
        reading = null; lastText = lastFiles = null; initialized = true;
        return true;
    }
    public void Dispose() { closed = true; Interlocked.Exchange(ref published, null)?.Dispose(); }
}
