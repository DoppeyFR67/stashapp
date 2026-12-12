using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Stash.Capture
{
    internal static class BitmapTools
    {
        // CroppedBitmap keeps its entire source alive, even for a tiny selection.
        public static BitmapSource CopyRegion(BitmapSource source, Int32Rect region)
        {
            int stride = checked((region.Width * source.Format.BitsPerPixel + 7) / 8);
            var pixels = new byte[checked(stride * region.Height)];
            source.CopyPixels(region, pixels, stride, 0);
            var copy = BitmapSource.Create(region.Width, region.Height, source.DpiX, source.DpiY,
                source.Format, source.Palette, pixels, stride);
            copy.Freeze();
            return copy;
        }

        public static BitmapSource Preview(ImageSource source)
        {
            double scale = Math.Min(1, Math.Min(128 / source.Width, 88 / source.Height));
            int width = Math.Max(1, (int)Math.Ceiling(source.Width * scale));
            int height = Math.Max(1, (int)Math.Ceiling(source.Height * scale));
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen()) drawing.DrawImage(source, new Rect(0, 0, width, height));
            var preview = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            preview.Render(visual);
            preview.Freeze();
            return preview;
        }
    }
}
