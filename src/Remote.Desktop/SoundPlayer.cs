using Remote.Core;
using SDL;
using static SDL.SDL3;

namespace Remote.Desktop;

internal sealed unsafe class SoundPlayer : IDisposable
{
    private SDL_AudioStream* output;
    private (int Rate, int Channels, int Bits) format;
    private bool initialized;
    internal void Play(AudioBlock block)
    {
        var current = (block.Rate, block.Channels, block.Bits);
        if (!initialized)
        {
            if (!SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO)) throw new IOException(SDL_GetError());
            initialized = true;
        }
        if (output == null || format != current)
        {
            if (output != null) SDL_DestroyAudioStream(output);
            var spec = new SDL_AudioSpec
            {
                freq = block.Rate,
                channels = block.Channels,
                format = block.Bits == 8 ? SDL_AudioFormat.SDL_AUDIO_U8 : SDL_AudioFormat.SDL_AUDIO_S16LE
            };
            output = SDL_OpenAudioDeviceStream(SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &spec, null, 0);
            if (output == null || !SDL_ResumeAudioStreamDevice(output)) throw new IOException(SDL_GetError());
            format = current;
        }
        if (SDL_GetAudioStreamQueued(output) > block.Rate * block.Channels * (block.Bits / 8) / 3)
            SDL_ClearAudioStream(output);
        fixed (byte* samples = block.Data)
            if (!SDL_PutAudioStreamData(output, (nint)samples, block.Data.Length)) throw new IOException(SDL_GetError());
    }
    public void Dispose()
    {
        if (output != null) { SDL_DestroyAudioStream(output); output = null; }
        if (initialized) { SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO); initialized = false; }
    }
}
