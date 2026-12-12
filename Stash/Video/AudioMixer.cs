using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Stash.Video
{
    /// <summary>System audio (WASAPI loopback) plus an optional microphone, mixed to 48 kHz stereo float on demand.</summary>
    internal sealed class AudioMixer : IDisposable
    {
        public const int Rate = 48000, Channels = 2;

        readonly MixingSampleProvider mix = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels)) { ReadFully = true };
        readonly object gate = new object();
        readonly Source system;
        readonly MMDevice systemDevice;
        Source mic;
        bool started, micWanted;

        public AudioMixer(bool microphone)
        {
            MMDevice device = null;
            system = Source.Open(() =>
            {
                device = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                return new WasapiLoopbackCapture(device);
            }, "system audio");
            systemDevice = device;
            if (system != null) mix.AddMixerInput(new MasterVolumeCompensation(system.Output, device));
            micWanted = microphone;
        }

        public bool HasSystemAudio => system != null;

        public void Start()
        {
            lock (gate)
            {
                started = true;
                // A device that fails to start (e.g. held in exclusive mode) stays in the mix and reads as silence.
                system?.TryStart("system audio");
                if (micWanted) OpenMic();
            }
        }

        // The microphone is opened only while wanted, so Windows' "mic in use" indicator stays truthful.
        public void SetMicrophone(bool on)
        {
            lock (gate)
            {
                micWanted = on;
                if (!started) return;
                if (on && mic == null) OpenMic();
                else if (!on && mic != null)
                {
                    mix.RemoveMixerInput(mic.Output);
                    mic.Dispose();
                    mic = null;
                }
            }
        }

        void OpenMic()
        {
            mic = Source.Open(() => new WasapiCapture(), "microphone");
            if (mic == null) return;
            if (!mic.TryStart("microphone"))
            {
                mic.Dispose();
                mic = null;
                return;
            }
            mix.AddMixerInput(mic.Output);
        }

        /// <summary>Always fills <paramref name="count"/> samples; missing input (silence, no device) becomes zeros.</summary>
        public void Read(float[] buffer, int count)
        {
            int got = mix.Read(buffer, 0, count);
            if (got < count) Array.Clear(buffer, got, count - got);
        }

        public void Dispose()
        {
            lock (gate)
            {
                started = false;
                system?.Dispose();
                systemDevice?.Dispose();
                mic?.Dispose();
                mic = null;
            }
        }

        sealed class Source : IDisposable
        {
            readonly IWaveIn capture;
            readonly BufferedWaveProvider buffer;
            public readonly ISampleProvider Output;

            Source(IWaveIn capture)
            {
                this.capture = capture;
                // Loopback delivers nothing while the PC is silent; ReadFully turns gaps into silence.
                buffer = new BufferedWaveProvider(capture.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromSeconds(1),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true,
                };
                capture.DataAvailable += (s, e) => buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                ISampleProvider p = new StereoSampleProvider(buffer.ToSampleProvider());
                if (p.WaveFormat.SampleRate != Rate) p = new WdlResamplingSampleProvider(p, Rate);
                Output = p;
            }

            public static Source Open(Func<IWaveIn> create, string name)
            {
                IWaveIn capture = null;
                try
                {
                    capture = create();
                    return new Source(capture);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "opening " + name);
                    capture?.Dispose();
                    return null;
                }
            }

            // WASAPI initializes inside StartRecording, so an audio failure here must not take the video down with it.
            public bool TryStart(string name)
            {
                try
                {
                    capture.StartRecording();
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "starting " + name);
                    return false;
                }
            }

            public void Dispose()
            {
                try { capture.StopRecording(); } catch { }
                capture.Dispose();
            }
        }

        /// <summary>
        /// Outputs without hardware volume (S/PDIF, HDMI, many USB DACs) get the Windows master volume applied in software
        /// before the loopback tap, so at 14 % the recording comes out ~30 dB down even though an amplifier makes it loud.
        /// Undo that gain so the recording keeps the content's own level. The mix is float, so nothing is lost by it.
        /// </summary>
        sealed class MasterVolumeCompensation : ISampleProvider
        {
            const float MaxGainDb = 60;
            readonly ISampleProvider source;
            readonly AudioEndpointVolume volume;
            float gain = 1;

            public MasterVolumeCompensation(ISampleProvider source, MMDevice device)
            {
                this.source = source;
                try
                {
                    var v = device.AudioEndpointVolume;
                    if ((v.HardwareSupport & EEndpointHardwareSupport.Volume) == 0) volume = v;
                    gain = TargetGain();
                    Log.Info($"loopback volume compensation: {(volume == null ? "off (hardware volume)" : $"+{20 * Math.Log10(gain):F1} dB")}");
                }
                catch (Exception ex) { Log.Error(ex, "reading output volume"); volume = null; }
            }

            public WaveFormat WaveFormat => source.WaveFormat;

            float TargetGain()
            {
                if (volume == null) return 1;
                try { return (float)Math.Pow(10, Math.Min(-volume.MasterVolumeLevel, MaxGainDb) / 20); }
                catch { return gain; }
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int got = source.Read(buffer, offset, count);
                float target = TargetGain(), start = gain;
                if (target == 1 && start == 1) return got;
                // Ramp across the block when the user moves the volume slider mid-recording, so the change doesn't click.
                int frames = got / Channels;
                for (int f = 0; f < frames; f++)
                {
                    float g = start + (target - start) * (f + 1) / frames;
                    buffer[offset + 2 * f] *= g;
                    buffer[offset + 2 * f + 1] *= g;
                }
                gain = target;
                return got;
            }
        }

        /// <summary>Mono is duplicated; surround keeps front left/right.</summary>
        sealed class StereoSampleProvider : ISampleProvider
        {
            readonly ISampleProvider source;
            readonly int channels;
            float[] scratch = Array.Empty<float>();

            public StereoSampleProvider(ISampleProvider source)
            {
                this.source = source;
                channels = source.WaveFormat.Channels;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, Channels);
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count)
            {
                if (channels == Channels) return source.Read(buffer, offset, count);
                int frames = count / Channels, need = frames * channels;
                if (scratch.Length < need) scratch = new float[need];
                int got = source.Read(scratch, 0, need) / channels;
                for (int i = 0; i < got; i++)
                {
                    float l = scratch[i * channels];
                    buffer[offset + 2 * i] = l;
                    buffer[offset + 2 * i + 1] = channels == 1 ? l : scratch[i * channels + 1];
                }
                return got * Channels;
            }
        }
    }
}
