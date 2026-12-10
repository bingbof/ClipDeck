using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipDeck.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClipDeck.UI;

/// <summary>
/// bingbof.lol's hover sound (its ui-sound.js): a short tick when the pointer enters a
/// button, skipped for disabled ones. Settings → behaviour turns it off.
///
/// Every play is mixed into one open output, so quick hovers overlap instead of cutting
/// each other off — the site does the same with a pool of four players. The output opens
/// on the first hover and closes again after a few idle seconds, so ClipDeck holds no
/// audio stream while nobody is using its windows.
///
/// The site plays it at half its music's default volume; with no music here, it uses the
/// same level the site lands on: a quarter.
/// </summary>
public static class HoverSound
{
    private const float Volume = 0.25f;
    private static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(8);

    private static Func<bool> _enabled = () => false;
    private static float[]? _samples;
    private static WaveFormat? _format;
    private static MixingSampleProvider? _mixer;
#pragma warning disable CS0618 // WasapiOut, as used by the editor's preview
    private static WasapiOut? _output;
#pragma warning restore CS0618
    private static Timer? _idle;
    private static readonly object Gate = new();
    private static bool _broken;

    /// <summary>Hooks every Button in the app. Call once, on the UI thread.</summary>
    public static void Install(Func<bool> enabled)
    {
        _enabled = enabled;
        EventManager.RegisterClassHandler(typeof(Button), UIElement.MouseEnterEvent,
                                          new MouseEventHandler(OnMouseEnter));
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Button { IsEnabled: true } && _enabled()) Play();
    }

    public static void Play()
    {
        if (_broken) return;
        try
        {
            lock (Gate)
            {
                if (_samples is null) Load();
                if (_output is null)
                {
                    _mixer = new MixingSampleProvider(_format!) { ReadFully = true };
#pragma warning disable CS0618
                    _output = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 40);
#pragma warning restore CS0618
                    _output.Init(_mixer);
                    _output.Play();
                }
                _mixer!.AddMixerInput(new Clip(_samples!, _format!));
                (_idle ??= new Timer(_ => Close())).Change(IdleClose, Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception ex)
        {
            // No output device, or one that refuses the stream: stay quiet for the session
            // rather than retrying on every hover.
            _broken = true;
            Log.Warn($"Hover sound disabled: {ex.Message}");
            Close();
        }
    }

    private static void Load()
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/hover.wav", UriKind.Absolute))!;
        using var reader = new WaveFileReader(info.Stream);
        var provider = reader.ToSampleProvider();
        _format = provider.WaveFormat;
        var all = new float[reader.SampleCount * reader.WaveFormat.Channels];
        int n = provider.Read(all.AsSpan());
        for (int i = 0; i < n; i++) all[i] *= Volume;
        Array.Resize(ref all, n);
        _samples = all;
    }

    private static void Close()
    {
        lock (Gate)
        {
            try { _output?.Stop(); _output?.Dispose(); } catch { }
            _output = null;
            _mixer = null;
        }
    }

    /// <summary>One play of the preloaded samples.</summary>
    private sealed class Clip : ISampleProvider
    {
        private readonly float[] _data;
        private int _pos;

        public Clip(float[] data, WaveFormat format) { _data = data; WaveFormat = format; }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            int n = Math.Min(buffer.Length, _data.Length - _pos);
            if (n <= 0) return 0;
            _data.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
    }
}
