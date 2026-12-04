using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Remote.Core;

namespace Remote.Host;

internal sealed class HostSoundChannel(Action<byte[]> send)
{
    // mstsc's PCM output on some Windows builds plays 48 kHz samples at 44.1 kHz.
    // Prefer 44.1 kHz when available and keep the peer's actual format index on the wire.
    private static readonly int[] OfferedRates = [44100, 48000, 22050];
    private readonly object gate = new();
    private readonly Dictionary<byte, long> outstanding = [];
    private int rate, format, version;
    private int silenceTailFrames;
    private byte nextBlock;
    private ushort trainingStamp;
    private bool training, ready;

    internal void Start()
    {
        var body = new Packet(); body.Zero(14); body.U16(OfferedRates.Length); body.U8(0); body.U16(8); body.U8(0);
        foreach (int hz in OfferedRates)
        {
            body.U16(1); body.U16(2); body.U32((uint)hz); body.U32((uint)hz * 4);
            body.U16(4); body.U16(16); body.U16(0);
        }
        send(Message(7, body.Array()));
    }

    internal void Process(byte[] message)
    {
        var header = new Reader(message); int type = header.U8(); header.U8();
        var body = new Reader(header.Take(header.U16()));
        lock (gate)
        {
            if (type == 7)
            {
                bool plays = (body.U32() & 1) != 0;
                body.Take(10); int count = body.U16(); body.U8(); version = body.U16(); body.U8();
                if (count > 256) throw new InvalidDataException("RDP 音频格式过多。");
                rate = 0; ready = training = false; silenceTailFrames = 0; outstanding.Clear();
                int best = OfferedRates.Length;
                for (int i = 0; i < count; i++)
                {
                    int tag = body.U16(), channels = body.U16(); uint hz = body.U32(), speed = body.U32();
                    int align = body.U16(), bits = body.U16(); body.Take(body.U16());
                    if (!plays || tag != 1 || channels != 2 || align != 4 || bits != 16 || hz > 48000 || speed != hz * 4) continue;
                    int priority = Array.IndexOf(OfferedRates, (int)hz);
                    if (priority >= 0 && priority < best) { best = priority; rate = (int)hz; format = i; }
                }
                if (version < 6 && rate > 0) Train();
            }
            else if (type == 12 && version >= 6 && rate > 0 && !training && !ready)
            { body.Take(4); Train(); }
            else if (type == 6 && training && body.U16() == trainingStamp && body.U16() == 0)
            { training = false; ready = true; }
            else if (type == 5) { body.U16(); outstanding.Remove(body.U8()); }
        }
    }

    private void Train()
    {
        training = true; trainingStamp = unchecked((ushort)Environment.TickCount64);
        var p = new Packet(); p.U16(trainingStamp); p.U16(0);
        send(Message(6, p.Array()));
    }

    internal void Capture(IHostDesktop desktop, Action<string> status, CancellationToken token)
    {
        IHostAudio? source = null;
        int currentRate = 0;
        bool reported = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                int selected;
                lock (gate) selected = ready ? rate : 0;
                if (selected != 0 && desktop.IsPaused) selected = 0;
                int delay = selected == 0 ? 100 : 10;
                byte[]? samples = null;
                if (currentRate != selected) { source?.Dispose(); source = null; currentRate = selected; }
                if (selected != 0)
                {
                    try
                    {
                        source ??= desktop.OpenAudio(selected);
                        if (source == null) return;
                        samples = source.ReadPacket();
                        if (reported) { status("系统声音共享已恢复。"); reported = false; }
                    }
                    catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
                    {
                        source?.Dispose(); source = null; delay = 1500;
                        if (!reported)
                        {
                            status($"默认播放设备暂不可用（0x{ex.HResult:X8}），正在重试。");
                            send(Message(1, [])); reported = true;
                        }
                    }
                }
                if (samples is { Length: >= 4 })
                {
                    // At most 20 ms per PDU, including when WASAPI delivers a backlog.
                    int max = selected / 50 * 4;
                    for (int at = 0; at < samples.Length && !token.IsCancellationRequested && !desktop.IsPaused; at += max)
                        Wave(samples.AsSpan(at, Math.Min(max, samples.Length - at)), selected);
                    continue;
                }
                if (source != null) source.WaitForPacket(token);
                else if (token.WaitHandle.WaitOne(delay)) break;
            }
        }
        finally { source?.Dispose(); }
    }

    internal void Wave(ReadOnlySpan<byte> samples, int sampleRate)
    {
        lock (gate)
        {
            if (!ready || rate != sampleRate || samples.Length < 4 || samples.Length % 4 != 0) return;
            // A short tail preserves the timing of pauses within speech. Long digital silence
            // needs no RDP block or confirmation. Even a one-bit signal resumes immediately.
            if (!samples.ContainsAnyExcept((byte)0))
            {
                if (silenceTailFrames == 0) return;
                int frames = Math.Min(silenceTailFrames, samples.Length / 4);
                silenceTailFrames -= frames;
                samples = samples[..(frames * 4)];
            }
            else silenceTailFrames = rate / 10;
            long now = Environment.TickCount64;
            if (outstanding.Count >= 16)
            {
                if (now - outstanding.Values.Min() < 1500) return;
                outstanding.Clear();
            }
            byte block = nextBlock++;
            var body = new Packet(); body.U16(unchecked((ushort)now)); body.U16(format); body.U8(block); body.Zero(3);
            outstanding[block] = now;
            if (version >= 8)
            {
                body.U32(unchecked((uint)now)); body.Bytes(samples); send(Message(13, body.Array()));
            }
            else
            {
                body.Bytes(samples[..4]);
                byte[] info = Message(2, body.Array());
                BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(2), checked((ushort)(8 + samples.Length)));
                send(info);
                byte[] wave = samples.ToArray(); wave.AsSpan(0, 4).Clear(); send(wave);
            }
        }
    }

    private static byte[] Message(int type, ReadOnlySpan<byte> body)
    {
        var p = new Packet(); p.U8(type); p.U8(0); p.U16(body.Length); p.Bytes(body); return p.Array();
    }
}
