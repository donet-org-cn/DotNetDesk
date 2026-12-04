using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;

namespace Remote.Host;

internal sealed class LinuxLoopbackAudio : IHostAudio
{
    private readonly Process recorder;
    private readonly CancellationTokenSource stop = new();
    private readonly AutoResetEvent available = new(false);
    private readonly Channel<byte[]> packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(5)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task pump;
    private volatile string? failure;
    internal LinuxLoopbackAudio(int rate)
    {
        var options = new ProcessStartInfo("parec") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "--raw", "--device=@DEFAULT_MONITOR@", "--format=s16le", "--channels=2",
            "--rate=" + rate, "--latency-msec=30", "--client-name=DotNetDesk" }) options.ArgumentList.Add(argument);
        try { recorder = Process.Start(options) ?? throw new IOException("无法启动系统声音采集。"); }
        catch (Win32Exception ex) { throw new IOException("系统声音需要 PulseAudio 或 PipeWire 的 parec 工具。", ex); }
        recorder.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) failure = e.Data; };
        recorder.BeginErrorReadLine();
        pump = Pump(rate / 50 * 4, stop.Token);
    }
    private async Task Pump(int length, CancellationToken ct)
    {
        try
        {
            byte[] packet = new byte[length], silence = new byte[length];
            // Wave needs at most 100 ms of trailing PCM. After that there is no reason
            // to wake the sender until a new nonzero sample actually arrives.
            int silentBlocks = 5;
            while (!ct.IsCancellationRequested)
            {
                await recorder.StandardOutput.BaseStream.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
                if (packet.AsSpan().SequenceEqual(silence))
                {
                    if (silentBlocks >= 5) continue;
                    silentBlocks++;
                    packets.Writer.TryWrite(silence);
                }
                else
                {
                    silentBlocks = 0;
                    packets.Writer.TryWrite(packet);
                    packet = new byte[length];
                }
                available.Set();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException ex) { failure ??= ex.Message; }
        finally { packets.Writer.TryComplete(); available.Set(); }
    }
    public byte[]? ReadPacket()
    {
        if (packets.Reader.TryRead(out var packet)) return packet;
        if (pump.IsCompleted) throw new IOException(failure ?? "默认播放设备的声音采集已结束。");
        return null;
    }
    public void WaitForPacket(CancellationToken token)
    {
        // Recheck cancellation and format negotiation even if the device is suspended.
        if (!token.IsCancellationRequested) available.WaitOne(100);
    }
    public void Dispose()
    {
        stop.Cancel();
        try { if (!recorder.HasExited) recorder.Kill(); } catch (InvalidOperationException) { }
        try { pump.GetAwaiter().GetResult(); }
        finally { recorder.Dispose(); stop.Dispose(); available.Dispose(); }
    }
}
