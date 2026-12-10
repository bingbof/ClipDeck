using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClipDeck.Core;

public enum TapSource
{
    /// <summary>A capture endpoint (microphone).</summary>
    Microphone,

    /// <summary>A render endpoint captured in loopback: everything you hear.</summary>
    SystemLoopback,

    /// <summary>Loopback restricted to one process tree, e.g. Discord only.</summary>
    ProcessLoopback,
}

/// <summary>
/// One WASAPI source normalised to 48 kHz stereo float.
///
/// Reads never block or short-return: the underlying buffer runs in ReadFully mode so an
/// idle or stalled device yields silence instead of a gap, which is what keeps audio locked
/// to video across a long session. Capture runs at MMCSS "Pro Audio" priority so a busy
/// game cannot starve it into dropouts.
/// </summary>
public sealed class AudioTap : IDisposable
{
    public const int TargetSampleRate = 48000;

    private readonly object _gate = new();
    private readonly TapSource _source;
    private readonly string? _deviceId;
    private readonly uint _processId;

    /// <summary>
    /// For system audio: record only this app (e.g. "Discord") instead of everything heard.
    /// Null records the whole output mix.
    /// </summary>
    private readonly string? _appName;

    /// <summary>The app process capture is bound to, or 0 when recording the whole mix.</summary>
    private uint _boundProcessId;

    /// <summary>How to fold a multi-channel input down to stereo.</summary>
    public MicChannel Channel { get; set; } = MicChannel.Stereo;

    private WasapiRecorder? _recorder;
    private BufferedWaveProvider? _buffer;

    // Discards the standing backlog a device with a fast clock builds up; see BacklogTrimmer.
    private readonly BacklogTrimmer _trimmer = new();
    private byte[] _discard = new byte[64];
    private int _correctionsLogged;
    private DateTime _lastDriftLog = DateTime.MinValue;
    private DateTime _lastBacklogTrace = DateTime.MinValue;

    // Set CLIPDECK_TRACE_BACKLOG=1 to log each tap's standing backlog every 30 s.
    private static readonly bool TraceBacklog =
        Environment.GetEnvironmentVariable("CLIPDECK_TRACE_BACKLOG") == "1";
    private ISampleProvider? _chain;
    private byte[] _silence = Array.Empty<byte>();
    private bool _disposed;
    private DateTime _lastRestartAttempt = DateTime.MinValue;

    /// <summary>The endpoint capture is actually bound to, or null when following routing.</summary>
    private string? _boundDeviceId;

    /// <summary>
    /// Re-checks the device every few seconds. A tap used to settle for whatever it got:
    /// after a USB interface dropped out it stayed on the fallback microphone for the rest of
    /// the session, a tap that found no device never tried again, and "default playback
    /// device" stayed pinned to whichever device was default when capture started.
    /// </summary>
    private System.Threading.Timer? _watchdog;
    private int _watchFailures;
    private DateTime _nextWatchRetry = DateTime.MinValue;
    private static readonly TimeSpan WatchPeriod = TimeSpan.FromSeconds(3);

    public string DeviceName { get; private set; } = "(not started)";

    /// <summary>True when the configured device was missing and a fallback is in use.</summary>
    public bool IsSubstituteDevice { get; private set; }

    /// <summary>
    /// True when one app was asked for but is not running, so everything heard is being
    /// recorded instead. Kept apart from <see cref="IsSubstituteDevice"/>: the device itself
    /// is fine, and conflating the two would have the watchdog "restore" it every 3 s.
    /// </summary>
    public bool IsAppFallback { get; private set; }
    public bool IsLive { get; private set; }
    public float Gain { get; set; } = 1.0f;

    /// <summary>Peak absolute sample seen during the last read, for the UI level meters.</summary>
    public float PeakLevel { get; private set; }

    /// <summary>
    /// Per-channel peaks. An audio interface presents its inputs as a stereo pair, so a mono
    /// mic on input 1 shows signal on the left and nothing on the right — which is the
    /// signature the settings UI uses to suggest centring the input.
    /// </summary>
    public float PeakLeft { get; private set; }
    public float PeakRight { get; private set; }

    public AudioTap(TapSource source, string? deviceId = null, uint processId = 0, string? appName = null)
    {
        _source = source;
        _deviceId = deviceId;
        _processId = processId;
        _appName = source == TapSource.SystemLoopback && !string.IsNullOrWhiteSpace(appName) ? appName : null;
    }

    private string Kind => _source switch
    {
        TapSource.Microphone => "mic",
        TapSource.SystemLoopback => "loopback",
        _ => "process-loopback",
    };

