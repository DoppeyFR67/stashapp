using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Stash
{
    internal static class Paths
    {
        public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stash");
        public static readonly string Images = Path.Combine(Data, "images");
        public static readonly string History = Path.Combine(Data, "history.json");
        public static readonly string Captures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Stash");

        public static void Ensure()
        {
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Images);
        }
    }

    internal static class Log
    {
        static readonly object gate = new object();
        static string FilePath => Path.Combine(Paths.Data, "stash.log");

        public static void Info(string msg) => Write("INFO ", msg);
        public static void Error(Exception ex, string context) => Write("ERROR", context + ": " + ex);

        static void Write(string level, string msg)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Paths.Data);
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 1_000_000) fi.Delete();
                    File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}{Environment.NewLine}");
                }
            }
            catch { }
        }
    }

    internal static class Theme
    {
        public static Color Accent { get; private set; } = Color.FromRgb(0x4C, 0xC2, 0xFF);
        public static Color AccentLight { get; private set; } = Color.FromRgb(0x99, 0xEB, 0xFF);

        // Windows keeps a ready-made light/dark ramp of the accent colour; dark mode UI
        // uses the lighter steps, so prefer those over the raw accent.
        public static void Apply(ResourceDictionary res)
        {
            Color light3 = AccentLight, light2 = Accent;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
                if (key?.GetValue("AccentPalette") is byte[] p && p.Length >= 32)
                {
                    light3 = Color.FromRgb(p[0], p[1], p[2]);
                    light2 = Color.FromRgb(p[4], p[5], p[6]);
                }
            }
            catch { }
            Accent = light2;
            AccentLight = light3;
            res["AccentBrush"] = Frozen(light2);
            res["AccentFillBrush"] = Frozen(light2);
            res["AccentLightBrush"] = Frozen(light3);
            res["AccentSoftBrush"] = Frozen(Color.FromArgb(0x38, light2.R, light2.G, light2.B));
        }

        static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }

    internal static class Backdrop
    {
        // Gives a borderless WPF window the Windows 11 acrylic flyout material,
        // rounded corners and dark frame. Returns false where the OS can't do it.
        public static bool Apply(Window w)
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            // With the frame extended over the whole window DWM would paint its own caption
            // strip and close button on top; drop the system menu and the caption colour.
            const int GWL_STYLE = -16;
            const long WS_SYSMENU = 0x00080000;
            long style = Native.GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            Native.SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style & ~WS_SYSMENU));
            int noColor = unchecked((int)0xFFFFFFFE);
            Native.DwmSetWindowAttribute(hwnd, 35 /* DWMWA_CAPTION_COLOR */, ref noColor, 4);
            int on = 1;
            Native.DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref on, 4);
            int round = 2;
            Native.DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, 4);
            int acrylic = 3;
            return Native.DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref acrylic, 4) == 0;
        }
    }

    /// <summary>A Border that clips its content to its own rounded corners.</summary>
    public class ClipBorder : Border
    {
        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = base.ArrangeOverride(finalSize);
            double r = CornerRadius.TopLeft;
            Clip = new RectangleGeometry(new Rect(size), r, r);
            return size;
        }
    }

    internal static class InputSim
    {
        public static async Task WaitForModifiersReleased(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs &&
                   (Native.IsKeyDown(Native.VK_LWIN) || Native.IsKeyDown(Native.VK_RWIN) || Native.IsKeyDown(Native.VK_SHIFT) ||
                    Native.IsKeyDown(Native.VK_CONTROL) || Native.IsKeyDown(Native.VK_MENU)))
                await Task.Delay(15);
        }

        public static void CtrlV()
        {
            Native.keybd_event((byte)Native.VK_CONTROL, 0, 0, UIntPtr.Zero);
            Native.keybd_event((byte)'V', 0, 0, UIntPtr.Zero);
            Native.keybd_event((byte)'V', 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
            Native.keybd_event((byte)Native.VK_CONTROL, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
    }

    internal static class Format
    {
        public static string Duration(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

        public static string Size(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0} KB";
            return $"{bytes / (1024.0 * 1024):0.0} MB";
        }

        public static string Ago(DateTime t)
        {
            var d = DateTime.Now - t;
            if (d.TotalSeconds < 45) return "Just now";
            if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m ago";
            if (d.TotalHours < 24) return $"{(int)d.TotalHours}h ago";
            if (d.TotalDays < 2) return "Yesterday";
            if (d.TotalDays < 7) return t.ToString("dddd");
            return t.ToString(t.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy");
        }
    }
}
