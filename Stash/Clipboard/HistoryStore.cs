using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Stash.Clipboard
{
    public sealed class ImageData
    {
        public byte[] Pixels; public int Width, Height; public string Hash;
        public int Stride => Width * 4;
    }

    public sealed class HistoryStore
    {
        public const int MaxItems = 500;
        public ObservableCollection<ClipItem> Items { get; } = new();
        readonly DispatcherTimer saveTimer;
        Task saveTask = Task.CompletedTask;
        long revision, savedRevision = -1;

        HistoryStore()
        {
            saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            saveTimer.Tick += (s, e) => { saveTimer.Stop(); SaveInBackground(); };
        }

        public static HistoryStore Load()
        {
            var store = new HistoryStore();
            try
            {
                if (File.Exists(Paths.History))
                {
                    using var stream = File.OpenRead(Paths.History);
                    var items = JsonSerializer.Deserialize<List<ClipItem>>(stream);
                    if (items != null) foreach (var i in items) store.Items.Add(i);
                    store.savedRevision = 0;
                }
            }
            catch (Exception ex) { Log.Error(ex, "loading history"); }
            return store;
        }

        public void AddText(string text, string html, string rtf, string app, string exe)
        {
            if (Items.Count > 0 && Items[0].Kind == ClipKind.Text && string.Equals(Items[0].Text, text, StringComparison.Ordinal))
            {
                Touch(Items[0].Hash);
                return;
            }
            string hash = "T" + ShaText(text);
            if (Touch(hash)) return;
            Insert(new ClipItem
            {
                Kind = ClipKind.Text, Text = text,
                Html = html?.Length <= 2_000_000 ? html : null,
                Rtf = rtf?.Length <= 2_000_000 ? rtf : null,
                Hash = hash, SourceApp = app, SourceExe = exe,
            });
        }

        public void AddFiles(string[] files, string app, string exe)
        {
            string hash = "F" + Sha(Encoding.UTF8.GetBytes(string.Join("|", files)));
            if (Touch(hash)) return;
            Insert(new ClipItem { Kind = ClipKind.Files, Files = files.ToList(), Hash = hash, SourceApp = app, SourceExe = exe });
        }

        // Runs on a worker. Only the small metadata object returns to the UI thread.
        public static ClipItem PrepareImage(ImageData img, string app, string exe)
        {
            var item = new ClipItem { Kind = ClipKind.Image, ImageWidth = img.Width, ImageHeight = img.Height, Hash = img.Hash, SourceApp = app, SourceExe = exe };
            item.ImageFile = item.Id + ".png";
            var bmp = BitmapSource.Create(img.Width, img.Height, 96, 96, PixelFormats.Bgra32, null, img.Pixels, img.Stride);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            string path = Path.Combine(Paths.Images, item.ImageFile);
            try
            {
                using (var fs = File.Create(path)) enc.Save(fs);
                return item;
            }
            catch
            {
                try { File.Delete(path); } catch { }
                throw;
            }
        }

        public ClipItem AddPreparedImage(ClipItem item)
        {
            if (Touch(item.Hash))
            {
                DeleteFiles(item);
                return Items[0];
            }
            Insert(item);
            return item;
        }

        // Copying something that's already in the history moves it back to the top.
        bool Touch(string hash)
        {
            for (int index = 0; index < Items.Count; index++)
            {
                var existing = Items[index];
                if (existing.Hash != hash) continue;
                existing.Created = DateTime.Now;
                existing.RefreshTime();
                if (index > 0) Items.Move(index, 0);
                ScheduleSave();
                return true;
            }
            return false;
        }

        void Insert(ClipItem item)
        {
            Items.Insert(0, item);
            int unpinned = 0;
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i].Pinned || ++unpinned <= MaxItems) continue;
                var expired = Items[i];
                Items.RemoveAt(i--);
                DeleteFiles(expired);
            }
            ScheduleSave();
        }

        public void Remove(ClipItem item)
        {
            Items.Remove(item);
            DeleteFiles(item);
            ScheduleSave();
        }

        public void TogglePin(ClipItem item)
        {
            item.Pinned = !item.Pinned;
            ScheduleSave();
        }

        public void ClearUnpinned()
        {
            for (int index = Items.Count - 1; index >= 0; index--)
            {
                var item = Items[index];
                if (item.Pinned) continue;
                Items.RemoveAt(index);
                DeleteFiles(item);
            }
            ScheduleSave();
        }

        static void DeleteFiles(ClipItem item)
        {
            if (item.Kind != ClipKind.Image || string.IsNullOrEmpty(item.ImageFile)) return;
            string path = Path.Combine(Paths.Images, item.ImageFile);
            ThumbnailCache.Remove(path);
            try { File.Delete(path); } catch { }
        }

        public void ScheduleSave()
        {
            revision++;
            saveTimer.Stop();
            saveTimer.Start();
        }

        public void SaveNow()
        {
            saveTimer.Stop();
            // Finish an older write before the final shutdown snapshot replaces it.
            saveTask.GetAwaiter().GetResult();
            if (Volatile.Read(ref savedRevision) == revision) return;
            if (SaveSnapshot(Items)) Volatile.Write(ref savedRevision, revision);
        }

        void SaveInBackground()
        {
            if (!saveTask.IsCompleted)
            {
                saveTimer.Start();
                return;
            }
            // Pin/time changes stay on the UI thread; the writer gets stable values.
            var snapshot = Items.Select(item => item.Snapshot()).ToArray();
            long snapshotRevision = revision;
            saveTask = Task.Run(() =>
            {
                if (SaveSnapshot(snapshot)) Volatile.Write(ref savedRevision, snapshotRevision);
            });
        }

        static bool SaveSnapshot(IEnumerable<ClipItem> items)
        {
            try
            {
                string tmp = Paths.History + ".tmp";
                using (var stream = File.Create(tmp)) JsonSerializer.Serialize(stream, items);
                File.Move(tmp, Paths.History, true);
                return true;
            }
            catch (Exception ex) { Log.Error(ex, "saving history"); }
            return false;
        }

        internal static string ShaText(string text)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var encoder = Encoding.UTF8.GetEncoder();
            Span<byte> buffer = stackalloc byte[4096];
            ReadOnlySpan<char> remaining = text.AsSpan();
            bool completed;
            do
            {
                encoder.Convert(remaining, buffer, true, out int consumed, out int written, out completed);
                hash.AppendData(buffer[..written]);
                remaining = remaining[consumed..];
            } while (!completed);
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        public static string Sha(byte[] data) => Convert.ToHexString(SHA1.HashData(data));
    }

    internal static class AppIcons
    {
        static readonly Dictionary<string, ImageSource> icons = new(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);

        public static ImageSource Get(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return null;
            if (icons.TryGetValue(exe, out var cached)) return cached;
            ImageSource img = null;
            try
            {
                if (File.Exists(exe))
                {
                    using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                    if (icon != null)
                    {
                        var bs = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        bs.Freeze();
                        img = bs;
                    }
                }
            }
            catch { }
            icons[exe] = img;
            return img;
        }

        public static string FriendlyName(string exe)
        {
            if (names.TryGetValue(exe, out var n)) return n;
            string name = null;
            try { name = FileVersionInfo.GetVersionInfo(exe).FileDescription?.Trim(); } catch { }
            if (string.IsNullOrWhiteSpace(name) || name.Length > 32) name = Path.GetFileNameWithoutExtension(exe);
            return names[exe] = name;
        }
    }
}
