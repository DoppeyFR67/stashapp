extern alias app;

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Stash.Clipboard;

internal static class ScreenshotChecks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run()
    {
        var refs = new System.Collections.Generic.List<WeakReference>();
        var outputs = new System.Collections.Generic.List<BitmapSource>();
        for (int i = 0; i < 20; i++)
        {
            var (output, original, pixels, overlay, toast) = Capture();
            outputs.Add(output);
            refs.AddRange(new[] { original, pixels, overlay, toast });
        }
        PumpUntil(() => true);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        foreach (var reference in refs) Check(!reference.IsAlive, "Closed screenshot/notification retained a window or full monitor image");
        foreach (var output in outputs)
        {
            var pixel = new byte[4];
            output.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
            Check(output.PixelWidth == 80 && output.PixelHeight == 60 && output.DpiX == 144 && pixel[2] == 123,
                "Detached crop changed pixels, dimensions, or DPI");
        }
        GC.KeepAlive(outputs);
        Pixelation();
        BackgroundImages();
        CopyWorker();
        Console.WriteLine("PASS: 20 capture/close cycles release monitor pixels, overlays, notification timers and images; detached crops preserve pixels/DPI.");
    }

    static void CopyWorker()
    {
        var pixels = new byte[640 * 480 * 4];
        new Random(123).NextBytes(pixels);
        var bitmap = BitmapSource.Create(640, 480, 96, 96, PixelFormats.Bgra32, null, pixels, 640 * 4);
        bitmap.Freeze();
        int uiThread = Environment.CurrentManagedThreadId;
        var task = ClipboardWriter.CopyImageAsync(bitmap, data =>
        {
            Check(Environment.CurrentManagedThreadId != uiThread && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
                "Screenshot copy did not run on a separate STA thread");
            Check(data.GetData(ClipboardWriter.StoredImageFormat) as string == ClipboardWriter.ImageToken, "Missing already-stored marker");
            var stream = (MemoryStream)data.GetData("PNG");
            var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var actual = new byte[pixels.Length];
            decoded.CopyPixels(actual, 640 * 4, 0);
            Check(pixels.AsSpan().SequenceEqual(actual), "Clipboard PNG pixels changed");
            return true;
        });
        PumpUntil(() => task.IsCompleted);
        var item = task.GetAwaiter().GetResult();
        Check(File.Exists(Path.Combine(Stash.Paths.Images, item.ImageFile)), "Successful clipboard copy lost its history file");
        var before = Directory.GetFiles(Stash.Paths.Images).Length;
        var other = BitmapSource.Create(640, 360, 96, 96, PixelFormats.Bgra32, null, System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(pixels, b => (byte)(b ^ 0x5A))), 640 * 4);
        other.Freeze();
        var busy = ClipboardWriter.CopyImageAsync(other, _ => false);
        PumpUntil(() => busy.IsCompleted);
        Check(busy.Exception?.InnerException is ClipboardBusyException be && File.Exists(Path.Combine(Stash.Paths.Images, be.Item.ImageFile)),
            "Busy clipboard lost the screenshot instead of keeping it for history");
        File.Delete(Path.Combine(Stash.Paths.Images, ((ClipboardBusyException)busy.Exception.InnerException).Item.ImageFile));
        var failed = ClipboardWriter.CopyImageAsync(other, _ => throw new InvalidOperationException("boom"));
        PumpUntil(() => failed.IsCompleted);
        Check(failed.IsFaulted && Directory.GetFiles(Stash.Paths.Images).Length == before, "Failed clipboard copy leaked an image file");
        var dib = RawClipboard.Dib(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 1, 2);
        Check(BitConverter.ToInt32(dib, 8) == 2 && dib[40] == 5 && dib[44] == 1, "Direct-write DIB is not bottom-up");
        var drop = RawClipboard.DropFiles(new[] { @"C:\a.txt", @"D:\b" });
        Check(BitConverter.ToInt32(drop, 0) == 20 && BitConverter.ToInt32(drop, 16) == 1 &&
              System.Text.Encoding.Unicode.GetString(drop, 20, drop.Length - 20) == "C:\\a.txt\0D:\\b\0\0", "CF_HDROP layout wrong");
        var rawMarker = new MemoryStream(System.Text.Encoding.Unicode.GetBytes(ClipboardWriter.ImageToken + "\0"));
        Check(ClipboardWriter.IsOwnImage(rawMarker) && ClipboardWriter.IsOwnImage(ClipboardWriter.ImageToken) && !ClipboardWriter.IsOwnImage("other"),
            "Stored-image marker not recognised in both string and raw forms");
        Console.WriteLine("PASS: screenshot copy encodes once on STA worker, supplies exact PNG pixels and stored marker, keeps the image when the clipboard is busy, and cleans up other failures (isolated clipboard sink).");
    }

    static void Pixelation()
    {
        const int width = 80, height = 60;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) pixels[(y * width + x) * 4 + 2] = (byte)(x + y);
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        source.Freeze();
        var overlay = new app::Stash.Capture.OverlayWindow(new app::Stash.Capture.CaptureSession(),
            new app::Stash.Capture.ScreenMonitor { Bounds = new Int32Rect(0, 0, width, height) }, source);
        var root = (FrameworkElement)overlay.FindName("Root");
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        var pixelated = (Image)typeof(app::Stash.Capture.OverlayWindow).GetMethod("Pixelate", Private)
            .Invoke(overlay, new object[] { new Rect(10, 20, 31, 19) });
        var result = (BitmapSource)pixelated.Source;
        var actual = new byte[result.PixelWidth * result.PixelHeight * 4];
        result.CopyPixels(actual, result.PixelWidth * 4, 0);
        // Default block size is 14; include partial blocks at both right and bottom.
        for (int cy = 0; cy < 2; cy++)
            for (int cx = 0; cx < 3; cx++)
            {
                int sum = 0, count = 0;
                for (int y = cy * 14; y < Math.Min(19, (cy + 1) * 14); y++)
                    for (int x = cx * 14; x < Math.Min(31, (cx + 1) * 14); x++) { sum += x + y + 30; count++; }
                Check(actual[(cy * 3 + cx) * 4 + 2] == sum / count, "Strip pixelation changed block average");
            }
        overlay.Close();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (BitmapSource, WeakReference, WeakReference, WeakReference, WeakReference) Capture()
    {
        const int width = 3840, height = 2160;
        var pixels = new byte[width * height * 4];
        pixels[(20 * width + 10) * 4 + 2] = 123;
        var source = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgr32, null, pixels, width * 4);
        source.Freeze();
        var session = new app::Stash.Capture.CaptureSession();
        var monitor = new app::Stash.Capture.ScreenMonitor { Bounds = new Int32Rect(0, 0, width, height), Scale = 1.5 };
        var overlay = new app::Stash.Capture.OverlayWindow(session, monitor, source);
        typeof(app::Stash.Capture.OverlayWindow).GetField("sel", Private).SetValue(overlay, new Int32Rect(10, 20, 80, 60));
        var output = overlay.RenderSelection();
        overlay.Close();
        Check(typeof(app::Stash.Capture.OverlayWindow).GetField("shot", Private).GetValue(overlay) == null,
            "Closed overlay retained screenshot");
        var toast = (Window)Activator.CreateInstance(typeof(app::Stash.Toast), Private, null,
            new object[] { "Synthetic check", "", source }, null);
        var thumbnail = (BitmapSource)((Image)toast.FindName("Thumb")).Source;
        Check(thumbnail.PixelWidth <= 128 && thumbnail.PixelHeight <= 88, "Notification retained a large preview");
        var timer = (DispatcherTimer)typeof(app::Stash.Toast).GetField("hold", Private).GetValue(toast);
        timer.Start(); // Reproduce replacement before the notification's timeout.
        toast.Close();
        Check(!timer.IsEnabled && ((Image)toast.FindName("Thumb")).Source == null, "Closing notification left its timer/image alive");
        return (output, new WeakReference(source), new WeakReference(pixels), new WeakReference(overlay), new WeakReference(toast));
    }

    static void BackgroundImages()
    {
        var store = HistoryStore.Load();
        var pixels = new byte[1920 * 1080 * 4];
        new Random(42).NextBytes(pixels);
        var img = new ImageData { Pixels = pixels, Width = 1920, Height = 1080, Hash = "burst-check" };
        var watch = Stopwatch.StartNew();
        double last = 0, maxGap = 0;
        int ticks = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { double now = watch.Elapsed.TotalMilliseconds; maxGap = Math.Max(maxGap, now - last); last = now; ticks++; };
        timer.Start();
        string firstFile = null;
        for (int i = 0; i < 6; i++)
        {
            var task = Task.Run(() => HistoryStore.PrepareImage(img, "Synthetic", null));
            PumpUntil(() => task.IsCompleted);
            var prepared = task.GetAwaiter().GetResult();
            var preparedPath = Path.Combine(Stash.Paths.Images, prepared.ImageFile);
            var item = store.AddPreparedImage(prepared);
            firstFile ??= item.ImageFile;
            Check(item.ImageFile == firstFile, "Image deduplication failed");
            if (i > 0) Check(!File.Exists(preparedPath), "Duplicate image file leaked");
        }
        timer.Stop();
        Check(ticks >= 5, "PNG encoding blocked the dispatcher");
        using (var stream = File.OpenRead(Path.Combine(Stash.Paths.Images, firstFile)))
        {
            var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var result = new byte[pixels.Length];
            decoded.CopyPixels(result, 1920 * 4, 0);
            Check(pixels.AsSpan().SequenceEqual(result), "Saved PNG pixels differ");
        }
        store.SaveNow();
        Check(HistoryStore.Load().Items[0].ImageFile == firstFile, "Prepared image failed persistence");
        Console.WriteLine($"6 noisy 1080p PNGs: {watch.Elapsed.TotalMilliseconds:F0} ms total; dispatcher ticks={ticks}, max gap={maxGap:F1} ms; duplicate files removed.");
    }

    static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) => { if (done() || watch.Elapsed.TotalSeconds > 20) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Check(done(), "Timed out");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Screenshot: " + message);
    }
}
