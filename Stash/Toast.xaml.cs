using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Stash.Capture;

namespace Stash
{
    /// <summary>Small click-through confirmation that slides up near the bottom of the screen.</summary>
    public partial class Toast : Window
    {
        static Toast current;
        readonly ScreenMonitor monitor;
        readonly DispatcherTimer hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2100) };
        IntPtr hwnd;

        Toast(string title, string subtitle, ImageSource thumbnail)
        {
            InitializeComponent();
            TitleText.Text = title;
            SubText.Text = subtitle ?? "";
            SubText.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
            if (thumbnail != null) Thumb.Source = BitmapTools.Preview(thumbnail);
            else
            {
                ThumbBox.Visibility = Visibility.Collapsed;
                IconBox.Visibility = Visibility.Visible;
            }
            monitor = ScreenMonitor.AtCursor();
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(hwnd, Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                Place();
            };
            ContentRendered += (s, e) => Place();
            DpiChanged += (s, e) => Dispatcher.BeginInvoke(new Action(Place));
            hold.Tick += Fade;
        }

        protected override void OnClosed(EventArgs e)
        {
            hold.Stop();
            hold.Tick -= Fade;
            BeginAnimation(OpacityProperty, null);
            Slide.BeginAnimation(TranslateTransform.YProperty, null);
            Thumb.Source = null;
            hwnd = IntPtr.Zero;
            if (current == this) current = null;
            base.OnClosed(e);
        }

        void Fade(object sender, EventArgs e)
        {
            hold.Stop();
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260));
            fade.Completed += (s, args) => Close();
            BeginAnimation(OpacityProperty, fade);
        }

        public static void Show(string title, string subtitle, ImageSource thumbnail)
        {
            try
            {
                current?.Close();
                current = new Toast(title, subtitle, thumbnail);
                current.Animate();
            }
            catch (Exception ex) { Log.Error(ex, "toast"); }
        }

        void Place()
        {
            if (hwnd == IntPtr.Zero) return;
            double s = monitor.Scale;
            int w = (int)(ActualWidth * s), h = (int)(ActualHeight * s);
            var wa = monitor.WorkArea;
            int x = wa.X + (wa.Width - w) / 2;
            int y = wa.Y + wa.Height - h - (int)(12 * s);
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void Animate()
        {
            Opacity = 0;
            base.Show();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            hold.Start();
        }
    }
}
