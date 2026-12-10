using ClipDeck.Export;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// The editor's preview and its export command have to agree about what is audible.
///
/// They did not: WPF's MediaElement plays only one of a clip's audio tracks (measured to
/// be the last one — system audio), so the preview never sounded the microphone and the
/// mix faders moved something nobody could hear. The preview now does its own mixing, and
/// these tests pin it to the same mapping the exporter uses.
/// </summary>
public sealed class PreviewMixTests
{
    private static MixState Mix(AudioExportMode mode, bool twoTracks = true,
                                float mic = 1f, float sys = 1f, bool gif = false) =>
        MixState.For(mode, twoTracks, mic, sys, gif);

    [Fact]
    public void A_mixed_export_sounds_both_tracks_at_their_own_gains()
    {
        var m = Mix(AudioExportMode.Mixed, mic: 1.8f, sys: 0.5f);

        Assert.True(m.Mic);
        Assert.True(m.System);
        Assert.Equal(1.8f, m.MicGain);
        Assert.Equal(0.5f, m.SystemGain);
    }

    [Fact]
    public void Microphone_only_silences_system_audio()
    {
        // The exact case the user hit: choosing "Microphone only" still played desktop
        // audio, which made it impossible to tell whether the mic was being captured.
        var m = Mix(AudioExportMode.MicOnly, mic: 1.2f, sys: 1f);

        Assert.True(m.Mic);
        Assert.False(m.System);
        Assert.Equal(1.2f, m.MicGain);
    }

    [Fact]
    public void System_only_silences_the_microphone()
    {
        var m = Mix(AudioExportMode.SystemOnly, sys: 0.9f);

        Assert.False(m.Mic);
        Assert.True(m.System);
        Assert.Equal(0.9f, m.SystemGain);
    }

    [Fact]
    public void Keep_separate_sounds_both_tracks_because_the_export_now_carries_both_gains()
    {
        var m = Mix(AudioExportMode.KeepSeparate, mic: 2f, sys: 0.25f);

        Assert.True(m.Mic);
        Assert.True(m.System);
        Assert.Equal(2f, m.MicGain);
        Assert.Equal(0.25f, m.SystemGain);
    }

    [Fact]
    public void No_audio_is_silent()
    {
        Assert.Equal(MixState.Silent, Mix(AudioExportMode.None, mic: 2f, sys: 2f));
    }

    [Fact]
    public void A_gif_is_silent_whatever_the_audio_mode_says()
    {
        Assert.Equal(MixState.Silent, Mix(AudioExportMode.Mixed, gif: true));
        Assert.Equal(MixState.Silent, Mix(AudioExportMode.MicOnly, gif: true));
    }

    [Theory]
    [InlineData(AudioExportMode.Mixed)]
    [InlineData(AudioExportMode.KeepSeparate)]
    [InlineData(AudioExportMode.MicOnly)]
    public void A_single_track_clip_never_tries_to_sound_a_second_track(AudioExportMode mode)
    {
        // Exporter degrades these to "-map 0:a:0?" on a one-track clip, so the preview
        // must not invent a system track that the file does not have.
        var m = Mix(mode, twoTracks: false);

        Assert.True(m.Mic);
        Assert.False(m.System);
    }

    [Fact]
    public void System_only_on_a_single_track_clip_plays_that_track_with_its_own_fader()
    {
        // Matches the exporter, which maps 0:a:0 and applies the system fader to it.
        var m = Mix(AudioExportMode.SystemOnly, twoTracks: false, mic: 3f, sys: 0.4f);

        Assert.True(m.Mic);
        Assert.False(m.System);
        Assert.Equal(0.4f, m.MicGain);
    }

    [Fact]
    public void A_fader_at_zero_mutes_a_track_without_detaching_it()
    {
        // The track stays selected so its meter keeps showing signal; only the gain is 0.
        var m = Mix(AudioExportMode.Mixed, mic: 0f);

        Assert.True(m.Mic);
        Assert.Equal(0f, m.MicGain);
    }
}