    public void Start()
    {
        lock (_gate)
        {
            StartLocked();
            _watchdog ??= new System.Threading.Timer(_ => Watch(), null, WatchPeriod, WatchPeriod);
        }
    }

    private bool FollowsDefault =>
        string.IsNullOrWhiteSpace(_deviceId) || _deviceId == AudioDeviceInfo.DefaultId;

    private void Watch()
    {
        try
        {
            if (_disposed || DateTime.UtcNow < _nextWatchRetry) return;

            // Asked outside the lock: device queries take milliseconds, and the PCM feeder
            // takes this lock every 10 ms to read audio.
            string? reason = RestartReasonLocked();
            if (reason is null) { _watchFailures = 0; return; }

            lock (_gate)
            {
                if (_disposed) return;

                // A device that is gone for good should not fill the log every 3 seconds,
                // so only the first attempt is announced and retries back off to 30 s.
                if (_watchFailures == 0) Log.Info($"{Kind} tap: {reason}; restarting it");
                StartLocked();

                if (IsLive && !IsSubstituteDevice)
                {
                    _watchFailures = 0;
                    _nextWatchRetry = DateTime.MinValue;
                }
                else
                {
                    _watchFailures++;
                    _nextWatchRetry = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(30, 3 * _watchFailures));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"{Kind} tap watchdog failed: {ex.Message}");
        }
    }

    /// <summary>Why the tap should be rebuilt now, or null if it is where it should be.</summary>
    private string? RestartReasonLocked()
    {
        if (!IsLive) return "not capturing";
        if (_source == TapSource.ProcessLoopback) return null;

        if (_appName is not null)
        {
            if (_boundProcessId != 0)
                return AppAudio.IsStillRunning(_boundProcessId, _appName) ? null : $"{_appName} closed";
            if (AppAudio.FindRoot(_appName) != 0) return $"{_appName} started";
        }

        // Default-device stream routing follows Windows by itself.
        if (_source == TapSource.Microphone && FollowsDefault) return null;

        if (IsSubstituteDevice && _deviceId is not null && AudioDevices.IsActive(_deviceId))
            return "the chosen device is available again";

        if (_source == TapSource.SystemLoopback && FollowsDefault)
        {
            var current = AudioDevices.DefaultId(DataFlow.Render);
            if (current is not null && _boundDeviceId is not null && current != _boundDeviceId)
                return "the default playback device changed";
        }
        return null;
    }

