using System.Buffers.Binary;
using System.Text;
using Remote.Core;
using Xunit;

namespace Remote.Tests;

public class ChannelTests
{
    [Fact]
    public void ClipboardExchangesUnicodeAndSerializesRequests()
    {
        List<byte[]> sent = []; string? remote = null;
        var c = new ClipboardChannel(sent.Add, t => remote = t);
        void In(int type, int flags, byte[] body)
        { var p = new Packet(); p.U16(type); p.U16(flags); p.U32((uint)body.Length); p.Bytes(body); c.Process(p.Array()); }
        In(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 2, 0, 0, 0]); In(1, 0, []);
        c.Offer("本机\n文字"); In(4, 0, [13, 0, 0, 0]);
        Assert.Equal("本机\r\n文字\0", Encoding.Unicode.GetString(sent[^1][8..]));
        In(2, 0, [13, 0, 0, 0, 0, 0]); In(2, 0, [13, 0, 0, 0, 0, 0]);
        In(5, 1, Encoding.Unicode.GetBytes("旧\0")); Assert.Null(remote);
        In(5, 1, Encoding.Unicode.GetBytes("远程🌏\0")); Assert.Equal("远程🌏", remote);
        In(2, 0, [13, 0, 0, 0, 0, 0]); In(2, 0, []);
        In(5, 1, Encoding.Unicode.GetBytes("已失效\0")); Assert.Equal("远程🌏", remote);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasteWaitsForItsOwnFormatListResponse(bool accept)
    {
        List<byte[]> sent = [];
        var c = new ClipboardChannel(sent.Add, _ => { });
        c.Process([1,0,0,0,0,0,0,0]); // Initial list
        c.Offer("先前的内容");
        var paste = c.PreparePaste("当前\n🌏", CancellationToken.None).AsTask();
        byte[] ack = [3,0,1,0,0,0,0,0];
        c.Process(ack); c.Process(ack);
        Assert.False(paste.IsCompleted);
        ack[2] = accept ? (byte)1 : (byte)2; c.Process(ack);
        if (accept)
        {
            Assert.Null(await paste);
            c.Process([4,0,0,0,4,0,0,0,13,0,0,0]);
            Assert.Equal("当前\r\n🌏\0", Encoding.Unicode.GetString(sent[^1][8..]));
        }
        else Assert.Contains("拒绝", await paste);
    }
    [Fact]
    public async Task MissingClipboardAckTimesOutAndLateAckCannotConfirmNextPaste()
    {
        var c = new ClipboardChannel(_ => { }, _ => { });
        var first = c.PreparePaste("first", CancellationToken.None).AsTask();
        c.Process([1,0,0,0,0,0,0,0]);
        Assert.Contains("未确认", await first.WaitAsync(TimeSpan.FromSeconds(6)));
        using var stop = new CancellationTokenSource();
        var second = c.PreparePaste("second", stop.Token).AsTask();
        c.Process([3,0,1,0,0,0,0,0]);
        Assert.False(second.IsCompleted);
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }
    [Fact]
    public void SoundNegotiatesPcmAndAcknowledgesBothWaveFormats()
    {
        List<byte[]> sent = []; List<AudioBlock> samples = []; var s = new SoundChannel(sent.Add, samples.Add);
        var p = new Packet(); p.U16(7); p.U16(38); p.Zero(14); p.U16(1); p.U8(0); p.U16(8); p.U8(0);
        p.U16(1); p.U16(2); p.U32(48000); p.U32(192000); p.U16(4); p.U16(16); p.U16(0); s.Process(p.Array());
        Assert.Equal(7, sent[0][0]); Assert.Equal(12, sent[1][0]);
        s.Process([13, 0, 16, 0, 1, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4]);
        s.Process([2, 0, 16, 0, 2, 0, 0, 0, 5, 0, 0, 0, 5, 6, 7, 8]); s.Process([0, 0, 0, 0, 9, 10, 11, 12]);
        Assert.Equal(48000, samples[0].Rate); Assert.Equal(new byte[] { 5, 6, 7, 8, 9, 10, 11, 12 }, samples[1].Data);
        Assert.Equal(new byte[] { 5, 0, 4, 0, 2, 0, 5, 0 }, sent[^1]);
    }
    [Fact]
    public void FragmentsAreBoundedAndJoined()
    {
        var f = new ChannelFragments();
        Assert.Null(f.Add([4, 0, 0, 0, 1, 0, 0, 0, 5, 6]));
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, f.Add([4, 0, 0, 0, 2, 0, 0, 0, 7, 8]));
        Assert.Throws<InvalidDataException>(() => f.Add([4, 0, 0, 0, 2, 0, 0, 0, 1]));
        Assert.Throws<InvalidDataException>(() => f.Add([0, 0, 0, 127, 1, 0, 0, 0]));
    }
    [Fact]
    public void RedirectedDriveRoundTripsAndEnforcesReadOnly()
    {
        string dir = Directory.CreateTempSubdirectory("remote-drive-test-").FullName;
        try
        {
            byte[] completion = [];
            using var d = new DriveChannel(dir, true, b => completion = b);
            byte[] Io(DriveChannel drive, uint file, uint op, Packet body, uint minor = 0)
            {
                var p = new Packet(); p.U16(0x4472); p.U16(0x4952); p.U32(1); p.U32(file); p.U32(42); p.U32(op); p.U32(minor);
                p.Bytes(body.Array()); drive.Process(p.Array()); return completion;
            }
            Packet Create(string name, uint disp, uint access)
            {
                var p = new Packet(); p.U32(access); p.I64(0); p.U32(0); p.U32(7); p.U32(disp); p.U32(0);
                p.U32((uint)name.Length * 2); p.Wide(name); return p;
            }
            byte[] made = Io(d, 0, 0, Create(@"\hello.txt", 2, 0xc0000000));
            uint Status(byte[] b) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(12));
            Assert.Equal(0u, Status(made)); uint id = BinaryPrimitives.ReadUInt32LittleEndian(made.AsSpan(16));
            var w = new Packet(); w.U32(4); w.I64(0); w.Zero(20); w.Bytes("test"u8);
            Assert.Equal(0u, Status(Io(d, id, 4, w))); var read = new Packet(); read.U32(4); read.I64(0); read.Zero(20);
            Assert.Equal("test"u8.ToArray(), Io(d, id, 3, read)[20..]); Io(d, id, 2, new Packet());
            Assert.Equal("test", File.ReadAllText(Path.Combine(dir, "hello.txt")));
            using var ro = new DriveChannel(dir, false, b => completion = b);
            Assert.NotEqual(0u, Status(Io(ro, 0, 0, Create(@"\hello.txt", 4, 0x40000000))));
            Assert.NotEqual(0u, Status(Io(ro, 0, 0, Create(@"\..\other", 1, 0x80000000))));
            Assert.Throws<UnauthorizedAccessException>(() => d.Resolve(@"\hello.txt:other"));
            Assert.Throws<UnauthorizedAccessException>(() => d.Resolve(@"\NUL.txt"));
            var rootHandle = Io(d, 0, 0, Create(@"\", 1, 0x80000000));
            Assert.Equal(0u, Status(rootHandle));
            uint directory = BinaryPrimitives.ReadUInt32LittleEndian(rootHandle.AsSpan(16));
            var query = new Packet(); query.U32(3); query.U8(1); query.U32(6); query.Zero(23); query.Wide("\\*\0");
            var entry = Io(d, directory, 12, query, 1);
            Assert.Equal(0u, Status(entry)); Assert.Equal("hello.txt", Encoding.Unicode.GetString(entry.AsSpan(20 + 93)));
            var more = new Packet(); more.U32(3); more.U8(0); more.U32(0); more.Zero(23);
            Assert.Equal(0x80000006u, Status(Io(d, directory, 12, more, 1)));
            var open = Io(d, 0, 0, Create(@"\hello.txt", 1, 0x10010000));
            uint file = BinaryPrimitives.ReadUInt32LittleEndian(open.AsSpan(16));
            Packet Set(uint kind, byte[] data)
            { var p = new Packet(); p.U32(kind); p.U32((uint)data.Length); p.Zero(24); p.Bytes(data); return p; }
            var name = new Packet(); name.U16(0); name.U32(18); name.Wide(@"\moved.md");
            Assert.Equal(0u, Status(Io(d, file, 6, Set(10, name.Array()))));
            Assert.True(File.Exists(Path.Combine(dir, "moved.md")));
            Assert.Equal(0u, Status(Io(d, file, 6, Set(13, []))));
            Assert.Equal(0u, Status(Io(d, file, 2, new Packet())));
            Assert.False(File.Exists(Path.Combine(dir, "moved.md")));
        }
        finally { File.Delete(Path.Combine(dir, "hello.txt")); File.Delete(Path.Combine(dir, "moved.md")); Directory.Delete(dir); }
    }
}
