using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace ClipDeck.Core;

/// <summary>
/// Interleaves the microphone and system-audio taps into a single 4-channel
/// 48 kHz signed-16 PCM stream and writes it to the ffmpeg stdin pipe:
/// channels 0/1 carry the mic, channels 2/3 carry system audio.
///
/// Two reasons for one 4-channel stream rather than two separate pipes:
/// the sources are written in lockstep from a single thread, so they are
/// sample-locked to each other by construction; and there is only one pipe to
/// go wrong. ffmpeg splits them back into two stereo tracks with pan filters.
///
/// The reader is paced by a wall clock, not by device callbacks. Every pass it
/// takes exactly as many frames as have elapsed in real time, drawing silence
/// from idle taps. That is what prevents audio from drifting out of sync with
/// video across a long session.
///
/// Reading and writing are separate threads with a queue between them. ffmpeg stops
/// taking audio whenever it is waiting for video — on a still screen Graphics Capture can
/// go many seconds without a frame — and a pipe write then blocks. With one thread, that
/// stopped the taps being read: their 2-second buffers overflowed and everything said
/// during the stall was lost. Now the reader keeps draining the taps on time and the queue
/// holds the audio (up to <see cref="MaxQueuedSeconds"/>) until ffmpeg takes it again.
/// </summary>
public sealed class QuadPcmFeeder : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 4;
    public const int BytesPerSample = 2;
    public const int BytesPerFrame = Channels * BytesPerSample;

    /// <summary>Audio held for a stalled ffmpeg before the reader waits too: about 23 MB.</summary>
    public const int MaxQueuedSeconds = 60;
    private const long MaxQueuedBytes = (long)MaxQueuedSeconds * SampleRate * BytesPerFrame;

    private const int MaxFramesPerPass = 4800;   // 100 ms ceiling per iteration
    private const int PassSleepMs = 5;

    // Swappable so a device change can be applied without stopping the writer. Stopping it
    // would leave a hole in the stream, and because raw PCM carries no timestamps ffmpeg
    // would simply close the gap, shifting every later sample out of sync with the video.
    private readonly object _sourceGate = new();
    private AudioTap _mic;
    private AudioTap _system;

    private readonly Stream _output;
    private readonly Thread _reader;
    private readonly Thread _writer;
    private readonly CancellationTokenSource _cts = new();
    private readonly BlockingCollection<(byte[] Buffer, int Length)> _queue = new();
    private long _queuedBytes;
    private int _broken;

    private readonly float[] _micBuf = new float[MaxFramesPerPass * 2];
    private readonly float[] _sysBuf = new float[MaxFramesPerPass * 2];

    private long _framesRead;
    private DateTime _lastStallLog = DateTime.MinValue;
    private bool _disposed;

    /// <summary>Raised once if the pipe breaks, which in practice means ffmpeg exited.</summary>
    public event Action<Exception>? PipeBroken;

    /// <summary>Seconds of audio read from the taps but not yet taken by ffmpeg.</summary>
    public double QueuedSeconds => Volatile.Read(ref _queuedBytes) / (double)(SampleRate * BytesPerFrame);

    /// <remarks>
    /// The feeder applies no A/V offset. ffmpeg re-zeroes each encoded stream's start, so
    /// delaying or padding the PCM here only moves the start-up race between the first
    /// sample and the first frame — 100 ms more hold-off measured 9 ms less lag. The
    /// offset is applied when a clip is saved instead; see <see cref="ClipSaver"/>.
    /// </remarks>
    public QuadPcmFeeder(AudioTap mic, AudioTap system, Stream output)
    {
        _mic = mic;
        _system = system;
        _output = output;
        _reader = new Thread(Pump)
        {
            IsBackground = true,
            Name = "ClipDeck PCM reader",
            // Audio starvation shows up as silence in a saved clip, so this thread
            // outranks normal work but stays below the system.
            Priority = ThreadPriority.AboveNormal,
        };
        _writer = new Thread(Drain)
        {
            IsBackground = true,
            Name = "ClipDeck PCM writer",
            Priority = ThreadPriority.AboveNormal,
        };
    }

    public void Start()
    {
        _writer.Start();
        _reader.Start();
    }

    /// <summary>
    /// Replaces the audio sources mid-flight. The writer keeps its clock and keeps emitting
    /// samples, so switching microphone mid-session costs at most one 10 ms block of the old
    /// device rather than a gap and a permanent sync offset.
    /// </summary>
    public void SwapSources(AudioTap mic, AudioTap system)
    {
        lock (_sourceGate)
        {
            _mic = mic;
            _system = system;
        }
        Log.Info($"PCM feeder sources swapped: mic=\"{mic.DeviceName}\" system=\"{system.DeviceName}\"");
    }

    private void Pump()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Log.Info("PCM feeder started");
        try
        {
            while (!_cts.IsCancellationRequested && Volatile.Read(ref _broken) == 0)
            {
                var elapsed = clock.Elapsed;
                long targetFrames = (long)(elapsed.TotalSeconds * SampleRate);
                long behind = targetFrames - _framesRead;
                if (behind <= 0)
                {
                    Thread.Sleep(PassSleepMs);
                    continue;
                }

                // ffmpeg has stopped taking audio for a whole minute: wait with it rather
                // than hold more. Past this point audio is lost as it was before the queue.
                if (Volatile.Read(ref _queuedBytes) >= MaxQueuedBytes)
                {
                    Thread.Sleep(PassSleepMs);
                    continue;
                }

                int frames = (int)Math.Min(behind, MaxFramesPerPass);
                int floatCount = frames * 2;

                AudioTap mic, system;
                lock (_sourceGate) { mic = _mic; system = _system; }

                mic.ReadStereo(_micBuf.AsSpan(0, floatCount));
                system.ReadStereo(_sysBuf.AsSpan(0, floatCount));

                int bytes = frames * BytesPerFrame;
                byte[] chunk = ArrayPool<byte>.Shared.Rent(bytes);
                Interleave(chunk, frames);
                Interlocked.Add(ref _queuedBytes, bytes);
                _queue.Add((chunk, bytes));
                _framesRead += frames;

                if (QueuedSeconds > 2 && DateTime.UtcNow - _lastStallLog > TimeSpan.FromMinutes(5))
                {
                    _lastStallLog = DateTime.UtcNow;
                    Log.Info($"ffmpeg is not taking audio (waiting for video?); holding {QueuedSeconds:F1}s until it does.");
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            Log.Error("PCM feeder failed", ex);
            Break(ex);
        }
        finally
        {
            try { _queue.CompleteAdding(); } catch { }
            Log.Info($"PCM feeder stopped after {_framesRead / (double)SampleRate:F1}s of audio");
        }
    }

    private void Drain()
    {
        try
        {
            foreach (var (buffer, length) in _queue.GetConsumingEnumerable(_cts.Token))
            {
                try
                {
                    _output.Write(buffer, 0, length);
                }
                finally
                {
                    Interlocked.Add(ref _queuedBytes, -length);
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                // Only flush when caught up; mid-burst flushes just add syscalls.
                if (_queue.Count == 0) _output.Flush();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            if (!_cts.IsCancellationRequested)
            {
                Log.Warn($"PCM pipe closed: {ex.Message}");
                Break(ex);
            }
        }
        catch (Exception ex)
        {
            Log.Error("PCM writer failed", ex);
            Break(ex);
        }
    }

    private void Break(Exception ex)
    {
        if (Interlocked.Exchange(ref _broken, 1) == 1) return;
        PipeBroken?.Invoke(ex);
    }

    /// <summary>mic L, mic R, sys L, sys R per frame, converted float to clipped s16 little-endian.</summary>
    private void Interleave(byte[] target, int frames)
    {
        var outSpan = target.AsSpan();
        int o = 0;
        for (int f = 0; f < frames; f++)
        {
            int s = f * 2;
            WriteSample(outSpan, ref o, _micBuf[s]);
            WriteSample(outSpan, ref o, _micBuf[s + 1]);
            WriteSample(outSpan, ref o, _sysBuf[s]);
            WriteSample(outSpan, ref o, _sysBuf[s + 1]);
        }
    }

    private static void WriteSample(Span<byte> dest, ref int offset, float sample)
    {
        // Hard-clip instead of wrapping: a loud moment should distort, not invert.
        int v = (int)MathF.Round(Math.Clamp(sample, -1f, 1f) * 32767f);
        dest[offset++] = (byte)(v & 0xFF);
        dest[offset++] = (byte)((v >> 8) & 0xFF);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { if (_reader.IsAlive) _reader.Join(1500); } catch { /* shutting down */ }
        try { if (_writer.IsAlive) _writer.Join(1500); } catch { /* shutting down */ }
        _cts.Dispose();
        // The writer may be stuck in a pipe write; the pipe is closed by the engine, which
        // unblocks it. Whatever is still queued is discarded with the process.
    }
}
