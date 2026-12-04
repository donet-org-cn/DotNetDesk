using System.Buffers.Binary;
using System.Text;
using Remote.Core;
using Xunit;

namespace Remote.Tests;

public class MediaTransferTests
{
    private static byte[] Clip(int type,int flags,byte[] body)
    { var p = new Packet(); p.U16(type); p.U16(flags); p.U32((uint)body.Length); p.Bytes(body); return p.Array(); }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RdpFileDescriptorsAndIndependentRangesRoundTrip(bool longNames)
    {
        var dir = Directory.CreateTempSubdirectory("rdp-file-test-");
        try
        {
            string path = Path.Combine(dir.FullName,"测试🌙.bin"); byte[] content = new byte[90013];
            new Random(42).NextBytes(content); File.WriteAllBytes(path,content);
            var sent = new List<byte[]>(); var channel = new ClipboardChannel(sent.Add,_=>{});
            channel.Process(Clip(7,0,[1,0,0,0,1,0,12,0,2,0,0,0,(byte)(longNames ? 22 : 20),0,0,0]));
            channel.Process(Clip(1,0,[])); channel.Process(Clip(3,1,[]));
            var confirmed = channel.PreparePaste("",CancellationToken.None,[LocalClipboardFile.FromFile(path)]).AsTask();
            var ad = sent[^1]; Assert.Equal(longNames ? 0 : 4,ad[2]); Assert.False(confirmed.IsCompleted);
            uint format = BinaryPrimitives.ReadUInt32LittleEndian(ad.AsSpan(8)); channel.Process(Clip(3,1,[]));
            Assert.Null(await confirmed);
            var get = new Packet(); get.U32(format); channel.Process(Clip(4,0,get.Array()));
            var descriptor = sent[^1][8..]; Assert.Equal(596,descriptor.Length);
            Assert.Equal("测试🌙.bin", Encoding.Unicode.GetString(descriptor[76..]).TrimEnd('\0'));
            byte[] Range(uint mode,int pos,int count)
            {
                var p = new Packet(); p.U32(42); p.U32(0); p.U32(mode); p.I64(pos); p.U32((uint)count);
                channel.Process(Clip(8,0,p.Array())); var answer = sent[^1];
                Assert.Equal(9,answer[0]); Assert.Equal(1,answer[2]); Assert.Equal(42,answer[8]); return answer[12..];
            }
            Assert.Equal(content.Length,BinaryPrimitives.ReadInt64LittleEndian(Range(1,0,8)));
            Assert.Equal(content,Range(2,0,65536).Concat(Range(2,65536,65536)).ToArray());
            // Reverse direction uses the ID assigned by the peer and the file's ordinal.
            var remote = (byte[])ad.Clone(); remote[8] = 0x71; channel.Process(remote);
            Assert.Equal(0x71,sent[^1][8]); channel.Process(Clip(5,1,descriptor));
            var selection = channel.RemoteFiles; var only = Assert.Single(selection.Items);
            Assert.Equal(content.Length,only.Size);
            var pending = channel.FetchRange(selection.Revision,only.Index,100,29,false,CancellationToken.None);
            var request = sent[^1]; Assert.Equal(100,BinaryPrimitives.ReadInt64LittleEndian(request.AsSpan(20)));
            var reply = new Packet(); reply.Bytes(request.AsSpan(8,4)); reply.Bytes(content.AsSpan(100,29));
            channel.Process(Clip(9,1,reply.Array())); Assert.Equal(content[100..129],await pending);
            var stale = channel.FetchRange(selection.Revision,0,0,8,true,CancellationToken.None);
            channel.Process(Clip(10,0,[77,0,0,0]));
            channel.Offer("新选区"); await Assert.ThrowsAsync<IOException>(()=>stale);
            Assert.Empty(channel.RemoteFiles.Items);
            var locked = new Packet(); locked.U32(43); locked.U32(0); locked.U32(2); locked.I64(10); locked.U32(40); locked.U32(77);
            channel.Process(Clip(8,0,locked.Array())); Assert.Equal(content[10..50],sent[^1][12..]);
            channel.Process(Clip(11,0,[77,0,0,0])); channel.Process(Clip(8,0,locked.Array())); Assert.Equal(2,sent[^1][2]);
        }
        finally { dir.Delete(true); }
    }
    [Fact]
    public async Task CancelledTightUploadRemovesItsStagingFileAndLeavesChannelUsable()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path,[1,2,3]); var file = LocalClipboardFile.FromFile(path);
            const uint start = 0xfc000106, data = start + 2, end = start + 4, remove = 0xfc000113, rename = 0xfc000115;
            var sent = new List<uint>(); var chunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TightFileTransfer transfer = null!;
            transfer = new(packet =>
            {
                uint type = BinaryPrimitives.ReadUInt32BigEndian(packet); sent.Add(type);
                if (type == data && chunk.TrySetResult()) return;
                transfer.Reply(type+1,null);
            });
            transfer.Negotiate([(start+1,"TGHTFTSFURLY"),(data+1,"TGHTFTSUDRLY"),(end+1,"TGHTFTSUERLY"),
                (remove+1,"TGHTFTSFTRLY"),(rename+1,"TGHTFTSFMRLY"),(TightFileTransfer.Failure,"TGHTFTLRFRLY")],
                [(start,"TGHTFTCFURST"),(data,"TGHTFTCUDRST"),(end,"TGHTFTCUERST"),(remove,"TGHTFTCFRRST"),(rename,"TGHTFTCFMRST")]);
            using var cancel = new CancellationTokenSource();
            var interrupted = transfer.Upload(file,"/inbox",cancel.Token);
            await chunk.Task.WaitAsync(TimeSpan.FromSeconds(2)); cancel.Cancel(); transfer.Reply(data+1,null);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
            Assert.Equal(new[] {start,data,end,remove},sent); Assert.True(transfer.Enabled);
            sent.Clear(); await transfer.Upload(file,"/inbox",CancellationToken.None);
            Assert.Equal(new[] {start,data,end,rename},sent);
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public void DecodesPcmFloatG711AndBothAdpcmBlockLayouts()
    {
        static short[] Decode(RdpAudioFormat f,byte[] bytes)
        {
            Assert.True(f.Supported()); var pcm = f.Decode(bytes); Assert.Equal(16,pcm.Bits);
            return Enumerable.Range(0,pcm.Data.Length/2).Select(i=>BinaryPrimitives.ReadInt16LittleEndian(pcm.Data.AsSpan(i*2))).ToArray();
        }
        Assert.Equal(new short[]{32767,-32768},Decode(new(1,1,44100,24,3,[]),[255,255,127,0,0,128]));
        Assert.Equal(new short[]{16384,-16384},Decode(new(3,2,48000,32,8,[]),[0,0,0,63,0,0,0,191]));
        Assert.Equal(new short[]{0,32124,-32124},Decode(new(7,1,8000,8,1,[]),[255,128,0]));
        Assert.Equal(new short[]{8,-8},Decode(new(6,1,8000,8,1,[]),[213,85]));
        Assert.Equal(new short[]{500,1000,1016,1000},Decode(new(2,1,16000,4,8,[4,0,1,0,0,1,0,0]),[0,16,0,232,3,244,1,31]));
        var stereo = Decode(new(17,2,22050,4,16,[9,0]),[0,0,0,0,100,0,0,0,0x77,0,0,0,0,0,0,0]);
        Assert.Equal(18,stereo.Length); Assert.Equal(new short[]{0,100,11,100,41,100},stereo[..6]);
        Assert.False(new RdpAudioFormat(17,2,44100,4,16,[100,0]).Supported());
    }
}
