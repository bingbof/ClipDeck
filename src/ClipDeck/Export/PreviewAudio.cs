using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ClipDeck.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ClipDeck.Export;

/// <summary>Which captured tracks the preview should sound, and how loud.</summary>
public readonly record struct MixState(bool Mic, bool System, float MicGain, float SystemGain)
{
    public static readonly MixState Silent = new(false, false, 0f, 0f);

    /// <summary>
    /// What the preview should sound for a given export setting. This mirrors the mapping
    /// in <see cref="Exporter.BuildMp4Args"/>, including how each mode degrades on a clip
    /// that only has one track — if the two ever disagree, the preview is lying about what
    /// the export will contain.
    /// </summary>
    public static MixState For(AudioExportMode mode, bool twoTracks,
                               float micGain, float systemGain, bool silentFormat = false)
    {
        if (silentFormat || mode == AudioExportMode.None) return Silent;

        return mode switch
        {
            AudioExportMode.MicOnly => new MixState(true, false, micGain, 0f),

            // With one track there is no system audio to isolate, so the mode falls back
            // to the only track there is — and its own fader is the one that applies.
            AudioExportMode.SystemOnly => twoTracks
                ? new MixState(false, true, 0f, systemGain)
                : new MixState(true, false, systemGain, 0f),

            _ => new MixState(true, twoTracks, micGain, systemGain),
        };
    }
}

/// <summary>
/// How loud a track is, in dBFS: its peak, and its level while it is actually sounding.
///
/// <paramref name="ActiveDb"/> deliberately ignores silence. Averaging a whole clip
/// compares a microphone that is quiet between sentences against game audio that never
/// stops, and reports a voice as far quieter than it really is — on a clip with speech in
/// 10% of it, by about 10 dB. Every judgement about balance uses the active level.
/// </summary>
public readonly record struct TrackLevel(double PeakDb, double ActiveDb)
{
    public static readonly TrackLevel Silent = new(double.NegativeInfinity, double.NegativeInfinity);

    public bool HasSignal => PeakDb > -80;

    /// <summary>Short enough to sit on the same line as the fader's name.</summary>
    public string Describe() => HasSignal
        ? $"{ActiveDb:F0} db · peak {PeakDb:F0}"
        : "silent";
}

/// <summary>
/// The outcome of matching the microphone to the other track: where to put the fader, and
/// why it could not go further if it could not.
/// </summary>
/// <param name="Percent">Fader position to apply.</param>
/// <param name="ShortfallDb">How far under the other track the mic still sits, 0 if matched.</param>
/// <param name="LimitedByClipping">True when the stop was the mic's own headroom.</param>
public readonly record struct MatchResult(double Percent, double ShortfallDb, bool LimitedByClipping);

/// <summary>
/// Works out where the microphone fader has to go for the two tracks to sit level.
///
/// Two things stop it short, and the caller needs to tell them apart. The fader's own
/// ceiling, past which a quiet mic's noise floor rises with the voice; and the track's
/// remaining headroom — boosting a mic that already peaks near full scale just feeds the
/// limiter, which sounds worse than the imbalance did.
/// </summary>
public static class LevelMatcher
{
    public static MatchResult Match(TrackLevel mic, TrackLevel system,
                                    double systemFaderPercent, double faderMax)
    {
        if (!mic.HasSignal || !system.HasSignal)
            return new MatchResult(100, 0, false);

        double gapDb = system.ActiveDb - mic.ActiveDb;
        double wanted = Math.Pow(10, gapDb / 20.0) * systemFaderPercent;

        // Gain that would put the track's loudest moment exactly at full scale.
        double headroom = mic.PeakDb < 0 ? Math.Pow(10, -mic.PeakDb / 20.0) * 100 : 100;

        // Never force a cut in the name of "matching": leaving a track alone is the
        // safer default, and the user can still pull the fader down by hand.
        double ceiling = Math.Max(100, Math.Min(faderMax, headroom));
        double applied = Math.Min(wanted, ceiling);

        return wanted > ceiling
            ? new MatchResult(Math.Round(ceiling), 20 * Math.Log10(wanted / ceiling),
                              LimitedByClipping: headroom < faderMax)
            : new MatchResult(Math.Round(applied), 0, false);
    }
}

