using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Stash.Clipboard
{
    public enum ClipKind { Text, Image, Files }

    public sealed class ClipItem : INotifyPropertyChanged
    {
        static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };
        static readonly Regex HexColor = new(@"^#?([0-9a-fA-F]{6}|[0-9a-fA-F]{3})$", RegexOptions.Compiled);

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public ClipKind Kind { get; set; }
        public string Text { get; set; }
        public string Html { get; set; }
        public string Rtf { get; set; }
        public string ImageFile { get; set; }
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public List<string> Files { get; set; }
        public DateTime Created { get; set; } = DateTime.Now;
        public string SourceApp { get; set; }
        public string SourceExe { get; set; }
        public string Hash { get; set; }

        bool pinned;
        public bool Pinned
        {
            get => pinned;
            set { pinned = value; Notify(nameof(Pinned)); Notify(nameof(PinGlyph)); Notify(nameof(PinTip)); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        public void RefreshTime() => Notify(nameof(Meta));
        internal ClipItem Snapshot() => (ClipItem)MemberwiseClone();

        // ---- view helpers -------------------------------------------------

        [JsonIgnore] public bool IsText => Kind == ClipKind.Text;
        [JsonIgnore] public bool HasThumbnail => Kind == ClipKind.Image || (Kind == ClipKind.Files && Files?.Count == 1 && ImageExtensions.Contains(Path.GetExtension(Files[0])));
        [JsonIgnore] public bool ShowFiles => Kind == ClipKind.Files && !HasThumbnail;
        [JsonIgnore] public string PinGlyph => Pinned ? "" : "";
        [JsonIgnore] public string PinTip => Pinned ? "Unpin  (Ctrl+P)" : "Pin  (Ctrl+P)";

        string preview;
        [JsonIgnore]
        public string Preview
        {
            get
            {
                if (preview != null || Text == null) return preview;
                var t = Text.Length > 600 ? Text.Substring(0, 600) : Text;
                var lines = t.Replace("\r\n", "\n").Replace('\t', ' ').Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Take(4);
                return preview = string.Join("\n", lines).Trim();
            }
        }

        [JsonIgnore] public bool IsLink => IsText && Text.Length < 2000 && !Text.Trim().Contains(' ') && Uri.TryCreate(Text.Trim(), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https");

        [JsonIgnore] public bool HasSwatch => IsText && Text.Length <= 8 && HexColor.IsMatch(Text.Trim());

        [JsonIgnore]
        public Brush Swatch
        {
            get
            {
                if (!HasSwatch) return null;
                try
                {
                    var hex = Text.Trim().TrimStart('#');
                    if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));
                    var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
                    b.Freeze();
                    return b;
                }
                catch { return null; }
            }
        }

        [JsonIgnore]
        public ImageSource Thumbnail
        {
            get
            {
                if (!HasThumbnail) return null;
                string path = Kind == ClipKind.Image ? Path.Combine(Paths.Images, ImageFile ?? "") : Files?.FirstOrDefault();
                return ThumbnailCache.Get(path);
            }
        }

        [JsonIgnore] public string Badge => Kind == ClipKind.Files && Files?.Count == 1 && Path.GetExtension(Files[0]).Equals(".gif", StringComparison.OrdinalIgnoreCase) ? "GIF" : null;
        [JsonIgnore] public bool HasBadge => Badge != null;

        [JsonIgnore] public ImageSource AppIcon => AppIcons.Get(SourceExe);
        [JsonIgnore] public bool HasAppIcon => AppIcon != null;

        [JsonIgnore]
        public string Meta
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(SourceApp)) parts.Add(SourceApp);
                parts.Add(Format.Ago(Created));
                if (Kind == ClipKind.Image && ImageWidth > 0) parts.Add($"{ImageWidth} × {ImageHeight}");
                if (IsText && Text.Length > 600) parts.Add($"{Text.Length:N0} chars");
                return string.Join("  ·  ", parts);
            }
        }

        [JsonIgnore] public string FileGlyph => Files?.Count == 1 && Directory.Exists(Files[0]) ? "" : "";

        [JsonIgnore]
        public string FilesTitle => Files == null ? "" : Files.Count == 1 ? Path.GetFileName(Files[0].TrimEnd('\\')) : $"{Files.Count} items";

        [JsonIgnore]
        public string FilesSubtitle => Files == null ? "" : Files.Count == 1 ? Path.GetDirectoryName(Files[0]) : string.Join(", ", Files.Take(3).Select(f => Path.GetFileName(f.TrimEnd('\\')))) + (Files.Count > 3 ? "…" : "");

        public bool MatchesSearch(string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            if (SourceApp?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) return true;
            if (Kind == ClipKind.Files)
            {
                if (Files != null)
                    foreach (var file in Files)
                        if (file.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            return Kind switch
            {
                ClipKind.Text => Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true,
                _ => "image screenshot picture".Contains(query, StringComparison.OrdinalIgnoreCase),
            };
        }

        [JsonIgnore]
        public string ShortLabel => Kind switch
        {
            ClipKind.Text => Preview?.Split('\n')[0] is string s && s.Length > 60 ? s.Substring(0, 60) + "…" : Preview?.Split('\n')[0],
            ClipKind.Image => $"Image · {ImageWidth} × {ImageHeight}",
            _ => FilesTitle,
        };
    }

    // Visible Image controls own their current bitmap; history items never retain decoded pixels.
    internal static class ThumbnailCache
    {
        internal const long MaxBytes = 8 * 1024 * 1024;
        static readonly Dictionary<string, LinkedListNode<(string Path, BitmapSource Image, long Bytes)>> entries = new(StringComparer.OrdinalIgnoreCase);
        static readonly LinkedList<(string Path, BitmapSource Image, long Bytes)> recent = new();
        internal static long CachedBytes { get; private set; }

        public static BitmapSource Get(string path)
        {
            if (path == null) return null;
            if (entries.TryGetValue(path, out var hit))
            {
                recent.Remove(hit);
                recent.AddFirst(hit);
                return hit.Value.Image;
            }
            try
            {
                using var stream = File.OpenRead(path);
                var header = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                double scale = Math.Min(1, Math.Min(640.0 / header.PixelWidth, 300.0 / header.PixelHeight));
                int width = Math.Max(1, (int)(header.PixelWidth * scale));
                int height = Math.Max(1, (int)(header.PixelHeight * scale));
                stream.Position = 0;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = stream;
                bmp.DecodePixelWidth = width;
                bmp.DecodePixelHeight = height;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.EndInit();
                bmp.Freeze();
                long bytes = (long)bmp.PixelWidth * bmp.PixelHeight * Math.Max(4, (bmp.Format.BitsPerPixel + 7) / 8);
                if (bytes > MaxBytes) return bmp;
                while ((CachedBytes + bytes > MaxBytes || entries.Count >= 32) && recent.Last != null)
                    Remove(recent.Last.Value.Path);
                var node = recent.AddFirst((path, (BitmapSource)bmp, bytes));
                entries.Add(path, node);
                CachedBytes += bytes;
                return bmp;
            }
            catch { return null; }
        }

        public static void Remove(string path)
        {
            if (!entries.Remove(path, out var node)) return;
            recent.Remove(node);
            CachedBytes -= node.Value.Bytes;
        }
    }
}
