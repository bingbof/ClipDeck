using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ClipDeck.Core;
using WinForms = System.Windows.Forms;

namespace ClipDeck.UI;

public sealed record ComboOption<T>(T Value, string Label)
{
    // lowercase like everything else on screen, including labels built from device names
    public override string ToString() => Label.ToLowerInvariant();
}

public partial class SettingsWindow : Window
{
    private readonly Settings _settings;
    private readonly CaptureEngine _engine;
    private readonly DispatcherTimer _meterTimer;

    private float _micPeakHold;
    // Session maxima per channel: one silent input over a long window is the tell for a
    // mono microphone sitting on one half of an interface's stereo pair.
    private float _micSeenLeft;
    private float _micSeenRight;
    private float _sysPeakHold;
    private bool _loading = true;
    private bool _applying;   // guards the re-entrancy from LoadFromSettings
    private bool _dirty;

    public event Action<Settings>? SettingsApplied;

    public SettingsWindow(Settings settings, CaptureEngine engine)
    {
        _settings = settings;
        _engine = engine;

        InitializeComponent();
        TitleBar.Apply(this);

        PopulateChoices();
        LoadFromSettings();
        WireLiveUpdates();

        _loading = false;

        _meterTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _meterTimer.Tick += (_, _) => RefreshLive();
        _meterTimer.Start();

        Closed += (_, _) => _meterTimer.Stop();

        // Focusing a control inside the scroll region scrolls it into view, which otherwise
        // leaves the window opening halfway down the page.
        Loaded += (_, _) => MainScroll.ScrollToTop();

        RefreshLive();

        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = $"clipdeck {version?.ToString(3)} beta   ·   log: " + Log.Path_;
    }

    // ---------------------------------------------------------------- setup

    private void PopulateChoices()
    {
        foreach (var d in DisplayDevices.All()) DisplayCombo.Items.Add(d);

        foreach (var f in new[] { 30, 60, 120, 144 })
            FpsCombo.Items.Add(new ComboOption<int>(f, $"{f} fps"));

        foreach (var (id, label) in Encoders.All)
            EncoderCombo.Items.Add(new ComboOption<string>(id, label));

        CaptureMethodCombo.Items.Add(new ComboOption<CaptureMethod>(
            CaptureMethod.GraphicsCapture, "windows graphics capture (recommended)"));
        CaptureMethodCombo.Items.Add(new ComboOption<CaptureMethod>(
            CaptureMethod.DesktopDuplication, "desktop duplication (older, drops frames in games)"));

        LayoutCombo.Items.Add(new ComboOption<AudioLayout>(
            AudioLayout.SeparateTracks, "separate tracks  ·  mic and system apart"));
        LayoutCombo.Items.Add(new ComboOption<AudioLayout>(
            AudioLayout.SingleMixedTrack, "one mixed track  ·  simpler files"));

        foreach (var k in new[] { 128, 192, 256, 320 })
            AudioBitrateCombo.Items.Add(new ComboOption<int>(k, $"{k} kbps"));

        // An audio interface hands over its inputs as one stereo pair, so a mono mic on
        // input 1 arrives hard-left unless it is explicitly centred.
        MicChannelCombo.Items.Add(new ComboOption<MicChannel>(
            MicChannel.Stereo, "stereo  ·  both channels"));
        MicChannelCombo.Items.Add(new ComboOption<MicChannel>(
            MicChannel.Left, "input 1  ·  centred (mono mic)"));
        MicChannelCombo.Items.Add(new ComboOption<MicChannel>(
            MicChannel.Right, "input 2  ·  centred"));
        MicChannelCombo.Items.Add(new ComboOption<MicChannel>(
            MicChannel.Mono, "both, mixed to centre"));

        foreach (var d in AudioDevices.Inputs()) MicCombo.Items.Add(d);
        foreach (var d in AudioDevices.Outputs()) SysCombo.Items.Add(d);

        SysSourceCombo.Items.Add(new ComboOption<string?>(null, "everything i hear"));
        SysSourceCombo.Items.Add(new ComboOption<string?>("Discord", "only discord  (no game or browser audio)"));
    }