/// <summary>
/// Plays the clip's audio tracks the way the export will mix them.
///
/// WPF's MediaElement is the reason this exists. Given a clip with two audio tracks it
/// plays exactly one — measured to be the *last* one, i.e. system audio — with no API to
/// choose a track or set a per-track gain. So the editor's preview could never sound the
/// microphone, and the mix faders were adjusting something the user could not hear.
///
/// Instead the tracks are decoded to wav once, and mixed here under the editor's control:
/// gains and mute states take effect on the next buffer, so a fader move is audible
/// immediately. MediaElement keeps the video and is muted.
/// </summary>
public sealed class PreviewAudio : IDisposable
{
    /// <summary>
    /// Decoding every track up front is what buys instant fader response. Beyond this
    /// length the temp files get unreasonable, so a long clip keeps MediaElement's audio.
    /// </summary>
    public static readonly TimeSpan MaxClipLength = TimeSpan.FromMinutes(20);

    private const int SampleRate = 48000;
    private const int Channels = 2;

    private readonly object _gate = new();
    private readonly string _tempDir;

    private AudioFileReader? _mic;
    private AudioFileReader? _system;

    // WasapiOut is marked obsolete in favour of WasapiPlayer. It stays deliberately: the
    // preview's A/V lead was measured against WasapiOut's buffering and GetPosition clock,
    // and a different player would invalidate that calibration.
#pragma warning disable CS0618
    private WasapiOut? _output;
#pragma warning restore CS0618

    /// <summary>The clip time the current playback was started from.</summary>
    private TimeSpan _playOrigin;
    private MixProvider? _mixer;
    private bool _disposed;

    private PreviewAudio(string tempDir) => _tempDir = tempDir;

    /// <summary>Full-length level of each track, for display next to its fader.</summary>
    public TrackLevel MicLevel { get; private set; } = TrackLevel.Silent;
    public TrackLevel SystemLevel { get; private set; } = TrackLevel.Silent;

    /// <summary>Peak of each <see cref="EnvelopeStep"/> of the track, 0..1, for the timeline.</summary>
    public float[] MicEnvelope { get; private set; } = Array.Empty<float>();
    public float[] SystemEnvelope { get; private set; } = Array.Empty<float>();

    /// <summary>25 ms: fine enough to show a laugh or a word, coarse enough to stay small.</summary>
    public static readonly TimeSpan EnvelopeStep = TimeSpan.FromMilliseconds(25);

    public bool HasMic => _mic is not null;
    public bool HasSystem => _system is not null;

    /// <summary>Loudest sample seen since the last read, per track, for the meters.</summary>
    public float MicPeak => _mixer?.TakeMicPeak() ?? 0f;
    public float SystemPeak => _mixer?.TakeSystemPeak() ?? 0f;

    /// <summary>Where the readers are. Leads what is audible by the output buffer.</summary>
    public TimeSpan Position
    {
        get
        {
            lock (_gate) return _mic?.CurrentTime ?? _system?.CurrentTime ?? TimeSpan.Zero;
        }
    }

    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;

    /// <summary>
    /// The clip time coming out of the device right now: where playback started plus how
    /// much the device has actually played. This, not <see cref="Position"/>, is what has
    /// to line up with the picture — the read position runs ahead of the sound by however
    /// much audio is buffered, which measured ~130 ms against the video.
    /// </summary>
    public TimeSpan HeardPosition
    {
        get
        {
            if (_output is null || !IsPlaying) return Position;
            try
            {
                double played = _output.GetPosition() / (double)_output.OutputWaveFormat.AverageBytesPerSecond;
                return _playOrigin + TimeSpan.FromSeconds(played);
            }
            catch
            {
                return Position;
            }
        }
    }

