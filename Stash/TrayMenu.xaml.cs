using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Stash.Capture;

namespace Stash
{
    public partial class TrayMenu : Window
    {
        IntPtr hwnd;
        bool clearArmed;

        public TrayMenu()
        {
            InitializeComponent();
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                if (!Backdrop.Apply(this)) RootGrid.Background = new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x24));
            };
            Deactivated += (s, e) => Hide();
        }

        public void ShowAtCursor()
        {
            clearArmed = false;
            ClearText.Text = "Clear clipboard history";
            ClearText.ClearValue(ForegroundProperty);
            StartupCheck.Visibility = StartupRegistration.IsEnabled ? Visibility.Visible : Visibility.Hidden;
            int n = App.Store.Items.Count;
            Summary.Text = n == 1 ? "1 item" : $"{n} items";

            new WindowInteropHelper(this).EnsureHandle();
            Opacity = 0;
            Show();
            UpdateLayout();
            Place();
            Activate();
            Native.SetForegroundWindow(hwnd);
            Dispatcher.BeginInvoke(new Action(() => { Place(); Opacity = 1; }), DispatcherPriority.Loaded);
        }

        // The tray sits at the bottom of the screen, so open up and to the left of the click.
        void Place()
        {
            Native.GetCursorPos(out var c);
            var mon = ScreenMonitor.FromPoint(c.X, c.Y);
            double s = mon.Scale;
            int w = (int)(ActualWidth * s), h = (int)(ActualHeight * s), m = (int)(8 * s);
            var wa = mon.WorkArea;
            int x = Math.Clamp(c.X - w + (int)(16 * s), wa.X + m, Math.Max(wa.X + m, wa.X + wa.Width - w - m));
            int y = c.Y - h - m;
            if (y < wa.Y + m) y = c.Y + m;
            y = Math.Clamp(y, wa.Y + m, Math.Max(wa.Y + m, wa.Y + wa.Height - h - m));
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void History_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            App.ToggleHistory(IntPtr.Zero);
        }

        void Capture_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            Dispatcher.BeginInvoke(new Action(CaptureSession.Toggle), DispatcherPriority.Background);
        }

        void Folder_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            Directory.CreateDirectory(Paths.Captures);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Paths.Captures}\"") { UseShellExecute = true });
        }

        void Clear_Click(object sender, RoutedEventArgs e)
        {
            if (!clearArmed)
            {
                clearArmed = true;
                ClearText.Text = "Click again to clear (pins stay)";
                ClearText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x63));
                return;
            }
            Hide();
            App.Store.ClearUnpinned();
        }

        void Startup_Click(object sender, RoutedEventArgs e)
        {
            StartupRegistration.Set(!StartupRegistration.IsEnabled);
            StartupCheck.Visibility = StartupRegistration.IsEnabled ? Visibility.Visible : Visibility.Hidden;
        }

        void Quit_Click(object sender, RoutedEventArgs e) => App.Quit();
    }
}
