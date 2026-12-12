using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NAudio.MediaFoundation;
using Stash.Capture;

namespace Stash.Video
{
    /// <summary>
    /// Records a screen region to AV1 (or H.264 fallback) + AAC MP4 through the Media Foundation sink writer, with system
    /// audio and an optional microphone. One MTA thread grabs frames, pumps the audio mix by wall clock and writes both streams.
    /// </summary>
    /// <remarks>
    /// Encoder settings were chosen on an RTX 5080 (NVENC MFTs) with a synthetic 1080p clip of scrolling code, a fractal zoom
    /// and moving test pattern. Against the first version (H.264 Constrained Baseline, ~9 Mbit/s CBR, 1 s GOP; 7.7 MB, VMAF 98.5)
    /// AV1 constant quality 50 with a 10 s GOP gave 2.5 MB at VMAF 97.3 with sharp text. At equal VMAF, AV1 was 10-20% smaller
    /// than H.264 High; NVENC's HEVC was in between. Long GOPs saved ~20% because screens are mostly static. NVENC takes ARGB
    /// directly, so no CPU colour conversion is needed. B-frame and preset settings made no measurable difference.
    /// </remarks>
    internal sealed class VideoRecorder : IRecorder
    {
        const int Fps = 30;
        const long TicksPerSecond = 10_000_000;