    private void StartLocked()
    {
        if (_disposed) return;
        StopLocked();

        MMDevice? device = null;
        IsSubstituteDevice = false;
        IsAppFallback = false;
        _boundDeviceId = null;
        _boundProcessId = 0;
        try
        {
            var builder = new WasapiRecorderBuilder()
                .WithEventSync()
                .WithBufferLength(50)                      // ride out scheduling jitter
                .WithMmcssThreadPriority("Pro Audio");     // do not lose audio to a busy GPU frame

            uint appProcess = _appName is not null ? AppAudio.FindRoot(_appName) : 0;

            if (_source == TapSource.ProcessLoopback || appProcess != 0)
            {
                uint target = appProcess != 0 ? appProcess : _processId;

                // Process loopback has no endpoint mix format to inherit, so state one.
                builder.WithProcessLoopback(target, ProcessLoopbackMode.IncludeTargetProcessTree)
                       .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(TargetSampleRate, 2));
                DeviceName = appProcess != 0 ? $"{_appName} only" : $"process {target}";
                _boundProcessId = target;
            }
            else
            {
                var flow = _source == TapSource.Microphone ? DataFlow.Capture : DataFlow.Render;
                bool followDefault = string.IsNullOrWhiteSpace(_deviceId)
                                     || _deviceId == AudioDeviceInfo.DefaultId;

                // Stream routing is capture-only and *is* the device selection: it follows
                // whatever Windows calls default, so it combines with neither WithDevice()
                // nor WithLoopbackCapture(). Loopback therefore always pins a render device,
                // and relies on the RecordingStopped restart if that device goes away.
                bool canFollowDefault = followDefault && _source == TapSource.Microphone;

                if (_source == TapSource.SystemLoopback) builder.WithLoopbackCapture();

                if (canFollowDefault)
                {
                    builder.WithDefaultDeviceStreamRouting();

                    // Resolved purely to show a name in the UI; the recorder is not bound to it.
                    var shown = AudioDevices.Resolve(null, flow);
                    device = shown?.Device;
                    DeviceName = device is not null
                        ? $"{device.FriendlyName} (follows default)"
                        : "(default device)";
                }
                else
                {
                    var resolved = AudioDevices.Resolve(_deviceId, flow);
                    if (resolved is null)
                    {
                        DeviceName = "(no device)";
                        IsLive = false;
                        return;
                    }

                    device = resolved.Device;
                    IsSubstituteDevice = resolved.IsSubstitute;
                    _boundDeviceId = device.ID;

                    // Say plainly that this is not the chosen device, so a switched-off
                    // interface is visible in the UI instead of only in the recording.
                    DeviceName = resolved.IsSubstitute
                        ? $"{device.FriendlyName}  — chosen device unavailable"
                        : device.FriendlyName;

                    builder.WithDevice(device);
                }
            }

            if (_appName is not null && _boundProcessId == 0)
            {
                // Silence would be worse than a little extra sound: record everything and
                // say why, and the watchdog switches over when the app starts.
                IsAppFallback = true;
                DeviceName = $"{DeviceName}  — {_appName} isn't running, recording everything";
            }

            // BuildAsync, always: enabling default-device stream routing activates
            // asynchronously and the synchronous Build() throws outright when it is on.
            _recorder = builder.BuildAsync().GetAwaiter().GetResult();

            // Endpoints usually report WAVE_FORMAT_EXTENSIBLE, which hides whether the samples
            // are float or integer behind a subformat GUID. Resolving to the standard format
            // keeps the byte layout identical while making the sample type explicit, so the
            // right converter can be chosen below.
            var raw = _recorder.WaveFormat;
            var format = raw is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : raw;

            _trimmer.Reset();
            _correctionsLogged = 0;
            _buffer = new BufferedWaveProvider(format, TimeSpan.FromSeconds(2))
            {
                ReadFully = true,                 // pad with silence rather than short-read
                DiscardOnBufferOverflow = true,   // drop rather than grow without bound
            };

            ISampleProvider chain = ToSampleProvider(_buffer);
            chain = new ChannelAdaptSampleProvider(chain, Channel);
            if (chain.WaveFormat.SampleRate != TargetSampleRate)
                chain = new WdlResamplingSampleProvider(chain, TargetSampleRate);
            _chain = chain;

            _recorder.DataAvailable += OnDataAvailable;
            _recorder.RecordingStopped += OnRecordingStopped;
            _recorder.StartRecording();

            IsLive = true;
            Log.Info($"Audio tap started [{Kind}] \"{DeviceName}\" " +
                     $"{format.SampleRate}Hz {format.Channels}ch {format.BitsPerSample}bit" +
                     (_recorder.LowLatencyActive ? " low-latency" : ""));
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to start {Kind} tap on \"{DeviceName}\"", ex);
            IsLive = false;
            StopLocked();
        }
        finally
        {
            device?.Dispose();
        }
    }

    /// <summary>
    /// Picks the converter matching the endpoint's sample type. WASAPI hands back 32-bit
    /// float on most shared-mode endpoints, but integer PCM shows up on plenty of hardware
    /// (and on virtual devices), and the float-only converter throws outright on those.
    /// </summary>
    private static ISampleProvider ToSampleProvider(IWaveProvider source)
    {
        var f = source.WaveFormat;

        if (f.Encoding == WaveFormatEncoding.IeeeFloat && f.BitsPerSample == 32)
            return new WaveToSampleProvider(source);

        if (f.Encoding == WaveFormatEncoding.Pcm)
        {
            return f.BitsPerSample switch
            {
                8 => new Pcm8BitToSampleProvider(source),
                16 => new Pcm16BitToSampleProvider(source),
                24 => new Pcm24BitToSampleProvider(source),
                32 => new Pcm32BitToSampleProvider(source),
                _ => throw new NotSupportedException($"{f.BitsPerSample}-bit PCM capture is not supported."),
            };
        }

        throw new NotSupportedException(
            $"Unsupported capture format: {f.Encoding} {f.BitsPerSample}-bit at {f.SampleRate}Hz.");
    }

    /// <summary>
    /// Zero-copy capture callback. A buffer flagged Silent carries undefined bytes rather
    /// than zeros, so it must be replaced with real silence instead of being passed through.
    /// </summary>
    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags,
                                 long devicePosition, long qpcPosition)
    {
        var target = _buffer;
        if (target is null || buffer.Length == 0) return;

        try
        {
            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                if (_silence.Length < buffer.Length) _silence = new byte[buffer.Length];
                target.AddSamples(_silence.AsSpan(0, buffer.Length));
            }
            else
            {
                target.AddSamples(buffer);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Dropped an audio buffer: {ex.Message}");
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed) return;
        if (e.Exception is not null)
            Log.Warn($"{Kind} capture stopped: {e.Exception.Message}");

        // The device was unplugged or the endpoint reset. Rebuild it, but no more often than
        // every couple of seconds so a permanently dead device cannot spin the CPU.
        if ((DateTime.UtcNow - _lastRestartAttempt).TotalSeconds < 2) return;
        _lastRestartAttempt = DateTime.UtcNow;

        Task.Run(() =>
        {
            Thread.Sleep(400);
            lock (_gate) { if (!_disposed) StartLocked(); }
        });
    }

    /// <summary>
    /// Discards anything buffered so far. Used right before the feeder starts, so the
    /// stream begins at "now" rather than replaying audio captured while ffmpeg was
    /// still starting up — which would otherwise read as a permanent sync offset.
    /// </summary>
    public void FlushBuffer()
    {
        lock (_gate)
        {
            try { _buffer?.ClearBuffer(); } catch { /* not started yet */ }
            _trimmer.Reset();
            _correctionsLogged = 0;
            PeakLevel = PeakLeft = PeakRight = 0f;
        }
    }

    private void TrimBacklogLocked()
    {
        var buffer = _buffer;
        if (buffer is null) return;
        try
        {
            var format = buffer.WaveFormat;
            int drop = _trimmer.Observe(buffer.BufferedDuration.TotalMilliseconds,
                                        TimeSpan.FromMilliseconds(Environment.TickCount64),
                                        format.SampleRate);
            if (drop > 0)
            {
                int bytes = drop * format.BlockAlign;
                if (_discard.Length < bytes) _discard = new byte[bytes];
                buffer.Read(_discard.AsSpan(0, bytes));
            }

            if (TraceBacklog && DateTime.UtcNow - _lastBacklogTrace > TimeSpan.FromSeconds(30))
            {
                Log.Info($"{Kind} tap backlog: {_trimmer.LastBacklogMs:F1} ms standing, " +
                         $"{buffer.BufferedDuration.TotalMilliseconds:F1} ms now, {_trimmer.DroppedFrames} dropped");
                _lastBacklogTrace = DateTime.UtcNow;
            }

            // Say so the first time, then at most every ten minutes: steady trimming is the
            // expected state with a fast device clock, not something to fill the log with.
            if (_trimmer.Corrections > _correctionsLogged &&
                (_correctionsLogged == 0 || DateTime.UtcNow - _lastDriftLog > TimeSpan.FromMinutes(10)))
            {
                Log.Info($"{Kind} tap: device clock running ahead; trimmed a " +
                         $"{_trimmer.LastBacklogMs:F0} ms backlog (correction {_trimmer.Corrections}, " +
                         $"{_trimmer.DroppedFrames} frames dropped so far)");
                _correctionsLogged = _trimmer.Corrections;
                _lastDriftLog = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Audio backlog check failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Fills <paramref name="stereo"/> (interleaved L,R) with exactly as many frames as it holds,
    /// substituting silence when the tap is not live, so callers always observe a constant
    /// 48 kHz sample rate regardless of device state.
    /// </summary>
    public void ReadStereo(Span<float> stereo)
    {
        lock (_gate)
        {
            if (_chain is null || !IsLive)
            {
                stereo.Clear();
                PeakLevel = PeakLeft = PeakRight = 0f;
                return;
            }

            TrimBacklogLocked();

            int got;
            try { got = _chain.Read(stereo); }
            catch (Exception ex)
            {
                Log.Warn($"Audio read failed: {ex.Message}");
                stereo.Clear();
                PeakLevel = PeakLeft = PeakRight = 0f;
                return;
            }

            if (got < stereo.Length) stereo[got..].Clear();
        }

        float gain = Gain;
        float peakL = 0f, peakR = 0f;
        for (int i = 0; i < stereo.Length; i += 2)
        {
            float l = stereo[i] * gain;
            float r = stereo[i + 1] * gain;
            stereo[i] = l;
            stereo[i + 1] = r;

            float al = MathF.Abs(l);
            float ar = MathF.Abs(r);
            if (al > peakL) peakL = al;
            if (ar > peakR) peakR = ar;
        }
        PeakLeft = peakL;
        PeakRight = peakR;
        PeakLevel = MathF.Max(peakL, peakR);
    }

    private void StopLocked()
    {
        if (_recorder is not null)
        {
            try
            {
                _recorder.DataAvailable -= OnDataAvailable;
                _recorder.RecordingStopped -= OnRecordingStopped;
                _recorder.StopRecording();
                _recorder.Dispose();
            }
            catch { /* endpoint already torn down */ }
            _recorder = null;
        }
        _buffer = null;
        _chain = null;
        IsLive = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _watchdog?.Dispose();
            _watchdog = null;
            StopLocked();
        }
    }
}
