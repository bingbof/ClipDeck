using System;
using System.IO;
using System.Linq;
using System.Threading;
using ClipDeck.Core;
using NAudio.Wave;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>A sample provider that emits a fixed, repeating frame pattern.</summary>
internal sealed class PatternProvider : ISampleProvider
{
    private readonly float[] _frame;

    public PatternProvider(int sampleRate, params float[] frame)
    {
        _frame = frame;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, frame.Length);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        for (int i = 0; i < buffer.Length; i++) buffer[i] = _frame[i % _frame.Length];
        return buffer.Length;
    }
}

public sealed class ChannelAdaptTests
{
    [Fact]
    public void Stereo_mode_passes_both_channels_through_untouched()
    {
        var src = new PatternProvider(48000, 0.5f, -0.25f);
        var adapt = new ChannelAdaptSampleProvider(src, MicChannel.Stereo);

        var buf = new float[8];
        adapt.Read(buf);

        Assert.Equal(0.5f, buf[0]);
        Assert.Equal(-0.25f, buf[1]);
    }

    [Fact]
    public void Left_mode_centres_input_one()
    {
        // This is the audio-interface case: mic on input 1, input 2 silent.
        var src = new PatternProvider(48000, 0.8f, 0.0f);
        var adapt = new ChannelAdaptSampleProvider(src, MicChannel.Left);

        var buf = new float[8];
        adapt.Read(buf);

        for (int i = 0; i < buf.Length; i++)
            Assert.Equal(0.8f, buf[i]);
    }

    [Fact]
    public void Right_mode_centres_input_two()
    {
        var src = new PatternProvider(48000, 0.0f, 0.6f);
        var adapt = new ChannelAdaptSampleProvider(src, MicChannel.Right);

        var buf = new float[8];
        adapt.Read(buf);

        for (int i = 0; i < buf.Length; i++)
            Assert.Equal(0.6f, buf[i]);
    }

    [Fact]
    public void Mono_mode_averages_the_two_inputs()
    {
        var src = new PatternProvider(48000, 1.0f, 0.0f);
        var adapt = new ChannelAdaptSampleProvider(src, MicChannel.Mono);

        var buf = new float[4];
        adapt.Read(buf);

        for (int i = 0; i < buf.Length; i++)
            Assert.Equal(0.5f, buf[i], 5);
    }

    [Fact]
    public void A_mono_source_is_duplicated_to_both_channels()
    {
        var src = new PatternProvider(48000, 0.3f);
        var adapt = new ChannelAdaptSampleProvider(src);

        var buf = new float[6];
        int got = adapt.Read(buf);

        Assert.Equal(6, got);
        Assert.All(buf, v => Assert.Equal(0.3f, v));
    }

    [Fact]
    public void A_source_wider_than_stereo_is_truncated_to_its_first_two_channels()
    {
        var src = new PatternProvider(48000, 0.1f, 0.2f, 0.3f, 0.4f);
        var adapt = new ChannelAdaptSampleProvider(src, MicChannel.Stereo);

        var buf = new float[4];
        adapt.Read(buf);

        Assert.Equal(0.1f, buf[0]);
        Assert.Equal(0.2f, buf[1]);
        Assert.Equal(0.1f, buf[2]);
        Assert.Equal(0.2f, buf[3]);
    }

    [Fact]
    public void Output_is_always_stereo_at_the_source_rate()
    {
        var adapt = new ChannelAdaptSampleProvider(new PatternProvider(44100, 0.1f));
        Assert.Equal(2, adapt.WaveFormat.Channels);
        Assert.Equal(44100, adapt.WaveFormat.SampleRate);
    }
}

