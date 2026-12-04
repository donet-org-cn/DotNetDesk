using Remote.Core;
using Remote.Desktop;
using SDL;
using Xunit;

namespace Remote.Tests;

public class PlaybackTests
{
    [Fact]
    public void SdlPlaysBothPcmFormatsAndReopensAfterDisconnect()
    {
        Assert.True(SDL3.SDL_SetHint("SDL_AUDIO_DRIVER", "dummy"));
        try
        {
            using var player = new SoundPlayer();
            var stereo = new AudioBlock(48000, 2, 16, new byte[3840]);
            player.Play(stereo);
            Assert.Equal("dummy", SDL3.SDL_GetCurrentAudioDriver());
            player.Play(new(16000, 1, 8, new byte[320]));
            player.Dispose();
            player.Play(stereo);
        }
        finally { SDL3.SDL_ResetHint("SDL_AUDIO_DRIVER"); }
    }
}
