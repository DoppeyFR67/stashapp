using System;
using System.IO;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Stash.Capture
{
    /// <summary>
    /// A real tap for each pointer-stick hit: one of five hits recorded by the user (Assets/tap1-5.wav, picked at random so
    /// repeated taps don't sound looped), played on the default output. Video recordings capture that device with WASAPI
    /// loopback, so the taps land in the MP4 in sync with the picture. The stream stays open while the stick is out so a tap
    /// starts within one 20 ms buffer.
    /// </summary>
    public sealed class TapSound : IDisposable
    {
        public const int Takes = 5;

        readonly MMDevice device;
        readonly WasapiOut output;
        readonly MixingSampleProvider mixer;
        readonly float[][] variants;
        readonly Random random = new Random();

        public TapSound()
        {
            device = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var mix = device.AudioClient.MixFormat;
            mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels)) { ReadFully = true };
            variants = new float[Takes][];
            for (int i = 0; i < Takes; i++)
            {
                var (tap, rate) = Load(i + 1);
                variants[i] = rate == mix.SampleRate ? tap : Resample(tap, rate, mix.SampleRate);
            }
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, 20);
            output.Init(mixer);
            output.Play();
        }

        public void Play() => mixer.AddMixerInput(new Clip(variants[random.Next(variants.Length)], mixer.WaveFormat));

        public void Dispose()
        {
            output.Dispose();
            device.Dispose();
        }

        /// <summary>One bundled take (1-based) as mono floats (16-bit PCM WAV, mono or stereo).</summary>
        public static (float[] samples, int rate) Load(int take)
        {
            var info = Application.GetResourceStream(new Uri($"pack://application:,,,/StashClipboard;component/Assets/tap{take}.wav"));
            using var reader = new WaveFileReader(info.Stream);
            var provider = reader.ToSampleProvider();
            if (provider.WaveFormat.Channels > 1) provider = provider.ToMono();
            var all = new float[reader.SampleCount];
            int read = provider.Read(all, 0, all.Length);
            Array.Resize(ref all, read);
            return (all, provider.WaveFormat.SampleRate);
        }

        // Linear resampling, only needed when the output device doesn't run at the takes' 48 kHz.
        static float[] Resample(float[] source, double sourceRate, int rate)
        {
            double step = sourceRate / rate;
            var result = new float[(int)((source.Length - 1) / step)];
            for (int i = 0; i < result.Length; i++)
            {
                double pos = i * step;
                int j = (int)pos;
                result[i] = (float)(source[j] + (source[j + 1] - source[j]) * (pos - j));
            }
            return result;
        }

        // Plays one tap into the mixer on the front left/right channels, then ends (the mixer drops finished inputs).
        sealed class Clip : ISampleProvider
        {
            readonly float[] mono;
            int position;

            public Clip(float[] mono, WaveFormat format)
            {
                this.mono = mono;
                WaveFormat = format;
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count)
            {
                int channels = WaveFormat.Channels;
                int frames = Math.Min(count / channels, mono.Length - position);
                for (int f = 0; f < frames; f++)
                    for (int c = 0; c < channels; c++)
                        buffer[offset + f * channels + c] = c < 2 ? mono[position + f] : 0;
                position += frames;
                return frames * channels;
            }
        }
    }
}
