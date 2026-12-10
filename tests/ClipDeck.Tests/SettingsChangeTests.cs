using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// Applying settings must do the least disruptive thing — and must never restart capture
/// under a running recording. That restart used to drop the recording's pin, and re-arming
/// cleared the buffer folder, so changing the frame rate mid-recording discarded the whole
/// recording without a message.
/// </summary>
public sealed class SettingsChangeTests
{
    private static CaptureEngine.SettingsChange Plan(System.Action<Settings> change,
                                                     bool armed = true, bool recording = false)
    {
        var before = new Settings();
        var after = before.Clone();
        change(after);
        return CaptureEngine.PlanSettingsChange(before, after, armed, recording);
    }

    [Fact]
    public void A_pipeline_change_during_a_recording_saves_the_recording_first()
    {
        Assert.Equal(CaptureEngine.SettingsChange.SaveRecordingThenRestart,
                     Plan(s => s.Fps = 30, recording: true));
    }

    [Theory]
    [InlineData("fps")]
    [InlineData("encoder")]
    [InlineData("method")]
    [InlineData("display")]
    [InlineData("layout")]
    public void Changes_baked_into_the_command_line_restart_capture(string what)
    {
        var plan = Plan(s =>
        {
            switch (what)
            {
                case "fps": s.Fps = 30; break;
                case "encoder": s.VideoEncoder = "hevc_nvenc"; break;
                case "method": s.CaptureMethod = CaptureMethod.DesktopDuplication; break;
                case "display": s.DisplayIndex = 1; break;
                case "layout": s.AudioLayout = AudioLayout.SingleMixedTrack; break;
            }
        });
        Assert.Equal(CaptureEngine.SettingsChange.Restart, plan);
    }

    [Fact]
    public void Switching_microphone_keeps_capture_running()
    {
        // Rebuilding the taps in place keeps both capture and the buffered footage.
        Assert.Equal(CaptureEngine.SettingsChange.AudioRebuild,
                     Plan(s => s.MicDeviceId = "{some-other-mic}", recording: true));
    }

    [Fact]
    public void A_gain_change_only_changes_gains()
    {
        Assert.Equal(CaptureEngine.SettingsChange.Gains, Plan(s => s.MicGain = 1.5f, recording: true));
    }

    [Fact]
    public void The_sync_nudge_no_longer_restarts_capture()
    {
        // It is applied when a clip is saved, so the buffer survives changing it.
        Assert.Equal(CaptureEngine.SettingsChange.Gains, Plan(s => s.AudioSyncTrimMs = 40));
    }

    [Fact]
    public void Nothing_runs_when_disarmed()
    {
        Assert.Equal(CaptureEngine.SettingsChange.StoreOnly, Plan(s => s.Fps = 30, armed: false));
    }
}
