using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// "Only Discord" captures one app's process tree. Discord runs as several processes and its
/// voice comes from a child, so the capture has to target the root of the tree.
/// </summary>
public sealed class AppAudioTests
{
    private static readonly string[] Discord = AppAudio.ProcessNamesFor("Discord");

    [Fact]
    public void The_root_of_the_tree_is_chosen_not_a_child()
    {
        var processes = new[]
        {
            new ProcessEntry(900, 4, "explorer.exe"),
            new ProcessEntry(1200, 900, "Discord.exe"),      // root, started by explorer
            new ProcessEntry(1300, 1200, "Discord.exe"),     // renderer
            new ProcessEntry(1400, 1200, "Discord.exe"),     // voice / utility
            new ProcessEntry(1500, 900, "chrome.exe"),
        };
        Assert.Equal(1200u, AppAudio.SelectRoot(processes, Discord));
    }

    [Fact]
    public void Not_running_gives_zero()
    {
        var processes = new[] { new ProcessEntry(900, 4, "explorer.exe") };
        Assert.Equal(0u, AppAudio.SelectRoot(processes, Discord));
    }

    [Fact]
    public void Ptb_and_canary_builds_count_as_discord()
    {
        var processes = new[]
        {
            new ProcessEntry(700, 900, "DiscordCanary.exe"),
            new ProcessEntry(710, 700, "DiscordCanary.exe"),
        };
        Assert.Equal(700u, AppAudio.SelectRoot(processes, Discord));
    }

    [Fact]
    public void Matching_ignores_case_and_the_exe_suffix()
    {
        var processes = new[] { new ProcessEntry(42, 1, "discord.EXE") };
        Assert.Equal(42u, AppAudio.SelectRoot(processes, Discord));
    }

    [Fact]
    public void A_tree_whose_root_is_gone_still_yields_one_target()
    {
        // The root exited and its children were re-parented to something else: each child
        // now looks like a root; the choice must still be one, stable, process.
        var processes = new[]
        {
            new ProcessEntry(1400, 1, "Discord.exe"),
            new ProcessEntry(1300, 1, "Discord.exe"),
        };
        Assert.Equal(1300u, AppAudio.SelectRoot(processes, Discord));
    }

    [Fact]
    public void An_app_without_a_known_alias_is_matched_by_its_own_name()
    {
        Assert.Equal(new[] { "ffplay" }, AppAudio.ProcessNamesFor("ffplay"));
    }

    [Fact]
    public void The_live_snapshot_sees_this_test_process()
    {
        // Guards the P/Invoke struct layout: a wrong layout returns garbage or nothing.
        var me = System.Environment.ProcessId;
        Assert.Contains(AppAudio.Snapshot(), p => p.Id == (uint)me);
    }

    [Fact]
    public void Switching_to_discord_only_rebuilds_audio_without_restarting_capture()
    {
        var before = new Settings();
        var after = before.Clone();
        after.SystemAudioApp = "Discord";
        Assert.Equal(CaptureEngine.SettingsChange.AudioRebuild,
                     CaptureEngine.PlanSettingsChange(before, after, armed: true, recording: true));
    }

    [Fact]
    public void A_blank_app_name_means_everything()
    {
        var s = new Settings { SystemAudioApp = "  " };
        s.Clamp();
        Assert.Null(s.SystemAudioApp);
    }
}
