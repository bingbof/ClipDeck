using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ClipDeck.Core;
using ClipDeck.Export;
using Microsoft.Win32;

namespace ClipDeck.UI;

public partial class EditorWindow : Window
{
    private const double HandleHalf = 7;

    private readonly DispatcherTimer _ticker;

    private string? _clipPath;
    private MediaInfo? _info;
    private TimeSpan _duration;
    private TimeSpan _in;
    private TimeSpan _out;
    private int _sourceWidth;
    private int _sourceHeight;

    private CropRect? _crop;
    private bool _croppingNow;
    private Point _cropAnchor;

    /// <summary>
    /// The mouse went down on the picture but has not moved far enough to be a drag yet.
    /// A click plays or pauses; only a real drag draws a crop. Previously any click on the
    /// picture cleared the crop, which is what every other editor uses to play.
    /// </summary>
    private bool _cropPending;
    private Point _cropDown;
    private const double DragThreshold = 6;

    // Scrubbing: dragging along the timeline seeks continuously.
    private bool _scrubbing;
    private bool _resumeAfterScrub;
    private TimeSpan _scrubTarget;
    private DateTime _lastScrubSeek;

    private bool _playing;
    private bool _pendingAutoPause;
    private bool _exporting;
    private CancellationTokenSource? _exportCts;

    /// <summary>
    /// Owns the preview's audio. MediaElement plays only one of a clip's audio tracks
    /// (measured: the last one, i.e. system audio) and offers no per-track gain, so the
    /// mix faders were inaudible until this took over. Null means the fallback is in use:
    /// MediaElement's own audio, with the faders marked as not previewable.
    /// </summary>
    private PreviewAudio? _preview;
    private CancellationTokenSource? _previewCts;
    private bool _suppressMixUpdates;

    // Starting preview audio in step with the picture; see SyncPreviewAudio.
    private bool _audioStartPending;
    private TimeSpan _videoStartedFrom;
    private DateTime _playRequestedAt;
    private int _driftStrikes;
    private DateTime _lastResyncAt;

    /// <summary>
    /// The offset measured just after the sound started. The audio device's start-up time
    /// varies a little between starts; judging drift against zero would read that as drift
    /// and restart the sound every second, which is itself an audible stutter.
    /// </summary>
    private TimeSpan? _driftBaseline;

    public EditorWindow(string? clipPath = null)
    {
        InitializeComponent();
        TitleBar.Apply(this);
        PopulateChoices();

        _ticker = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _ticker.Tick += (_, _) => { SyncPlayhead(); SyncPreviewAudio(); };
        _ticker.Start();

        Player.MediaOpened += OnMediaOpened;
        Player.MediaFailed += OnMediaFailed;
        Player.MediaEnded += (_, _) => PausePlayback();

        Closed += (_, _) =>
        {
            _ticker.Stop();
            _exportCts?.Cancel();
            _previewCts?.Cancel();
            _preview?.Dispose();
            try { Player.Stop(); Player.Close(); } catch { }
        };

        // Opening the editor with an empty canvas makes the user hunt for a file they
        // almost certainly just recorded, so fall back to the newest clip.
        clipPath ??= MostRecentClip();
        if (clipPath is not null) _ = LoadClipAsync(clipPath);
    }

    /// <summary>Newest clip in the configured output folder, if there is one.</summary>
    private static string? MostRecentClip()
    {
        try
        {
            var folder = Settings.Load().OutputFolder;
            if (!Directory.Exists(folder)) return null;

            string? newest = null;
            DateTime newestAt = DateTime.MinValue;
            foreach (var f in Directory.EnumerateFiles(folder, "*.mp4"))
            {
                var at = File.GetLastWriteTimeUtc(f);
                if (at > newestAt) { newestAt = at; newest = f; }
            }
            return newest;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not look up the most recent clip: {ex.Message}");
            return null;
        }
    }

    // -------------------------------------------------------------- setup

    private void PopulateChoices()
    {
        FormatCombo.Items.Add(new ComboOption<ExportFormat>(ExportFormat.Mp4, "mp4  ·  video with audio"));
        FormatCombo.Items.Add(new ComboOption<ExportFormat>(ExportFormat.Gif, "gif  ·  silent, loops"));
        FormatCombo.SelectedIndex = 0;

        AudioCombo.Items.Add(new ComboOption<AudioExportMode>(AudioExportMode.Mixed, "mixed into one track"));
        AudioCombo.Items.Add(new ComboOption<AudioExportMode>(AudioExportMode.KeepSeparate, "keep separate tracks"));
        AudioCombo.Items.Add(new ComboOption<AudioExportMode>(AudioExportMode.MicOnly, "microphone only"));
        AudioCombo.Items.Add(new ComboOption<AudioExportMode>(AudioExportMode.SystemOnly, "system audio only"));
        AudioCombo.Items.Add(new ComboOption<AudioExportMode>(AudioExportMode.None, "no audio"));
        AudioCombo.SelectedIndex = 0;

        SizeCombo.Items.Add(new ComboOption<int>(0, "original"));
        SizeCombo.Items.Add(new ComboOption<int>(1920, "1920 wide"));
        SizeCombo.Items.Add(new ComboOption<int>(1280, "1280 wide"));
        SizeCombo.Items.Add(new ComboOption<int>(854, "854 wide"));
        SizeCombo.Items.Add(new ComboOption<int>(640, "640 wide"));
        SizeCombo.SelectedIndex = 0;

        QualitySlider.Value = 20;
        QualitySlider.ValueChanged += (_, _) => UpdateQualityLabel();
        UpdateQualityLabel();

        MicVolSlider.Value = 100;
        SysVolSlider.Value = 100;
        MicVolSlider.ValueChanged += (_, _) => { UpdateMixLabels(); PushMixToPreview(); };
        SysVolSlider.ValueChanged += (_, _) => { UpdateMixLabels(); PushMixToPreview(); };
        UpdateMixLabels();
        UpdateMixPanelVisibility();
    }