    private void LoadFromSettings()
    {
        var s = _settings;

        SelectDisplay(s.DisplayIndex);
        SelectByValue(FpsCombo, s.Fps);
        SelectByValue(EncoderCombo, s.VideoEncoder);
        SelectByValue(CaptureMethodCombo, s.CaptureMethod);
        SelectByValue(LayoutCombo, s.AudioLayout);
        SelectByValue(AudioBitrateCombo, s.AudioBitrateKbps);
        SelectAudioDevice(MicCombo, s.MicDeviceId);
        SelectByValue(MicChannelCombo, s.MicChannel);
        SelectAudioDevice(SysCombo, s.SystemDeviceId);
        SelectByValue(SysSourceCombo, s.SystemAudioApp);
        if (SysSourceCombo.SelectedIndex < 0) SysSourceCombo.SelectedIndex = 0;

        BitrateSlider.Value = s.VideoBitrateMbps;
        BufferSlider.Value = s.BufferSeconds;
        AudioOffsetSlider.Value = s.AudioSyncTrimMs;
        MicGainSlider.Value = Math.Round(s.MicGain * 100);
        SysGainSlider.Value = Math.Round(s.SystemGain * 100);

        CursorCheck.IsChecked = s.DrawCursor;
        MicEnabledCheck.IsChecked = s.MicEnabled;
        SysEnabledCheck.IsChecked = s.SystemEnabled;
        ArmOnLaunchCheck.IsChecked = s.ArmOnLaunch;
        LaunchAtLoginCheck.IsChecked = StartupManager.IsEnabled();
        NotifyCheck.IsChecked = s.ShowSaveNotification;
        OpenAfterSaveCheck.IsChecked = s.OpenEditorAfterSave;
        HoverSoundCheck.IsChecked = s.HoverSounds;

        OutputFolderBox.Text = s.OutputFolder;
        BufferFolderBox.Text = s.BufferFolder;
        FfmpegPathBox.Text = s.FfmpegPath;

        SaveHotkeyBox.Value = s.SaveClipHotkey.Clone();
        RecordHotkeyBox.Value = s.ToggleRecordingHotkey.Clone();
        ArmHotkeyBox.Value = s.ToggleArmedHotkey.Clone();

        UpdateDerivedLabels();
    }

    private void WireLiveUpdates()
    {
        BitrateSlider.ValueChanged += (_, _) => UpdateDerivedLabels();
        BufferSlider.ValueChanged += (_, _) => UpdateDerivedLabels();
        MicGainSlider.ValueChanged += (_, _) => UpdateDerivedLabels();
        AudioOffsetSlider.ValueChanged += (_, _) => UpdateDerivedLabels();
        SysGainSlider.ValueChanged += (_, _) => UpdateDerivedLabels();

        MicEnabledCheck.Checked += (_, _) => { UpdateEnabledStates(); ApplyLive(); };
        MicEnabledCheck.Unchecked += (_, _) => { UpdateEnabledStates(); ApplyLive(); };
        SysEnabledCheck.Checked += (_, _) => { UpdateEnabledStates(); ApplyLive(); };
        SysEnabledCheck.Unchecked += (_, _) => { UpdateEnabledStates(); ApplyLive(); };

        // Audio choices take effect the moment you make them. Hiding a device change behind
        // the Apply button makes a correctly chosen mic look broken, because the meter above
        // keeps reporting the device capture is still bound to.
        MicCombo.SelectionChanged += (_, _) => { ResetChannelObservation(); ApplyLive(); };
        MicChannelCombo.SelectionChanged += (_, _) => { ResetChannelObservation(); ApplyLive(); };
        SysCombo.SelectionChanged += (_, _) => ApplyLive();
        SysSourceCombo.SelectionChanged += (_, _) => { UpdateEnabledStates(); ApplyLive(); };
        MicGainSlider.ValueChanged += (_, _) => ApplyLive();
        SysGainSlider.ValueChanged += (_, _) => ApplyLive();
        HoverSoundCheck.Checked += (_, _) => ApplyLive();
        HoverSoundCheck.Unchecked += (_, _) => ApplyLive();

        // Everything else is a capture-pipeline change, so it waits for Apply - but say so.
        foreach (var box in new[] { DisplayCombo, FpsCombo, EncoderCombo, CaptureMethodCombo, LayoutCombo, AudioBitrateCombo })
            box.SelectionChanged += (_, _) => MarkDirty();
        AudioOffsetSlider.ValueChanged += (_, _) => MarkDirty();
        BitrateSlider.ValueChanged += (_, _) => MarkDirty();
        BufferSlider.ValueChanged += (_, _) => MarkDirty();
        CursorCheck.Checked += (_, _) => MarkDirty();
        CursorCheck.Unchecked += (_, _) => MarkDirty();

        UpdateEnabledStates();
    }

    private void ResetChannelObservation() => _micSeenLeft = _micSeenRight = 0f;

    private void MarkDirty()
    {
        if (_loading || _applying) return;
        _dirty = true;
        FooterHint.Text = "unsaved changes — click apply";
        FooterHint.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
    }