    /// <summary>
    /// Decodes the clip's audio tracks and prepares playback. Returns null when the clip
    /// has no audio, is too long to decode up front, or ffmpeg is unavailable — all cases
    /// where the caller should fall back to MediaElement's own audio.
    /// </summary>
    public static async Task<PreviewAudio?> CreateAsync(
        string clipPath, int trackCount, TimeSpan duration, CancellationToken ct = default)
    {
        if (trackCount <= 0) return null;
        if (duration > MaxClipLength)
        {
            Log.Info($"Preview mixer skipped: clip is {duration.TotalMinutes:F0} min, " +
                     $"over the {MaxClipLength.TotalMinutes:F0} min decode limit.");
            return null;
        }
        if (FFmpegLocator.FfmpegPath is null) return null;

        string dir = Path.Combine(RootTempDir, Guid.NewGuid().ToString("N")[..8]);

        var instance = new PreviewAudio(dir);
        try
        {
            Directory.CreateDirectory(dir);
            if (!await instance.ExtractAsync(clipPath, trackCount, ct).ConfigureAwait(false))
            {
                instance.Dispose();
                return null;
            }
            instance.Open();
            return instance;
        }
        catch (Exception ex)
        {
            Log.Warn($"Preview mixer unavailable: {ex.Message}");
            instance.Dispose();
            return null;
        }
    }

    private static string RootTempDir =>
        Path.Combine(Path.GetTempPath(), "ClipDeck", "preview");

    /// <summary>
    /// Clears decoded audio left behind by a previous run. Dispose handles the normal
    /// case, but a crash or a force-quit cannot, and these files are tens of megabytes
    /// each — enough to matter if they accumulate silently.
    /// </summary>
    public static void ClearStaleTempFiles()
    {
        try
        {
            if (!Directory.Exists(RootTempDir)) return;

            int cleared = 0;
            long bytes = 0;
            foreach (var dir in Directory.EnumerateDirectories(RootTempDir))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir))
                        bytes += new FileInfo(f).Length;

                    Directory.Delete(dir, recursive: true);
                    cleared++;
                }
                catch
                {
                    // Still in use by another ClipDeck instance; leave it alone.
                }
            }

            if (cleared > 0)
            {
                Log.Info($"Cleared {cleared} stale preview audio folder(s), " +
                         $"{bytes / (1024.0 * 1024.0):F0} MB");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not clear stale preview audio: {ex.Message}");
        }
    }

    // ------------------------------------------------------------ decoding

    private string MicPath => Path.Combine(_tempDir, "mic.wav");
    private string SystemPath => Path.Combine(_tempDir, "system.wav");

    private async Task<bool> ExtractAsync(string clipPath, int trackCount, CancellationToken ct)
    {
        // One pass, one output per track. 16-bit is plenty for auditioning and keeps the
        // temp files to roughly 11 MB per minute per track.
        var args = new System.Text.StringBuilder();
        args.Append("-hide_banner -loglevel error -y -i ")
            .Append(FFmpegRunner.Q(clipPath)).Append(' ');

        args.Append($"-map 0:a:0 -ac {Channels} -ar {SampleRate} -c:a pcm_s16le ")
            .Append(FFmpegRunner.Q(MicPath)).Append(' ');

        if (trackCount >= 2)
        {
            args.Append($"-map 0:a:1 -ac {Channels} -ar {SampleRate} -c:a pcm_s16le ")
                .Append(FFmpegRunner.Q(SystemPath));
        }

        var sw = Stopwatch.StartNew();
        var result = await FFmpegRunner.RunAsync(args.ToString(), null, ct).ConfigureAwait(false);

        if (!result.Ok || !File.Exists(MicPath))
        {
            Log.Warn($"Could not decode preview audio: {result.Tail()}");
            return false;
        }

        Log.Info($"Preview audio decoded in {sw.ElapsedMilliseconds}ms " +
                 $"({(trackCount >= 2 ? 2 : 1)} track(s))");
        return true;
    }

    private void Open()
    {
        _mic = new AudioFileReader(MicPath);
        if (File.Exists(SystemPath)) _system = new AudioFileReader(SystemPath);

        (MicLevel, MicEnvelope) = Measure(_mic);
        if (_system is not null) (SystemLevel, SystemEnvelope) = Measure(_system);

        _mixer = new MixProvider(_mic, _system, _gate);
#pragma warning disable CS0618 // see the field comment
        _output = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 80);
