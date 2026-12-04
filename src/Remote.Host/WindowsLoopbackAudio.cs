using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Remote.Host;

[SupportedOSPlatform("windows")]
internal sealed class WindowsLoopbackAudio : IHostAudio
{
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private IDeviceEnumerator? devices;
    private IDevice? device;
    private IAudioClient? client;
    private ICaptureClient? capture;
    private string deviceId = "";
    private long nextCheck;
    private bool started;

    internal WindowsLoopbackAudio(int rate)
    {
        try
        {
            devices = (IDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(EnumeratorClass, true)!)!;
            devices.GetDefaultAudioEndpoint(0, 1, out device); // eRender, eMultimedia
            device.GetId(out deviceId);
            var id = typeof(IAudioClient).GUID;
            device.Activate(ref id, 1, 0, out var audio);
            client = (IAudioClient)audio;
            var format = new WaveFormat { Tag = 1, Channels = 2, Rate = rate, Average = rate * 4, Align = 4, Bits = 16 };
            const uint Loopback = 0x20000, AutoConvertPcm = 0x80000000, DefaultSrcQuality = 0x08000000;
            client.Initialize(0, Loopback | AutoConvertPcm | DefaultSrcQuality, 1_000_000, 0, ref format, 0);
            id = typeof(ICaptureClient).GUID;
            client.GetService(ref id, out var service);
            capture = (ICaptureClient)service;
            client.Start(); started = true;
            nextCheck = Environment.TickCount64 + 2000;
        }
        catch { Dispose(); throw; }
    }

    public byte[]? ReadPacket()
    {
        if (Environment.TickCount64 >= nextCheck)
        {
            nextCheck = Environment.TickCount64 + 2000;
            devices!.GetDefaultAudioEndpoint(0, 1, out var current);
            try
            {
                current.GetId(out var currentId);
                if (currentId != deviceId) throw new IOException("默认播放设备已更换。");
            }
            finally { Marshal.ReleaseComObject(current); }
        }
        capture!.GetNextPacketSize(out uint available);
        if (available == 0) return null;
        capture.GetBuffer(out nint samples, out uint frames, out uint flags, 0, 0);
        try
        {
            if (frames > 48000) throw new IOException("系统音频缓冲超出范围。");
            byte[] data = new byte[checked((int)frames * 4)];
            if ((flags & 2) == 0 && samples != 0) Marshal.Copy(samples, data, 0, data.Length);
            return data;
        }
        finally { capture.ReleaseBuffer(frames); }
    }

    public void Dispose()
    {
        if (started)
        {
            try { client!.Stop(); } catch (COMException) { }
            started = false;
        }
        if (capture != null) { Marshal.ReleaseComObject(capture); capture = null; }
        if (client != null) { Marshal.ReleaseComObject(client); client = null; }
        if (device != null) { Marshal.ReleaseComObject(device); device = null; }
        if (devices != null) { Marshal.ReleaseComObject(devices); devices = null; }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal int Rate, Average;
        internal ushort Align, Bits, Extra;
    }

    // WASAPI vtables must retain their native method order, including slots unused by loopback.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint state, out nint collection);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, uint context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void OpenPropertyStore(uint mode, out nint store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int mode, uint flags, long duration, long period, ref WaveFormat format, nint session);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        void IsFormatSupported(int mode, nint format, out nint closest);
        void GetMixFormat(out nint format);
        void GetDevicePeriod(out long typical, out long minimum);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(nint handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }
    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureClient
    {
        void GetBuffer(out nint data, out uint frames, out uint flags, nint position, nint timestamp);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
}
