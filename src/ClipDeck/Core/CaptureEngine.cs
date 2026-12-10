using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClipDeck.Core;

public enum CaptureState
{
    Idle,
    Starting,
    Armed,
    Recording,
    Error,
}

/// <summary>
/// Owns the live capture: one ffmpeg process writing rolling segments, the two audio taps,
/// and the PCM feeder between them.
///
/// There is deliberately only one capture pipeline. "Save the last 30 seconds" and
/// "record until I say stop" are the same mechanism — the first concatenates the tail of the
/// ring, the second pins the ring so nothing is pruned and then concatenates from the pin.
/// That means a long recording also finishes instantly, because it is never re-encoded.
/// </summary>
public sealed class CaptureEngine : IDisposable
{
    private readonly object _gate = new();

    private Settings _settings;
    private RingBuffer _ring;

    private Process? _ffmpeg;

    /// <summary>
    /// The capture API actually in use. It can differ from the setting: an ffmpeg without
    /// gfxcapture, or Graphics Capture failing to start, drops back to Desktop Duplication
    /// for the rest of the session rather than leaving the user with no capture at all.
    /// </summary>
    private CaptureMethod _activeCapture;
    private DateTime _ffmpegStartedAt;

    /// <summary>
    /// Bumped every time an ffmpeg process is started. An exit event or a scheduled restart
    /// belongs to one generation; once a newer pipeline exists it is stale and must be
    /// ignored, or it tears down the healthy process that replaced the one it was about.
    /// </summary>
    private int _pipelineGeneration;

    /// <summary>A capture that dies this soon after starting, having written nothing, failed to start.</summary>
    private static readonly TimeSpan StartupFailureWindow = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Consecutive Graphics Capture start-up failures. One is not enough to give up on it:
    /// a crash just after a restart (a second resolution change, a lost device) would
    /// otherwise switch the whole session to Desktop Duplication, which drops frames in games.
    /// </summary>
    private int _graphicsCaptureStartFailures;
    private const int StartFailuresBeforeFallback = 2;

    /// <summary>The ring's next index when the current ffmpeg started: did it write anything?</summary>
    private int _segmentIndexAtStart;
    private AudioTap? _mic;
    private AudioTap? _system;
    private QuadPcmFeeder? _feeder;
    private Timer? _pruneTimer;
    private CancellationTokenSource? _lifetime;

    private readonly StringBuilder _stderrTail = new();
    private int _restartAttempts;
    private DateTime _lastRestartAt = DateTime.MinValue;
    private int? _recordingFromIndex;

    // Pruning must stand down while a save is reading segments. A save walks the files it
    // listed moments earlier, and deleting them underneath it truncates the clip without
    // any error - a long recording silently comes back a fraction of its real length.
    private int _savesInFlight;
    private string? _activeEncoder;
    private int _recoveriesInFlight;
    private int _recovering;
    private DateTime _recordingStartedAt;
    private bool _disposed;

    /// <summary>Capture that has run this long since the last restart counts as recovered.</summary>
    private static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(90);

    /// <summary>Stop a recording rather than fill the volume it is being written to.</summary>
    private const long MinFreeBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Raised when the engine stops a recording by itself, with the reason.</summary>
    public event Action<string>? RecordingAutoStopped;

    public CaptureState State { get; private set; } = CaptureState.Idle;
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    public CaptureEngine(Settings settings)
    {
        _settings = settings;
        _ring = new RingBuffer(settings.BufferFolder);
    }

    public bool IsArmed => State is CaptureState.Armed or CaptureState.Recording;
    public bool IsRecording => State == CaptureState.Recording;

    public TimeSpan RecordingDuration =>
        IsRecording ? DateTime.UtcNow - _recordingStartedAt : TimeSpan.Zero;

    public float MicLevel => _mic?.PeakLevel ?? 0f;
    public float MicLeft => _mic?.PeakLeft ?? 0f;
    public float MicRight => _mic?.PeakRight ?? 0f;
    public float SystemLevel => _system?.PeakLevel ?? 0f;
    public string MicDeviceName => _mic?.DeviceName ?? "(inactive)";
    public string SystemDeviceName => _system?.DeviceName ?? "(inactive)";

    /// <summary>True when the chosen device was missing and a fallback is recording instead.</summary>
    public bool MicIsSubstitute => _mic?.IsSubstituteDevice ?? false;
    public bool SystemIsSubstitute => _system is { } t && (t.IsSubstituteDevice || t.IsAppFallback);

    /// <summary>True while a clip is being written out.</summary>
    /// <summary>The encoder capture is actually using ("auto" resolved), once armed.</summary>
    public string ActiveEncoder => _activeEncoder ?? _settings.VideoEncoder;

    public bool IsSaving => Volatile.Read(ref _savesInFlight) > 0 || Volatile.Read(ref _recoveriesInFlight) > 0;