#pragma warning restore CS0618
        _output.Init(_mixer.ToWaveProvider());
    }

    /// <summary>
    /// Scans a decoded track for its peak and RMS. The imbalance between a quiet mic and
    /// loud game audio is the usual reason a voice is inaudible in the mix, so it is worth
    /// showing outright rather than leaving the user to guess from a fader position.
    /// </summary>
    private static (TrackLevel Level, float[] Envelope) Measure(AudioFileReader reader)
    {
        // 100 ms blocks: long enough to be a stable level, short enough that the gaps
        // between words fall into their own blocks rather than dragging speech down.
        int blockSamples = SampleRate / 10 * Channels;
        var buffer = new float[blockSamples];

        // The waveform rides along in the same pass: a peak per 25 ms step.
        int stepSamples = (int)(SampleRate * EnvelopeStep.TotalSeconds) * Channels;
        var envelope = new List<float>();
        float stepPeak = 0;
        int inStep = 0;

        var blockPower = new List<double>();
        float peak = 0;

        try
        {
            int read;
            while ((read = reader.Read(buffer.AsSpan())) > 0)
            {
                double sumSquares = 0;
                for (int i = 0; i < read; i++)
                {
                    float s = Math.Abs(buffer[i]);
                    if (s > peak) peak = s;
                    if (s > stepPeak) stepPeak = s;
                    if (++inStep == stepSamples)
                    {
                        envelope.Add(Math.Min(1f, stepPeak));
                        stepPeak = 0;
                        inStep = 0;
                    }
                    sumSquares += (double)buffer[i] * buffer[i];
                }
                blockPower.Add(sumSquares / read);
            }
            if (inStep > 0) envelope.Add(Math.Min(1f, stepPeak));
        }
        finally
        {
            reader.Position = 0;
        }

        if (blockPower.Count == 0) return (TrackLevel.Silent, Array.Empty<float>());
        return (new TrackLevel(ToDb(peak), ToDb(Math.Sqrt(GatedPower(blockPower)))), envelope.ToArray());
    }

    /// <summary>
    /// Mean power of the blocks where the track is actually sounding, gated the way
    /// EBU R128 gates loudness: an absolute floor to drop silence and room tone, then a
    /// relative floor 10 dB below the running mean to drop the quiet tail.
    /// </summary>
    private static double GatedPower(List<double> blockPower)
    {
        // -60 dBFS: above a preamp's noise floor, below anything anyone would call audio.
        const double AbsoluteGate = 1e-6;

        double sum = 0;
        int n = 0;
        foreach (var power in blockPower)
        {
            if (power <= AbsoluteGate) continue;
            sum += power;
            n++;
        }

        // Nothing above the floor: the track is silence or hiss, so report it as it is.
        if (n == 0)
        {
            double all = 0;
            foreach (var power in blockPower) all += power;
            return all / blockPower.Count;
        }

        // A tenth of the preliminary mean power is -10 dB relative.
        double relativeGate = sum / n * 0.1;

        double gatedSum = 0;
        int gatedN = 0;
        foreach (var power in blockPower)
        {
            if (power <= AbsoluteGate || power < relativeGate) continue;
            gatedSum += power;
            gatedN++;
        }

        return gatedN > 0 ? gatedSum / gatedN : sum / n;
    }

    private static double ToDb(double amplitude) =>
        amplitude <= 1e-7 ? double.NegativeInfinity : 20 * Math.Log10(amplitude);

    // ------------------------------------------------------------ playback

    /// <summary>Applies the export's audio mode and faders to what is being heard.</summary>
    public void SetMix(MixState mix)
    {
        if (_mixer is not null) _mixer.Mix = mix;
    }

    /// <summary>Starts (or restarts) playback from a clip time.</summary>
    public void Play(TimeSpan from)
    {
        if (_disposed || _output is null) return;

        // Always a full stop first. Pausing keeps the device's buffer, so resuming after a
        // seek played a blip of the old position before the new one.
        if (_output.PlaybackState != PlaybackState.Stopped) _output.Stop();

        Seek(from);
        _playOrigin = from;
        _output.Play();
    }

    public void Pause()
    {
        if (_disposed || _output is null) return;
        if (_output.PlaybackState != PlaybackState.Stopped) _output.Stop();
        _mixer?.ResetPeaks();
    }

    public void Seek(TimeSpan to)
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_mic is not null) _mic.CurrentTime = Clamp(to, _mic);
            if (_system is not null) _system.CurrentTime = Clamp(to, _system);
        }
    }

    private static TimeSpan Clamp(TimeSpan t, AudioFileReader reader) =>
        t < TimeSpan.Zero ? TimeSpan.Zero
        : t > reader.TotalTime ? reader.TotalTime
        : t;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _mic?.Dispose();
        _system?.Dispose();

        // The decoded wavs are large; leaving them behind would quietly fill the temp drive.
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not clear preview audio temp files: {ex.Message}");
        }
    }

    // -------------------------------------------------------------- mixing

    /// <summary>
    /// Sums the two tracks with the editor's gains, matching what the export's
    /// "volume → amix → alimiter" graph produces: an unnormalised sum, then a ceiling.
    /// </summary>
    private sealed class MixProvider : ISampleProvider
    {
        /// <summary>The same ceiling the export's alimiter uses.</summary>
        private const float Limit = 0.97f;

        private readonly AudioFileReader? _mic;
        private readonly AudioFileReader? _system;
        private readonly object _gate;

        private float[] _micBuf = Array.Empty<float>();
        private float[] _sysBuf = Array.Empty<float>();

        private float _micPeak;
        private float _sysPeak;

        public MixProvider(AudioFileReader? mic, AudioFileReader? system, object gate)
        {
            _mic = mic;
            _system = system;
            _gate = gate;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
        }

        public WaveFormat WaveFormat { get; }

        public MixState Mix { get; set; } = MixState.Silent;

        public int Read(Span<float> buffer)
        {
            var mix = Mix;
            int count = buffer.Length;

            if (_micBuf.Length < count) _micBuf = new float[count];
            if (_sysBuf.Length < count) _sysBuf = new float[count];

            int micRead = 0, sysRead = 0;

            // Both tracks are always advanced, muted or not, so the two readers and the
            // video stay on the same timeline when a track is unmuted mid-playback.
            lock (_gate)
            {
                if (_mic is not null) micRead = _mic.Read(_micBuf.AsSpan(0, count));
                if (_system is not null) sysRead = _system.Read(_sysBuf.AsSpan(0, count));
            }

            int n = Math.Max(micRead, sysRead);
            float localMicPeak = 0, localSysPeak = 0;

            for (int i = 0; i < n; i++)
            {
                float m = i < micRead ? _micBuf[i] : 0f;
                float s = i < sysRead ? _sysBuf[i] : 0f;

                float ma = Math.Abs(m);
                float sa = Math.Abs(s);
                if (ma > localMicPeak) localMicPeak = ma;
                if (sa > localSysPeak) localSysPeak = sa;

                float sum = 0f;
                if (mix.Mic) sum += m * mix.MicGain;
                if (mix.System) sum += s * mix.SystemGain;

                buffer[i] = Math.Clamp(sum, -Limit, Limit);
            }

            // Meters report what the track holds, not what the fader does to it, so a
            // fader at zero still shows signal arriving.
            if (localMicPeak > _micPeak) _micPeak = localMicPeak;
            if (localSysPeak > _sysPeak) _sysPeak = localSysPeak;

            // Never report completion: the editor decides when playback stops, and a
            // returned zero would end the WASAPI stream at the first gap.
            for (int i = n; i < count; i++) buffer[i] = 0f;
            return count;
        }

        public float TakeMicPeak()
        {
            float v = _micPeak;
            _micPeak = 0;
            return v;
        }

        public float TakeSystemPeak()
        {
            float v = _sysPeak;
            _sysPeak = 0;
            return v;
        }

        public void ResetPeaks()
        {
            _micPeak = 0;
            _sysPeak = 0;
        }
    }
}
