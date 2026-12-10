using System;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// Simulates a capture buffer fed by a device clock and drained at the system clock's pace,
/// read every 5 ms like the PCM feeder, with 10 ms device packets.
/// </summary>
public sealed class BacklogTrimmerTests
{
    private const int Rate = 44100;

    /// <summary>Runs <paramref name="minutes"/> of capture; returns the final standing backlog in ms.</summary>
    private static (double backlogMs, BacklogTrimmer trimmer) Run(double ppmFast, double minutes, bool trim = true)
    {
        var t = new BacklogTrimmer();
        double deviceFrames = 0, readFrames = 0;
        double nextPacket = 0;
        double buffered = 0;               // frames
        double minLastWindow = double.MaxValue, min = double.MaxValue;
        long lastWindow = 0;
        long totalMs = (long)(minutes * 60_000);
        for (long ms = 0; ms <= totalMs; ms += 5)
        {
            // Device delivers 10 ms packets, at its own (slightly fast) clock.
            while (nextPacket <= ms)
            {
                double frames = Rate * 0.010 * (1 + ppmFast / 1e6);
                deviceFrames += frames;
                buffered += frames;
                nextPacket += 10;
            }
            if (trim)
            {
                int drop = t.Observe(buffered * 1000.0 / Rate, TimeSpan.FromMilliseconds(ms), Rate);
                buffered -= Math.Min(drop, buffered);
            }
            // The feeder reads exactly 5 ms of system time.
            double want = Rate * 0.005;
            readFrames += want;
            buffered = Math.Max(0, buffered - want);

            if (buffered < min) min = buffered;
            if (ms - lastWindow >= 2000) { minLastWindow = min; min = double.MaxValue; lastWindow = ms; }
        }
        return (minLastWindow * 1000.0 / Rate, t);
    }

    [Fact]
    public void Without_trimming_a_fast_clock_builds_a_standing_lag()
    {
        // 7 ppm over 100 minutes: about 42 ms, which would never drain on its own.
        var (backlog, _) = Run(7, 100, trim: false);
        Assert.InRange(backlog, 35, 50);
    }

    [Fact]
    public void A_fast_clock_is_held_to_about_a_frame_of_backlog()
    {
        var (backlog, t) = Run(7, 180);
        Assert.True(backlog <= BacklogTrimmer.AllowedMs + 2, $"backlog {backlog:F1} ms");
        Assert.True(t.Corrections >= 3, $"corrections {t.Corrections}");
    }

    [Fact]
    public void A_badly_fast_clock_is_still_held()
    {
        var (backlog, _) = Run(500, 30);
        Assert.True(backlog <= BacklogTrimmer.AllowedMs + 2, $"backlog {backlog:F1} ms");
    }

    [Fact]
    public void An_accurate_clock_is_never_touched()
    {
        var (_, t) = Run(0, 60);
        Assert.Equal(0, t.DroppedFrames);
    }

    [Fact]
    public void A_slow_clock_is_never_touched()
    {
        var (_, t) = Run(-50, 60);
        Assert.Equal(0, t.DroppedFrames);
    }

    [Fact]
    public void Trimming_is_spread_out_not_a_jump()
    {
        var t = new BacklogTrimmer();
        // A steady 60 ms standing backlog for one full window.
        for (int ms = 0; ms <= 2000; ms += 5) t.Observe(60, TimeSpan.FromMilliseconds(ms), Rate);
        int drop = t.Observe(60, TimeSpan.FromMilliseconds(2005), Rate);
        Assert.InRange(drop, 1, BacklogTrimmer.MaxDropPerRead);
    }

    [Fact]
    public void Never_drains_below_the_target()
    {
        var t = new BacklogTrimmer();
        for (int ms = 0; ms <= 2000; ms += 5) t.Observe(60, TimeSpan.FromMilliseconds(ms), Rate);
        Assert.Equal(0, t.Observe(BacklogTrimmer.TargetMs, TimeSpan.FromMilliseconds(2005), Rate));
    }
}
