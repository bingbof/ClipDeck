using System;

namespace ClipDeck.Core;

/// <summary>
/// Keeps audio from landing late after something holds up the tap reads.
///
/// The PCM feeder takes samples from each tap at the system clock's pace. Anything that
/// leaves audio sitting in a tap's buffer — the reader being held up, or a device whose
/// clock runs fast — stays there for good, because the reader never takes more than real
/// time's worth: every millisecond of that standing backlog is a millisecond the audio lands
/// after the picture. The overnight soak measured +27, +55 and +32 ms at three points
/// against +14 ms freshly armed. The cause there was the reader blocking behind a stalled
/// ffmpeg pipe, fixed at the source in <see cref="QuadPcmFeeder"/>; this is the safety net
/// for any other cause. (A slow device is harmless: its buffer runs dry and is padded with
/// silence, so nothing accumulates.)
///
/// The backlog is judged by the buffer's lowest level over a window: the level swings with
/// every device packet, but its minimum is the part that never drains. When that standing
/// backlog passes <see cref="AllowedMs"/> it is discarded a couple of frames per read —
/// single samples, far below what can be heard — back down to <see cref="TargetMs"/>.
/// </summary>
public sealed class BacklogTrimmer
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    /// <summary>Standing backlog tolerated before trimming: about one video frame.</summary>
    public const double AllowedMs = 20;

    /// <summary>Level a trim brings the buffer back down to.</summary>
    public const double TargetMs = 5;

    /// <summary>Most frames discarded per read, so a trim is spread out rather than a jump.</summary>
    public const int MaxDropPerRead = 2;

    private double _windowMin = double.MaxValue;
    private TimeSpan _windowStart;
    private bool _started;
    private double _owedMs;

    /// <summary>Frames discarded since the last reset.</summary>
    public long DroppedFrames { get; private set; }

    /// <summary>Number of times a standing backlog was found and trimmed.</summary>
    public int Corrections { get; private set; }

    /// <summary>The standing backlog found by the most recent completed window, in ms.</summary>
    public double LastBacklogMs { get; private set; }

    /// <summary>
    /// Call once per read with the buffer's current level. Returns how many frames to discard
    /// from the front of the buffer before reading.
    /// </summary>
    public int Observe(double bufferedMs, TimeSpan now, int sampleRate)
    {
        if (!_started)
        {
            _started = true;
            _windowStart = now;
        }

        if (bufferedMs < _windowMin) _windowMin = bufferedMs;

        if (now - _windowStart >= Window)
        {
            LastBacklogMs = _windowMin;
            if (_owedMs <= 0 && _windowMin > AllowedMs)
            {
                _owedMs = _windowMin - TargetMs;
                Corrections++;
            }
            _windowMin = double.MaxValue;
            _windowStart = now;
        }

        if (_owedMs <= 0) return 0;

        double frameMs = 1000.0 / sampleRate;
        double spare = bufferedMs - TargetMs;       // never drain below the target
        int n = (int)Math.Min(MaxDropPerRead, Math.Floor(Math.Min(_owedMs, spare) / frameMs));
        if (n > 0)
        {
            _owedMs -= n * frameMs;
            DroppedFrames += n;
        }
        // Less than a frame left over is as good as done; otherwise it would never finish.
        if (_owedMs < frameMs) FinishTrim(now);
        return Math.Max(n, 0);
    }

    private void FinishTrim(TimeSpan now)
    {
        _owedMs = 0;
        // Judge the next window afresh: one that began mid-trim would still see the old level.
        _windowMin = double.MaxValue;
        _windowStart = now;
    }

    public void Reset()
    {
        _windowMin = double.MaxValue;
        _started = false;
        _owedMs = 0;
        DroppedFrames = 0;
        Corrections = 0;
        LastBacklogMs = 0;
    }
}