    /// <summary>Cached ring snapshot — safe to poll from a UI timer.</summary>
    public RingStats Stats => _ring.Stats();

    // ---------------------------------------------------------------- arming

    public Task<bool> ArmAsync() => Task.Run(Arm);

    private bool Arm()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (IsArmed) return true;

            SetState(CaptureState.Starting, null);

            // Re-resolve whenever an explicit path is configured: a user who just pointed
            // us at a different ffmpeg expects that to take effect, not the cached one.
            bool haveFfmpeg = FFmpegLocator.IsAvailable;
            if (!haveFfmpeg || !string.IsNullOrWhiteSpace(_settings.FfmpegPath))
                haveFfmpeg = FFmpegLocator.Resolve(_settings.FfmpegPath) || haveFfmpeg;

            if (!haveFfmpeg)
            {
                SetState(CaptureState.Error, "ffmpeg could not be found. Set its path in Settings.");
                return false;
            }

            try
            {
                // Before Prepare clears the buffer: a recording left by a crash or a
                // shutdown is moved somewhere clearing cannot reach, and saved below.
                RecordingJournal.SetAside(_settings.BufferFolder);
                _ring = new RingBuffer(_settings.BufferFolder);
                _ring.Prepare();

                _lifetime = new CancellationTokenSource();
                _stderrTail.Clear();

                _activeCapture = _settings.CaptureMethod;
                _graphicsCaptureStartFailures = 0;
                if (_activeCapture == CaptureMethod.GraphicsCapture && !FFmpegLocator.HasGraphicsCapture)
                {
                    Log.Warn("This ffmpeg has no gfxcapture source; using Desktop Duplication.");
                    _activeCapture = CaptureMethod.DesktopDuplication;
                }

                CreateTapsLocked();
                StartFfmpegLocked();
                StartFeederLocked();

                _pruneTimer = new Timer(_ => PruneTick(), null,
                    TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

                SetState(CaptureState.Armed, null);
                Log.Info($"Armed: {_settings.Fps}fps via {_activeCapture}, {_settings.VideoBitrateMbps}Mbps, " +
                         $"{_settings.BufferSeconds}s buffer, encoder {_activeEncoder}" +
                         (string.Equals(_settings.VideoEncoder, Encoders.Auto, StringComparison.OrdinalIgnoreCase) ? " (auto)" : ""));
                if (RecordingJournal.Pending(_settings.BufferFolder).Count > 0)
                    _ = Task.Run(RecoverPendingAsync);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Arming failed", ex);
                TeardownLocked();
                SetState(CaptureState.Error, ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Disarms, finishing a running recording first. Use this rather than <see cref="Disarm"/>
    /// for anything the user triggers: disarming drops the recording's pin and the next arm
    /// clears the buffer, so toggling "Armed" off mid-recording used to discard it silently.
    /// </summary>
    public async Task DisarmAsync()
    {
        if (IsRecording)
        {
            Log.Info("Disarm requested while recording; saving the recording first.");
            var saved = await StopRecordingAsync().ConfigureAwait(false);
            try { RecordingSavedAutomatically?.Invoke(saved); } catch { }
        }
        Disarm();
    }

    public void Disarm()
    {
        lock (_gate)
        {
            if (State == CaptureState.Idle) return;
            if (State == CaptureState.Recording)
                Log.Warn("Disarming with a recording still running; it will not be saved.");
            TeardownLocked();
            SetState(CaptureState.Idle, null);
            Log.Info("Disarmed");
        }
    }

    private void StartFfmpegLocked()
    {
        long monitor = DisplayDevices.MonitorHandle(_settings.DisplayIndex).ToInt64();
        // "auto" becomes an encoder that has just been seen to work on this machine
        // (tested once per session; restarts reuse the answer).
        var effective = _settings.Clone();
        effective.VideoEncoder = EncoderProbe.Resolve(_settings, VideoSource(_settings, _activeCapture, monitor));
        _activeEncoder = effective.VideoEncoder;

        var psi = new ProcessStartInfo
        {
            FileName = FFmpegLocator.FfmpegPath!,
            Arguments = BuildCaptureArguments(effective, _ring.FilePattern, _ring.NextWriteIndex(),
                                              _activeCapture, monitor),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };

        Log.Info("ffmpeg " + psi.Arguments);

        // Each process is judged on its own output. A tail carried over from a previous
        // process could make a later, unrelated exit look like a full disk.
        lock (_stderrTail) _stderrTail.Clear();
        _pipelineGeneration++;

        _ffmpeg = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _ffmpeg.ErrorDataReceived += OnFfmpegStdErr;
        _ffmpeg.Exited += OnFfmpegExited;

        _segmentIndexAtStart = _ring.NextWriteIndex();
        if (!_ffmpeg.Start())
            throw new InvalidOperationException("The ffmpeg process refused to start.");
        _ffmpegStartedAt = DateTime.UtcNow;

        // Tie ffmpeg's lifetime to ours so a crash cannot leave it writing segments forever.
        ProcessJob.Shared.Assign(_ffmpeg);

        _ffmpeg.BeginErrorReadLine();
    }

    /// <summary>
    /// Opens the capture endpoints. Done before ffmpeg starts, because opening a WASAPI
    /// device takes long enough that doing it afterwards would leave ffmpeg recording video
    /// with no audio arriving — and raw PCM carries no timestamps, so that startup gap would
    /// become a permanent audio delay in every clip.
    /// </summary>
    private void CreateTapsLocked()
    {
        _mic = new AudioTap(TapSource.Microphone, _settings.MicDeviceId)
        {
            Gain = _settings.MicEnabled ? _settings.MicGain : 0f,
            Channel = _settings.MicChannel,
        };
        _system = new AudioTap(TapSource.SystemLoopback, _settings.SystemDeviceId,
                               appName: _settings.SystemAudioApp)
        {
            Gain = _settings.SystemEnabled ? _settings.SystemGain : 0f,
        };

        if (_settings.MicEnabled) _mic.Start();
        if (_settings.SystemEnabled) _system.Start();
    }

    /// <summary>
    /// Starts writing PCM into ffmpeg. The taps are flushed first so the stream opens at the
    /// present moment instead of replaying the backlog captured while ffmpeg was starting.
    /// </summary>
    private void StartFeederLocked()
    {
        _mic?.FlushBuffer();
        _system?.FlushBuffer();

        _feeder = new QuadPcmFeeder(_mic!, _system!, _ffmpeg!.StandardInput.BaseStream);
        _feeder.PipeBroken += _ => { /* the process Exited handler drives recovery */ };
        _feeder.Start();
    }

    // ------------------------------------------------------- ffmpeg arguments

    /// <summary>
    /// The screen source. Graphics Capture is asked for twice the output rate and thinned
    /// back to an even one: under a GPU-bound game its delivery misses some ticks, and
    /// oversampling turns most of those misses into a slightly earlier frame instead of a
    /// repeated one. Measured on an RTX 4060 at 165 Hz against a 157 fps GPU-bound load:
    ///
    ///   Desktop Duplication at 60      40.8 new frames/s, 16% repeats
    ///   Graphics Capture at 60         51.0 new frames/s
    ///   Graphics Capture at 120 → 60   55.0 new frames/s,  8% repeats, max freeze 2
    ///
    /// With GPU headroom both are a clean 60. Raising ffmpeg's CPU or GPU scheduling
    /// priority made no measurable difference with hardware GPU scheduling on, and
    /// realtime GPU priority corrupted Graphics Capture output, so neither is used.
    /// </summary>
    private static string VideoSource(Settings s, CaptureMethod method, long monitorHandle)
    {
        if (method == CaptureMethod.GraphicsCapture)
        {
            // The monitor handle is exact; its own index is only a fallback, because
            // gfxcapture's monitor numbering is not guaranteed to match ours.
            string monitor = monitorHandle != 0
                ? $"hmonitor={monitorHandle}"
                : $"monitor_idx={s.DisplayIndex}";

            // scale_aspect: when the screen changes resolution mid-capture (a game going
            // exclusive fullscreen at 720p, say) the picture is scaled to fill the frame.
            // The default crops instead, which left a 720p game in the top-left corner of a
            // frame that was 54% black.
            return $"gfxcapture={monitor}:max_framerate={s.Fps * 2}" +
                   $":capture_cursor={(s.DrawCursor ? 1 : 0)}:resize_mode=scale_aspect,fps={s.Fps}";
        }

        return $"ddagrab=output_idx={s.DisplayIndex}:framerate={s.Fps}" +
               $":draw_mouse={(s.DrawCursor ? '1' : '0')}";
    }

    /// <summary>
    /// Builds the capture command. The shape of this was validated empirically:
    /// handing ddagrab's d3d11 frames straight to NVENC costs about a tenth of what
    /// gdigrab does, and carrying both audio sources as one 4-channel stdin stream keeps
    /// them sample-locked before pan filters split them back into two tracks.
    /// </summary>
    internal static string BuildCaptureArguments(Settings s, string filePattern, int segmentStartNumber,
                                                 CaptureMethod? method = null, long monitorHandle = 0)
    {
        var capture = method ?? s.CaptureMethod;
        var inv = CultureInfo.InvariantCulture;
        // The engine resolves "auto" before calling; standing alone it means the first choice.
        string encoder = string.Equals(s.VideoEncoder, Encoders.Auto, StringComparison.OrdinalIgnoreCase)
            ? Encoders.AutoOrder[0]
            : s.VideoEncoder;
        bool separate = s.AudioLayout == AudioLayout.SeparateTracks;

        var a = new StringBuilder();
        a.Append("-hide_banner -loglevel warning -nostats -y ");

        // Both capture sources produce d3d11 textures; NVENC consumes them directly.
        a.Append("-init_hw_device d3d11va ");

        // A generous queue here absorbs scheduling hiccups on the PCM pipe without
        // ffmpeg dropping audio.
        a.Append("-thread_queue_size 4096 ");

        a.Append($"-f s16le -ar {QuadPcmFeeder.SampleRate} -ac {QuadPcmFeeder.Channels} -i pipe:0 ");

        var filters = new StringBuilder();
        filters.Append(VideoSource(s, capture, monitorHandle));

        // Frames in the form the encoder takes. A CPU encoder cannot read GPU textures:
        // without the copy-down the libx264 setting failed at graph setup with
        // "Impossible to convert between the formats".
        filters.Append(Encoders.FrameAdapter(encoder));

        filters.Append("[v];");

        if (separate)
        {
            filters.Append("[0:a]pan=stereo|c0=c0|c1=c1[amic];");
            filters.Append("[0:a]pan=stereo|c0=c2|c1=c3[asys]");
        }
        else
        {
            // -3 dB per source so a full-scale mic plus full-scale system audio cannot clip.
            filters.Append("[0:a]pan=stereo|c0=0.7071*c0+0.7071*c2|c1=0.7071*c1+0.7071*c3[amix]");
        }

        a.Append("-filter_complex \"").Append(filters).Append("\" ");

        a.Append("-map \"[v]\" ");
        if (separate) a.Append("-map \"[amic]\" -map \"[asys]\" ");
        else a.Append("-map \"[amix]\" ");

        // Video encode. A keyframe every segment keeps segments independently decodable,
        // which is what makes the save a stream copy rather than a re-encode.
        int gop = Math.Max(1, (int)Math.Round(s.Fps * RingBuffer.SegmentSeconds));
        a.Append(Encoders.Arguments(encoder, s.VideoBitrateMbps, gop, s.NvencPreset));

        a.Append($"-c:a aac -b:a {s.AudioBitrateKbps}k -ar {QuadPcmFeeder.SampleRate} ");

        a.Append("-f segment ")
         .Append($"-segment_time {RingBuffer.SegmentSeconds.ToString(inv)} ")
         // Continue the count instead of restarting at zero. On recovery the ring still
         // holds live segments, and rewriting them from 000000 would scramble the ordering
         // every save depends on.
         .Append($"-segment_start_number {segmentStartNumber} ")
         // Timestamps run on continuously across segments; they are NOT reset per file.
         // Resetting them forced the saver to re-time each segment by its length, and a
         // segment's length is set by its last AAC packet (21.3 ms), which overhangs the
         // last video frame by a varying amount. That inserted a 3-19 ms video gap at every
         // one-second boundary: a visible hitch each second, and video falling ~0.9%
         // behind the audio (275 ms over a 30 s clip). Measured on a real clip.
         .Append("-segment_format mpegts ")
         .Append(FFmpegRunner.Q(filePattern));

        return a.ToString();
    }

    // ----------------------------------------------------------------- saving

    /// <summary>Saves the trailing <see cref="Settings.BufferSeconds"/> of the ring.</summary>
    public async Task<SaveResult> SaveReplayAsync()
    {
        List<Segment> segs;
        string folder;
        AudioLayout layout;
        int audioShift;

        lock (_gate)
        {
            if (!IsArmed)
                return new SaveResult(false, null, "Capture is not armed.", TimeSpan.Zero);
            segs = _ring.LastSeconds(_settings.BufferSeconds);
            folder = _settings.OutputFolder;
            layout = _settings.AudioLayout;
            audioShift = AudioShiftForSaveMs;
        }

        Interlocked.Increment(ref _savesInFlight);
        try
        {
            return await ClipSaver.SaveAsync(segs, folder, layout, "Clip", audioShift).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _savesInFlight);
        }
    }

    public bool StartRecording() => StartRecording(out _);

    /// <summary>
    /// Starts a recording, or explains why not. Too little free space is refused up front:
    /// starting anyway only had the disk guard stop it again a second later.
    /// </summary>
    public bool StartRecording(out string? refusedBecause)
    {
        refusedBecause = null;
        lock (_gate)
        {
            if (!IsArmed || IsRecording) return false;

            long free = _ring.FreeSpaceBytes();
            if (free >= 0 && free < MinFreeBytes)
            {
                refusedBecause = $"Only {free / (1024 * 1024)} MB free on " +
                                 $"{Path.GetPathRoot(Path.GetFullPath(_settings.BufferFolder))} — " +
                                 $"a recording needs at least {MinFreeBytes / (1024 * 1024 * 1024)} GB.";
                Log.Warn("Recording refused: " + refusedBecause);
                return false;
            }

            _recordingFromIndex = _ring.PinIndex();
            _recordingStartedAt = DateTime.UtcNow;
            RecordingJournal.Write(_ring.Directory_, new RecordingMarker(
                _recordingFromIndex.Value, _recordingStartedAt, _settings.AudioLayout, AudioShiftForSaveMs));
            SetState(CaptureState.Recording, null);
            Log.Info($"Recording started at segment {_recordingFromIndex}");
            return true;
        }
    }

    public async Task<SaveResult> StopRecordingAsync()
    {
        List<Segment> segs;
        string folder;
        AudioLayout layout;
        int audioShift;

        int? pin;

        lock (_gate)
        {
            if (!IsRecording)
                return new SaveResult(false, null, "No recording is in progress.", TimeSpan.Zero);

            pin = _recordingFromIndex;
            segs = _ring.SegmentsFrom(pin ?? 0);
            folder = _settings.OutputFolder;
            layout = _settings.AudioLayout;
            audioShift = AudioShiftForSaveMs;

            // State returns to Armed immediately so the UI responds, but the pin stays put:
            // releasing it here would let pruning delete the segments being saved.
            SetState(CaptureState.Armed, null);
        }

        Interlocked.Increment(ref _savesInFlight);
        SaveResult result;
        try
        {
            result = await ClipSaver.SaveAsync(segs, folder, layout, "Recording", audioShift).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _savesInFlight);
            lock (_gate)
            {
                if (_recordingFromIndex == pin) _recordingFromIndex = null;
                RecordingJournal.Clear(_ring.Directory_);
            }
        }

        // Now that the pin is released, reclaim the recording's segments.
        PruneTick();
        return result;
    }

    // --------------------------------------------------------------- plumbing

    private void PruneTick()
    {
        bool stopRecordingForSpace = false;

        try
        {
            if (Volatile.Read(ref _savesInFlight) > 0) return;

            lock (_gate)
            {
                if (!IsArmed) return;
                _ring.Prune(_settings.BufferSeconds, _recordingFromIndex);

                // Treat a long clean run as recovery. Without this the restart budget is
                // spent for the lifetime of the process, so the sixth unrelated glitch
                // days later would permanently stop capture.
                if (_restartAttempts > 0 && DateTime.UtcNow - _lastRestartAt > StableAfter)
                {
                    Log.Info($"Capture stable for {StableAfter.TotalSeconds:F0}s; " +
                             $"clearing the restart counter (was {_restartAttempts}).");
                    _restartAttempts = 0;
                }

                // A recording pins the ring, so pruning cannot reclaim anything while it
                // runs. Left alone it would keep growing until the volume is full.
                if (IsRecording)
                {
                    long free = _ring.FreeSpaceBytes();
                    if (free >= 0 && free < MinFreeBytes) stopRecordingForSpace = true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Prune pass failed: {ex.Message}");
        }

        if (!stopRecordingForSpace) return;

        Log.Warn("Stopping the recording: the buffer volume is nearly full.");
        _ = Task.Run(async () =>
        {
            var result = await StopRecordingAsync().ConfigureAwait(false);
            var note = result.Ok
                ? $"Disk nearly full — recording stopped and saved as {Path.GetFileName(result.Path!)}."
                : "Disk nearly full — recording stopped, but saving failed. See the log.";
            try { RecordingAutoStopped?.Invoke(note); } catch { }
        });
    }

    /// <summary>
    /// How far each capture method's audio lags its video, as a save-time correction.
    /// Measured end to end through ClipDeck with a flash-and-beep rig whose two signals
    /// share one clock, on an RTX 4060 at 165 Hz with the Focusrite as output:
    ///
    ///   Graphics Capture      audio +228, +234, +226, +227 ms late
    ///   Desktop Duplication   audio +206, +197 ms late
    ///
    /// Each is corrected to leave audio ~10 ms late rather than exactly on: viewers notice
    /// audio that arrives early well before audio that arrives a little late.
    /// </summary>
    internal static int CalibratedAudioShiftMs(CaptureMethod method) => method switch
    {
        CaptureMethod.GraphicsCapture => -220,
        _ => -190,
    };

    /// <summary>The shift a save applies: the method's calibration plus the user's nudge.</summary>
    private int AudioShiftForSaveMs => CalibratedAudioShiftMs(_activeCapture) + _settings.AudioSyncTrimMs;

    internal static bool IsDiskFull(string stderr) =>
        stderr.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("There is not enough space on the disk", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Messages ffmpeg emits during entirely normal operation. Logging these as warnings
    /// buries the ones that actually matter.
    /// </summary>
    private static bool IsRoutineFfmpegNotice(string line) =>
        // The 4-channel PCM input has no declared layout; ffmpeg picks the obvious one.
        line.Contains("Guessed Channel Layout", StringComparison.OrdinalIgnoreCase) ||
        // Desktop Duplication only hands over a frame when the screen changes, so a static
        // desktop legitimately produces duplicates to hold the frame rate.
        line.Contains("frames duplicated", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("past duration", StringComparison.OrdinalIgnoreCase);

    private void OnFfmpegStdErr(object? sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;
        lock (_stderrTail)
        {
            _stderrTail.AppendLine(e.Data);
            if (_stderrTail.Length > 8000) _stderrTail.Remove(0, _stderrTail.Length - 8000);
        }

        if (IsRoutineFfmpegNotice(e.Data)) Log.Info("ffmpeg: " + e.Data);
        else Log.Warn("ffmpeg: " + e.Data);
    }

    private void OnFfmpegExited(object? sender, EventArgs e)
    {
        bool shouldRestart;
        string tail;

        int generation;

        lock (_gate)
        {
            if (_disposed || _lifetime is null || _lifetime.IsCancellationRequested) return;
            if (!IsArmed) return;

            // An exit already queued for a process that has since been replaced (by a
            // restart or a settings change) is not news about the current one.
            if (!ReferenceEquals(sender, _ffmpeg)) return;
            generation = _pipelineGeneration;

            lock (_stderrTail) tail = _stderrTail.ToString();
            Log.Error($"ffmpeg exited unexpectedly (code {SafeExitCode()}). Tail:{Environment.NewLine}{tail}");

            // A full disk will fail every restart the same way. Retrying five times only
            // hid the reason behind "capture stopped repeatedly".
            if (IsDiskFull(tail))
            {
                TeardownLocked();
                SetState(CaptureState.Error,
                    $"The buffer drive ({Path.GetPathRoot(Path.GetFullPath(_settings.BufferFolder))}) " +
                    "is full — free up some space.");
                return;
            }

            // Graphics Capture can be unavailable in ways no probe reveals in advance
            // (remote sessions, some virtual displays). Dying straight after start is the
            // sign; fall back instead of burning the restart budget on it.
            if (_activeCapture == CaptureMethod.GraphicsCapture)
            {
                bool failedAtStart = DateTime.UtcNow - _ffmpegStartedAt < StartupFailureWindow &&
                                     _ring.NextWriteIndex() <= _segmentIndexAtStart + 1;
                _graphicsCaptureStartFailures = failedAtStart ? _graphicsCaptureStartFailures + 1 : 0;

                if (_graphicsCaptureStartFailures >= StartFailuresBeforeFallback)
                {
                    Log.Warn($"Graphics Capture failed to start {_graphicsCaptureStartFailures} times " +
                             "in a row; falling back to Desktop Duplication for this session.");
                    _activeCapture = CaptureMethod.DesktopDuplication;
                }
            }

            _lastRestartAt = DateTime.UtcNow;
            shouldRestart = ++_restartAttempts <= 5;
            if (!shouldRestart)
            {
                TeardownLocked();
                SetState(CaptureState.Error,
                    "Capture stopped repeatedly. See the log for the ffmpeg output.");
            }
        }

        if (!shouldRestart) return;

        // Rebuild the pipeline. A lost d3d11 device (resolution change, lock screen,
        // a game taking exclusive fullscreen) is the usual cause and it recovers cleanly.
        Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1 + _restartAttempts)).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || !IsArmed) return;

                // Someone else already rebuilt the pipeline meanwhile (a settings change,
                // a disarm and re-arm); restarting it again would only cost footage.
                if (_pipelineGeneration != generation) return;
                try
                {
                    bool wasRecording = IsRecording;
                    TeardownProcessLocked();
                    CreateTapsLocked();
                    StartFfmpegLocked();
                    StartFeederLocked();
                    Log.Info($"Capture restarted (attempt {_restartAttempts})");
                    if (wasRecording) _recordingFromIndex ??= _ring.PinIndex();
                }
                catch (Exception ex)
                {
                    Log.Error("Capture restart failed", ex);
                    TeardownLocked();
                    SetState(CaptureState.Error, ex.Message);
                }
            }
        });
    }

    private int SafeExitCode()
    {
        try { return _ffmpeg?.ExitCode ?? -1; } catch { return -1; }
    }

    private void TeardownProcessLocked()
    {
        _feeder?.Dispose();
        _feeder = null;

        _mic?.Dispose();
        _mic = null;
        _system?.Dispose();
        _system = null;

        if (_ffmpeg is not null)
        {
            try
            {
                _ffmpeg.ErrorDataReceived -= OnFfmpegStdErr;
                _ffmpeg.Exited -= OnFfmpegExited;

                if (!_ffmpeg.HasExited)
                {
                    // Closing stdin is the graceful stop: ffmpeg flushes and finalises the
                    // current segment instead of leaving a torn file behind.
                    try { _ffmpeg.StandardInput.BaseStream.Close(); } catch { }
                    if (!_ffmpeg.WaitForExit(2500)) _ffmpeg.Kill(entireProcessTree: true);
                }
            }
            catch { /* already dead */ }
            finally
            {
                try { _ffmpeg.Dispose(); } catch { }
                _ffmpeg = null;
            }
        }
    }

    private void TeardownLocked()
    {
        _lifetime?.Cancel();

        if (_pruneTimer is not null)
        {
            _pruneTimer.Dispose();
            _pruneTimer = null;
        }

        TeardownProcessLocked();

        _lifetime?.Dispose();
        _lifetime = null;
        _recordingFromIndex = null;
        _restartAttempts = 0;
    }

    /// <summary>
    /// Changes baked into the ffmpeg command line. Only these force the pipeline down, and
    /// taking it down costs the user whatever was in the buffer.
    /// </summary>
    private static bool NeedsPipelineRestart(Settings a, Settings b) =>
        a.Fps != b.Fps ||
        a.VideoBitrateMbps != b.VideoBitrateMbps ||
        a.VideoEncoder != b.VideoEncoder ||
        a.NvencPreset != b.NvencPreset ||
        a.DisplayIndex != b.DisplayIndex ||
        a.CaptureMethod != b.CaptureMethod ||
        a.DrawCursor != b.DrawCursor ||
        a.AudioLayout != b.AudioLayout ||
        a.AudioBitrateKbps != b.AudioBitrateKbps ||
        a.BufferFolder != b.BufferFolder;

    /// <summary>
    /// Changes that need different audio endpoints but not a different ffmpeg command. The
    /// taps can be rebuilt and swapped into the running feeder, so switching microphone
    /// mid-session keeps both the capture and everything already buffered.
    /// </summary>
    private static bool NeedsAudioRebuild(Settings a, Settings b) =>
        a.MicDeviceId != b.MicDeviceId ||
        a.MicChannel != b.MicChannel ||
        a.SystemDeviceId != b.SystemDeviceId ||
        a.SystemAudioApp != b.SystemAudioApp ||
        a.MicEnabled != b.MicEnabled ||
        a.SystemEnabled != b.SystemEnabled;

    internal enum SettingsChange
    {
        /// <summary>Not armed: nothing running to update.</summary>
        StoreOnly,
        Gains,
        AudioRebuild,
        Restart,
        /// <summary>A restart is needed but a recording is running: save it first.</summary>
        SaveRecordingThenRestart,
    }

    /// <summary>
    /// What applying a settings change has to do. Pure, so it can be tested: the one thing
    /// it must never do is restart under a running recording — the restart dropped the
    /// recording's pin and re-arming cleared the buffer, discarding it without a word.
    /// </summary>
    internal static SettingsChange PlanSettingsChange(Settings previous, Settings updated,
                                                      bool armed, bool recording)
    {
        if (!armed) return SettingsChange.StoreOnly;
        if (NeedsPipelineRestart(previous, updated))
            return recording ? SettingsChange.SaveRecordingThenRestart : SettingsChange.Restart;
        return NeedsAudioRebuild(previous, updated) ? SettingsChange.AudioRebuild : SettingsChange.Gains;
    }

    /// <summary>
    /// Raised when the engine had to finish a recording itself — to apply a settings change,
    /// or because capture was disarmed mid-recording — so the user can be told where it went.
    /// </summary>
    public event Action<SaveResult>? RecordingSavedAutomatically;

    /// <summary>Raised for each recording saved at start-up after it was cut off last time.</summary>
    public event Action<SaveResult>? RecordingRecovered;

    /// <summary>
    /// Saves recordings that a crash, a kill or a shutdown cut off, from the folders
    /// <see cref="RecordingJournal.SetAside"/> moved them to. Runs after arming so capture
    /// is never held up by it. A folder that will not save is kept and retried at the next
    /// few starts, never deleted unsaved.
    /// </summary>
    private async Task RecoverPendingAsync()
    {
        if (Interlocked.Exchange(ref _recovering, 1) == 1) return;
        Interlocked.Increment(ref _recoveriesInFlight);
        try
        {
            string buffer, output;
            lock (_gate) { buffer = _settings.BufferFolder; output = _settings.OutputFolder; }

            foreach (var dir in RecordingJournal.Pending(buffer))
            {
                var marker = RecordingJournal.Read(dir);
                var segs = RecordingJournal.SegmentsIn(dir, 0);
                if (marker is null || segs.Count == 0)
                {
                    TryDeleteFolder(dir);
                    continue;
                }

                var result = await ClipSaver.SaveAsync(segs, output, marker.Layout,
                    "Recording (recovered)", marker.AudioShiftMs).ConfigureAwait(false);

                // The newest segment was being written when everything stopped and can be
                // cut mid-packet; if that sinks the save, the rest is still worth having.
                if (!result.Ok && segs.Count > 1)
                {
                    Log.Warn($"Recovery save failed ({result.Error}); retrying without the last segment.");
                    result = await ClipSaver.SaveAsync(segs.GetRange(0, segs.Count - 1), output, marker.Layout,
                        "Recording (recovered)", marker.AudioShiftMs).ConfigureAwait(false);
                }

                if (result.Ok)
                {
                    Log.Info($"Recovered recording saved: {result.Path}");
                    TryDeleteFolder(dir);
                }
                else
                {
                    var failed = marker with { FailedAttempts = marker.FailedAttempts + 1 };
                    RecordingJournal.Write(dir, failed);
                    Log.Warn(failed.FailedAttempts >= RecordingJournal.MaxAttempts
                        ? $"Giving up on recovering {dir}; its segments are kept there."
                        : $"Could not recover {dir} ({result.Error}); will retry next start.");
                }

                try { RecordingRecovered?.Invoke(result); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Recording recovery failed", ex);
        }
        finally
        {
            Interlocked.Decrement(ref _recoveriesInFlight);
            Volatile.Write(ref _recovering, 0);
        }
    }

    private static void TryDeleteFolder(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception ex) { Log.Warn($"Could not remove {dir}: {ex.Message}"); }
    }

    /// <summary>Applies new settings, doing the least disruptive thing that can work.</summary>
    public async Task ApplySettingsAsync(Settings updated)
    {
        SettingsChange plan;

        lock (_gate)
        {
            var previous = _settings;
            plan = PlanSettingsChange(previous, updated, IsArmed, IsRecording);

            switch (plan)
            {
                case SettingsChange.StoreOnly:
                    _settings = updated;
                    _ring = new RingBuffer(updated.BufferFolder);
                    return;
                case SettingsChange.Gains:
                    _settings = updated;
                    ApplyGainsLocked();
                    return;
                case SettingsChange.AudioRebuild:
                    _settings = updated;
                    ReconfigureAudioLocked();
                    return;
                case SettingsChange.Restart:
                    _settings = updated;
                    break;
                case SettingsChange.SaveRecordingThenRestart:
                    // The recording is saved with the settings it was captured under.
                    break;
            }
        }

        if (plan == SettingsChange.SaveRecordingThenRestart)
        {
            Log.Info("Settings change needs a capture restart; saving the running recording first.");
            var saved = await StopRecordingAsync().ConfigureAwait(false);
            try { RecordingSavedAutomatically?.Invoke(saved); } catch { }
            lock (_gate) _settings = updated;
        }

        Disarm();
        await ArmAsync().ConfigureAwait(false);
    }

    private void ApplyGainsLocked()
    {
        if (_mic is not null) _mic.Gain = _settings.MicEnabled ? _settings.MicGain : 0f;
        if (_system is not null) _system.Gain = _settings.SystemEnabled ? _settings.SystemGain : 0f;
    }

    /// <summary>
    /// Rebuilds the audio taps and hands them to the running feeder. ffmpeg keeps running
    /// and the ring is untouched, so changing microphone does not cost the buffered footage
    /// — which is the whole point of the buffer being armed in the first place.
    /// </summary>
    private void ReconfigureAudioLocked()
    {
        if (_feeder is null) { ApplyGainsLocked(); return; }

        var previousMic = _mic;
        var previousSystem = _system;

        var mic = new AudioTap(TapSource.Microphone, _settings.MicDeviceId)
        {
            Gain = _settings.MicEnabled ? _settings.MicGain : 0f,
            Channel = _settings.MicChannel,
        };
        var system = new AudioTap(TapSource.SystemLoopback, _settings.SystemDeviceId,
                                  appName: _settings.SystemAudioApp)
        {
            Gain = _settings.SystemEnabled ? _settings.SystemGain : 0f,
        };

        // Only open a device that is actually wanted: starting a muted microphone would
        // still light up the recording indicator in Windows.
        if (_settings.MicEnabled) mic.Start();
        if (_settings.SystemEnabled) system.Start();

        _mic = mic;
        _system = system;
        _feeder.SwapSources(mic, system);

        // Released only after the swap, so the feeder never reads a tap being torn down.
        previousMic?.Dispose();
        previousSystem?.Dispose();

        Log.Info("Audio devices reconfigured without interrupting capture");
    }

    private void SetState(CaptureState state, string? error)
    {
        State = state;
        LastError = error;
        try { StateChanged?.Invoke(); } catch { /* UI handler threw; not our problem */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            TeardownLocked();
            State = CaptureState.Idle;
        }
    }
}