    private void UpdateQualityLabel()
    {
        bool gif = SelectedFormat == ExportFormat.Gif;
        QualityText.Text = gif
            ? $"{(int)QualitySlider.Value} fps"
            : $"cq {(int)QualitySlider.Value}";
    }

    private ExportFormat SelectedFormat =>
        FormatCombo.SelectedItem is ComboOption<ExportFormat> o ? o.Value : ExportFormat.Mp4;

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QualitySlider is null) return;   // fires during InitializeComponent

        bool gif = SelectedFormat == ExportFormat.Gif;

        AudioCombo.IsEnabled = !gif;
        AudioLabel.Foreground = (System.Windows.Media.Brush)FindResource(gif ? "TextFaint" : "TextMuted");

        if (gif)
        {
            QualityLabel.Text = "frame rate";
            QualitySlider.Minimum = 5;
            QualitySlider.Maximum = 30;
            QualitySlider.Value = 15;
        }
        else
        {
            QualityLabel.Text = "quality  (lower = better)";
            QualitySlider.Minimum = 14;
            QualitySlider.Maximum = 34;
            QualitySlider.Value = 20;
        }
        UpdateQualityLabel();
        UpdateMixPanelVisibility();
        PushMixToPreview();
    }

    private void UpdateMixLabels()
    {
        MicVolText.Text = $"{(int)MicVolSlider.Value}%";
        SysVolText.Text = $"{(int)SysVolSlider.Value}%";
    }

    /// <summary>
    /// The per-track sliders only mean something when there are two tracks to balance and
    /// the export is actually carrying audio.
    /// </summary>
    private void UpdateMixPanelVisibility()
    {
        if (TrackMixPanel is null) return;

        var mode = AudioCombo.SelectedItem is ComboOption<AudioExportMode> m
            ? m.Value : AudioExportMode.Mixed;

        bool gif = SelectedFormat == ExportFormat.Gif;
        bool twoTracks = (_info?.AudioTracks.Length ?? 0) >= 2;

        // Nothing to balance on a clip with no audio at all.
        bool hasAudio = (_info?.AudioTracks.Length ?? 0) > 0;
        bool showAny = !gif && hasAudio && mode != AudioExportMode.None;
        TrackMixPanel.Visibility = showAny ? Visibility.Visible : Visibility.Collapsed;

        // With one track, or when exporting a single track, only its own fader applies.
        // "Keep separate" carries the gains through to the two exported tracks, so both
        // faders still mean something there.
        bool micRelevant = twoTracks
            ? mode is AudioExportMode.Mixed or AudioExportMode.MicOnly or AudioExportMode.KeepSeparate
            : mode != AudioExportMode.SystemOnly;
        bool sysRelevant = twoTracks &&
            mode is AudioExportMode.Mixed or AudioExportMode.SystemOnly or AudioExportMode.KeepSeparate;

        MicVolSlider.IsEnabled = micRelevant;
        MicVolLabel.Opacity = micRelevant ? 1.0 : 0.4;
        MicVolText.Opacity = micRelevant ? 1.0 : 0.4;

        SysVolSlider.IsEnabled = sysRelevant;
        SysVolLabel.Opacity = sysRelevant ? 1.0 : 0.4;
        SysVolText.Opacity = sysRelevant ? 1.0 : 0.4;

        SysVolLabel.Text = twoTracks ? "everyone else" : "everyone else  (no separate track)";

        BalanceButton.IsEnabled = _preview is not null &&
                                  _preview.MicLevel.HasSignal && _preview.SystemLevel.HasSignal;
        UpdateMixHint();
    }

    /// <summary>
    /// Says plainly whether what you hear is the mix you are about to export. Silence on
    /// this point is what made the faders feel broken.
    /// </summary>
    private void UpdateMixHint()
    {
        if (MixHintText is null) return;

        if (SelectedFormat == ExportFormat.Gif)
        {
            MixHintText.Text = "gifs carry no audio.";
            return;
        }
        if ((_info?.AudioTracks.Length ?? 0) == 0)
        {
            MixHintText.Text = "this clip has no audio.";
            return;
        }
        if (_preview is null)
        {
            MixHintText.Text = _previewCts is not null
                ? "preparing preview audio..."
                : "preview is playing the clip's own audio, so these faders affect the " +
                  "export but not what you hear.";
            return;
        }

        // Compared while each track is actually sounding, so a mic that is simply quiet
        // between sentences is not mistaken for a quiet mic.
        var gap = _preview.SystemLevel.ActiveDb - _preview.MicLevel.ActiveDb;
        if (_preview.MicLevel.HasSignal && _preview.SystemLevel.HasSignal && gap > 10)
        {
            MixHintText.Text =
                $"when you talk, your mic sits {gap:F0} db under everyone else, so it will " +
                "be hard to hear in a mix. “match levels” evens them out.";
        }
        else if (!_preview.MicLevel.HasSignal)
        {
            MixHintText.Text = "the microphone track is silent in this clip.";
        }
        else
        {
            MixHintText.Text = "press play to hear the mix exactly as it will export.";
        }
    }

    private void OnAudioModeChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateMixPanelVisibility();
        PushMixToPreview();
    }

    /// <summary>Keeps the playing flag and the button caption from drifting apart.</summary>
    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayButton.Content = playing ? "pause" : "play";
        PausedGlyph.Visibility = !playing && _clipPath is not null && _duration > TimeSpan.Zero
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ------------------------------------------------------------ loading

    public async Task LoadClipAsync(string path)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "that clip no longer exists.", "clipdeck",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _clipPath = path;
        ClipNameText.Text = Path.GetFileName(path).ToLowerInvariant();
        PreviewHint.Visibility = Visibility.Collapsed;

        ClearCrop();

        // Play/Pause issued now would be ignored: the media is not open yet, and the clip
        // would start playing on its own. ScrubbingEnabled still renders the first frame,
        // and OnMediaOpened settles the paused state once the pipeline is actually up.
        _pendingAutoPause = true;
        Player.Source = new Uri(path);
        Player.Position = TimeSpan.Zero;
        Player.Play();
        SetPlaying(false);

        _info = await MediaProbe.ReadAsync(path);

        if (_info is null)
        {
            // Without the real track count, "mix both tracks" could silently export only
            // the microphone. Fall back to passing every track through untouched.
            ClipInfoText.Text = "could not read clip details — exporting all audio tracks as-is.";
            SelectByValue(AudioCombo, AudioExportMode.KeepSeparate);
            UpdateMixPanelVisibility();
        }
        else
        {
            _sourceWidth = _info.Width;
            _sourceHeight = _info.Height;
            _duration = _info.Duration;
            _in = TimeSpan.Zero;
            _out = _duration;

            string tracks = _info.AudioTracks.Length switch
            {
                0 => "no audio",
                1 => "1 audio track",
                _ => $"{_info.AudioTracks.Length} audio tracks",
            };
            ClipInfoText.Text =
                $"{_info.Width}×{_info.Height}  ·  {_info.FrameRate:F0} fps  ·  " +
                $"{Fmt(_duration)}  ·  {tracks}";

            // A clip saved as one mixed track cannot be split apart again.
            if (_info.AudioTracks.Length < 2 && AudioCombo.SelectedIndex == 1)
                AudioCombo.SelectedIndex = 0;

            LayoutTimeline();
            UpdateMixPanelVisibility();
        }

        await StartPreviewAudioAsync();
    }

    // ------------------------------------------------------- preview audio

    /// <summary>
    /// Decodes the clip's audio tracks so the preview can mix them the way the export
    /// will. Falls back silently to MediaElement's audio if that is not possible.
    /// </summary>
    private async Task StartPreviewAudioAsync()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        _preview?.Dispose();
        _preview = null;

        Player.Volume = 1.0;
        UpdateTrackLevelText();

        if (_clipPath is null) return;

        int tracks = _info?.AudioTracks.Length ?? 0;
        if (tracks == 0)
        {
            UpdateMixPanelVisibility();
            return;
        }

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        UpdateMixHint();

        string forClip = _clipPath;
        PreviewAudio? mixer = null;
        try
        {
            mixer = await PreviewAudio.CreateAsync(forClip, tracks, _duration, cts.Token);
        }
        catch (Exception ex)
        {
            Log.Warn($"Preview audio could not start: {ex.Message}");
        }

        // The user may have loaded another clip, or closed the window, while we decoded.
        if (cts.IsCancellationRequested || _clipPath != forClip)
        {
            mixer?.Dispose();
            return;
        }

        if (_previewCts == cts)
        {
            _previewCts.Dispose();
            _previewCts = null;
        }

        _preview = mixer;

        if (_preview is not null)
        {
            // Two audio paths at once would double every sound.
            Player.Volume = 0.0;
            PushMixToPreview();
            if (_playing) _preview.Play(Player.Position);
        }

        UpdateTrackLevelText();
        UpdateMixPanelVisibility();
        DrawWaveform();
    }

    /// <summary>Hands the current mode and fader positions to the preview mixer.</summary>
    private void PushMixToPreview()
    {
        if (_preview is null || _suppressMixUpdates) return;

        var mode = AudioCombo.SelectedItem is ComboOption<AudioExportMode> m
            ? m.Value : AudioExportMode.Mixed;

        float micGain = (float)(MicVolSlider.Value / 100.0);
        float sysGain = (float)(SysVolSlider.Value / 100.0);
        bool twoTracks = (_info?.AudioTracks.Length ?? 0) >= 2;

        _preview.SetMix(MixState.For(mode, twoTracks, micGain, sysGain,
                                     silentFormat: SelectedFormat == ExportFormat.Gif));
    }

    /// <summary>Keeps the mixer on the video's timeline and drives the meters.</summary>
    /// <summary>
    /// Keeps the preview's sound on the picture's timeline and drives the meters.
    ///
    /// Two things made it drift before. MediaElement takes a moment to start after Play(),
    /// while the sound started at once and stayed ahead for the whole playback. And drift
    /// was judged by the read position, which runs ~130 ms ahead of what is audible because
    /// of the output buffer, against a 180 ms threshold — so it was never corrected. Now the
    /// sound starts when the picture visibly moves, and drift is judged by what is heard.
    /// </summary>
    private void SyncPreviewAudio()
    {
        if (_preview is null) return;

        if (_playing)
        {
            if (_audioStartPending)
            {
                bool videoMoving = Player.Position != _videoStartedFrom;
                bool waitedLongEnough = DateTime.UtcNow - _playRequestedAt > TimeSpan.FromMilliseconds(400);
                if (videoMoving || waitedLongEnough)
                {
                    _preview.Play(Player.Position + PreviewAudioLead);
                    _audioStartPending = false;
                    _driftStrikes = 0;
                    _driftBaseline = null;
                    _lastResyncAt = DateTime.UtcNow;
                }
            }
            else
            {
                var offset = _preview.HeardPosition - (Player.Position + PreviewAudioLead);

                // Let the device settle before taking the baseline.
                if (_driftBaseline is null)
                {
                    if (DateTime.UtcNow - _lastResyncAt > TimeSpan.FromMilliseconds(300))
                        _driftBaseline = offset;
                    goto Meters;
                }

                var drift = offset - _driftBaseline.Value;

                // Only a sustained offset triggers a restart, and not more than once a
                // second: each restart is itself a small audible discontinuity.
                if (drift.Duration() > ResyncThreshold)
                {
                    if (++_driftStrikes >= 3 && DateTime.UtcNow - _lastResyncAt > TimeSpan.FromSeconds(1))
                    {
                        Log.Info($"Preview audio re-synced (had drifted {drift.TotalMilliseconds:F0} ms)");
                        _preview.Play(Player.Position + PreviewAudioLead);
                        _driftStrikes = 0;
                        _driftBaseline = null;
                        _lastResyncAt = DateTime.UtcNow;
                    }
                }
                else
                {
                    _driftStrikes = 0;
                }
            }
        }

    Meters:
        UpdateMeter(MicMeter, _preview.MicPeak);
        UpdateMeter(SysMeter, _preview.SystemPeak);
    }

    /// <summary>
    /// How far ahead of MediaElement's reported position the sound has to run to land on
    /// the frame actually on screen. Measured by recording the editor's own playback of a
    /// flash-and-beep clip: with no lead the sound arrived ~115 ms after the flash — about
    /// 40 ms of audio-device start-up, and the rest because MediaElement's Position trails
    /// the frame it is displaying. A 110 ms lead measured +34 ms and 140 measured -22 ms.
    /// </summary>
    private static readonly TimeSpan PreviewAudioLead = TimeSpan.FromMilliseconds(125);

    /// <summary>Offsets under this are below what anyone notices in a preview.</summary>
    private static readonly TimeSpan ResyncThreshold = TimeSpan.FromMilliseconds(45);

    /// <summary>
    /// Draws one peak meter. The scale is dBFS rather than linear amplitude, because a
    /// voice at -30 dB would be an invisible sliver on a linear bar.
    /// </summary>
    private static void UpdateMeter(System.Windows.Controls.Border meter, float peak)
    {
        var host = meter.Parent as System.Windows.Controls.Border;
        double full = host?.ActualWidth ?? 0;
        if (full <= 0) return;

        double db = peak <= 1e-6 ? -60 : 20 * Math.Log10(peak);
        double fraction = Math.Clamp((db + 60) / 60.0, 0, 1);

        // Fall back quickly enough to track speech, slowly enough to be readable.
        double target = full * fraction;
        meter.Width = target > meter.Width ? target : Math.Max(target, meter.Width - full * 0.06);
    }

    /// <summary>Shows each track's measured loudness, so the imbalance is visible.</summary>
    private void UpdateTrackLevelText()
    {
        if (MicLevelText is null) return;

        bool twoTracks = (_info?.AudioTracks.Length ?? 0) >= 2;

        MicLevelText.Text = _preview is null ? "" : _preview.MicLevel.Describe();
        SysLevelText.Text = _preview is null || !twoTracks ? "" : _preview.SystemLevel.Describe();

        string tip = "level while sounding, and the loudest peak, measured across the whole clip.";
        MicLevelText.ToolTip = tip;
        SysLevelText.ToolTip = tip;
    }

    /// <summary>
    /// Sets the mic fader so the two tracks' average levels match. This is the fix for the
    /// common case: a voice recorded well below game audio and buried in the mix.
    /// </summary>
    private void OnBalanceTracks(object sender, RoutedEventArgs e)
    {
        if (_preview is null) return;
        if (!_preview.MicLevel.HasSignal || !_preview.SystemLevel.HasSignal) return;

        var match = LevelMatcher.Match(_preview.MicLevel, _preview.SystemLevel,
                                       SysVolSlider.Value, MicVolSlider.Maximum);
        MicVolSlider.Value = match.Percent;

        MixHintText.Text = match.ShortfallDb <= 0
            ? "levels matched. press play to check it."
            : match.LimitedByClipping
                ? $"mic raised as far as it goes without clipping — it is still " +
                  $"{match.ShortfallDb:F0} db under everyone else. pull “everyone " +
                  "else” down instead."
                : $"mic raised to the {MicVolSlider.Maximum:F0}% limit — it is still " +
                  $"{match.ShortfallDb:F0} db under everyone else. pull “everyone " +
                  "else” down instead.";
    }

    private void OnResetMix(object sender, RoutedEventArgs e)
    {
        _suppressMixUpdates = true;
        MicVolSlider.Value = 100;
        SysVolSlider.Value = 100;
        _suppressMixUpdates = false;
        UpdateMixLabels();
        PushMixToPreview();
    }

    /// <summary>
    /// Space for play/pause, and I/O for the trim handles. Auditioning a mix means
    /// starting and stopping constantly, and reaching for the mouse each time is friction.
    /// </summary>
    private void OnEditorKeyDown(object sender, KeyEventArgs e)
    {
        // Never steal keys from a control that is taking text.
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;

        // Arrow keys belong to a focused slider or list; Space and the letters do not.
        bool arrowsBelongToControl = Keyboard.FocusedElement is System.Windows.Controls.Primitives.RangeBase
                                     or ComboBox or ComboBoxItem;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (e.Key)
        {
            case Key.Space:
                OnPlayPause(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.I:
                OnSetIn(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.O:
                OnSetOut(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Left when !arrowsBelongToControl:
                Step(shift ? -TimeSpan.FromSeconds(1) : -FrameDuration);
                e.Handled = true;
                break;
            case Key.Right when !arrowsBelongToControl:
                Step(shift ? TimeSpan.FromSeconds(1) : FrameDuration);
                e.Handled = true;
                break;
            case Key.Home:
                SeekTo(_in);
                e.Handled = true;
                break;
            case Key.End:
                SeekTo(_out);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Moves the playhead by a frame or a second, pausing first.</summary>
    private void Step(TimeSpan by)
    {
        if (_duration <= TimeSpan.Zero) return;
        if (_playing) PausePlayback();
        SeekTo(Player.Position + by);
    }

    private void SeekTo(TimeSpan t)
    {
        if (_duration <= TimeSpan.Zero) return;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t > _duration) t = _duration;

        Player.Position = t;
        if (_playing) _preview?.Play(t + PreviewAudioLead);
        SyncPlayhead();
    }

    private void OnMediaOpened(object? sender, RoutedEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan && _duration == TimeSpan.Zero)
        {
            _duration = Player.NaturalDuration.TimeSpan;
            _out = _duration;
        }
        if (_sourceWidth == 0)
        {
            _sourceWidth = Player.NaturalVideoWidth;
            _sourceHeight = Player.NaturalVideoHeight;
        }

        if (_pendingAutoPause)
        {
            _pendingAutoPause = false;
            Player.Pause();
            Player.Position = TimeSpan.Zero;
            SetPlaying(false);
        }
        LayoutTimeline();
        UpdateCropVisuals();
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        PreviewHint.Visibility = Visibility.Visible;
        PreviewHint.Text = "could not play this clip:\n" + e.ErrorException?.Message?.ToLowerInvariant();
        Log.Error("Editor playback failed", e.ErrorException ?? new Exception("unknown"));
    }

    private async void OnOpenClip(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "open a clip",
            Filter = "video|*.mp4;*.mkv;*.mov;*.ts|all files|*.*",
            InitialDirectory = _clipPath is not null
                ? Path.GetDirectoryName(_clipPath)
                : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        };
        if (dlg.ShowDialog(this) == true) await LoadClipAsync(dlg.FileName);
    }

    // ----------------------------------------------------------- playback

    private void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_playing) PausePlayback();
        else StartPlayback();
    }

    private void StartPlayback()
    {
        if (_clipPath is null || _duration <= TimeSpan.Zero) return;

        // Restart inside the selection if the playhead has drifted outside it, or sits on
        // the very end of it (where playback would stop again immediately).
        if (Player.Position < _in || Player.Position >= _out - FrameDuration) Player.Position = _in;

        Player.Play();
        SetPlaying(true);

        // The sound starts once the picture is actually moving: see SyncPreviewAudio.
        _audioStartPending = _preview is not null;
        _videoStartedFrom = Player.Position;
        _playRequestedAt = DateTime.UtcNow;
    }

    private void PausePlayback()
    {
        Player.Pause();
        _preview?.Pause();
        _audioStartPending = false;
        SetPlaying(false);
    }

    /// <summary>One frame of the clip, for stepping and end-of-range checks.</summary>
    private TimeSpan FrameDuration =>
        TimeSpan.FromSeconds(1.0 / (_info?.FrameRate is > 1 and < 1000 ? _info.FrameRate : 60));

    private void SyncPlayhead()
    {
        if (_duration <= TimeSpan.Zero) return;

        // While scrubbing, the playhead follows the mouse; seeks are throttled and the
        // player's own position lags behind them.
        var pos = _scrubbing ? _scrubTarget : Player.Position;

        // Playback is scoped to the trimmed range so you audition what you will export.
        if (_playing && pos >= _out)
        {
            PausePlayback();
            Player.Position = _in;
            pos = _in;
        }

        TimeText.Text = $"{Fmt(pos)} / {Fmt(_duration)}";
        Canvas.SetLeft(Playhead, TimeToX(pos));
    }

    // ----------------------------------------------------------- timeline

    private double TrackLeft => HandleHalf;
    private double TrackRight => Math.Max(HandleHalf + 1, Timeline.ActualWidth - HandleHalf);

    private double TimeToX(TimeSpan t)
    {
        if (_duration <= TimeSpan.Zero) return TrackLeft;
        double f = Math.Clamp(t.TotalSeconds / _duration.TotalSeconds, 0, 1);
        return TrackLeft + f * (TrackRight - TrackLeft);
    }

    private TimeSpan XToTime(double x)
    {
        double f = Math.Clamp((x - TrackLeft) / Math.Max(1, TrackRight - TrackLeft), 0, 1);
        return TimeSpan.FromSeconds(f * _duration.TotalSeconds);
    }

    private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e) => LayoutTimeline();

    private void LayoutTimeline()
    {
        double w = Math.Max(0, TrackRight - TrackLeft);
        Canvas.SetLeft(TrackBg, TrackLeft);
        TrackBg.Width = w;

        double xIn = TimeToX(_in);
        double xOut = TimeToX(_out);

        Canvas.SetLeft(TrackSel, xIn);
        TrackSel.Width = Math.Max(0, xOut - xIn);

        Canvas.SetLeft(InThumb, xIn - HandleHalf);
        Canvas.SetLeft(OutThumb, xOut - HandleHalf);

        DrawRuler();
        DrawWaveform();
        UpdateTrimState();
        SyncPlayhead();
    }

    /// <summary>
    /// Draws both tracks' envelopes into the timeline, one vertical stroke per pixel column.
    /// Heights are on a dB scale: on a linear one, a normal speaking voice is a sliver.
    /// </summary>
    private void DrawWaveform()
    {
        SysWave.Data = null;
        MicWave.Data = null;
        if (_preview is null || _duration <= TimeSpan.Zero) return;

        bool twoTracks = (_info?.AudioTracks.Length ?? 0) >= 2;
        double left = TrackLeft, right = TrackRight;
        const double mid = 15, half = 13;

        // One mixed track: draw it centred across both halves instead.
        if (twoTracks)
        {
            SysWave.Data = Envelope(_preview.SystemEnvelope, left, right, mid, -half);
            MicWave.Data = Envelope(_preview.MicEnvelope, left, right, mid, half);
        }
        else
        {
            MicWave.Data = Envelope(_preview.MicEnvelope, left, right, mid, half, mirrored: true);
        }
    }

    private System.Windows.Media.Geometry? Envelope(float[] env, double left, double right,
                                                    double mid, double extent, bool mirrored = false)
    {
        if (env.Length == 0 || right <= left) return null;

        double step = PreviewAudio.EnvelopeStep.TotalSeconds;
        double seconds = _duration.TotalSeconds;
        var geo = new System.Windows.Media.StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (double x = Math.Floor(left); x < right; x += 1)
            {
                double t0 = (x - left) / (right - left) * seconds;
                double t1 = (x + 1 - left) / (right - left) * seconds;
                int i0 = Math.Clamp((int)(t0 / step), 0, env.Length - 1);
                int i1 = Math.Clamp((int)Math.Ceiling(t1 / step), i0 + 1, env.Length);

                float peak = 0;
                for (int i = i0; i < i1; i++) if (env[i] > peak) peak = env[i];
                if (peak <= 0.003f) continue;          // below -50 dB: nothing worth drawing

                double db = 20 * Math.Log10(peak);
                double h = Math.Clamp((db + 50) / 50, 0, 1) * Math.Abs(extent);
                if (h < 0.5) continue;

                double x0 = x + 0.5;
                if (mirrored)
                {
                    ctx.BeginFigure(new Point(x0, mid - h), false, false);
                    ctx.LineTo(new Point(x0, mid + h), true, false);
                }
                else
                {
                    ctx.BeginFigure(new Point(x0, mid), false, false);
                    ctx.LineTo(new Point(x0, mid + Math.Sign(extent) * h), true, false);
                }
            }
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>Time labels above the track, spaced so they never crowd.</summary>
    private void DrawRuler()
    {
        Ruler.Children.Clear();
        if (_duration <= TimeSpan.Zero) return;

        double width = TrackRight - TrackLeft;
        double seconds = _duration.TotalSeconds;
        double[] steps = { 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        double step = steps[^1];
        foreach (var candidate in steps)
        {
            if (width * candidate / seconds >= 64) { step = candidate; break; }
        }

        var faint = (System.Windows.Media.Brush)FindResource("TextFaint");
        for (double t = 0; t <= seconds + 1e-6; t += step)
        {
            double x = TimeToX(TimeSpan.FromSeconds(t));
            var tick = new System.Windows.Shapes.Rectangle { Width = 1, Height = 5, Fill = faint };
            Canvas.SetLeft(tick, x);
            Canvas.SetTop(tick, 12);
            Ruler.Children.Add(tick);

            var label = new TextBlock
            {
                Text = RulerLabel(t, step),
                Foreground = faint,
                FontSize = 10.5,
            };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double lx = Math.Clamp(x - label.DesiredSize.Width / 2, 0,
                                   Math.Max(0, Timeline.ActualWidth - label.DesiredSize.Width));
            Canvas.SetLeft(label, lx);
            Canvas.SetTop(label, -2);
            Ruler.Children.Add(label);
        }
    }

    private static string RulerLabel(double t, double step) =>
        step < 1 ? TimeSpan.FromSeconds(t).ToString(@"m\:ss\.f")
                 : TimeSpan.FromSeconds(t).ToString(t >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>The selection readout and whether there is a trim to reset.</summary>
    private void UpdateTrimState()
    {
        bool trimmed = _duration > TimeSpan.Zero &&
                       (_in > TimeSpan.FromMilliseconds(1) || _out < _duration - TimeSpan.FromMilliseconds(1));
        ResetTrimButton.IsEnabled = trimmed;
        SelectionText.Text = _duration <= TimeSpan.Zero ? ""
            : trimmed ? $"keeping {Fmt(_out - _in)}   ({Fmt(_in)} – {Fmt(_out)})"
            : $"keeping all {Fmt(_duration)}";
    }

    private void OnTimelineMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_duration <= TimeSpan.Zero) return;
        if (IsInside<Thumb>(e.OriginalSource as DependencyObject)) return;   // handles drag themselves

        _scrubbing = true;
        _resumeAfterScrub = _playing;
        if (_playing) PausePlayback();

        Timeline.CaptureMouse();
        ScrubTo(e.GetPosition(Timeline).X, force: true);
        e.Handled = true;
    }

    private void OnTimelineMouseMove(object sender, MouseEventArgs e)
    {
        if (!_scrubbing) return;
        ScrubTo(e.GetPosition(Timeline).X, force: false);
    }

    private void OnTimelineMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scrubbing) return;
        ScrubTo(e.GetPosition(Timeline).X, force: true);
        _scrubbing = false;
        Timeline.ReleaseMouseCapture();
        if (_resumeAfterScrub) StartPlayback();
    }

    /// <summary>
    /// Moves the playhead to the mouse at once, but seeks the player at most every 40 ms:
    /// MediaElement decodes on every seek, and a seek per mouse event queues up and lags.
    /// </summary>
    private void ScrubTo(double x, bool force)
    {
        _scrubTarget = XToTime(x);
        Canvas.SetLeft(Playhead, TimeToX(_scrubTarget));
        TimeText.Text = $"{Fmt(_scrubTarget)} / {Fmt(_duration)}";

        if (force || DateTime.UtcNow - _lastScrubSeek > TimeSpan.FromMilliseconds(40))
        {
            Player.Position = _scrubTarget;
            _lastScrubSeek = DateTime.UtcNow;
        }
    }

    private static bool IsInside<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T) return true;
            node = node is System.Windows.Media.Visual
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void OnTrimDragCompleted(object sender, DragCompletedEventArgs e) => UpdateTrimState();

    private void OnInDrag(object sender, DragDeltaEventArgs e)
    {
        if (_duration <= TimeSpan.Zero) return;
        var t = XToTime(TimeToX(_in) + e.HorizontalChange);
        // Keep at least a quarter second of selection.
        _in = t < _out - TimeSpan.FromSeconds(0.25) ? t : _out - TimeSpan.FromSeconds(0.25);
        if (_in < TimeSpan.Zero) _in = TimeSpan.Zero;
        Player.Position = _in;
        LayoutTimeline();
    }

    private void OnOutDrag(object sender, DragDeltaEventArgs e)
    {
        if (_duration <= TimeSpan.Zero) return;
        var t = XToTime(TimeToX(_out) + e.HorizontalChange);
        _out = t > _in + TimeSpan.FromSeconds(0.25) ? t : _in + TimeSpan.FromSeconds(0.25);
        if (_out > _duration) _out = _duration;
        Player.Position = _out;
        LayoutTimeline();
    }

    private void OnSetIn(object sender, RoutedEventArgs e)
    {
        if (_duration <= TimeSpan.Zero) return;
        _in = Player.Position < _out ? Player.Position : _out - TimeSpan.FromSeconds(0.25);
        LayoutTimeline();
    }

    private void OnSetOut(object sender, RoutedEventArgs e)
    {
        if (_duration <= TimeSpan.Zero) return;
        _out = Player.Position > _in ? Player.Position : _in + TimeSpan.FromSeconds(0.25);
        if (_out > _duration) _out = _duration;
        LayoutTimeline();
    }

    private void OnResetTrim(object sender, RoutedEventArgs e)
    {
        _in = TimeSpan.Zero;
        _out = _duration;
        LayoutTimeline();
    }

    // --------------------------------------------------------------- crop

    /// <summary>
    /// Where the video actually sits inside the preview box. Stretch is Uniform, so the
    /// frame is letterboxed and overlay coordinates must be mapped through this rect
    /// rather than the control bounds.
    /// </summary>
    private Rect VideoRect()
    {
        double ew = CropLayer.ActualWidth, eh = CropLayer.ActualHeight;
        if (_sourceWidth <= 0 || _sourceHeight <= 0 || ew <= 0 || eh <= 0) return Rect.Empty;

        double scale = Math.Min(ew / _sourceWidth, eh / _sourceHeight);
        double w = _sourceWidth * scale, h = _sourceHeight * scale;
        return new Rect((ew - w) / 2, (eh - h) / 2, w, h);
    }

    /// <summary>
    /// The crop is stored in source pixels, so the on-screen overlay has to be recomputed
    /// whenever the preview changes size — otherwise resizing the window leaves the
    /// rectangle floating over the wrong part of the frame.
    /// </summary>
    private void OnCropLayerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_croppingNow) UpdateCropVisuals();
    }

    private void OnCropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_clipPath is null) return;
        _cropDown = e.GetPosition(CropLayer);
        _cropPending = true;
        CropLayer.CaptureMouse();
    }

    private void OnCropMouseMove(object sender, MouseEventArgs e)
    {
        if (!_cropPending && !_croppingNow) return;
        var vr = VideoRect();
        if (vr.IsEmpty) return;

        var p = e.GetPosition(CropLayer);

        if (!_croppingNow)
        {
            if ((p - _cropDown).Length < DragThreshold) return;   // still a click
            _croppingNow = true;
            _cropAnchor = Clamp(_cropDown, vr);
            CropLayer.Cursor = Cursors.Cross;
        }

        DrawCropOverlay(new Rect(_cropAnchor, Clamp(p, vr)));
    }

    private void OnCropMouseUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDrag = _croppingNow;
        bool wasPress = _cropPending;
        _croppingNow = false;
        _cropPending = false;
        CropLayer.ReleaseMouseCapture();
        CropLayer.Cursor = Cursors.Hand;

        if (!wasDrag)
        {
            // A plain click on the picture plays or pauses, as in any player.
            if (wasPress) OnPlayPause(this, new RoutedEventArgs());
            return;
        }

        var vr = VideoRect();
        if (vr.IsEmpty) return;

        var p = Clamp(e.GetPosition(CropLayer), vr);
        var rect = new Rect(_cropAnchor, p);

        // Too small to be meant: put back whatever crop there was rather than losing it.
        if (rect.Width < 12 || rect.Height < 12)
        {
            UpdateCropVisuals();
            return;
        }

        double scale = _sourceWidth / vr.Width;
        int x = (int)Math.Round((rect.X - vr.X) * scale);
        int y = (int)Math.Round((rect.Y - vr.Y) * scale);
        int w = (int)Math.Round(rect.Width * scale);
        int h = (int)Math.Round(rect.Height * scale);

        // h264 needs even dimensions; clamp inside the frame too.
        x = Math.Clamp(x, 0, Math.Max(0, _sourceWidth - 2));
        y = Math.Clamp(y, 0, Math.Max(0, _sourceHeight - 2));
        w = Math.Clamp(w - (w % 2), 2, _sourceWidth - x);
        h = Math.Clamp(h - (h % 2), 2, _sourceHeight - y);

        _crop = new CropRect(x, y, w, h);
        CropText.Text = $"{w}×{h} from {x},{y}";
        ClearCropButton.IsEnabled = true;
        UpdateCropVisuals();
    }

    private static Point Clamp(Point p, Rect bounds) => new(
        Math.Clamp(p.X, bounds.Left, bounds.Right),
        Math.Clamp(p.Y, bounds.Top, bounds.Bottom));

    private void OnClearCrop(object sender, RoutedEventArgs e) => ClearCrop();

    private void ClearCrop()
    {
        _crop = null;
        CropText.Text = "full frame — drag across the video to crop";
        ClearCropButton.IsEnabled = false;
        HideShades();
        CropOutline.Visibility = Visibility.Collapsed;
    }

    private void UpdateCropVisuals()
    {
        if (_crop is null) { HideShades(); CropOutline.Visibility = Visibility.Collapsed; return; }

        var vr = VideoRect();
        if (vr.IsEmpty) return;

        double scale = vr.Width / _sourceWidth;
        DrawCropOverlay(new Rect(
            vr.X + _crop.X * scale,
            vr.Y + _crop.Y * scale,
            _crop.Width * scale,
            _crop.Height * scale));
    }

    private void DrawCropOverlay(Rect r)
    {
        CropOutline.Visibility = Visibility.Visible;
        Canvas.SetLeft(CropOutline, r.X);
        Canvas.SetTop(CropOutline, r.Y);
        CropOutline.Width = r.Width;
        CropOutline.Height = r.Height;

        double cw = CropLayer.ActualWidth, ch = CropLayer.ActualHeight;
        Place(ShadeTop, 0, 0, cw, r.Y);
        Place(ShadeBottom, 0, r.Bottom, cw, Math.Max(0, ch - r.Bottom));
        Place(ShadeLeft, 0, r.Y, r.X, r.Height);
        Place(ShadeRight, r.Right, r.Y, Math.Max(0, cw - r.Right), r.Height);
    }

    private static void Place(System.Windows.Shapes.Rectangle rect, double x, double y, double w, double h)
    {
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        rect.Width = Math.Max(0, w);
        rect.Height = Math.Max(0, h);
        rect.Visibility = Visibility.Visible;
    }

    private void HideShades()
    {
        foreach (var r in new[] { ShadeTop, ShadeBottom, ShadeLeft, ShadeRight })
            r.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------- export

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_exporting) { _exportCts?.Cancel(); return; }
        if (_clipPath is null)
        {
            MessageBox.Show(this, "open a clip first.", "clipdeck",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var format = SelectedFormat;
        var suggested = Exporter.SuggestPath(_clipPath, format);

        var dlg = new SaveFileDialog
        {
            Title = "export",
            FileName = Path.GetFileName(suggested),
            InitialDirectory = Path.GetDirectoryName(suggested),
            Filter = format == ExportFormat.Gif ? "gif|*.gif" : "mp4 video|*.mp4",
            DefaultExt = format == ExportFormat.Gif ? ".gif" : ".mp4",
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        int quality = (int)QualitySlider.Value;
        var request = new ExportRequest(
            SourcePath: _clipPath,
            OutputPath: dlg.FileName,
            Format: format,
            Start: _in,
            End: _out,
            Crop: _crop,
            Audio: AudioCombo.SelectedItem is ComboOption<AudioExportMode> am
                   ? am.Value : AudioExportMode.Mixed,
            Quality: format == ExportFormat.Gif ? 20 : quality,
            GifFps: format == ExportFormat.Gif ? quality : 15,
            MaxWidth: SizeCombo.SelectedItem is ComboOption<int> sz ? sz.Value : 0,
            SourceAudioTracks: _info?.AudioTracks.Length ?? 1,
            MicVolume: (float)(MicVolSlider.Value / 100.0),
            SystemVolume: (float)(SysVolSlider.Value / 100.0));

        if (_playing) PausePlayback();

        _exporting = true;
        _exportCts = new CancellationTokenSource();
        ExportButton.Content = "cancel";
        ExportProgress.Visibility = Visibility.Visible;
        ExportProgress.Value = 0;
        ExportStatus.Text = "exporting...";

        var progress = new Progress<double>(v => ExportProgress.Value = v);

        try
        {
            var result = await Exporter.RunAsync(request, progress, _exportCts.Token);
            ExportStatus.Text = result.Ok
                ? "saved " + Path.GetFileName(result.Path!)
                : "failed: " + result.Error?.ToLowerInvariant();

            if (result.Ok)
            {
                // Reveal it in Explorer so it can be dragged straight into Discord.
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{result.Path}\"",
                        UseShellExecute = true,
                    });
                }
                catch { /* not worth bothering the user about */ }
            }
        }
        catch (OperationCanceledException)
        {
            ExportStatus.Text = "cancelled.";
        }
        catch (Exception ex)
        {
            Log.Error("Export threw", ex);
            ExportStatus.Text = "failed: " + ex.Message.ToLowerInvariant();
        }
        finally
        {
            _exporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            ExportButton.Content = "export";
            ExportProgress.Visibility = Visibility.Collapsed;
        }
    }

    private static void SelectByValue<T>(ComboBox combo, T value)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboOption<T> opt &&
                System.Collections.Generic.EqualityComparer<T>.Default.Equals(opt.Value, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.ff") : t.ToString(@"m\:ss\.ff");
}