        static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00AA00389B71");
        static readonly Guid MFVideoFormat_AV1 = new Guid("31305641-0000-0010-8000-00AA00389B71");
        static readonly Guid MFVideoFormat_ARGB32 = new Guid("00000015-0000-0010-8000-00AA00389B71");
        static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        static readonly Guid MF_MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        static readonly Guid MF_MT_DEFAULT_STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        static readonly Guid MF_MT_MPEG2_PROFILE = new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036");
        static readonly Guid MF_MT_YUV_MATRIX = new Guid("3e23d450-2c75-4d25-a00e-b91670d12327");
        static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new Guid("c21b8ee5-b956-4071-8daf-325edf5cab11");
        static readonly Guid MF_MT_VIDEO_PRIMARIES = new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
        static readonly Guid MF_MT_TRANSFER_FUNCTION = new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93");
        static readonly Guid CODECAPI_AVEncCommonRateControlMode = new Guid("1c0608e9-370c-4710-8a58-cb6181c42423");
        static readonly Guid CODECAPI_AVEncCommonQuality = new Guid("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
        static readonly Guid CODECAPI_AVEncMPVGOPSize = new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        const int MFVideoInterlace_Progressive = 2;
        const int eAVEncCommonRateControlMode_Quality = 3;
        const int eAVEncH264VProfile_High = 100;
        const int GopSeconds = 10;

        // Tried in order; a codec whose encoder is missing or rejects the region falls through to the next.
        sealed record Codec(string Name, Guid Subtype, int Profile, int Quality, bool Hardware);
        static readonly Codec[] Codecs =
        {
            new Codec("AV1", MFVideoFormat_AV1, 0, 50, true),
            new Codec("H.264", MFVideoFormat_H264, eAVEncH264VProfile_High, 65, true),
            new Codec("H.264 (software)", MFVideoFormat_H264, eAVEncH264VProfile_High, 65, false),
        };

        readonly Int32Rect region;
        readonly string path;
        readonly Stopwatch clock = new Stopwatch();
        readonly TaskCompletionSource<string> done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        volatile bool stopRequested, cancelled, microphone;
        AudioMixer audio;
        IMFSinkWriter writer;
        int videoStream, audioStream = -1;
        long audioFrames;
        float[] mixBuffer;

        public VideoRecorder(Int32Rect region, string path, bool microphone)
        {
            // H.264 needs even dimensions.
            this.region = new Int32Rect(region.X, region.Y, Math.Max(2, region.Width & ~1), Math.Max(2, region.Height & ~1));
            this.path = path;
            this.microphone = microphone;
        }

        public TimeSpan Elapsed => clock.Elapsed;

        public bool Microphone
        {
            get => microphone;
            set
            {
                microphone = value;
                audio?.SetMicrophone(value);
            }
        }

        public void Start()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "Video capture" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public Task<string> StopAsync()
        {
            stopRequested = true;
            return done.Task;
        }

        public void Cancel()
        {
            cancelled = true;
            stopRequested = true;
        }

        void Run()
        {
            string result = null;
            Native.timeBeginPeriod(1);
            try
            {
                MediaFoundationApi.Startup();
                audio = new AudioMixer(microphone);
                if (!audio.HasSystemAudio && !microphone) { audio.Dispose(); audio = null; }
                OpenWriter();

                using var grabber = new ScreenGrabber(region);
                long frameTicks = TicksPerSecond / Fps;
                double interval = 1000.0 / Fps, next = 0;
                audio?.Start();
                clock.Start();
                while (!stopRequested)
                {
                    WriteFrame(grabber, clock.Elapsed.Ticks, frameTicks);
                    PumpAudio(clock.Elapsed.Ticks);
                    next += interval;
                    double wait = next - clock.Elapsed.TotalMilliseconds;
                    if (wait > 0) Thread.Sleep((int)Math.Ceiling(wait));
                    else next = clock.Elapsed.TotalMilliseconds;
                }
                PumpAudio(clock.Elapsed.Ticks);
                clock.Stop();
                if (!cancelled)
                {
                    writer.DoFinalize();
                    result = path;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "video recording");
            }
            finally
            {
                clock.Stop();
                audio?.Dispose();
                audio = null;
                if (writer != null) Marshal.ReleaseComObject(writer);
                writer = null;
                try { MediaFoundationApi.Shutdown(); } catch { }
                Native.timeEndPeriod(1);
                if (result == null) { try { File.Delete(path); } catch { } }
                done.TrySetResult(result);
            }
        }

        void OpenWriter()
        {
            foreach (var codec in Codecs)
            {
                try
                {
                    writer = CreateWriter(codec.Hardware);
                    AddVideoStream(codec);
                    if (audio != null) audioStream = AddAudioStream();
                    writer.BeginWriting();
                    Log.Info($"Video recording: {codec.Name}, {region.Width}x{region.Height}");
                    return;
                }
                catch (Exception ex) when (codec != Codecs[^1])
                {
                    Log.Error(ex, codec.Name + " encoder unavailable");
                    if (writer != null) Marshal.ReleaseComObject(writer);
                    writer = null;
                    try { File.Delete(path); } catch { }
                }
            }
        }

        IMFSinkWriter CreateWriter(bool hardware)
        {
            var attrs = MediaFoundationApi.CreateAttributes(1);
            try
            {
                attrs.SetUINT32(MediaFoundationAttributes.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hardware ? 1 : 0);
                MediaFoundationInterop.MFCreateSinkWriterFromURL(path, null, attrs, out var w);
                return w;
            }
            finally { Marshal.ReleaseComObject(attrs); }
        }

        void AddVideoStream(Codec codec)
        {
            int w = region.Width, h = region.Height;
            // Constant-quality mode ignores this; it is only a hint for encoders that want one.
            int bitrate = (int)Math.Clamp((long)w * h * Fps / 10, 1_000_000, 30_000_000);
            var output = VideoType(codec.Subtype, w, h);
            var input = VideoType(MFVideoFormat_ARGB32, w, h);
            var encoder = MediaFoundationApi.CreateAttributes(3);
            try
            {
                output.SetUINT32(MediaFoundationAttributes.MF_MT_AVG_BITRATE, bitrate);
                if (codec.Profile != 0) output.SetUINT32(MF_MT_MPEG2_PROFILE, codec.Profile);
                // Encoders convert with BT.709 limited range; tag it so players don't guess BT.601.
                output.SetUINT32(MF_MT_YUV_MATRIX, 1);          // MFVideoTransferMatrix_BT709
                output.SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, 2); // MFNominalRange_16_235
                output.SetUINT32(MF_MT_VIDEO_PRIMARIES, 2);     // MFVideoPrimaries_BT709
                output.SetUINT32(MF_MT_TRANSFER_FUNCTION, 5);   // MFVideoTransFunc_709
                input.SetUINT32(MF_MT_DEFAULT_STRIDE, w * 4); // positive stride: rows are top-down
                encoder.SetUINT32(CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_Quality);
                encoder.SetUINT32(CODECAPI_AVEncCommonQuality, codec.Quality);
                encoder.SetUINT32(CODECAPI_AVEncMPVGOPSize, Fps * GopSeconds);
                writer.AddStream(output, out videoStream);
                writer.SetInputMediaType(videoStream, input, encoder);
            }
            finally
            {
                Marshal.ReleaseComObject(output);
                Marshal.ReleaseComObject(input);
                Marshal.ReleaseComObject(encoder);
            }
        }

