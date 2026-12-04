using System.Buffers.Binary;

namespace Remote.Core;

internal sealed record RdpAudioFormat(int Tag, int Channels, int Rate, int Bits, int Align, byte[] Extra)
{
    private static readonly int[] Steps = [7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767];
    private static readonly int[] IndexDelta = [-1,-1,-1,-1,2,4,6,8];
    private static readonly int[] Adapt = [230,230,230,230,307,409,512,614,768,614,512,409,307,230,230,230];
    private static readonly byte[] WaveSubformat = [0,0,0,0,16,0,128,0,0,170,0,56,155,113];
    private int Codec => Tag == 0xfffe && Extra.Length >= 22 &&
        Extra.AsSpan(8,14).SequenceEqual(WaveSubformat)
            ? BinaryPrimitives.ReadUInt16LittleEndian(Extra.AsSpan(6)) : Tag;
    public bool Supported()
    {
        if (Channels is not (1 or 2) || Rate is < 8000 or > 192000 || Align <= 0) return false;
        return Codec switch
        {
            1 => Bits is 8 or 16 or 24 or 32 && Align == Channels * Bits / 8,
            3 => Bits == 32 && Align == Channels * 4,
            6 or 7 => Bits == 8 && Align == Channels,
            17 => Bits == 4 && Align >= Channels * 4 && (Align - Channels * 4) % (4 * Channels) == 0 &&
                Extra.Length >= 2 && SamplesPerBlock == 1 + (Align - Channels * 4) * 2 / Channels,
            2 => Bits == 4 && Align >= Channels * 7 && Extra.Length >= 8 && Coefficients is > 0 and <= 256 &&
                Extra.Length >= 4 + 4 * Coefficients && SamplesPerBlock == 2 + 2 * (Align - Channels * 7) / Channels,
            _ => false
        };
    }
    private int SamplesPerBlock => BinaryPrimitives.ReadUInt16LittleEndian(Extra);
    private int Coefficients => BinaryPrimitives.ReadUInt16LittleEndian(Extra.AsSpan(2));
    public AudioBlock Decode(byte[] data)
    {
        if (data.Length % Align != 0) throw new InvalidDataException("声音块未按格式对齐。");
        int codec = Codec;
        if (codec == 1 && Bits is 8 or 16) return new(Rate,Channels,Bits,data);
        if (codec is 2 or 17)
        {
            byte[] pcm = new byte[checked(data.Length / Align * SamplesPerBlock * Channels * 2)];
            for (int pos = 0, output = 0; pos < data.Length; pos += Align, output += SamplesPerBlock * Channels * 2)
                DecodeBlock(data.AsSpan(pos,Align),pcm.AsSpan(output),codec);
            return new(Rate,Channels,16,pcm);
        }
        int step = Bits / 8;
        byte[] result = new byte[data.Length / step * 2];
        for (int i = 0, o = 0; i < data.Length; i += step, o += 2)
        {
            int sample;
            if (codec == 1) sample = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i + step - 2));
            else if (codec == 3)
            {
                float f = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(i));
                sample = float.IsFinite(f) ? (int)Math.Clamp(f * 32768, -32768, 32767) : 0;
            }
            else if (codec == 7)
            {
                int u = data[i] ^ 255, magnitude = (((u & 15) * 8 + 132) << ((u >> 4) & 7)) - 132;
                sample = (u & 128) == 0 ? magnitude : -magnitude;
            }
            else
            {
                int a = data[i] ^ 85, exponent = (a >> 4) & 7;
                int magnitude = ((a & 15) * 16 + (exponent == 0 ? 8 : 264)) << Math.Max(0,exponent - 1);
                sample = (a & 128) != 0 ? magnitude : -magnitude;
            }
            BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(o),(short)sample);
        }
        return new(Rate,Channels,16,result);
    }
    private void DecodeBlock(ReadOnlySpan<byte> b, Span<byte> pcm, int codec)
    {
        Span<int> prev = stackalloc int[2], older = stackalloc int[2], state = stackalloc int[2], predictor = stackalloc int[2];
        for (int ch = 0; ch < Channels; ch++)
        {
            if (codec == 17)
            {
                prev[ch] = BinaryPrimitives.ReadInt16LittleEndian(b[(4 * ch)..]); state[ch] = b[4 * ch + 2];
                if (state[ch] >= Steps.Length) throw new InvalidDataException("IMA ADPCM 步长无效。");
                Write(pcm,ch,prev[ch]);
            }
            else
            {
                predictor[ch] = b[ch];
                if (predictor[ch] >= Coefficients) throw new InvalidDataException("MS ADPCM 系数无效。");
                state[ch] = Math.Max(16,(int)BinaryPrimitives.ReadUInt16LittleEndian(b[(Channels + 2 * ch)..]));
                prev[ch] = BinaryPrimitives.ReadInt16LittleEndian(b[(3 * Channels + 2 * ch)..]);
                older[ch] = BinaryPrimitives.ReadInt16LittleEndian(b[(5 * Channels + 2 * ch)..]);
                Write(pcm,ch,older[ch]); Write(pcm,Channels + ch,prev[ch]);
            }
        }
        int start = Channels * (codec == 17 ? 4 : 7);
        for (int i = 0; i < (b.Length - start) * 2; i++)
        {
            int value = b[start + i / 2], ch, output;
            if (codec == 17)
            {
                int nibble = (i & 1) == 0 ? value & 15 : value >> 4;
                ch = i / 8 % Channels;
                int step = Steps[state[ch]], mag = nibble & 7;
                int delta = (step >> 3) + ((mag & 4) != 0 ? step : 0) + ((mag & 2) != 0 ? step >> 1 : 0) + ((mag & 1) != 0 ? step >> 2 : 0);
                prev[ch] = Math.Clamp(prev[ch] + ((nibble & 8) == 0 ? delta : -delta),-32768,32767);
                state[ch] = Math.Clamp(state[ch] + IndexDelta[mag],0,88);
                output = (1 + i / (8 * Channels) * 8 + i % 8) * Channels + ch;
            }
            else
            {
                int nibble = (i & 1) == 0 ? value >> 4 : value & 15; ch = i % Channels;
                int at = 4 + 4 * predictor[ch];
                long prediction = ((long)prev[ch] * BinaryPrimitives.ReadInt16LittleEndian(Extra.AsSpan(at)) +
                    (long)older[ch] * BinaryPrimitives.ReadInt16LittleEndian(Extra.AsSpan(at + 2))) / 256;
                older[ch] = prev[ch]; prev[ch] = (int)Math.Clamp(prediction + (nibble >= 8 ? nibble - 16 : nibble) * (long)state[ch],-32768,32767);
                state[ch] = (int)Math.Clamp((long)Adapt[nibble] * state[ch] / 256,16,int.MaxValue);
                output = 2 * Channels + i;
            }
            Write(pcm,output,prev[ch]);
        }
    }
    private static void Write(Span<byte> pcm,int index,int value) =>
        BinaryPrimitives.WriteInt16LittleEndian(pcm[(index * 2)..],(short)value);
}
