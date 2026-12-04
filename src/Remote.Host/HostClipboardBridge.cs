using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Remote.Core;

namespace Remote.Host;

internal sealed class HostClipboardBridge
{
    private readonly IHostDesktop desktop;
    private readonly IHostClipboard local;
    private readonly ClipboardChannel channel;
    private readonly object gate = new();
    private readonly List<HostInput> delayed = [];
    private readonly Action<string> status;
    private string? incoming;
    private ClipboardFileOffer? fileOffer;
    private long fileRevision = -1;
    private readonly CancellationToken lifetime;
    private long requestedAt, nextPoll;
    private bool received, paused;
    private byte[]? pastedDigest;

    internal HostClipboardBridge(IHostDesktop desktop, IHostClipboard local, Action<byte[]> send, Action<string> status,
        CancellationToken lifetime, ClipboardChannel? negotiated = null, byte[]? pastedDigest = null)
    {
        this.desktop = desktop; this.local = local; this.status = status; this.lifetime = lifetime;
        this.pastedDigest = pastedDigest;
        channel = negotiated ?? new(send, ReceiveText);
        if (negotiated == null) channel.StartServer(local.SupportsFiles);
        else fileRevision = channel.RemoteFiles.Revision;
    }

    internal void ReceiveText(string text)
    {
        // Some clients advertise their unchanged local selection again after desktop activation.
        if (pastedDigest != null)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()), hash);
            if (CryptographicOperations.FixedTimeEquals(hash, pastedDigest)) return;
            pastedDigest = null;
        }
        incoming = text; received = true;
    }

    internal void Process(byte[] message)
    {
        lock (gate)
        {
            if (!DesktopReady())
            {
                channel.Process(message);
                return;
            }
            bool wasPending = channel.WaitingForRemoteData;
            received = false;
            channel.Process(message);
            var files = channel.RemoteFiles;
            bool selectionChanged = files.Revision != fileRevision;
            if (selectionChanged || (fileOffer == null && files.Items.Count != 0 && wasPending))
            {
                if (selectionChanged && !received) incoming = null;
                fileOffer = null; fileRevision = files.Revision;
                if (files.Items.Count != 0 && local.SupportsFiles)
                {
                    fileOffer = new(files, (index, offset, count, size, ct) =>
                        channel.FetchRange(files.Revision, index, offset, count, size, ct),
                        () => !desktop.IsPaused && channel.RemoteFiles.Revision == files.Revision, lifetime);
                    received = true;
                }
            }
            if (channel.WaitingForRemoteData)
            {
                if (!wasPending || selectionChanged) requestedAt = Environment.TickCount64;
            }
            else if ((wasPending || selectionChanged) && !received) CancelPaste();
            Apply();
        }
    }

    // Ctrl+V can arrive before the format-data response on another RDP channel.
    internal void Input(ReadOnlySpan<HostInput> events)
    {
        lock (gate)
        {
            if (!DesktopReady()) return;
            if (channel.WaitingForRemoteData || incoming != null || fileOffer != null || delayed.Count > 0)
            {
                for (int i = 0; i < events.Length; i++)
                    if (delayed.Count > 0 || events[i] is { Type: HostInput.ScanCode, A: 0x2f or 0x52 })
                    {
                        desktop.Input(events[..i]);
                        if (delayed.Count + events.Length - i > 512) { CancelPaste(); return; }
                        delayed.AddRange(events[i..]);
                        return;
                    }
            }
            desktop.Input(events);
        }
    }

    internal void Poll()
    {
        lock (gate)
        {
            if (!DesktopReady()) return;
            long now = Environment.TickCount64;
            if (now < nextPoll) return;
            nextPoll = now + 100;
            if (channel.WaitingForRemoteData || incoming != null || fileOffer != null)
            {
                if (now - requestedAt > 4000)
                {
                    if (incoming != null || fileOffer != null || delayed.Count > 0) { CancelPaste(); status("剪贴板更新超时，请重新复制。"); }
                }
                else { Apply(); return; }
            }
            if (local.TryReadChange(out string? text, out var files))
            {
                if (files is { Count: > 0 } && local.SupportsFiles) channel.OfferFiles(files);
                else if (text != null) channel.Offer(text); else channel.ClearOffer();
            }
        }
    }

    internal void PauseDesktop()
    {
        lock (gate) SetPaused(true);
    }

    private bool DesktopReady()
    {
        SetPaused(desktop.IsPaused);
        return !paused;
    }

    private void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        channel.PauseServerDesktop(value);
        if (value) CancelPaste();
    }

    private void Apply()
    {
        if (channel.WaitingForRemoteData) return;
        if (incoming != null && !local.TryWrite(incoming)) return;
        incoming = null;
        if (fileOffer != null && !local.TryWriteFiles(fileOffer)) return;
        fileOffer = null;
        if (delayed.Count == 0) return;
        desktop.Input(CollectionsMarshal.AsSpan(delayed));
        delayed.Clear();
    }

    private void CancelPaste()
    {
        incoming = null; fileOffer = null;
        if (delayed.Count > 0) { delayed.Clear(); desktop.ReleaseInput(); }
    }
}