public sealed class QuadPcmFeederTests
{
    /// <summary>A stream that only counts what it is given, so the writer can run full tilt.</summary>
    private sealed class CountingStream : Stream
    {
        public long Written;   // read via Interlocked in tests
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) { }
        public override void Write(byte[] buffer, int offset, int count)
            => Interlocked.Add(ref Written, count);
    }

    [Fact]
    public void The_stream_layout_is_four_channels_of_sixteen_bit_audio()
    {
        Assert.Equal(48000, QuadPcmFeeder.SampleRate);
        Assert.Equal(4, QuadPcmFeeder.Channels);
        Assert.Equal(8, QuadPcmFeeder.BytesPerFrame);
    }

    [Fact]
    public void The_writer_paces_itself_by_the_wall_clock()
    {
        // The guarantee that keeps audio locked to video: bytes written must track elapsed
        // real time, regardless of what the devices are doing. Both taps here are dead, so
        // every sample is substituted silence - and the rate must still be exact.
        // Deliberately not started: no device is opened, every sample is substituted
        // silence, and the only thing under test is the pacing.
        using var mic = new AudioTap(TapSource.Microphone);
        using var system = new AudioTap(TapSource.SystemLoopback);
        var sink = new CountingStream();

        using (var feeder = new QuadPcmFeeder(mic, system, sink))
        {
            feeder.Start();
            Thread.Sleep(1500);
        }

        double seconds = sink.Written / (double)(QuadPcmFeeder.SampleRate * QuadPcmFeeder.BytesPerFrame);

        // Allow generous slack for scheduling; the point is that it is neither starved
        // (which would desync) nor racing ahead (which would overrun ffmpeg).
        Assert.InRange(seconds, 1.2, 1.8);
    }

    [Fact]
    public void Disposing_the_feeder_stops_it_writing()
    {
        using var mic = new AudioTap(TapSource.Microphone);
        using var system = new AudioTap(TapSource.SystemLoopback);
        var sink = new CountingStream();

        var feeder = new QuadPcmFeeder(mic, system, sink);
        feeder.Start();
        Thread.Sleep(300);
        feeder.Dispose();

        long afterDispose = sink.Written;
        Thread.Sleep(300);

        Assert.Equal(afterDispose, sink.Written);
    }
}

public sealed class AudioTapTests
{
    private const string MissingDevice = "{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}";

    [Fact]
    public void A_missing_device_falls_back_rather_than_going_silent()
    {
        // Losing audio entirely because an interface was switched off would be worse than
        // recording from whatever Windows considers default.
        using var tap = new AudioTap(TapSource.Microphone, MissingDevice);
        tap.Start();

        if (!tap.IsLive)
        {
            // Legitimate on a machine with no capture endpoint at all.
            Assert.Contains("no device", tap.DeviceName, StringComparison.OrdinalIgnoreCase);
            return;
        }

        Assert.True(tap.IsSubstituteDevice);
    }

    [Fact]
    public void A_substituted_device_says_so_in_its_name()
    {
        using var tap = new AudioTap(TapSource.Microphone, MissingDevice);
        tap.Start();

        if (!tap.IsLive) return;   // no capture hardware on this machine

        // The UI shows this string; silently showing the fallback's own name would make a
        // dead interface indistinguishable from a working one.
        Assert.Contains("unavailable", tap.DeviceName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_tap_that_was_never_started_reads_as_silence_not_a_short_read()
    {
        // No Start(), so nothing is opened: this is purely the "no signal" contract.
        using var tap = new AudioTap(TapSource.Microphone, MissingDevice);

        var buf = new float[960];
        Array.Fill(buf, 1.0f);
        tap.ReadStereo(buf);

        Assert.All(buf, v => Assert.Equal(0f, v));
        Assert.Equal(0f, tap.PeakLevel);
    }

    [Fact]
    public void Disposing_a_tap_leaves_it_readable_and_silent()
    {
        var tap = new AudioTap(TapSource.Microphone, MissingDevice);
        tap.Start();
        tap.Dispose();

        var buf = new float[480];
        tap.ReadStereo(buf);        // must not throw after disposal
        Assert.All(buf, v => Assert.Equal(0f, v));
    }
}
