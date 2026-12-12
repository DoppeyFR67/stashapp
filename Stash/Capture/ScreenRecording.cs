using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Stash.Clipboard;
using Stash.Gif;

namespace Stash.Capture
{
    /// <summary>A GIF or MP4 recording in progress: red frame around the region, a control pill, and the recorder.</summary>
    public sealed class ScreenRecording
    {
        static readonly TimeSpan MaxGifDuration = TimeSpan.FromMinutes(3);
        const int GifFps = 15;
        static string MicPreferencePath => Path.Combine(Paths.Data, "record-microphone");

        readonly Int32Rect region;
        readonly string path;
        readonly bool video;
        IRecorder recorder;
        RecordingFrame frame;
        RecordingBar bar;
        PointerStickWindow stick;
        DispatcherTimer timer;
        bool stopping;

        public ScreenRecording(Int32Rect region, bool video)
        {
            this.region = region;
            this.video = video;
            Directory.CreateDirectory(Paths.Captures);
            path = Path.Combine(Paths.Captures, $"Recording {DateTime.Now:yyyy-MM-dd HHmmss}.{(video ? "mp4" : "gif")}");
        }

        static bool MicPreference
        {
            get { try { return File.ReadAllText(MicPreferencePath).Trim() == "1"; } catch { return false; } }
            set { try { File.WriteAllText(MicPreferencePath, value ? "1" : "0"); } catch (Exception ex) { Log.Error(ex, "saving microphone preference"); } }
        }

        public async void Start()
        {
            frame = new RecordingFrame(region);
            frame.Show();
            bar = new RecordingBar(region, video);
            bar.StopRequested += Stop;
            bar.CancelRequested += Cancel;
            bar.PointerToggled += SetPointer;
            if (video)
            {
                bar.SetMicrophone(MicPreference);
                bar.MicrophoneToggled += on =>
                {
                    MicPreference = on;
                    if (recorder is Video.VideoRecorder v) v.Microphone = on;
                };
            }
            bar.Show();

            await Task.Delay(150); // let the capture overlay finish disappearing
            if (stopping) return;
            recorder = video
                ? new Video.VideoRecorder(region, path, MicPreference)
                : new GifRecorder(region, path, GifFps);
            recorder.Start();
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (s, e) =>
            {
                bar.SetElapsed(recorder.Elapsed);
                if (!video && recorder.Elapsed >= MaxGifDuration) Stop();
            };
            timer.Start();
        }

        public async void Stop()
        {
            if (stopping) return;
            stopping = true;
            timer?.Stop();
            if (recorder == null)
            {
                CloseStick();
                frame?.Close();
                bar?.Close();
                CaptureSession.Recording = null;
                return;
            }
            // The frame and bar are excluded from capture, so this is exactly the last recorded picture.
            var preview = video ? LastFrame() : null;
            CloseStick();
            frame?.Close();
            var duration = recorder.Elapsed;
            bar.ShowSaving();
            string file = await recorder.StopAsync();
            bar.Close();
            CaptureSession.Recording = null;
            if (file == null || !File.Exists(file))
            {
                Toast.Show("Recording failed", "Check stash.log for details", null);
                return;
            }
            ClipboardWriter.SetFile(file);
            Toast.Show(video ? "Video copied to clipboard" : "GIF copied to clipboard",
                $"{Format.Duration(duration)}  ·  {Format.Size(new FileInfo(file).Length)}", preview ?? FirstFrame(file));
        }

        public void Cancel()
        {
            if (stopping) return;
            stopping = true;
            timer?.Stop();
            recorder?.Cancel();
            CloseStick();
            frame?.Close();
            bar?.Close();
            CaptureSession.Recording = null;
        }

        // The stick layer is recorded like any other window; while it is out it owns the mouse inside the region.
        void SetPointer(bool on)
        {
            if (stopping) return;
            if (on)
            {
                if (stick == null)
                {
                    stick = new PointerStickWindow(region);
                    stick.PutAway += () => SetPointer(false);
                }
                stick.Show();
                bar.BringToFront();
            }
            else stick?.Hide();
            bar.SetPointer(on);
        }

        void CloseStick()
        {
            stick?.Close();
            stick = null;
        }

        ImageSource LastFrame()
        {
            try
            {
                using var g = new ScreenGrabber(region);
                var pixels = new byte[g.ByteCount];
                g.Grab(pixels, false);
                var bmp = BitmapSource.Create(g.Width, g.Height, 96, 96, PixelFormats.Bgr32, null, pixels, g.Width * 4);
                return BitmapTools.Preview(bmp);
            }
            catch { return null; }
        }

        static ImageSource FirstFrame(string file)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(file);
                bmp.DecodePixelWidth = 160;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }
    }

    /// <summary>Click-through red outline around the area being recorded. Hidden from screen capture.</summary>
    internal sealed class RecordingFrame : Window
    {
        readonly Int32Rect region;
        IntPtr hwnd;

        public RecordingFrame(Int32Rect region)
        {
            this.region = region;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Content = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(3),
            };
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(hwnd, Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
                Fit();
            };
            Loaded += (s, e) => Fit();
            DpiChanged += (s, e) => Dispatcher.BeginInvoke(new Action(Fit));
        }

        void Fit()
        {
            if (hwnd == IntPtr.Zero) return;
            const int pad = 4;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, region.X - pad, region.Y - pad, region.Width + 2 * pad, region.Height + 2 * pad, Native.SWP_NOACTIVATE);
        }
    }
}