    /// <summary>
    /// Applies the audio choices right away, without waiting for the Apply button — and only
    /// those. This used to run the full Apply, so touching the microphone list also applied
    /// any unapplied capture change (a frame rate, an encoder), restarting capture and
    /// emptying the buffer while the footer still said those changes needed Apply.
    /// </summary>
    private void ApplyLive()
    {
        if (_loading || _applying) return;

        var s = _settings;
        CopyAudioFromControls(s);
        s.Clamp();
        SettingsApplied?.Invoke(s.Clone());

        if (!_dirty)
        {
            FooterHint.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
            FooterHint.Text = "audio updated";
        }
    }

    /// <summary>The audio fields that apply live, read from their controls.</summary>
    private void CopyAudioFromControls(Settings s)
    {
        s.MicEnabled = MicEnabledCheck.IsChecked == true;
        s.SystemEnabled = SysEnabledCheck.IsChecked == true;
        s.MicGain = (float)(MicGainSlider.Value / 100.0);
        s.SystemGain = (float)(SysGainSlider.Value / 100.0);
        s.MicDeviceId = (MicCombo.SelectedItem as AudioDeviceInfo)?.Id;
        s.MicChannel = ValueOf(MicChannelCombo, s.MicChannel);
        s.SystemDeviceId = (SysCombo.SelectedItem as AudioDeviceInfo)?.Id;
        s.SystemAudioApp = SysSourceCombo.SelectedItem is ComboOption<string?> app ? app.Value : null;
        // also live: unticking it and then hovering apply should already be silent
        s.HoverSounds = HoverSoundCheck.IsChecked == true;
    }

    private void UpdateEnabledStates()
    {
        bool mic = MicEnabledCheck.IsChecked == true;
        MicCombo.IsEnabled = mic;
        MicChannelCombo.IsEnabled = mic;
        MicGainSlider.IsEnabled = mic;

        bool sys = SysEnabledCheck.IsChecked == true;
        SysCombo.IsEnabled = sys;
        SysSourceCombo.IsEnabled = sys;
        bool appOnly = SysSourceCombo.SelectedItem is ComboOption<string?> { Value: not null };
        SysSourceHint.Visibility = sys && appOnly ? Visibility.Visible : Visibility.Collapsed;
        SysGainSlider.IsEnabled = sys;
    }

    private void UpdateDerivedLabels()
    {
        int mbps = (int)BitrateSlider.Value;
        int seconds = (int)BufferSlider.Value;

        BitrateText.Text = $"{mbps} mbps";
        BufferText.Text = seconds >= 60
            ? $"{seconds / 60}m {seconds % 60:00}s"
            : $"{seconds} s";
        int trim = (int)AudioOffsetSlider.Value;
        AudioOffsetText.Text = trim == 0 ? "0 ms" : $"{trim:+0;-0} ms";
        MicGainText.Text = $"{(int)MicGainSlider.Value}%";
        SysGainText.Text = $"{(int)SysGainSlider.Value}%";

        // Rough: video bitrate dominates; two AAC tracks add a little.
        double mbPerSecond = (mbps + 0.7) / 8.0;
        double bufferMb = mbPerSecond * seconds;
        DiskEstimateText.Text =
            $"about {bufferMb:F0} mb held on disk, writing roughly {mbPerSecond:F1} mb/s while armed.";
    }

    // --------------------------------------------------------------- live

    private void RefreshLive()
    {
        StatusText.Text = _engine.IsSaving ? "saving the clip..." : _engine.State switch
        {
            CaptureState.Recording => $"recording — {_engine.RecordingDuration:mm\\:ss}",
            CaptureState.Armed => $"armed — rolling buffer is live · {Encoders.ShortName(_engine.ActiveEncoder)}",
            CaptureState.Starting => "starting...",
            CaptureState.Error => "error: " + (_engine.LastError ?? "see log").ToLowerInvariant(),
            _ => "idle — nothing is being captured",
        };

        ArmButton.Content = _engine.IsArmed ? "disarm" : "arm";

        MicDeviceText.Text = _engine.IsArmed ? _engine.MicDeviceName.ToLowerInvariant() : "—";
        SysDeviceText.Text = _engine.IsArmed ? _engine.SystemDeviceName.ToLowerInvariant() : "—";

        // A fallback device must look different from the one that was asked for.
        MicDeviceText.Foreground = (System.Windows.Media.Brush)FindResource(
            _engine.IsArmed && _engine.MicIsSubstitute ? "Warn" : "TextMuted");
        SysDeviceText.Foreground = (System.Windows.Media.Brush)FindResource(
            _engine.IsArmed && _engine.SystemIsSubstitute ? "Warn" : "TextMuted");

        _micPeakHold = Decay(_micPeakHold, _engine.MicLevel);
        _sysPeakHold = Decay(_sysPeakHold, _engine.SystemLevel);
        SetMeter(MicMeter, _micPeakHold);
        SetMeter(SysMeter, _sysPeakHold);
        MicDbText.Text = _engine.IsArmed ? Db(_micPeakHold) : "";
        SysDbText.Text = _engine.IsArmed ? Db(_sysPeakHold) : "";
        UpdateMicChannelHint();

        if (_engine.IsArmed)
        {
            var stats = _engine.Stats;
            string free = stats.FreeBytes > 0
                ? $"   ·   {stats.FreeBytes / (1024.0 * 1024 * 1024):F0} gb free"
                : "";
            BufferStatsText.Text =
                $"{stats.Seconds:F0}s buffered   ·   {stats.Bytes / (1024.0 * 1024.0):F0} mb on disk{free}";
        }
        else
        {
            BufferStatsText.Text = "buffer empty";
        }
    }

