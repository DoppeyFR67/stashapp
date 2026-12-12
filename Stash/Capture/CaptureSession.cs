using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Stash.Clipboard;

namespace Stash.Capture
{
    /// <summary>One Win+Shift+S: freezes every monitor, lets the user pick a region, then copies, saves or records it.</summary>
    public sealed class CaptureSession
    {
        public static CaptureSession Current { get; private set; }
        public static ScreenRecording Recording { get; set; }
        static Task<ClipItem> copyWork;
        static bool captureAgain;

        readonly List<OverlayWindow> overlays = new List<OverlayWindow>();
        bool closed;

        public List<Int32Rect> Windows { get; private set; }
        public OverlayWindow SelectionOwner { get; set; }

        public static void Toggle()
        {
            if (copyWork != null) { captureAgain = true; return; }
            if (Recording != null)
            {
                Recording.Stop();
                return;
            }
            if (Current != null)
            {
                Current.Close();
                return;
            }
            try
            {
                Current = new CaptureSession();
                Current.Open();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "starting capture");
                Current?.Close();
            }
        }

        void Open()
        {
            Windows = WindowFinder.Snapshot();
            var shots = ScreenMonitor.All().Select(m => (monitor: m, shot: ScreenGrabber.CaptureMonitor(m))).ToList();
            foreach (var (monitor, shot) in shots) overlays.Add(new OverlayWindow(this, monitor, shot));
            foreach (var o in overlays) o.Show();

            Native.GetCursorPos(out var c);
            var active = overlays.FirstOrDefault(o => o.Monitor.Contains(c.X, c.Y)) ?? overlays[0];
            active.Activate();
            Native.SetForegroundWindow(active.Handle);
            active.Focus();
        }

        public void ClearOthers(OverlayWindow keep)
        {
            foreach (var o in overlays)
                if (o != keep && o.HasSelection) o.ResetSelection();
            if (SelectionOwner != keep) SelectionOwner = null;
        }

        public void HandleKey(OverlayWindow from, KeyEventArgs e)
        {
            if (from.IsEditingText) return;
            var owner = SelectionOwner;
            var mods = Keyboard.Modifiers;
            bool ctrl = mods == ModifierKeys.Control;
            switch (e.Key)
            {
                case Key.Escape:
                    Close();
                    e.Handled = true;
                    return;
                case Key.C when ctrl:
                case Key.Enter:
                    if (owner != null) Copy(owner);
                    e.Handled = true;
                    return;
                case Key.S when ctrl:
                    if (owner != null) Save(owner);
                    e.Handled = true;
                    return;
                case Key.Z when ctrl:
                    owner?.Undo();
                    e.Handled = true;
                    return;
            }
            if (owner != null && mods == ModifierKeys.None && owner.HandleToolKey(e.Key)) e.Handled = true;
        }

        public async void Copy(OverlayWindow o)
        {
            if (!o.HasSelection || copyWork != null) return;
            var bmp = o.RenderSelection();
            Close();
            var preview = BitmapTools.Preview(bmp);
            copyWork = ClipboardWriter.CopyImageAsync(bmp);
            var work = copyWork;
            try { await work; }
            catch { /* FinishCopy reports failure and also handles shutdown. */ }
            if (!ReferenceEquals(copyWork, work)) return;
            var item = FinishCopy(out var busy);
            if (item != null && busy == null)
                Toast.Show("Copied to clipboard", $"Screenshot  ·  {item.ImageWidth} × {item.ImageHeight}", preview);
            else if (item != null)
                Toast.Show("Clipboard busy, saved to history",
                    busy.Holder != null ? $"Held open by {busy.Holder}. Copy it from history (Win+V)." : "Copy it from history (Win+V).", preview);
            else Toast.Show("Screenshot copy failed", "Check stash.log for details", null);
            if (captureAgain) { captureAgain = false; Toggle(); }
        }

        public static ClipItem FinishCopy() => FinishCopy(out _);

        static ClipItem FinishCopy(out ClipboardBusyException busy)
        {
            busy = null;
            var work = copyWork;
            copyWork = null;
            if (work == null) return null;
            try { return App.Store.AddPreparedImage(work.GetAwaiter().GetResult()); }
            catch (ClipboardBusyException ex)
            {
                busy = ex;
                Log.Info("Screenshot kept in history only: " + ex.Message);
                try { return App.Store.AddPreparedImage(ex.Item); }
                catch (Exception inner) { Log.Error(inner, "saving screenshot to history"); return null; }
            }
            catch (Exception ex) { Log.Error(ex, "copying screenshot"); return null; }
        }

        public void Save(OverlayWindow o)
        {
            if (!o.HasSelection) return;
            var bmp = o.RenderSelection();
            Close();
            Directory.CreateDirectory(Paths.Captures);
            var dlg = new SaveFileDialog
            {
                Title = "Save screenshot",
                Filter = "PNG image|*.png|JPEG image|*.jpg",
                FileName = $"Screenshot {DateTime.Now:yyyy-MM-dd HHmmss}.png",
                InitialDirectory = Paths.Captures,
            };
            if (dlg.ShowDialog() != true) return;
            BitmapEncoder enc = dlg.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                ? new JpegBitmapEncoder { QualityLevel = 92 }
                : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(dlg.FileName)) enc.Save(fs);
            Toast.Show("Screenshot saved", Path.GetFileName(dlg.FileName), bmp);
        }

        public void Record(OverlayWindow o, bool video = false)
        {
            if (!o.HasSelection) return;
            var s = o.Selection;
            var region = new Int32Rect(o.Monitor.Bounds.X + s.X, o.Monitor.Bounds.Y + s.Y, s.Width, s.Height);
            Close();
            Recording = new ScreenRecording(region, video);
            Recording.Start();
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            foreach (var o in overlays) o.Close();
            overlays.Clear();
            SelectionOwner = null;
            if (Current == this) Current = null;
        }
    }
}
