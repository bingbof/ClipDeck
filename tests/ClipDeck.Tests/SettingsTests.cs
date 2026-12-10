using System;
using System.Text.Json;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// Settings are never written to the real config path here — these tests only exercise
/// in-memory behaviour, so running the suite cannot disturb an installed ClipDeck.
/// </summary>
public sealed class SettingsTests
{
    [Fact]
    public void Defaults_are_the_ones_the_app_documents()
    {
        var s = new Settings();
        Assert.Equal(30, s.BufferSeconds);
        Assert.Equal(60, s.Fps);
        Assert.Equal(20, s.VideoBitrateMbps);
        Assert.Equal("auto", s.VideoEncoder);
        Assert.Equal(AudioLayout.SeparateTracks, s.AudioLayout);
        Assert.True(s.MicEnabled);
        Assert.True(s.SystemEnabled);
        Assert.True(s.ArmOnLaunch);
    }

    [Fact]
    public void Clamp_pulls_absurd_values_back_into_range()
    {
        var s = new Settings
        {
            BufferSeconds = 99999,
            Fps = 0,
            VideoBitrateMbps = -5,
            AudioBitrateKbps = 9999,
            MicGain = 50f,
            SystemGain = -1f,
            DisplayIndex = -3,
        };

        s.Clamp();

        Assert.InRange(s.BufferSeconds, 5, 600);
        Assert.InRange(s.Fps, 10, 240);
        Assert.InRange(s.VideoBitrateMbps, 1, 200);
        Assert.InRange(s.AudioBitrateKbps, 64, 512);
        Assert.InRange(s.MicGain, 0f, 4f);
        Assert.InRange(s.SystemGain, 0f, 4f);
        Assert.Equal(0, s.DisplayIndex);
    }

    [Fact]
    public void Clamp_restores_an_empty_encoder_rather_than_producing_a_broken_command()
    {
        var s = new Settings { VideoEncoder = "   ", NvencPreset = "" };
        s.Clamp();
        Assert.Equal("auto", s.VideoEncoder);
        Assert.Equal("p5", s.NvencPreset);
    }

    [Theory]
    [InlineData("av1_nvenc")]
    [InlineData("AV1_qsv")]
    public void An_av1_encoder_is_replaced_because_no_clip_could_be_saved_with_it(string encoder)
    {
        // MPEG-TS segments cannot carry AV1, so every save failed.
        var s = new Settings { VideoEncoder = encoder };
        s.Clamp();
        Assert.Equal("auto", s.VideoEncoder);
    }

    [Fact]
    public void The_buffer_clamp_agrees_with_what_the_slider_offers()
    {
        // A clamp wider than the UI silently discards whatever the user typed in the file.
        var s = new Settings { BufferSeconds = 600 };
        s.Clamp();
        Assert.Equal(600, s.BufferSeconds);
    }

    [Fact]
    public void Clone_is_a_deep_copy()
    {
        var s = new Settings { BufferSeconds = 45, MicChannel = MicChannel.Left };
        s.SaveClipHotkey = new HotkeySpec(HotkeyMods.Control, 0x41);

        var copy = s.Clone();
        copy.BufferSeconds = 99;
        copy.SaveClipHotkey.Key = 0x42;

        Assert.Equal(45, s.BufferSeconds);
        Assert.Equal(0x41u, s.SaveClipHotkey.Key);
        Assert.Equal(MicChannel.Left, copy.MicChannel);
    }

    [Fact]
    public void Enums_round_trip_as_names_so_the_file_stays_readable()
    {
        var s = new Settings { MicChannel = MicChannel.Right, AudioLayout = AudioLayout.SingleMixedTrack };
        var json = JsonSerializer.Serialize(s, new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        });

        Assert.Contains("\"Right\"", json);
        Assert.Contains("\"SingleMixedTrack\"", json);
    }
}

public sealed class AudioSyncTests
{
    [Fact]
    public void Each_capture_method_has_its_own_measured_correction()
    {
        // Measured lag: Graphics Capture ~229 ms, Desktop Duplication ~201 ms. Both are
        // corrected to leave audio a little late rather than early.
        Assert.Equal(-220, CaptureEngine.CalibratedAudioShiftMs(CaptureMethod.GraphicsCapture));
        Assert.Equal(-190, CaptureEngine.CalibratedAudioShiftMs(CaptureMethod.DesktopDuplication));
    }

    [Fact]
    public void The_user_nudge_defaults_to_zero()
    {
        Assert.Equal(0, new Settings().AudioSyncTrimMs);
    }

    [Fact]
    public void The_retired_offset_key_is_not_inherited_as_a_nudge()
    {
        // Existing settings files hold "AudioOffsetMs": -250, the old total offset. Read as
        // a nudge on top of the new correction it would push audio ~250 ms early.
        var opts = new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };
        var s = JsonSerializer.Deserialize<Settings>("{\"AudioOffsetMs\": -250}", opts)!;
        Assert.Equal(0, s.AudioSyncTrimMs);
    }

    [Fact]
    public void The_nudge_is_clamped_to_what_the_slider_offers()
    {
        var s = new Settings { AudioSyncTrimMs = 5000 };
        s.Clamp();
        Assert.Equal(300, s.AudioSyncTrimMs);
    }
}

public sealed class HotkeySpecTests
{
    [Fact]
    public void Modifiers_render_in_a_stable_order()
    {
        var spec = new HotkeySpec(HotkeyMods.Shift | HotkeyMods.Control | HotkeyMods.Alt, 0x53);
        Assert.Equal("Ctrl + Alt + Shift + S", spec.ToString());
    }

    [Fact]
    public void An_unassigned_hotkey_says_so()
    {
        Assert.Equal("(none)", new HotkeySpec().ToString());
        Assert.False(new HotkeySpec().IsAssigned);
    }

    [Theory]
    [InlineData(0x41, "A")]
    [InlineData(0x30, "0")]
    [InlineData(0x70, "F1")]
    [InlineData(0x7B, "F12")]
    [InlineData(0x20, "Space")]
    [InlineData(0x2C, "PrintScreen")]
    [InlineData(0x60, "Num0")]
    [InlineData(0xBC, ",")]
    public void Virtual_keys_get_readable_names(int vk, string expected)
    {
        Assert.Equal(expected, HotkeySpec.VirtualKeyName((uint)vk));
    }

    [Fact]
    public void An_unknown_key_falls_back_to_its_code_instead_of_throwing()
    {
        Assert.StartsWith("VK_0x", HotkeySpec.VirtualKeyName(0xFE));
    }

    [Fact]
    public void Clone_does_not_alias_the_original()
    {
        var a = new HotkeySpec(HotkeyMods.Control, 0x53);
        var b = a.Clone();
        b.Key = 0x54;
        Assert.Equal(0x53u, a.Key);
    }

    [Fact]
    public void The_default_bindings_are_the_documented_ones()
    {
        var s = new Settings();
        Assert.Equal("Ctrl + Alt + S", s.SaveClipHotkey.ToString());
        Assert.Equal("Ctrl + Alt + R", s.ToggleRecordingHotkey.ToString());
        Assert.Equal("Ctrl + Alt + B", s.ToggleArmedHotkey.ToString());
    }
}