    private static float Decay(float held, float current) =>
        current >= held ? current : Math.Max(current, held - 0.04f);

    /// <summary>
    /// Suggests centring a single input when one side of the pair never carries anything.
    /// Recording a mono mic as hard-panned stereo sounds like a half-broken microphone, and
    /// it is not obvious from the level meter alone that that is what is happening.
    /// </summary>
    private void UpdateMicChannelHint()
    {
        if (!_engine.IsArmed || MicEnabledCheck.IsChecked != true)
        {
            MicHintBox.Visibility = Visibility.Collapsed;
            return;
        }

        _micSeenLeft = Math.Max(_micSeenLeft, _engine.MicLeft);
        _micSeenRight = Math.Max(_micSeenRight, _engine.MicRight);

        var mode = ValueOf(MicChannelCombo, MicChannel.Stereo);
        bool oneSidedLeft = _micSeenLeft > 0.01f && _micSeenRight < _micSeenLeft * 0.02f;
        bool oneSidedRight = _micSeenRight > 0.01f && _micSeenLeft < _micSeenRight * 0.02f;

        if (mode == MicChannel.Stereo && (oneSidedLeft || oneSidedRight))
        {
            MicHintText.Text = oneSidedLeft
                ? "only input 1 is carrying signal. set mic input to “input 1 · centred”, "
                  + "or your voice will sit in the left ear only."
                : "only input 2 is carrying signal. set mic input to “input 2 · centred”, "
                  + "or your voice will sit in the right ear only.";
            MicHintBox.Visibility = Visibility.Visible;
        }
        else
        {
            MicHintBox.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Peak level as dB below full scale, which is how mic gain is usually judged.</summary>
    private static string Db(float level) =>
        level <= 0.0001f ? "—" : $"{20 * Math.Log10(level):F0} db";

    private void SetMeter(System.Windows.Controls.Border meter, float level)
    {
        if (meter.Parent is not System.Windows.Controls.Border track) return;
        double max = track.ActualWidth;
        if (max <= 0) return;

        // Square-root curve: quiet speech should still move the bar visibly.
        double scaled = Math.Sqrt(Math.Clamp(level, 0f, 1f));
        meter.Width = Math.Clamp(scaled * max, 0, max);

        // White while the level is usable; the one colour, Error, only when it clips.
        double db = level <= 0.0001f ? -99 : 20 * Math.Log10(level);
        string key = db >= -1.0 ? "Error" : "Fg";
        meter.Background = (System.Windows.Media.Brush)FindResource(key);
    }

    // ------------------------------------------------------------- actions

    private async void OnArmClick(object sender, RoutedEventArgs e)
    {
        ArmButton.IsEnabled = false;
        try
        {
            if (_engine.IsArmed) await _engine.DisarmAsync();
            else await _engine.ArmAsync();
        }
        finally
        {
            ArmButton.IsEnabled = true;
            RefreshLive();
        }
    }

    private void OnApplyClick(object sender, RoutedEventArgs e) => ApplySettings();

    private bool ApplySettings()
    {
        if (_loading || _applying) return false;

        var s = _settings;

        if (DisplayCombo.SelectedItem is DisplayInfo d) s.DisplayIndex = d.DdagrabIndex;
        s.Fps = ValueOf(FpsCombo, s.Fps);
        s.VideoEncoder = ValueOf(EncoderCombo, s.VideoEncoder);
        s.CaptureMethod = ValueOf(CaptureMethodCombo, s.CaptureMethod);
        s.AudioLayout = ValueOf(LayoutCombo, s.AudioLayout);
        s.AudioBitrateKbps = ValueOf(AudioBitrateCombo, s.AudioBitrateKbps);

        s.VideoBitrateMbps = (int)BitrateSlider.Value;
        s.BufferSeconds = (int)BufferSlider.Value;
        s.AudioSyncTrimMs = (int)AudioOffsetSlider.Value;

        s.DrawCursor = CursorCheck.IsChecked == true;
        s.ArmOnLaunch = ArmOnLaunchCheck.IsChecked == true;
        s.LaunchAtLogin = LaunchAtLoginCheck.IsChecked == true;
        s.ShowSaveNotification = NotifyCheck.IsChecked == true;
        s.OpenEditorAfterSave = OpenAfterSaveCheck.IsChecked == true;

        CopyAudioFromControls(s);

        if (!TrySetFolder(OutputFolderBox.Text, "clips folder", out var outFolder)) return false;
        s.OutputFolder = outFolder;

        if (!TrySetFolder(BufferFolderBox.Text, "buffer folder", out var bufFolder)) return false;
        s.BufferFolder = bufFolder;

        var ffmpeg = FfmpegPathBox.Text.Trim();
        if (ffmpeg.Length > 0 && !File.Exists(ffmpeg))
        {
            MessageBox.Show(this, "that ffmpeg.exe path does not exist.", "clipdeck",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        s.FfmpegPath = ffmpeg;

        s.SaveClipHotkey = SaveHotkeyBox.Value;
        s.ToggleRecordingHotkey = RecordHotkeyBox.Value;
        s.ToggleArmedHotkey = ArmHotkeyBox.Value;

        s.Clamp();

        // Reloading re-selects combo items, which would re-enter through SelectionChanged.
        _applying = true;
        try { LoadFromSettings(); }
        finally { _applying = false; }

        SettingsApplied?.Invoke(s.Clone());

        _dirty = false;
        FooterHint.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        FooterHint.Text = "applied at " + DateTime.Now.ToString("HH:mm:ss");
        return true;
    }

    private bool TrySetFolder(string raw, string what, out string folder)
    {
        folder = raw.Trim();
        if (folder.Length == 0)
        {
            MessageBox.Show(this, $"please choose a {what}.", "clipdeck",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        try
        {
            Directory.CreateDirectory(folder);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"that {what} cannot be used:\n\n{ex.Message.ToLowerInvariant()}", "clipdeck",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Silently discarding capture settings is how a correctly configured app ends up
        // behaving as though nothing was configured at all.
        if (_dirty)
        {
            var answer = MessageBox.Show(this,
                "you changed capture settings that have not been applied yet.\n\napply them now?",
                "clipdeck", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (answer == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (answer == MessageBoxResult.Yes && !ApplySettings()) { e.Cancel = true; return; }
        }
        base.OnClosing(e);
    }

    private void OnBrowseOutput(object sender, RoutedEventArgs e) =>
        BrowseFolder(OutputFolderBox, "where should finished clips go?");

    private void OnBrowseBuffer(object sender, RoutedEventArgs e) =>
        BrowseFolder(BufferFolderBox, "where should the rolling buffer live?");

    private static void BrowseFolder(TextBox target, string description)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(target.Text) ? target.Text : "",
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK) target.Text = dlg.SelectedPath;
    }

    private void OnBrowseFfmpeg(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.OpenFileDialog
        {
            Title = "locate ffmpeg.exe",
            Filter = "ffmpeg|ffmpeg.exe|executables|*.exe|all files|*.*",
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK) FfmpegPathBox.Text = dlg.FileName;
    }

    // ------------------------------------------------------------- helpers

    private void SelectDisplay(int ddagrabIndex)
    {
        foreach (var item in DisplayCombo.Items)
        {
            if (item is DisplayInfo d && d.DdagrabIndex == ddagrabIndex)
            {
                DisplayCombo.SelectedItem = item;
                return;
            }
        }
        if (DisplayCombo.Items.Count > 0) DisplayCombo.SelectedIndex = 0;
    }

    private static void SelectAudioDevice(ComboBox combo, string? id)
    {
        foreach (var item in combo.Items)
        {
            if (item is AudioDeviceInfo a &&
                string.Equals(a.Id, id ?? AudioDeviceInfo.DefaultId, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static void SelectByValue<T>(ComboBox combo, T value)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboOption<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static T ValueOf<T>(ComboBox combo, T fallback) =>
        combo.SelectedItem is ComboOption<T> opt ? opt.Value : fallback;
}
