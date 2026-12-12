using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Stash;
using Stash.Clipboard;
using Stash.Gif;

internal static class MemoryChecks
{
    public static void Run()
    {
        Hashing();
        Thumbnails();
        Recording();
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void Hashing()
    {
        foreach (var text in new[] { "", "hello Ω 😀", new string('a', 4095) + "😀", "bad\ud800surrogate", new string('x', 1_000_000) })
            Check(HistoryStore.ShaText(text) == HistoryStore.Sha(Encoding.UTF8.GetBytes(text)), "Chunked UTF-8 hash changed deduplication");
        var large = new string('x', 10_000_000);
        HistoryStore.ShaText(large);
        long before = GC.GetAllocatedBytesForCurrentThread();
        HistoryStore.ShaText(large);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 4096, "Hash allocated a full clipboard copy");
        Console.WriteLine($"Hashing a 10M-character clipboard entry: {allocated:N0} bytes allocated (previous UTF-8 copy alone: 10,000,024 bytes).");
    }

    static void Thumbnails()
    {
        string image = Path.Combine(Paths.Images, "synthetic-preview.png");
        WritePng(image, 640, 300);
        var evicted = LoadThumbnail(image);
        for (int i = 0; i < 100; i++)
        {
            string path = Path.Combine(Paths.Images, "preview-" + i + ".png");
            File.Copy(image, path);
            var item = new ClipItem { Kind = ClipKind.Image, ImageFile = Path.GetFileName(path) };
            Check(item.Thumbnail != null, "Thumbnail failed");
            Check(ThumbnailCache.CachedBytes <= ThumbnailCache.MaxBytes, "Thumbnail cache exceeded budget");
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(!evicted.IsAlive, "Evicted bitmap retained by the history item/cache");
        var tall = Path.Combine(Paths.Images, "tall.png");
        WritePng(tall, 10, 10000);
        var thumb = ThumbnailCache.Get(tall);
        Check(thumb.PixelWidth <= 640 && thumb.PixelHeight <= 300, "Tall thumbnail exceeds bounds");
        Check(ReferenceEquals(thumb, ThumbnailCache.Get(tall)), "Recent thumbnail decoded repeatedly");
        ThumbnailCache.Remove(tall);
        Check(!ReferenceEquals(thumb, ThumbnailCache.Get(tall)), "Deleted image kept stale cached pixels");
        Console.WriteLine($"100 decoded previews: cache {ThumbnailCache.CachedBytes / 1048576.0:F2} MiB / 8 MiB cap; previous item-owned pixels: 73.24 MiB. Tall image capped at {thumb.PixelWidth}x{thumb.PixelHeight}.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference LoadThumbnail(string path)
    {
        var item = new ClipItem { Kind = ClipKind.Image, ImageFile = Path.GetFileName(path) };
        return new WeakReference(item.Thumbnail);
    }

    static void WritePng(string path, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    static void Recording()
    {
        string output = Path.Combine(Paths.Data, "synthetic.gif");
        var recorder = new GifRecorder(new Int32Rect(0, 0, 32, 32), output, 60);
        recorder.Start();
        var pool = PoolReference(recorder);
        Thread.Sleep(120);
        Check(Finish(recorder) == output, "GIF did not complete");
        using (var stream = File.OpenRead(output))
        {
            var gif = new GifBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Check(gif.Frames.Count > 0 && gif.Frames[0].PixelWidth == 32, "GIF cannot be decoded");
        }
        Released(recorder, pool);

        // The tiny, high-FPS queue exercises cancellation under backpressure.
        recorder = new GifRecorder(new Int32Rect(0, 0, 128, 128), output, 10000);
        recorder.Start();
        pool = PoolReference(recorder);
        Thread.Sleep(80);
        recorder.Cancel();
        Check(Finish(recorder) == null && !File.Exists(output), "Cancelled GIF was retained");
        Released(recorder, pool);

        recorder = new GifRecorder(new Int32Rect(0, 0, 32, 32), Path.Combine(Paths.Data, "missing-directory", "fail.gif"), 10000);
        recorder.Start();
        Check(Finish(recorder) == null, "Encoder failure was not returned");
        Check(Log.Errors.TryDequeue(out var error) && error.Contains("GIF encode"), "Encoder failure not logged");
        Check(typeof(GifRecorder).GetField("buffers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(recorder) == null, "Failed recording retained pool");
        Console.WriteLine("PASS: synthetic GIF decodes; stop/cancel/encoder-failure finish without a stuck producer and release the recording pool.");
    }

    static string Finish(GifRecorder recorder)
    {
        var task = recorder.StopAsync();
        Check(task.Wait(TimeSpan.FromSeconds(10)), "Recording hung during cleanup");
        return task.Result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference PoolReference(GifRecorder recorder) => new(typeof(GifRecorder).GetField("buffers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(recorder));

    static void Released(GifRecorder recorder, WeakReference pool)
    {
        Check(typeof(GifRecorder).GetField("buffers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(recorder) == null, "Recorder retained frame pool");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(!pool.IsAlive, "Recording pool is still rooted after completion");
    }
}

namespace Stash.Capture
{
    // Compile the production recorder/encoder against synthetic pixels, never the screen.
    internal sealed class ScreenGrabber : IDisposable
    {
        readonly Int32Rect region;
        int frame;
        public ScreenGrabber(Int32Rect region) => this.region = region;
        public int ByteCount => region.Width * region.Height * 4;
        public void Grab(byte[] buffer, bool cursor)
        {
            frame++;
            for (int i = 0; i < ByteCount; i += 4)
            {
                buffer[i] = (byte)(i + frame);
                buffer[i + 1] = (byte)(frame * 3);
                buffer[i + 2] = (byte)(i / 4);
                buffer[i + 3] = 255;
            }
        }
        public void Dispose() { }
    }
}
