using System;
using NAudio.Wave;

namespace ClipDeck.Core;

/// <summary>
/// How a multi-channel capture device should be reduced to the stereo pair ClipDeck records.
/// </summary>
public enum MicChannel
{
    /// <summary>Keep both channels as they arrive. Correct for a genuine stereo source.</summary>
    Stereo,

    /// <summary>Take input 1 and centre it. Correct for a mono mic on an audio interface.</summary>
    Left,

    /// <summary>Take input 2 and centre it.</summary>
    Right,

    /// <summary>Average both inputs into a centred mono signal.</summary>
    Mono,
}

/// <summary>
/// Forces any channel count to stereo.
///
/// The <see cref="MicChannel"/> mode matters more than it looks: an audio interface exposes
/// its inputs as one stereo pair, so a mono microphone plugged into input 1 arrives with
/// audio on the left and digital silence on the right. Passing that straight through records
/// a voice that is hard-panned and half as loud as it should be, which sounds like the mic
/// is barely working. Picking the input and centring it is what makes it behave the way
/// every other application treats the same device.
/// </summary>
public sealed class ChannelAdaptSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _sourceChannels;
    private readonly MicChannel _mode;
    private float[] _scratch = Array.Empty<float>();

    public ChannelAdaptSampleProvider(ISampleProvider source, MicChannel mode = MicChannel.Stereo)
    {
        _source = source;
        _sourceChannels = source.WaveFormat.Channels;
        _mode = mode;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        // Straight passthrough only when the source is already the stereo we want.
        if (_sourceChannels == 2 && _mode == MicChannel.Stereo) return _source.Read(buffer);

        int framesWanted = buffer.Length / 2;
        if (framesWanted == 0) return 0;

        int needed = framesWanted * _sourceChannels;
        if (_scratch.Length < needed) _scratch = new float[needed];

        int got = _source.Read(_scratch.AsSpan(0, needed));
        int framesGot = got / _sourceChannels;

        if (_sourceChannels == 1)
        {
            for (int f = 0; f < framesGot; f++)
            {
                float s = _scratch[f];
                buffer[f * 2] = s;
                buffer[f * 2 + 1] = s;
            }
        }
        else
        {
            for (int f = 0; f < framesGot; f++)
            {
                int i = f * _sourceChannels;
                float l = _scratch[i];
                float r = _scratch[i + 1];

                float value = _mode switch
                {
                    MicChannel.Left => l,
                    MicChannel.Right => r,
                    MicChannel.Mono => (l + r) * 0.5f,
                    _ => 0f,
                };

                if (_mode == MicChannel.Stereo)
                {
                    buffer[f * 2] = l;
                    buffer[f * 2 + 1] = r;
                }
                else
                {
                    buffer[f * 2] = value;
                    buffer[f * 2 + 1] = value;
                }
            }
        }

        return framesGot * 2;
    }
}
