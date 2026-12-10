using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ClipDeck.Core;
using ClipDeck.UI;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace ClipDeck;

/// <summary>
/// The tray presence and the only place user intent turns into engine calls.
/// Everything the app does while it is "just running" happens from here.
/// </summary>
public sealed class TrayApp : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _tick;
    private readonly ClipDeck.UI.FrameHeartbeat _heartbeat;

    private readonly Drawing.Icon _iconIdle;
    private readonly Drawing.Icon _iconArmed;
    private readonly Drawing.Icon _iconRecording;
    private readonly Drawing.Icon _iconError;

    private Settings _settings;
    private CaptureEngine _engine;
    private HotkeyManager? _hotkeys;
    private SettingsWindow? _settingsWindow;
    private EditorWindow? _editorWindow;

    private string? _lastSavedClip;
    private bool _disposed;

    // Saving takes a moment. Without a guard, leaning on the hotkey would launch a stack of
    // overlapping ffmpeg jobs all concatenating the same segments.
    private CaptureState _lastState = CaptureState.Idle;
    private int _saveInFlight;
    private int _savePending;
    private bool _exiting;
    private int _recordToggleInFlight;

    private WinForms.ToolStripMenuItem _miHeader = null!;
    private WinForms.ToolStripMenuItem _miSaveClip = null!;
    private WinForms.ToolStripMenuItem _miRecord = null!;
    private WinForms.ToolStripMenuItem _miArmed = null!;
    private WinForms.ToolStripMenuItem _miOpenLast = null!;

    public TrayApp(Settings settings)
    {
        _settings = settings;
        _dispatcher = Dispatcher.CurrentDispatcher;

        _iconIdle = LoadIcon("clipdeck-idle.ico");
        _iconArmed = LoadIcon("clipdeck.ico");
        _iconRecording = LoadIcon("clipdeck-rec.ico");
        _iconError = LoadIcon("clipdeck-error.ico");

        _engine = new CaptureEngine(_settings);
        _engine.StateChanged += OnEngineStateChanged;
        _engine.RecordingAutoStopped += OnRecordingAutoStopped;
        _engine.RecordingSavedAutomatically += OnRecordingSavedAutomatically;
        _engine.RecordingRecovered += OnRecordingRecovered;

        _menu = BuildMenu();
        _icon = new WinForms.NotifyIcon
        {
            Icon = _iconIdle,
            Text = "clipdeck",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _icon.DoubleClick += (_, _) => ShowSettings();
        _icon.BalloonTipClicked += (_, _) => OpenLastClip();

        // Drives the recording timer in the tooltip and keeps the menu labels honest.
        _tick = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _tick.Tick += (_, _) => RefreshTrayVisuals();
        _tick.Start();

        _heartbeat = new ClipDeck.UI.FrameHeartbeat(() => _engine.IsArmed, () => _settings.DisplayIndex);
        HoverSound.Install(() => _settings.HoverSounds);
    }

    public void Start(bool showSettings)
    {
        ClipSaver.CleanupPartials(_settings.OutputFolder);
        RegisterHotkeys();

        if (_settings.ArmOnLaunch)
            _ = ArmAsync();

        if (showSettings) ShowSettings();
        RefreshTrayVisuals();
    }

    // ------------------------------------------------------------ menu

    private WinForms.ContextMenuStrip BuildMenu()
    {
        var menu = new WinForms.ContextMenuStrip
        {
            Renderer = new TrayMenuRenderer(),
            BackColor = TrayMenuRenderer.Black,
            ForeColor = TrayMenuRenderer.FgSoft,
            ShowImageMargin = false,
            Font = TrayFont.Create(9.5f),
            Padding = new WinForms.Padding(0, 4, 0, 4),
        };

        _miHeader = new WinForms.ToolStripMenuItem("clipdeck") { Enabled = false };
        _miSaveClip = new WinForms.ToolStripMenuItem("save last 30s", null, (_, _) => _ = SaveReplayAsync());
        _miRecord = new WinForms.ToolStripMenuItem("start recording", null, (_, _) => _ = ToggleRecordingAsync());
        _miArmed = new WinForms.ToolStripMenuItem("armed", null, (_, _) => _ = ToggleArmedAsync())
        {
            CheckOnClick = false,
        };
        _miOpenLast = new WinForms.ToolStripMenuItem("edit last clip", null, (_, _) => OpenLastClip())
        {
            Enabled = false,
        };

        menu.Items.Add(_miHeader);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_miSaveClip);
        menu.Items.Add(_miRecord);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_miArmed);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_miOpenLast);
        menu.Items.Add(new WinForms.ToolStripMenuItem("open editor...", null, (_, _) => OpenEditor(null)));
        menu.Items.Add(new WinForms.ToolStripMenuItem("open clips folder", null, (_, _) => OpenClipsFolder()));
        menu.Items.Add(new WinForms.ToolStripMenuItem("settings...", null, (_, _) => ShowSettings()));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(new WinForms.ToolStripMenuItem("view log", null, (_, _) => OpenPath(Log.Path_)));
        menu.Items.Add(new WinForms.ToolStripMenuItem("exit clipdeck", null, (_, _) => ExitApp()));

        menu.Opening += (_, _) => RefreshMenuLabels();
        return menu;
    }

    private void RefreshMenuLabels()
    {
        _miSaveClip.Text = $"save last {_settings.BufferSeconds}s" + HotkeySuffix(_settings.SaveClipHotkey);
        _miSaveClip.Enabled = _engine.IsArmed;

        _miRecord.Text = (_engine.IsRecording ? "stop recording" : "start recording")
                         + HotkeySuffix(_settings.ToggleRecordingHotkey);
        _miRecord.Enabled = _engine.IsArmed;

        _miArmed.Text = "armed" + HotkeySuffix(_settings.ToggleArmedHotkey);
        _miArmed.Checked = _engine.IsArmed;

        _miOpenLast.Enabled = _lastSavedClip is not null && File.Exists(_lastSavedClip);
        _miHeader.Text = "clipdeck  —  " + StatusLine();
    }

    private static string HotkeySuffix(HotkeySpec spec) =>
        spec.IsAssigned ? $"   ({spec.ToString().ToLowerInvariant()})" : "";

    private string StatusLine()
    {
        // A long recording is hundreds of megabytes to copy, so saying so beats looking idle.
        if (_engine.IsSaving) return "saving...";
        return StatusForState();
    }

    private string StatusForState() => _engine.State switch
    {
        CaptureState.Recording => $"recording {Format(_engine.RecordingDuration)}",
        CaptureState.Armed => $"armed · {_engine.Stats.Seconds:F0}s buffered",
        CaptureState.Starting => "starting...",
        CaptureState.Error => "error — see log",
        _ => "idle",
    };

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    // ------------------------------------------------------------ actions

    private async Task ArmAsync()
    {
        // A failure is announced by HandleStateChange, which sees the move to Error.
        await _engine.ArmAsync();
        RefreshTrayVisuals();
    }

    private async Task ToggleArmedAsync()
    {
        if (_engine.IsArmed) await _engine.DisarmAsync();
        else await ArmAsync();
        RefreshTrayVisuals();
    }

    private async Task SaveReplayAsync()
    {
        if (!_engine.IsArmed)
        {
            NotifyNotArmed("saving a clip");
            return;
        }

        // A save takes a few seconds. A second press during it used to be dropped without
        // a word; now it is remembered and runs as soon as the first finishes.
        if (Interlocked.Exchange(ref _saveInFlight, 1) == 1)
        {
            Interlocked.Exchange(ref _savePending, 1);
            return;
        }
        try
        {
            do
            {
                Interlocked.Exchange(ref _savePending, 0);
                var result = await _engine.SaveReplayAsync();
                OnClipSaved(result, $"last {_settings.BufferSeconds}s saved");
            }
            while (Interlocked.Exchange(ref _savePending, 0) == 1 && _engine.IsArmed);
        }
        finally
        {
            Interlocked.Exchange(ref _saveInFlight, 0);
        }
    }

    private async Task ToggleRecordingAsync()
    {
        if (!_engine.IsArmed)
        {
            NotifyNotArmed("recording");
            return;
        }

        if (Interlocked.Exchange(ref _recordToggleInFlight, 1) == 1) return;
        try
        {
            if (_engine.IsRecording)
            {
                var result = await _engine.StopRecordingAsync();
                OnClipSaved(result, "recording saved");
            }
            else if (_engine.StartRecording(out var refused))
            {
                Notify("recording started", "press the hotkey again to stop and save.",
                       WinForms.ToolTipIcon.None);
            }
            else if (refused is not null)
            {
                Notify("recording not started", refused, WinForms.ToolTipIcon.Warning);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _recordToggleInFlight, 0);
        }
        RefreshTrayVisuals();
    }

    private void OnClipSaved(SaveResult result, string title)
    {
        RefreshTrayVisuals();

        if (!result.Ok)
        {
            Notify("clip not saved", result.Error ?? "unknown error.", WinForms.ToolTipIcon.Error);
            return;
        }

        _lastSavedClip = result.Path;

        if (result.LooksTruncated)
        {
            Notify("clip saved but shorter than expected",
                   $"{Path.GetFileName(result.Path!)} is {result.DurationSeconds:F0}s. see the log.",
                   WinForms.ToolTipIcon.Warning);
        }
        else if (_settings.ShowSaveNotification)
        {
            string length = result.DurationSeconds > 0 ? $"{result.DurationSeconds:F0}s   ·   " : "";
            Notify(title,
                   $"{Path.GetFileName(result.Path!)}   ·   {length}click to open",
                   WinForms.ToolTipIcon.None);
        }

        if (_settings.OpenEditorAfterSave) OpenEditorAfterSave(result.Path!);
    }

    private void OpenLastClip()
    {
        if (_lastSavedClip is not null && File.Exists(_lastSavedClip)) OpenEditor(_lastSavedClip);
        else OpenClipsFolder();
    }

    /// <summary>Opens the editor from outside the tray, e.g. the --editor switch.</summary>
    public void ShowEditor(string? clipPath) => OpenEditor(clipPath);

    /// <summary>
    /// The automatic open after a hotkey save. A save usually happens mid-game, so this
    /// must never take focus: Activate() pulled players out of the match, and minimised
    /// exclusive-fullscreen games outright. With a fullscreen app in front it opens
    /// minimised, ready in the taskbar for later. An editor that is already open is left
    /// alone — swapping its clip silently threw away whatever trim and crop were in it.
    /// </summary>
    private void OpenEditorAfterSave(string clipPath)
    {
        if (_editorWindow is not null) return;   // the save toast still offers to open it

        bool overFullscreen = ForegroundApp.IsFullscreen();
        _editorWindow = new EditorWindow(clipPath) { ShowActivated = false };
        if (overFullscreen) _editorWindow.WindowState = WindowState.Minimized;
        _editorWindow.Closed += (_, _) => _editorWindow = null;
        _editorWindow.Show();

        Log.Info(overFullscreen
            ? "editor opened minimised: a fullscreen app has focus."
            : "editor opened without taking focus.");
    }

    /// <summary>Opens the trim/crop/export editor, reusing the window if it is already up.</summary>
    private void OpenEditor(string? clipPath)
    {
        if (_editorWindow is not null)
        {
            _editorWindow.Activate();
            if (clipPath is not null) _ = _editorWindow.LoadClipAsync(clipPath);
            return;
        }

        _editorWindow = new EditorWindow(clipPath);
        _editorWindow.Closed += (_, _) => _editorWindow = null;
        _editorWindow.Show();
        _editorWindow.Activate();
    }

    private void OpenClipsFolder()
    {
        try
        {
            Directory.CreateDirectory(_settings.OutputFolder);
            OpenPath(_settings.OutputFolder);
        }
        catch (Exception ex)
        {
            Log.Error("Could not open the clips folder", ex);
        }
    }

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error($"Could not open {path}", ex); }
    }

    private void ShowSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings.Clone(), _engine);
        _settingsWindow.SettingsApplied += OnSettingsApplied;
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private async void OnSettingsApplied(Settings updated)
    {
        try
        {
            bool hotkeysChanged =
                updated.SaveClipHotkey.ToString() != _settings.SaveClipHotkey.ToString() ||
                updated.ToggleRecordingHotkey.ToString() != _settings.ToggleRecordingHotkey.ToString() ||
                updated.ToggleArmedHotkey.ToString() != _settings.ToggleArmedHotkey.ToString();

            _settings = updated;
            _settings.Save();

            StartupManager.Set(_settings.LaunchAtLogin);

            if (hotkeysChanged) RegisterHotkeys();

            await _engine.ApplySettingsAsync(_settings);
            RefreshTrayVisuals();
        }
        catch (Exception ex)
        {
            Log.Error("Applying settings failed", ex);
            Notify("settings not fully applied", ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    // ------------------------------------------------------------ hotkeys

    private void RegisterHotkeys()
    {
        _hotkeys?.Dispose();
        _hotkeys = new HotkeyManager();

        var failed = new System.Collections.Generic.List<string>();

        // Two ClipDeck actions sharing a combination fails the same way as a clash with
        // another program, so say which it actually is.
        var seen = new System.Collections.Generic.HashSet<string>();
        var duplicates = new System.Collections.Generic.List<string>();
        foreach (var spec in new[] { _settings.SaveClipHotkey, _settings.ToggleRecordingHotkey,
                                     _settings.ToggleArmedHotkey })
        {
            if (spec.IsAssigned && !seen.Add(spec.ToString())) duplicates.Add(spec.ToString());
        }
        if (duplicates.Count > 0)
        {
            Notify("duplicate hotkeys",
                   string.Join(", ", duplicates) + " is assigned to more than one action.",
                   WinForms.ToolTipIcon.Warning);
        }

        if (!_hotkeys.Register(_settings.SaveClipHotkey, () => _ = SaveReplayAsync())
            && _settings.SaveClipHotkey.IsAssigned)
            failed.Add($"save clip ({_settings.SaveClipHotkey})");

        if (!_hotkeys.Register(_settings.ToggleRecordingHotkey, () => _ = ToggleRecordingAsync())
            && _settings.ToggleRecordingHotkey.IsAssigned)
            failed.Add($"record ({_settings.ToggleRecordingHotkey})");

        if (!_hotkeys.Register(_settings.ToggleArmedHotkey, () => _ = ToggleArmedAsync())
            && _settings.ToggleArmedHotkey.IsAssigned)
            failed.Add($"arm ({_settings.ToggleArmedHotkey})");

        if (failed.Count > 0)
        {
            Notify("some hotkeys are unavailable",
                   string.Join(", ", failed) + " — another app already owns them.",
                   WinForms.ToolTipIcon.Warning);
        }
    }

    // ------------------------------------------------------------ visuals

    private void OnRecordingAutoStopped(string reason)
    {
        _dispatcher.BeginInvoke(() =>
        {
            Notify("recording stopped", reason, WinForms.ToolTipIcon.Warning);
            RefreshTrayVisuals();
        });
    }

    /// <summary>
    /// The engine finished a recording itself — a settings change needed a capture restart,
    /// or capture was disarmed mid-recording.
    /// </summary>
    private void OnRecordingSavedAutomatically(SaveResult result)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (result.Ok)
            {
                _lastSavedClip = result.Path;
                Notify("recording saved",
                       $"{Path.GetFileName(result.Path!)} was saved before capture restarted.",
                       WinForms.ToolTipIcon.Info);
            }
            else
            {
                Notify("recording could not be saved",
                       result.Error ?? "see the log.", WinForms.ToolTipIcon.Error);
            }
            RefreshTrayVisuals();
        });
    }

    private void OnRecordingRecovered(SaveResult result)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (result.Ok)
            {
                _lastSavedClip = result.Path;
                Notify("recovered a recording",
                       $"a recording was cut off when clipdeck last closed. it is saved as " +
                       $"{Path.GetFileName(result.Path!)}.", WinForms.ToolTipIcon.Info);
            }
            else
            {
                Notify("could not recover a recording",
                       (result.Error ?? "see the log.") + " its footage is kept in the buffer folder.",
                       WinForms.ToolTipIcon.Warning);
            }
            RefreshTrayVisuals();
        });
    }

    private void OnEngineStateChanged()
    {
        if (_dispatcher.CheckAccess()) HandleStateChange();
        else _dispatcher.BeginInvoke(HandleStateChange);
    }

    /// <summary>
    /// Says so when capture stops by itself. A full disk or repeated crashes used to change
    /// only the tray icon's colour, which nobody sees mid-game — the first sign was a later
    /// save failing, after the moment was already lost.
    /// </summary>
    private void HandleStateChange()
    {
        var state = _engine.State;
        if (state == CaptureState.Error && _lastState != CaptureState.Error)
        {
            string title = _lastState == CaptureState.Starting
                ? "clipdeck could not start capturing"
                : "clipdeck stopped capturing";
            Notify(title, (_engine.LastError ?? "see the log for details.") +
                          " turn armed back on from the tray menu once it's fixed.",
                   WinForms.ToolTipIcon.Error);
        }
        _lastState = state;
        RefreshTrayVisuals();
    }

    /// <summary>The reason a save or recording can't happen right now.</summary>
    private void NotifyNotArmed(string what)
    {
        if (_engine.State == CaptureState.Error)
            Notify("capture is stopped", (_engine.LastError ?? "see the log.") +
                   " turn armed back on from the tray menu.", WinForms.ToolTipIcon.Warning);
        else
            Notify("not armed", $"turn on armed before {what}.", WinForms.ToolTipIcon.Warning);
    }

    private void RefreshTrayVisuals()
    {
        if (_disposed) return;

        _icon.Icon = _engine.State switch
        {
            CaptureState.Recording => _iconRecording,
            CaptureState.Armed => _iconArmed,
            // A failed capture must not look identical to a deliberately idle one.
            CaptureState.Error => _iconError,
            _ => _iconIdle,
        };

        // NotifyIcon truncates its tooltip at 63 characters.
        var text = "clipdeck — " + StatusLine();
        _icon.Text = text.Length > 62 ? text[..62] : text;
    }

    private void Notify(string title, string body, WinForms.ToolTipIcon icon)
    {
        if (_disposed) return;
        // Everything on screen is lowercase, including what comes from elsewhere:
        // engine errors, file names, hotkey names.
        title = title.ToLowerInvariant();
        body = body.ToLowerInvariant();
        // Logged too: when something goes wrong, "what was the user actually told" matters.
        Log.Info($"Notification: {title} — {body}");
        try { _icon.ShowBalloonTip(4000, title, body, icon); }
        catch (Exception ex) { Log.Warn($"Could not show a notification: {ex.Message}"); }
    }

    /// <summary>
    /// Quits, but never in the middle of a save. A save is ~1 s per 15 s of footage, so a
    /// long recording takes minutes; the old 30-second limit killed anything over about
    /// seven minutes mid-write, and the half-written file was deleted at the next start.
    /// </summary>
    private async void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;

        try
        {
            if (_engine.IsRecording)
            {
                Log.Info("Exit requested while recording — saving before shutdown.");
                Notify("saving your recording", "clipdeck will close as soon as it is saved.",
                       WinForms.ToolTipIcon.Info);
                var saved = await _engine.StopRecordingAsync();
                if (saved.Ok) Log.Info($"Saved {saved.Path} on exit.");
                else Log.Warn($"The recording could not be saved before exit: {saved.Error}");
            }
            else if (_engine.IsSaving)
            {
                Notify("finishing a save", "clipdeck will close as soon as it is written.",
                       WinForms.ToolTipIcon.Info);
            }

            // A replay save that was already running would be killed with its ffmpeg.
            while (_engine.IsSaving || Volatile.Read(ref _saveInFlight) == 1)
                await Task.Delay(200);
        }
        catch (Exception ex)
        {
            Log.Error("Saving on exit failed", ex);
        }

        Dispose();
        Application.Current.Shutdown();
    }

    private static Drawing.Icon LoadIcon(string fileName)
    {
        var uri = new Uri($"pack://application:,,,/Assets/{fileName}", UriKind.Absolute);
        using var stream = Application.GetResourceStream(uri)!.Stream;
        return new Drawing.Icon(stream);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _tick.Stop();
        _heartbeat.Dispose();
        _hotkeys?.Dispose();
        try { _editorWindow?.Close(); } catch { }

        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();

        _engine.StateChanged -= OnEngineStateChanged;
        _engine.RecordingAutoStopped -= OnRecordingAutoStopped;
        _engine.Dispose();

        _iconIdle.Dispose();
        _iconArmed.Dispose();
        _iconRecording.Dispose();
        _iconError.Dispose();
    }
}
