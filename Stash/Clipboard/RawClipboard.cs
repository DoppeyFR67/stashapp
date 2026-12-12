using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Stash.Clipboard
{
    /// <summary>
    /// Writes an image with plain Win32 clipboard calls and fully rendered data.
    /// OleSetClipboard (used by WPF) intermittently fails system-wide with
    /// 0x80070008 on this machine while direct SetClipboardData keeps working.
    /// Immediate data also needs no flush and no live data object afterwards.
    /// </summary>
    internal static class RawClipboard
    {
        const uint CF_UNICODETEXT = 13, CF_DIB = 8, CF_HDROP = 15, GMEM_MOVEABLE = 0x0002;

        /// <summary>One clipboard format and its fully rendered bytes.</summary>
        public readonly struct Entry
        {
            public readonly string Name; public readonly uint Id; public readonly byte[] Data;
            Entry(string name, uint id, byte[] data) { Name = name; Id = id; Data = data; }
            public static Entry Standard(uint id, string name, byte[] data) => new Entry(name, id, data);
            public static Entry Registered(string name, byte[] data) => new Entry(name, 0, data);
            public static Entry Text(string s) => new Entry("CF_UNICODETEXT", CF_UNICODETEXT, Utf16z(s));
            /// <summary>CF_HTML is UTF-8 with its own header; the stored string already carries the header.</summary>
            public static Entry Html(string s) => new Entry("HTML Format", 0, Utf8z(s));
            public static Entry Rtf(string s) => new Entry("Rich Text Format", 0, Utf8z(s));
            public static Entry Marker(string format, string s) => new Entry(format, 0, Utf16z(s));
            public static Entry Png(byte[] png) => new Entry("PNG", 0, png);
            public static Entry Dib(byte[] bgra, int w, int h) => new Entry("CF_DIB", CF_DIB, RawClipboard.Dib(bgra, w, h));
            public static Entry Files(System.Collections.Generic.IEnumerable<string> paths) => new Entry("CF_HDROP", CF_HDROP, DropFiles(paths));
            public static Entry DropEffectCopy() => new Entry("Preferred DropEffect", 0, BitConverter.GetBytes(1));
        }

        /// <summary>Returns null on success, otherwise a description of the failing step.</summary>
        public static string WriteImage(byte[] bgra, int width, int height, byte[] png, string markerFormat, string marker, int budgetMs)
        {
            // Windows synthesizes CF_BITMAP and CF_DIBV5 from CF_DIB on request.
            var entries = new System.Collections.Generic.List<Entry> { Entry.Dib(bgra, width, height), Entry.Png(png) };
            if (markerFormat != null) entries.Add(Entry.Marker(markerFormat, marker));
            return Write(entries, budgetMs);
        }

        /// <summary>Replaces the clipboard with these formats. Returns null on success, otherwise the failing step.</summary>
        public static string Write(System.Collections.Generic.IReadOnlyList<Entry> entries, int budgetMs)
        {
            IntPtr hwnd = CreateWindowEx(0, "STATIC", "Stash.ClipboardWriter", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!OpenClipboard(hwnd))
                {
                    if (sw.ElapsedMilliseconds >= budgetMs) return $"OpenClipboard failed (error {Marshal.GetLastWin32Error()})";
                    Thread.Sleep(30);
                }
                try
                {
                    if (!EmptyClipboard()) return $"EmptyClipboard failed (error {Marshal.GetLastWin32Error()})";
                    foreach (var e in entries)
                    {
                        string err = Put(e.Id != 0 ? e.Id : RegisterClipboardFormat(e.Name), e.Data, e.Name);
                        if (err != null) return err;
                    }
                    return null;
                }
                finally { CloseClipboard(); }
            }
            finally { if (hwnd != IntPtr.Zero) DestroyWindow(hwnd); }
        }

        static byte[] Utf16z(string s) => System.Text.Encoding.Unicode.GetBytes(s + "\0");
        static byte[] Utf8z(string s) => System.Text.Encoding.UTF8.GetBytes(s + "\0");

        /// <summary>DROPFILES header (wide) followed by a double-null-terminated path list.</summary>
        internal static byte[] DropFiles(System.Collections.Generic.IEnumerable<string> paths)
        {
            var list = System.Text.Encoding.Unicode.GetBytes(string.Concat(System.Linq.Enumerable.Select(paths, p => p + "\0")) + "\0");
            var buf = new byte[20 + list.Length];
            BitConverter.GetBytes(20).CopyTo(buf, 0);  // pFiles
            BitConverter.GetBytes(1).CopyTo(buf, 16);  // fWide
            Buffer.BlockCopy(list, 0, buf, 20, list.Length);
            return buf;
        }

        static string Put(uint format, byte[] data, string name)
        {
            IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
            if (h == IntPtr.Zero) return $"GlobalAlloc({data.Length}) for {name} failed (error {Marshal.GetLastWin32Error()})";
            IntPtr p = GlobalLock(h);
            Marshal.Copy(data, 0, p, data.Length);
            GlobalUnlock(h);
            if (SetClipboardData(format, h) == IntPtr.Zero)
            {
                int e = Marshal.GetLastWin32Error();
                GlobalFree(h);
                return $"SetClipboardData({name}) failed (error {e})";
            }
            return null; // The system owns the memory now.
        }

        /// <summary>Bottom-up 32-bit BI_RGB DIB; top-down DIBs confuse some readers.</summary>
        internal static byte[] Dib(byte[] bgra, int width, int height)
        {
            int stride = width * 4;
            var dib = new byte[40 + stride * height];
            BitConverter.GetBytes(40).CopyTo(dib, 0);
            BitConverter.GetBytes(width).CopyTo(dib, 4);
            BitConverter.GetBytes(height).CopyTo(dib, 8);
            BitConverter.GetBytes((short)1).CopyTo(dib, 12);
            BitConverter.GetBytes((short)32).CopyTo(dib, 14);
            BitConverter.GetBytes(stride * height).CopyTo(dib, 20);
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(bgra, y * stride, dib, 40 + (height - 1 - y) * stride, stride);
            return dib;
        }

        [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    }
}