        static IMFMediaType VideoType(Guid subtype, int w, int h)
        {
            var t = MediaFoundationApi.CreateMediaType();
            t.SetGUID(MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Video);
            t.SetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE, subtype);
            t.SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            t.SetUINT64(MF_MT_FRAME_SIZE, Pack(w, h));
            t.SetUINT64(MF_MT_FRAME_RATE, Pack(Fps, 1));
            t.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
            return t;
        }

        int AddAudioStream()
        {
            var output = AudioType(AudioSubtypes.MFAudioFormat_AAC);
            var input = AudioType(AudioSubtypes.MFAudioFormat_PCM);
            try
            {
                output.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24_000); // 192 kbit/s
                input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_BLOCK_ALIGNMENT, AudioMixer.Channels * 2);
                input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AudioMixer.Rate * AudioMixer.Channels * 2);
                writer.AddStream(output, out int stream);
                writer.SetInputMediaType(stream, input, null);
                mixBuffer = new float[AudioMixer.Rate / 10 * AudioMixer.Channels];
                return stream;
            }
            finally
            {
                Marshal.ReleaseComObject(output);
                Marshal.ReleaseComObject(input);
            }
        }

        static IMFMediaType AudioType(Guid subtype)
        {
            var t = MediaFoundationApi.CreateMediaType();
            t.SetGUID(MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Audio);
            t.SetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE, subtype);
            t.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            t.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_SAMPLES_PER_SECOND, AudioMixer.Rate);
            t.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_NUM_CHANNELS, AudioMixer.Channels);
            return t;
        }

        void WriteFrame(ScreenGrabber grabber, long time, long duration)
        {
            int bytes = grabber.ByteCount;
            var buffer = MediaFoundationApi.CreateMemoryBuffer(bytes);
            IMFSample sample = null;
            try
            {
                buffer.Lock(out var ptr, out _, out _);
                try { grabber.Grab(ptr, true); }
                finally { buffer.Unlock(); }
                buffer.SetCurrentLength(bytes);
                sample = MediaFoundationApi.CreateSample();
                sample.AddBuffer(buffer);
                sample.SetSampleTime(time);
                sample.SetSampleDuration(duration);
                writer.WriteSample(videoStream, sample);
            }
            finally
            {
                // Release now: waiting for finalizers would keep whole raw frames alive.
                if (sample != null) Marshal.ReleaseComObject(sample);
                Marshal.ReleaseComObject(buffer);
            }
        }

        // Audio is written up to the video clock, so silence and missing devices still keep both streams in sync.
        unsafe void PumpAudio(long now)
        {
            if (audio == null) return;
            long due = now * AudioMixer.Rate / TicksPerSecond - audioFrames;
            while (due > 0)
            {
                int frames = (int)Math.Min(due, AudioMixer.Rate / 10);
                int count = frames * AudioMixer.Channels, bytes = count * 2;
                audio.Read(mixBuffer, count);
                var buffer = MediaFoundationApi.CreateMemoryBuffer(bytes);
                IMFSample sample = null;
                try
                {
                    buffer.Lock(out var ptr, out _, out _);
                    try
                    {
                        var pcm = (short*)ptr;
                        for (int i = 0; i < count; i++)
                            pcm[i] = (short)(Math.Clamp(mixBuffer[i], -1f, 1f) * short.MaxValue);
                    }
                    finally { buffer.Unlock(); }
                    buffer.SetCurrentLength(bytes);
                    sample = MediaFoundationApi.CreateSample();
                    sample.AddBuffer(buffer);
                    sample.SetSampleTime(audioFrames * TicksPerSecond / AudioMixer.Rate);
                    sample.SetSampleDuration(frames * TicksPerSecond / AudioMixer.Rate);
                    writer.WriteSample(audioStream, sample);
                }
                finally
                {
                    if (sample != null) Marshal.ReleaseComObject(sample);
                    Marshal.ReleaseComObject(buffer);
                }
                audioFrames += frames;
                due -= frames;
            }
        }

        static long Pack(int high, int low) => ((long)high << 32) | (uint)low;
    }
}
