using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Stash.Capture
{
    /// <summary>A display, in physical pixels (the process is per-monitor DPI aware).</summary>
    public sealed class ScreenMonitor
    {
        public IntPtr Handle;
        public Int32Rect Bounds;
        public Int32Rect WorkArea;
        public double Scale = 1;
        public bool Primary;

        public bool Contains(int x, int y) => x >= Bounds.X && y >= Bounds.Y && x < Bounds.X + Bounds.Width && y < Bounds.Y + Bounds.Height;

        public static List<ScreenMonitor> All()
        {
            var list = new List<ScreenMonitor>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref Native.RECT r, IntPtr d) =>
            {
                var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>() };
                if (Native.GetMonitorInfo(h, ref mi))
                {
                    uint dpi = 96;
                    try { if (Native.GetDpiForMonitor(h, 0, out uint dx, out _) == 0) dpi = dx; } catch { }
                    list.Add(new ScreenMonitor
                    {
                        Handle = h,
                        Bounds = ToRect(mi.rcMonitor),
                        WorkArea = ToRect(mi.rcWork),
                        Scale = dpi / 96.0,
                        Primary = (mi.dwFlags & 1) != 0,
                    });
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static ScreenMonitor FromPoint(int x, int y)
        {
            var all = All();
            return all.FirstOrDefault(m => m.Contains(x, y)) ?? all.FirstOrDefault(m => m.Primary) ?? all[0];
        }

        public static ScreenMonitor AtCursor()
        {
            Native.GetCursorPos(out var p);
            return FromPoint(p.X, p.Y);
        }

        static Int32Rect ToRect(Native.RECT r) => new Int32Rect(r.Left, r.Top, r.Width, r.Height);
    }

    /// <summary>Copies a fixed screen rectangle into memory; reusable for video frames.</summary>
    public sealed class ScreenGrabber : IDisposable
    {
        public readonly int X, Y, Width, Height;
        readonly IntPtr screenDc, memDc, dib, previous, bits;

        public int ByteCount => Width * Height * 4;

        public ScreenGrabber(Int32Rect r)
        {
            X = r.X; Y = r.Y;
            Width = Math.Max(1, r.Width);
            Height = Math.Max(1, r.Height);
            screenDc = Native.GetDC(IntPtr.Zero);
            memDc = Native.CreateCompatibleDC(screenDc);
            var bi = new Native.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height, // top-down rows
                biPlanes = 1,
                biBitCount = 32,
            };
            dib = Native.CreateDIBSection(screenDc, ref bi, 0, out bits, IntPtr.Zero, 0);
            previous = Native.SelectObject(memDc, dib);
        }

        public void Grab(byte[] dest, bool includeCursor)
        {
            CaptureFrame(includeCursor);
            Marshal.Copy(bits, dest, 0, ByteCount);
        }

        /// <summary>Copies the top-down BGRA frame straight into native memory (e.g. a locked Media Foundation buffer).</summary>
        public unsafe void Grab(IntPtr dest, bool includeCursor)
        {
            CaptureFrame(includeCursor);
            Buffer.MemoryCopy((void*)bits, (void*)dest, ByteCount, ByteCount);
        }

        void CaptureFrame(bool includeCursor)
        {
            const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
            Native.BitBlt(memDc, 0, 0, Width, Height, screenDc, X, Y, SRCCOPY | CAPTUREBLT);
            if (includeCursor) DrawCursor();
        }

        void DrawCursor()
        {
            var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
            if (!Native.GetCursorInfo(ref ci) || (ci.flags & 1) == 0) return;
            if (!Native.GetIconInfo(ci.hCursor, out var ii)) return;
            Native.DrawIconEx(memDc, ci.pt.X - X - ii.xHotspot, ci.pt.Y - Y - ii.yHotspot, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3 /* DI_NORMAL */);
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }

        public void Dispose()
        {
            Native.SelectObject(memDc, previous);
            Native.DeleteObject(dib);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }

        /// <summary>Freezes a whole monitor. The bitmap's DPI matches the monitor so it maps 1:1 onto an overlay there.</summary>
        public static BitmapSource CaptureMonitor(ScreenMonitor m)
        {
            using var g = new ScreenGrabber(m.Bounds);
            g.CaptureFrame(false);
            var bmp = BitmapSource.Create(g.Width, g.Height, 96 * m.Scale, 96 * m.Scale,
                PixelFormats.Bgr32, null, g.bits, g.ByteCount, g.Width * 4);
            bmp.Freeze();
            return bmp;
        }
    }

    /// <summary>Snapshot of top-level window rectangles, front to back, for click-to-capture.</summary>
    public static class WindowFinder
    {
        public static List<Int32Rect> Snapshot()
        {
            var list = new List<Int32Rect>();
            uint self = (uint)Environment.ProcessId;
            var cls = new StringBuilder(256);
            Native.EnumWindows((h, l) =>
            {
                if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                Native.GetWindowThreadProcessId(h, out uint pid);
                if (pid == self) return true;
                if (Native.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
                long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                if ((ex & (Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW)) != 0) return true;
                cls.Clear();
                Native.GetClassName(h, cls, cls.Capacity);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW") return true;
                if (Native.DwmGetWindowAttribute(h, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out Native.RECT r, Marshal.SizeOf<Native.RECT>()) != 0)
                    Native.GetWindowRect(h, out r);
                if (r.Width < 8 || r.Height < 8) return true;
                list.Add(new Int32Rect(r.Left, r.Top, r.Width, r.Height));
                return true;
            }, IntPtr.Zero);
            return list;
        }
    }
}
