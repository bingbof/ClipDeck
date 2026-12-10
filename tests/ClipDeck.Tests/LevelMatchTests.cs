using ClipDeck.Export;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// "Match levels" has to reason about a voice that stops between sentences, against game
/// audio that never stops.
///
/// The first version averaged each track over the whole clip, which counts a microphone's
/// silences against it: on a clip where someone speaks a tenth of the time, a correctly
/// set mic measured about 10 dB quieter than it really was, and matching would have
/// pushed it 7 dB too hot — straight into the limiter. Levels are now compared only while
/// each track is actually sounding.
/// </summary>
public sealed class LevelMatchTests
{
    private static TrackLevel Track(double peak, double active) => new(peak, active);

    [Fact]
    public void A_mic_that_is_already_louder_is_turned_down_not_up()
    {
        // The real case: speech peaking healthily, above the game audio while it sounds.
        var result = LevelMatcher.Match(
            mic: Track(peak: -6, active: -27),
            system: Track(peak: -9, active: -30),
            systemFaderPercent: 100, faderMax: 400);

        Assert.True(result.Percent < 100);
        Assert.Equal(0, result.ShortfallDb);
    }

    [Fact]
    public void A_genuinely_quiet_mic_is_raised_to_meet_the_other_track()
    {
        // 12 dB under while sounding, and peaking at -40 so there is room to lift it.
        var result = LevelMatcher.Match(
            mic: Track(peak: -40, active: -42),
            system: Track(peak: -24, active: -30),
            systemFaderPercent: 100, faderMax: 400);

        Assert.Equal(398, result.Percent, 0);   // 10^(12/20) = 3.98x
        Assert.Equal(0, result.ShortfallDb);
    }

    [Fact]
    public void The_fader_ceiling_stops_a_hopeless_boost_and_says_how_short_it_fell()
    {
        // 20 dB under wants 10x, but the fader stops at 4x.
        var result = LevelMatcher.Match(
            mic: Track(peak: -50, active: -50),
            system: Track(peak: -24, active: -30),
            systemFaderPercent: 100, faderMax: 400);

        Assert.Equal(400, result.Percent);
        Assert.Equal(8, result.ShortfallDb, 0);  // 20*log10(1000/400)
        Assert.False(result.LimitedByClipping);
    }

    [Fact]
    public void A_mic_with_no_headroom_is_not_boosted_into_the_limiter()
    {
        // Peaks at -3 dB already: only 1.41x available however far under it averages.
        var result = LevelMatcher.Match(
            mic: Track(peak: -3, active: -40),
            system: Track(peak: -10, active: -28),
            systemFaderPercent: 100, faderMax: 400);

        Assert.Equal(141, result.Percent, 0);
        Assert.True(result.LimitedByClipping);
        Assert.True(result.ShortfallDb > 0);
    }

    [Fact]
    public void The_other_track_s_own_fader_is_taken_into_account()
    {
        // Matching means matching what will be heard, not the raw file.
        var result = LevelMatcher.Match(
            mic: Track(peak: -40, active: -36),
            system: Track(peak: -20, active: -30),
            systemFaderPercent: 50, faderMax: 400);

        // 6 dB under, but the other track is already halved, so they are level as they are.
        Assert.Equal(100, result.Percent, 0);
    }

    [Fact]
    public void A_silent_track_leaves_the_fader_alone()
    {
        Assert.Equal(100, LevelMatcher.Match(TrackLevel.Silent, Track(-10, -20), 100, 400).Percent);
        Assert.Equal(100, LevelMatcher.Match(Track(-10, -20), TrackLevel.Silent, 100, 400).Percent);
    }

    [Fact]
    public void Matching_never_pushes_a_fader_above_its_own_maximum()
    {
        var result = LevelMatcher.Match(
            mic: Track(peak: -80, active: -80),
            system: Track(peak: -6, active: -10),
            systemFaderPercent: 200, faderMax: 400);

        Assert.InRange(result.Percent, 0, 400);
    }
}
