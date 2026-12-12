using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WpfClipboard = System.Windows.Clipboard;

namespace Stash.Clipboard
{
    /// <summary>Records everything copied to the Windows clipboard into the history.</summary>
    internal sealed class ClipboardWatcher : IDisposable
    {
        readonly HistoryStore store;
        readonly HwndSource window;
        readonly DispatcherTimer debounce;
        int readAttempts;
        Task<ClipItem> imageWork;
        bool pending, disposed;

        public ClipboardWatcher(HistoryStore store)
        {
            this.store = store;
            window = new HwndSource(new HwndSourceParameters("Stash.Clipboard") { ParentWindow = Native.HWND_MESSAGE, WindowStyle = 0 });
            window.AddHook(WndProc);
            if (!Native.AddClipboardFormatListener(window.Handle)) Log.Info("AddClipboardFormatListener failed");
            // Apps often write the clipboard in several steps; wait for them to finish.
            debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            debounce.Tick += (s, e) => { debounce.Stop(); Capture(); };
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_CLIPBOARDUPDATE)
            {
                debounce.Stop();
                readAttempts = 0;
                debounce.Interval = TimeSpan.FromMilliseconds(120);
                debounce.Start();
            }
            return IntPtr.Zero;
        }

        void Capture()
        {
            if (disposed) return;
            // While encoding, keep only a signal to reread the latest clipboard,
            // never a queue of decoded full-resolution images.
            if (imageWork != null) { pending = true; return; }
            try
            {
                IDataObject data;
                try { data = WpfClipboard.GetDataObject(); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    if (++readAttempts < 10)
                    {
                        debounce.Interval = TimeSpan.FromMilliseconds(30);
                        debounce.Start();
                    }
                    return;
                }
                if (data == null) return;

                string[] formats = data.GetFormats(false);
                if (formats.Contains(ClipboardWriter.StoredImageFormat) && ClipboardWriter.IsOwnImage(data.GetData(ClipboardWriter.StoredImageFormat))) return;
                // Password managers mark secrets so clipboard history tools leave them alone.
                if (formats.Contains("ExcludeClipboardContentFromMonitorProcessing") || formats.Contains("Clipboard Viewer Ignore")) return;
                if (formats.Contains("CanIncludeInClipboardHistory") && data.GetData("CanIncludeInClipboardHistory") is MemoryStream allow &&
                    allow.Length >= 4 && BitConverter.ToInt32(allow.ToArray(), 0) == 0) return;

                var (app, exe) = SourceInfo();

                if (formats.Contains(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    store.AddFiles(files, app, exe);
                    return;
                }

                if (formats.Contains(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
                {
                    if (text.Length > 10_000_000) return;
                    store.AddText(text, TryGetString(data, formats, DataFormats.Html), TryGetString(data, formats, DataFormats.Rtf), app, exe);
                    return;
                }

                var bmp = ReadImage(data, formats);
                if (bmp != null)
                {
                    bmp.Freeze();
                    imageWork = Task.Run(() =>
                    {
                        var img = ToImageData(bmp);
                        return img == null ? null : HistoryStore.PrepareImage(img, app, exe);
                    });
                    FinishImageAsync(imageWork);
                }
            }
            catch (Exception ex) { Log.Error(ex, "reading clipboard"); }
        }

        async void FinishImageAsync(Task<ClipItem> work)
        {
            try { await work; }
            catch { /* CommitImage reports errors, including during shutdown. */ }
            if (!ReferenceEquals(imageWork, work)) return;
            CommitImage();
            if (pending && !disposed)
            {
                pending = false;
                Capture();
            }
        }

        void CommitImage()
        {
            var work = imageWork;
            imageWork = null;
            if (work == null) return;
            try
            {
                var item = work.GetAwaiter().GetResult();
                if (item != null) store.AddPreparedImage(item);
            }
            catch (Exception ex) { Log.Error(ex, "saving clipboard image"); }
        }

        static (string app, string exe) SourceInfo()
        {
            uint pid = 0;
            IntPtr owner = Native.GetClipboardOwner();
            if (owner != IntPtr.Zero) Native.GetWindowThreadProcessId(owner, out pid);
            if (pid == 0) Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            if (pid == (uint)Environment.ProcessId) return ("Stash", null);
            string exe = Native.GetProcessPath(pid);
            return exe == null ? (null, null) : (AppIcons.FriendlyName(exe), exe);
        }

        static string TryGetString(IDataObject data, string[] formats, string format)
        {
            try { return formats.Contains(format) ? data.GetData(format) as string : null; }
            catch { return null; }
        }

        static BitmapSource ReadImage(IDataObject data, string[] formats)
        {
            try
            {
                if (formats.Contains("PNG") && data.GetData("PNG") is MemoryStream png)
                    return BitmapDecoder.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            }
            catch { }
            try
            {
                if (formats.Contains(DataFormats.Dib) && data.GetData(DataFormats.Dib) is MemoryStream dib)
                {
                    var b = FromDib(dib.ToArray());
                    if (b != null) return b;
                }
            }
            catch { }
            try
            {
                if (formats.Contains(DataFormats.Bitmap)) return data.GetData(DataFormats.Bitmap) as BitmapSource;
            }
            catch { }
            return null;
        }

        // CF_DIB is a BMP file without its 14-byte file header; add one and let WIC decode it.
        static BitmapSource FromDib(byte[] dib)
        {
            if (dib.Length < 40) return null;
            int headerSize = BitConverter.ToInt32(dib, 0);
            int bitCount = BitConverter.ToInt16(dib, 14);
            int compression = BitConverter.ToInt32(dib, 16);
            int clrUsed = BitConverter.ToInt32(dib, 32);
            int paletteEntries = bitCount <= 8 ? (clrUsed == 0 ? 1 << bitCount : clrUsed) : clrUsed;
            int masks = compression == 3 && headerSize == 40 ? 12 : 0;
            int offset = 14 + headerSize + masks + paletteEntries * 4;

            var file = new byte[14 + dib.Length];
            file[0] = (byte)'B';
            file[1] = (byte)'M';
            BitConverter.GetBytes(file.Length).CopyTo(file, 2);
            BitConverter.GetBytes(offset).CopyTo(file, 10);
            Buffer.BlockCopy(dib, 0, file, 14, dib.Length);
            return new BmpBitmapDecoder(new MemoryStream(file), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        }

        public static ImageData ToImageData(BitmapSource src)
        {
            if ((long)src.PixelWidth * src.PixelHeight > 120_000_000) return null;
            BitmapSource conv = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);
            // 32-bit DIBs usually carry garbage (all-zero) alpha; treat those as opaque.
            bool zeroAlpha = true;
            for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { zeroAlpha = false; break; }
            if (zeroAlpha) for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            return new ImageData { Pixels = px, Width = w, Height = h, Hash = "I" + HistoryStore.Sha(px) + w + "x" + h };
        }

        public void Dispose()
        {
            disposed = true;
            debounce.Stop();
            CommitImage();
            Native.RemoveClipboardFormatListener(window.Handle);
            window.Dispose();
        }
    }

    internal static class ClipboardWriter
    {
        internal const string StoredImageFormat = "Stash.StoredImage";
        internal static readonly string ImageToken = Guid.NewGuid().ToString();

        /// <summary>The marker arrives as a string (OLE write) or raw UTF-16 bytes (direct write).</summary>
        internal static bool IsOwnImage(object marker)
        {
            if (marker is string s) return s == ImageToken;
            if (marker is MemoryStream ms) return System.Text.Encoding.Unicode.GetString(ms.ToArray()).TrimEnd('\0') == ImageToken;
            return false;
        }
        public static void Write(ClipItem item, bool plainText)
        {
            var entries = DirectEntries(item, plainText);
            if (entries != null)
            {
                string err = RawClipboard.Write(entries, 1000);
                if (err == null) return;
                Log.Info("Direct clipboard write failed, trying OLE: " + err);
            }
            var data = new DataObject();
            switch (item.Kind)
            {
                case ClipKind.Text:
                    data.SetData(DataFormats.UnicodeText, item.Text);
                    if (!plainText)
                    {
                        if (item.Html != null) data.SetData(DataFormats.Html, item.Html);
                        if (item.Rtf != null) data.SetData(DataFormats.Rtf, item.Rtf);
                    }
                    break;
                case ClipKind.Image:
                    var path = Path.Combine(Paths.Images, item.ImageFile);
                    if (!File.Exists(path)) return;
                    var bytes = File.ReadAllBytes(path);
                    var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                    data.SetImage(frame);
                    data.SetData("PNG", new MemoryStream(bytes), false);
                    break;
                case ClipKind.Files:
                    var list = new StringCollection();
                    list.AddRange(item.Files.ToArray());
                    data.SetFileDropList(list);
                    break;
            }
            Set(data);
        }

        public static Task<ClipItem> CopyImageAsync(BitmapSource bmp) => CopyImageAsync(bmp, d => Set(d, 4000), raw: true);

        internal static Task<ClipItem> CopyImageAsync(BitmapSource bmp, Func<DataObject, bool> write, bool raw = false)
        {
            // OLE clipboard access requires STA. Encoding and flushing a large image
            // must not occupy the WPF dispatcher. CaptureSession permits one job.
            var completion = new TaskCompletionSource<ClipItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                ClipItem item = null;
                try
                {
                    var img = ClipboardWatcher.ToImageData(bmp);
                    if (img == null) throw new InvalidOperationException("Screenshot is too large");
                    item = HistoryStore.PrepareImage(img, "Stash", null);
                    var pngBytes = File.ReadAllBytes(Path.Combine(Paths.Images, item.ImageFile));
                    if (raw)
                    {
                        string rawError = RawClipboard.WriteImage(img.Pixels, img.Width, img.Height, pngBytes, StoredImageFormat, ImageToken, 2000);
                        if (rawError == null) { completion.SetResult(item); return; }
                        Log.Info("Direct clipboard write failed, trying OLE: " + rawError);
                    }
                    using var png = new MemoryStream(pngBytes);
                    var data = new DataObject();
                    data.SetImage(bmp);
                    data.SetData("PNG", png, false);
                    data.SetData(StoredImageFormat, ImageToken);
                    if (!write(data)) throw new ClipboardBusyException(item, LastBusyHolder);
                    completion.SetResult(item);
                }
                catch (ClipboardBusyException ex)
                {
                    // Keep the encoded screenshot so it still lands in history.
                    completion.SetException(ex);
                }
                catch (Exception ex)
                {
                    if (item != null) { try { File.Delete(Path.Combine(Paths.Images, item.ImageFile)); } catch { } }
                    completion.SetException(ex);
                }
            }) { IsBackground = true, Name = "Stash screenshot copy" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return completion.Task;
        }

        /// <summary>Fully rendered formats for a history item, or null to use the OLE path.</summary>
        internal static System.Collections.Generic.List<RawClipboard.Entry> DirectEntries(ClipItem item, bool plainText)
        {
            var list = new System.Collections.Generic.List<RawClipboard.Entry>();
            switch (item.Kind)
            {
                case ClipKind.Text:
                    if (item.Text == null) return null;
                    list.Add(RawClipboard.Entry.Text(item.Text));
                    if (!plainText)
                    {
                        if (item.Html != null) list.Add(RawClipboard.Entry.Html(item.Html));
                        if (item.Rtf != null) list.Add(RawClipboard.Entry.Rtf(item.Rtf));
                    }
                    return list;
                case ClipKind.Image:
                    var path = Path.Combine(Paths.Images, item.ImageFile);
                    if (!File.Exists(path)) return null;
                    var bytes = File.ReadAllBytes(path);
                    var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    var img = ClipboardWatcher.ToImageData(frame);
                    if (img == null) return null;
                    list.Add(RawClipboard.Entry.Dib(img.Pixels, img.Width, img.Height));
                    list.Add(RawClipboard.Entry.Png(bytes));
                    return list;
                case ClipKind.Files:
                    if (item.Files == null || item.Files.Count == 0) return null;
                    list.Add(RawClipboard.Entry.Files(item.Files));
                    return list;
            }
            return null;
        }

        public static void SetFile(string path)
        {
            string err = RawClipboard.Write(new[] { RawClipboard.Entry.Files(new[] { path }), RawClipboard.Entry.DropEffectCopy() }, 1000);
            if (err == null) return;
            Log.Info("Direct clipboard write failed, trying OLE: " + err);
            var data = new DataObject();
            data.SetFileDropList(new StringCollection { path });
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)), false); // DROPEFFECT_COPY
            Set(data);
        }

        /// <summary>Name of the process that held the clipboard during the last failed write.</summary>
        internal static string LastBusyHolder { get; private set; }

        // WPF's SetDataObject already retries OleSetClipboard/OleFlushClipboard for about
        // a second each, so a fixed outer retry count could block for 20 s while another
        // process keeps the clipboard open. Bound the total wait instead.
        // UI-thread callers get a short budget; the screenshot copy thread can wait longer.
        static bool Set(DataObject data) => Set(data, 1500);

        static bool Set(DataObject data, int budgetMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Exception last = null;
            string holder = null;
            int attempts = 0;
            do
            {
                attempts++;
                try { WpfClipboard.SetDataObject(data, true); return true; }
                catch (Exception ex)
                {
                    last = ex;
                    holder ??= ClipboardHolder();
                    Thread.Sleep(50);
                }
            } while (sw.ElapsedMilliseconds < budgetMs);
            LastBusyHolder = holder ?? ClipboardHolder();
            int hr = last is System.Runtime.InteropServices.ExternalException ee ? ee.ErrorCode : last?.HResult ?? 0;
            Log.Info($"Could not write to the clipboard after {attempts} attempts / {sw.ElapsedMilliseconds} ms; " +
                     $"hr=0x{hr:X8}; held open by {LastBusyHolder ?? "unknown"}; {last?.GetType().Name}: {last?.Message}");
            return false;
        }

        static string ClipboardHolder()
        {
            try
            {
                IntPtr hwnd = Native.GetOpenClipboardWindow();
                if (hwnd == IntPtr.Zero) return null;
                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0) return null;
                if (pid == (uint)Environment.ProcessId) return "Stash (pid " + pid + ")";
                string exe = Native.GetProcessPath(pid);
                return (exe != null ? Path.GetFileName(exe) : "?") + " (pid " + pid + ")";
            }
            catch { return null; }
        }
    }

    internal sealed class ClipboardBusyException : InvalidOperationException
    {
        public ClipItem Item { get; }
        public string Holder { get; }
        public ClipboardBusyException(ClipItem item, string holder)
            : base("Clipboard is busy" + (holder != null ? " (held open by " + holder + ")" : "")) { Item = item; Holder = holder; }
    }
}
