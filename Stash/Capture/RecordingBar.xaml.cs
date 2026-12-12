using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;

namespace Stash.Capture
{
    /// <summary>Timer + Stop pill shown next to the recorded area. Hidden from screen capture.</summary>
    public partial class RecordingBar : Window
    {
        readonly Int32Rect region;
        IntPtr hwnd;

        public event Action StopRequested;
        public event Action CancelRequested;
        public event Action<bool> MicrophoneToggled;
        public event Action<bool> PointerToggled;
        bool microphone, live;

        public RecordingBar(Int32Rect region, bool video)
        {
            InitializeComponent();
            this.region = region;
            if (video)
            {
                MicButton.Visibility = Visibility.Visible;
                StopButton.ToolTip = "Stop and copy the video  (Win+Shift+S)";
                SavingText.Text = "Saving video…";
            }
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
                Place();
            };
            ContentRendered += (s, e) => Place();
            DpiChanged += (s, e) => Dispatcher.BeginInvoke(new Action(Place));
        }

        // Below the region if there's room, otherwise above it, otherwise inside its bottom edge.
        void Place()
        {
            if (hwnd == IntPtr.Zero) return;
            var mon = ScreenMonitor.FromPoint(region.X + region.Width / 2, region.Y + region.Height - 1);
            double s = mon.Scale;
            int w = (int)(ActualWidth * s), h = (int)(ActualHeight * s);
            var wa = mon.WorkArea;
            int x = region.X + region.Width / 2 - w / 2;
            int y = region.Y + region.Height - (int)(8 * s);
            if (y + h > wa.Y + wa.Height)
            {
                y = region.Y - h + (int)(8 * s);
                if (y < wa.Y) y = region.Y + region.Height - h;
            }
            x = Math.Clamp(x, wa.X, Math.Max(wa.X, wa.X + wa.Width - w));
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        // The dot stays dim while the recorder is still starting (video setup takes up to a second).
        public void SetElapsed(TimeSpan t)
        {
            Time.Text = Format.Duration(t);
            if (live || t == TimeSpan.Zero) return;
            live = true;
            var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            Dot.BeginAnimation(OpacityProperty, pulse);
        }

        public void ShowSaving()
        {
            Live.Visibility = Visibility.Collapsed;
            Saving.Visibility = Visibility.Visible;
            SpinnerRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(800)) { RepeatBehavior = RepeatBehavior.Forever });
            Dispatcher.BeginInvoke(new Action(Place), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        public void SetMicrophone(bool on)
        {
            microphone = on;
            MicButton.Content = on ? "\uE720" : "\uEC71"; // Microphone / MicOff
            MicButton.Opacity = on ? 1 : 0.55;
            MicButton.ToolTip = on ? "Microphone on (click to mute)" : "Microphone off (click to record your mic)";
        }

        void Mic_Click(object sender, RoutedEventArgs e)
        {
            SetMicrophone(!microphone);
            MicrophoneToggled?.Invoke(microphone);
        }

        public void SetPointer(bool on) => PointerButton.IsChecked = on;

        /// <summary>Keeps the pill clickable above the pointer-stick layer when it overlaps the recorded area.</summary>
        public void BringToFront()
        {
            if (hwnd != IntPtr.Zero)
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void Pointer_Click(object sender, RoutedEventArgs e) => PointerToggled?.Invoke(PointerButton.IsChecked == true);
        void Stop_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
        void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
    }
}
