using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Threading;
using Stash;
using Stash.Clipboard;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Directory.CreateDirectory(Paths.Images);
        try
        {
            SearchChecks();
            PersistenceChecks();
            MemoryChecks.Run();
            UiChecks.Run();
            if (!Log.Errors.IsEmpty) throw new Exception(string.Join(Environment.NewLine, Log.Errors));
            Console.WriteLine("PASS: search, snapshots, background saves, shutdown ordering, failed-write recovery, and retention.");
        }
        finally { Directory.Delete(Paths.Data, true); }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void SearchChecks()
    {
        var text = new ClipItem { Kind = ClipKind.Text, Text = "Hello world", SourceApp = "Notepad" };
        Check(text.MatchesSearch("WORLD") && text.MatchesSearch("notepad") && text.MatchesSearch(""), "Text/source search");
        Check(!text.MatchesSearch("missing"), "Nonmatching search");
        var files = new ClipItem { Kind = ClipKind.Files, Files = new List<string> { @"C:\one.txt", @"C:\two.png" } };
        Check(files.MatchesSearch("TWO.PNG") && !files.MatchesSearch("missing"), "File search");
        Check(new ClipItem { Kind = ClipKind.Image }.MatchesSearch("SCREENSHOT"), "Image search");
        Check(files.Thumbnail == null && text.Thumbnail == null, "Non-thumbnail entries must not decode files");

        var snapshot = text.Snapshot();
        var savedTime = snapshot.Created;
        text.Pinned = true;
        text.Created = text.Created.AddDays(1);
        Check(!snapshot.Pinned && snapshot.Created == savedTime, "Snapshot changed with live item");

        text.Text = new string('a', 1_000_000) + "needle";
        for (int i = 0; i < 20; i++) text.MatchesSearch("needle");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 200; i++) Check(text.MatchesSearch("needle"), "Large-text search");
        watch.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 4096, $"Search allocated {allocated} bytes");
        Console.WriteLine($"200 searches of 1M-character text: {watch.Elapsed.TotalMilliseconds:F1} ms, {allocated} bytes allocated.");
    }

    static void PersistenceChecks()
    {
        var store = HistoryStore.Load();
        store.AddText("text Ω", "<b>text Ω</b>", @"{\rtf1 text}", "Editor", null);
        var pinned = store.Items[0];
        store.TogglePin(pinned);
        store.AddFiles(new[] { @"C:\synthetic.txt" }, "Explorer", null);
        byte[] pixels = { 0, 0, 255, 255 };
        store.AddPreparedImage(HistoryStore.PrepareImage(new ImageData { Pixels = pixels, Width = 1, Height = 1, Hash = "test-image" }, "Tests", null));
        var imagePath = Path.Combine(Paths.Images, store.Items[0].ImageFile);
        PumpUntil(() => File.Exists(Paths.History));
        var loaded = HistoryStore.Load();
        Check(loaded.Items.Count == 3 && loaded.Items.Single(i => i.Kind == ClipKind.Text).Pinned, "Background round trip");
        Check(loaded.Items.Single(i => i.Kind == ClipKind.Text).Html == "<b>text Ω</b>", "Rich text lost");
        Check(loaded.Items.Single(i => i.Kind == ClipKind.Files).Files[0] == @"C:\synthetic.txt", "Files lost");
        Check(File.Exists(imagePath), "Image not saved");
        store.AddText("text Ω", null, null, "Editor", null);
        Check(store.Items.Count == 3 && ReferenceEquals(store.Items[0], pinned), "Deduplication/order");

        // Exercise shutdown while an older background snapshot is being written.
        var saveField = typeof(HistoryStore).GetField("saveTask", BindingFlags.Instance | BindingFlags.NonPublic);
        var previous = (Task)saveField.GetValue(store);
        for (int i = 0; i < 40; i++)
            store.AddText(new string((char)('a' + i % 26), 500_000) + i, null, null, "Synthetic", null);
        PumpUntil(() => !ReferenceEquals(saveField.GetValue(store), previous));
        store.ClearUnpinned();
        store.AddText("latest at shutdown", null, null, "Tests", null);
        store.SaveNow();
        loaded = HistoryStore.Load();
        Check(loaded.Items.Count == 2 && loaded.Items[0].Text == "latest at shutdown", "Older save overwrote shutdown changes");
        Check(loaded.Items[1].Pinned && !File.Exists(imagePath), "Clear/pin/image cleanup");
        Check(!File.Exists(Paths.History + ".tmp"), "Successful write left temp file");
        var untouchedTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Paths.History, untouchedTime);
        store.SaveNow();
        Check(File.GetLastWriteTimeUtc(Paths.History) == untouchedTime, "Unchanged history was rewritten");

        var original = File.ReadAllBytes(Paths.History);
        using (var locked = new FileStream(Paths.History + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            store.AddText("recover after locked file", null, null, "Tests", null);
            store.SaveNow();
            Check(File.ReadAllBytes(Paths.History).SequenceEqual(original), "Failed save damaged existing history");
        }
        Check(Log.Errors.TryDequeue(out var error) && error.Contains("saving history"), "Failed save was not reported");
        store.SaveNow();
        Check(HistoryStore.Load().Items[0].Text == "recover after locked file", "Write did not recover");

        for (int i = 0; i < 510; i++) store.AddText("retention-" + i, null, null, null, null);
        store.SaveNow();
        loaded = HistoryStore.Load();
        Check(loaded.Items.Count(i => !i.Pinned) == HistoryStore.MaxItems && loaded.Items.Count(i => i.Pinned) == 1, "Retention dropped pinned data");
    }

    static void PumpUntil(Func<bool> condition)
    {
        var frame = new DispatcherFrame();
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) => { if (condition() || watch.Elapsed > TimeSpan.FromSeconds(15)) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Check(condition(), "Timed out waiting for background save");
    }
}

// The linked production code uses synthetic data in a fresh temporary directory only.
namespace Stash
{
    internal static class Paths
    {
        public static readonly string Data = Path.Combine(Path.GetTempPath(), "Stash-performance-tests-" + Guid.NewGuid().ToString("N"));
        public static readonly string Images = Path.Combine(Data, "images");
        public static readonly string History = Path.Combine(Data, "history.json");
    }
    internal static class Log
    {
        public static readonly ConcurrentQueue<string> Errors = new();
        public static void Error(Exception ex, string context) => Errors.Enqueue(context + ": " + ex.Message);
        public static void Info(string message) { }
    }
    internal static class Format
    {
        public static string Ago(DateTime value) => value.ToString("O");
    }
}
