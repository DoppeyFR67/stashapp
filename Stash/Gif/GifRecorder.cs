using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Stash.Capture;

namespace Stash.Gif
{
    /// <summary>Captures a screen region on one thread and encodes it to GIF on another.</summary>
    internal sealed class GifRecorder : IRecorder
    {
        readonly Int32Rect region;
        readonly string path;
        readonly int fps;
        readonly Stopwatch clock = new Stopwatch();
        readonly TaskCompletionSource<string> done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockingCollection<Frame> queue;
        ArrayPool<byte> buffers;
        Thread captureThread;
        volatile bool stopRequested, cancelled;

        readonly record struct Frame(byte[] Pixels, long Ms);

        public GifRecorder(Int32Rect region, string path, int fps)
        {
            this.region = region;
            this.path = path;
            this.fps = fps;
        }

        public TimeSpan Elapsed => clock.Elapsed;

        public void Start()
        {
            long frameBytes = (long)region.Width * region.Height * 4;
            // Include the producer, pending frame and encoder in the buffer budget.
            long rentedBytes = BitOperations.RoundUpToPowerOf2((uint)frameBytes);
            int capacity = (int)Math.Clamp(32L * 1024 * 1024 / Math.Max(1, rentedBytes) - 3, 1, 8);
            queue = new BlockingCollection<Frame>(capacity);
            buffers = ArrayPool<byte>.Create(checked((int)frameBytes), capacity + 3);
            clock.Start();
            captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "GIF capture" };
            captureThread.Start();
            new Thread(EncodeLoop) { IsBackground = true, Name = "GIF encode" }.Start();
        }

        public Task<string> StopAsync()
        {
            stopRequested = true;
            return done.Task;
        }

        public void Cancel()
        {
            cancelled = true;
            stopRequested = true;
        }

        void CaptureLoop()
        {
            Native.timeBeginPeriod(1);
            try
            {
                using var grabber = new ScreenGrabber(region);
                double interval = 1000.0 / fps, next = 0;
                while (!stopRequested)
                {
                    long t = clock.ElapsedMilliseconds;
                    var buf = buffers.Rent(grabber.ByteCount);
                    bool queued = false;
                    try
                    {
                        grabber.Grab(buf, true);
                        while (!stopRequested && !(queued = queue.TryAdd(new Frame(buf, t), 50))) { }
                    }
                    finally
                    {
                        if (!queued) buffers.Return(buf);
                    }
                    next += interval;
                    double wait = next - clock.Elapsed.TotalMilliseconds;
                    if (wait > 0) Thread.Sleep((int)Math.Ceiling(wait));
                    else next = clock.Elapsed.TotalMilliseconds;
                }
            }
            catch (Exception ex) { cancelled = true; Log.Error(ex, "GIF capture"); }
            finally
            {
                queue.CompleteAdding();
                Native.timeEndPeriod(1);
            }
        }

        void EncodeLoop()
        {
            Frame? pending = null;
            string result = null;
            try
            {
                double carry = 0;
                using (var writer = new GifWriter(path, region.Width, region.Height))
                {
                    foreach (var f in queue.GetConsumingEnumerable())
                    {
                        if (cancelled) { buffers.Return(f.Pixels); continue; }
                        if (pending is Frame p)
                        {
                            pending = null;
                            try { Write(writer, p, f.Ms - p.Ms, ref carry); }
                            catch { buffers.Return(f.Pixels); throw; }
                        }
                        pending = f;
                    }
                    if (!cancelled && pending is Frame last)
                    {
                        pending = null;
                        Write(writer, last, (long)(1000.0 / fps), ref carry);
                    }
                }
                if (!cancelled) result = path;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GIF encode");
            }
            finally
            {
                stopRequested = true;
                captureThread.Join();
                if (pending is Frame remaining) buffers.Return(remaining.Pixels);
                while (queue.TryTake(out var remainingFrame)) buffers.Return(remainingFrame.Pixels);
                queue.Dispose();
                queue = null;
                // A recording owns its pool. Finished frames must not stay in the shared pool.
                buffers = null;
                clock.Stop();
                if (result == null) { try { File.Delete(path); } catch { } }
                done.TrySetResult(result);
            }
        }

        // GIF delays are in centiseconds; carry the rounding error so playback keeps real time.
        void Write(GifWriter writer, Frame f, long ms, ref double carry)
        {
            double exact = ms / 10.0 + carry;
            int cs = Math.Max(2, (int)Math.Round(exact));
            carry = exact - cs;
            try { writer.AddFrame(f.Pixels, cs); }
            finally { buffers.Return(f.Pixels); }
        }
    }
}
