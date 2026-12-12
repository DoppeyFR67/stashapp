using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Forms = System.Windows.Forms;

namespace Stash
{
    internal sealed class Tray : IDisposable
    {
        readonly Forms.NotifyIcon icon;
        TrayMenu menu;

        public Tray()
        {
            icon = new Forms.NotifyIcon
            {
                Icon = AppIcon.CreateTrayIcon(),
                Text = "Stash  ·  Win+V clipboard  ·  Win+Shift+S capture",
                Visible = true,
            };
            icon.MouseUp += (s, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left) App.ToggleHistory(IntPtr.Zero);
                else if (e.Button == Forms.MouseButtons.Right) (menu ??= new TrayMenu()).ShowAtCursor();
            };
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
        }
    }

    internal static class AppIcon
    {
        public static Icon CreateTrayIcon()
        {
            int size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
            using var bmp = Render(size);
            return Icon.FromHandle(bmp.GetHicon());
        }

        // Segoe Fluent Icons ships only with Windows 11; Windows 10 has the same glyph in Segoe MDL2 Assets.
        // GDI+ silently substitutes a text font for a missing family, which would draw a box instead.
        static string IconFontName()
        {
            try { using var f = new FontFamily("Segoe Fluent Icons"); return f.Name; }
            catch (ArgumentException) { return "Segoe MDL2 Assets"; }
        }

        /// <summary>Rounded accent tile with the clipboard glyph, matching the in-app header.</summary>
        public static Bitmap Render(int size)
        {
            var light = Theme.AccentLight;
            var accent = Theme.Accent;
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            var rect = new RectangleF(0.5f, 0.5f, size - 1f, size - 1f);
            float r = size * 0.3f;
            using var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, r, r, 180, 90);
            path.AddArc(rect.Right - r, rect.Y, r, r, 270, 90);
            path.AddArc(rect.Right - r, rect.Bottom - r, r, r, 0, 90);
            path.AddArc(rect.X, rect.Bottom - r, r, r, 90, 90);
            path.CloseFigure();
            using (var fill = new LinearGradientBrush(rect, Color.FromArgb(light.R, light.G, light.B), Color.FromArgb(accent.R, accent.G, accent.B), 60f))
                g.FillPath(fill, path);
            using var font = new Font(IconFontName(), size * 0.56f, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var glyph = new SolidBrush(Color.FromArgb(235, 18, 18, 18));
            g.DrawString("", font, glyph, new RectangleF(0, size * 0.04f, size, size), sf);
            return bmp;
        }
    }
}
