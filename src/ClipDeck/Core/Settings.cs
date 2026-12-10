using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipDeck.Core;

public enum AudioLayout
{
    /// <summary>Mic and system audio as two independent tracks you can balance later. Default.</summary>
    SeparateTracks,
    /// <summary>One pre-mixed stereo track. Smaller files, no post-hoc balancing.</summary>
    SingleMixedTrack,
}

/// <summary>Which Windows API grabs the screen.</summary>
public enum CaptureMethod
{
    /// <summary>
    /// Windows Graphics Capture. Measured under a GPU-bound game on an RTX 4060 at 165 Hz,
    /// it delivered 55 new frames a second where Desktop Duplication managed 41, and
    /// costs less CPU while idle. Default.
    /// </summary>
    GraphicsCapture,

    /// <summary>
    /// DXGI Desktop Duplication (ddagrab). Kept as the fallback for ffmpeg builds without
    /// gfxcapture, and used automatically if Graphics Capture fails to start.
    /// </summary>
    DesktopDuplication,
}

public sealed class Settings
{
    // ---- capture ----
    public int BufferSeconds { get; set; } = 30;
    public int Fps { get; set; } = 60;
    public int VideoBitrateMbps { get; set; } = 20;

    /// <summary>
    /// h264_nvenc | hevc_nvenc | libx264 (CPU fallback). Not AV1: ffmpeg's MPEG-TS muxer
    /// cannot carry it ("muxed as a private data stream"), so with it selected no clip
    /// could ever be saved.
    /// </summary>
    public string VideoEncoder { get; set; } = Encoders.Auto;

    /// <summary>NVENC preset p1 (fastest) .. p7 (best quality). p5 is a good default.</summary>
    public string NvencPreset { get; set; } = "p5";

    public int DisplayIndex { get; set; }
    public bool DrawCursor { get; set; } = true;
    public CaptureMethod CaptureMethod { get; set; } = CaptureMethod.GraphicsCapture;

    // ---- audio ----
    /// <summary>WASAPI device ID, or null for the system default.</summary>
    public string? MicDeviceId { get; set; }
    public string? SystemDeviceId { get; set; }
    public bool MicEnabled { get; set; } = true;

    /// <summary>
    /// Which input of the microphone device to record. An audio interface presents its
    /// inputs as a stereo pair, so a mono mic on input 1 needs Left to sit centred.
    /// </summary>
    public MicChannel MicChannel { get; set; } = MicChannel.Stereo;
    public bool SystemEnabled { get; set; } = true;

    /// <summary>Linear gain multipliers applied before encode. 1.0 = unity.</summary>
    /// <summary>
    /// Record system audio from one app only (see <see cref="AppAudio.Known"/>), or null for
    /// everything heard. "Discord" captures the call without game or browser sound.
    /// </summary>
    public string? SystemAudioApp { get; set; }

    public float MicGain { get; set; } = 1.0f;
    public float SystemGain { get; set; } = 1.0f;

    /// <summary>
    /// A manual nudge on top of ClipDeck's own sync correction, in milliseconds. Negative
    /// pulls audio earlier. Zero is right for almost everyone: the correction for each
    /// capture method is measured and built in (see CaptureEngine.CalibratedAudioShiftMs).
    /// </summary>
    /// <remarks>
    /// Replaces AudioOffsetMs, which held a total offset of -250 that never worked as
    /// intended. The old key is simply no longer read, so nobody inherits it as a nudge.
    /// </remarks>
    public int AudioSyncTrimMs { get; set; }

    public AudioLayout AudioLayout { get; set; } = AudioLayout.SeparateTracks;
    public int AudioBitrateKbps { get; set; } = 320;

    // ---- behaviour ----
    public bool ArmOnLaunch { get; set; } = true;
    public bool LaunchAtLogin { get; set; }
    public bool ShowSaveNotification { get; set; } = true;
    public bool OpenEditorAfterSave { get; set; }
    /// <summary>bingbof.lol's tick when the pointer enters a button.</summary>
    public bool HoverSounds { get; set; } = true;

    // ---- paths ----
    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ClipDeck");

    /// <summary>Where the rolling segments live. Keep this on a fast drive.</summary>
    public string BufferFolder { get; set; } =
        Path.Combine(Path.GetTempPath(), "ClipDeck", "buffer");

    /// <summary>Explicit ffmpeg.exe path. Empty = auto-detect.</summary>
    public string FfmpegPath { get; set; } = "";

    // ---- hotkeys ----
    public HotkeySpec SaveClipHotkey { get; set; } = new(HotkeyMods.Control | HotkeyMods.Alt, 0x53); // Ctrl+Alt+S
    public HotkeySpec ToggleRecordingHotkey { get; set; } = new(HotkeyMods.Control | HotkeyMods.Alt, 0x52); // Ctrl+Alt+R
    public HotkeySpec ToggleArmedHotkey { get; set; } = new(HotkeyMods.Control | HotkeyMods.Alt, 0x42); // Ctrl+Alt+B

    // ---- persistence ----

    [JsonIgnore]
    public static string ConfigDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipDeck");

    [JsonIgnore]
    public static string ConfigPath { get; } = Path.Combine(ConfigDirectory, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath), JsonOpts);
                if (s is not null) { s.Clamp(); return s; }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read settings, falling back to defaults: {ex.Message}");
        }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Clamp();
            Directory.CreateDirectory(ConfigDirectory);
            // Write-then-replace so a crash mid-write can't leave a truncated config.
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not save settings: {ex.Message}");
        }
    }

    /// <summary>Keep values inside ranges the capture pipeline can actually honour.</summary>
    public void Clamp()
    {
        BufferSeconds = Math.Clamp(BufferSeconds, 5, 600);
        Fps = Math.Clamp(Fps, 10, 240);
        VideoBitrateMbps = Math.Clamp(VideoBitrateMbps, 1, 200);
        AudioBitrateKbps = Math.Clamp(AudioBitrateKbps, 64, 512);
        AudioSyncTrimMs = Math.Clamp(AudioSyncTrimMs, -300, 300);
        if (string.IsNullOrWhiteSpace(SystemAudioApp)) SystemAudioApp = null;
        MicGain = Math.Clamp(MicGain, 0f, 4f);
        SystemGain = Math.Clamp(SystemGain, 0f, 4f);
        DisplayIndex = Math.Max(0, DisplayIndex);
        if (string.IsNullOrWhiteSpace(NvencPreset)) NvencPreset = "p5";
        // Unknown, blank or AV1 (which never produced a saveable clip) all mean "auto".
        if (!Encoders.IsKnown(VideoEncoder)) VideoEncoder = Encoders.Auto;
    }

    public Settings Clone()
    {
        var json = JsonSerializer.Serialize(this, JsonOpts);
        return JsonSerializer.Deserialize<Settings>(json, JsonOpts) ?? new Settings();
    }
}
