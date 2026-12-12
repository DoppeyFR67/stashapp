using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Stash.Capture
{
    /// <summary>
    /// Where the pointer stick is and what it is doing. The finger pad tracks the cursor exactly; the person holding the stick
    /// stands below the recorded area and follows slowly, so the stick pivots and telescopes like a real one. Taps are direct:
    /// pressing slams the pad down onto the target (seen from above), it stays down while held, and releasing lifts it.
    /// Dragging while it is down draws a line under the finger; every bit of line stays for a second, then slowly fades.
    /// </summary>
    public sealed class PointerStickMotion
    {
        public const double SlamTime = 0.045;   // full hover height to contact
        public const double MinContact = 0.045; // even a quick click stays down long enough for a 30 fps frame
        public const double ImpactLife = 0.3;
        public const double TrailHold = 1.0, TrailFade = 2.0;
        const double LiftTau = 0.045;
        const double DrawAfter = 3, PointSpacing = 1.5; // DIPs: a tap that barely moves leaves no dot

        public Point Tip, Anchor, ImpactAt;
        public double Lift = 1;             // 1 = hovering above the page, 0 = pressed onto it
        public double Presence;             // 0 = put away below the area, 1 = fully out
        public double ImpactAge = double.PositiveInfinity; // seconds since the pad last hit
        public double Clock;                // seconds since Reset; trail points are stamped with it
        public int Taps;
        public readonly List<List<TrailPoint>> Trails = new List<List<TrailPoint>>();

        bool pressed, slamming, down, placed;
        double slamFrom, slamTime, contactTime;
        List<TrailPoint> drawing;

        public bool Down => down;

        public readonly struct TrailPoint
        {
            public readonly Point Position;
            public readonly double Time;
            public TrailPoint(Point position, double time) { Position = position; Time = time; }
        }

        /// <summary>Opacity of a bit of line drawn <paramref name="age"/> seconds ago.</summary>
        public static double TrailAlpha(double age) => age < TrailHold ? 1 : Math.Max(0, 1 - (age - TrailHold) / TrailFade);

        public void Press()
        {
            pressed = true;
            if (slamming || down) return;
            slamming = true;
            slamFrom = Lift;
            slamTime = 0;
        }

        public void Release() => pressed = false;

        public void Reset()
        {
            Presence = 0;
            Lift = 1;
            pressed = slamming = down = placed = false;
            ImpactAge = double.PositiveInfinity;
            Clock = 0;
            Trails.Clear();
            drawing = null;
        }

        /// <summary>Advances by <paramref name="dt"/> seconds. Returns true when the picture changed.</summary>
        public bool Step(double dt, Point cursor, bool inside, Size area)
        {
            var before = (Tip, Anchor, Lift, Presence, impact: ImpactAge < ImpactLife ? ImpactAge : -1);
            bool hadTrails = Trails.Count > 0;

            Clock += dt;
            Tip = cursor;
            var home = AnchorFor(cursor, area);
            if (!placed || Presence < 0.01) { Anchor = home; placed = true; }
            else Anchor = new Point(Approach(Anchor.X, home.X, dt, 0.22), home.Y);

            Presence = Approach(Presence, inside ? 1 : 0, dt, 0.07);
            if (Math.Abs(Presence - (inside ? 1 : 0)) < 0.002) Presence = inside ? 1 : 0;

            if (ImpactAge < ImpactLife) ImpactAge += dt;
            if (slamming)
            {
                slamTime += dt;
                double duration = SlamTime * Math.Max(0.3, slamFrom);
                Lift = slamFrom * (1 - EaseIn(slamTime / duration));
                if (slamTime >= duration)
                {
                    slamming = false;
                    down = true;
                    contactTime = 0;
                    Lift = 0;
                    ImpactAge = slamTime - duration;
                    ImpactAt = cursor;
                    Taps++;
                }
            }
            else if (down)
            {
                contactTime += dt;
                if (!pressed && contactTime >= MinContact) down = false;
            }
            else if (Lift < 1)
            {
                Lift = Approach(Lift, 1, dt, LiftTau);
                if (Lift > 0.998) Lift = 1;
            }
            Draw(cursor);

            var after = (Tip, Anchor, Lift, Presence, impact: ImpactAge < ImpactLife ? ImpactAge : -1);
            if (hadTrails || Trails.Count > 0) return true; // fading lines change every frame
            if (before.Presence == 0 && after.Presence == 0) return false; // put away: nothing on screen to update
            return !Close(before.Tip, after.Tip) || !Close(before.Anchor, after.Anchor) || before.Lift != after.Lift
                || before.Presence != after.Presence || before.impact != after.impact;
        }

        void Draw(Point cursor)
        {
            if (down && pressed)
            {
                if (drawing == null && (cursor - ImpactAt).Length > DrawAfter)
                {
                    drawing = new List<TrailPoint> { new TrailPoint(ImpactAt, Clock) };
                    Trails.Add(drawing);
                }
                // (The line being drawn can be empty: holding still past the fade time expires all of it.)
                if (drawing != null && (drawing.Count == 0 || (cursor - drawing[^1].Position).Length >= PointSpacing))
                    drawing.Add(new TrailPoint(cursor, Clock));
            }
            else drawing = null;

            // Points are in time order, so expired ones are always at the start of a line.
            foreach (var trail in Trails)
            {
                int gone = 0;
                while (gone < trail.Count && Clock - trail[gone].Time >= TrailHold + TrailFade) gone++;
                if (gone > 0) trail.RemoveRange(0, gone);
            }
            Trails.RemoveAll(t => t.Count < 2 && !ReferenceEquals(t, drawing));
        }

        /// <summary>The holder stands off the bottom edge, leaning in from the right and drifting toward the target.</summary>
        public static Point AnchorFor(Point cursor, Size area)
        {
            double y = area.Height + 150;
            double x = cursor.X * 0.6 + area.Width * 0.2 + 0.45 * (y - cursor.Y);
            return new Point(x, y);
        }

        static double Approach(double from, double to, double dt, double tau) => to + (from - to) * Math.Exp(-dt / tau);
        static double EaseIn(double t) { t = Math.Clamp(t, 0, 1); return t * t; }
        static bool Close(Point a, Point b) => Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01;
    }

    /// <summary>
    /// Draws the pointer stick (a cut-out photo of a hand on a telescoping stick), its shadow on the page, the hit effect and
    /// any lines dragged with the finger.
    /// Lifting is shown from above: the hand grows toward the viewer and its shadow drifts off; on contact they meet.
    /// </summary>
    public sealed class PointerStickVisual : FrameworkElement
    {
        // Sprite measurements in image pixels: the finger pad (the hotspot), then row boundaries hand | rod | collar | tube | grip.
        const double PadX = 58, PadY = 40, HandEnd = 214, RodEnd = 316, TubeStart = 394, TubeEnd = 580, GripMiddle = 796;
        const double Scale = 0.7;      // DIPs per sprite pixel: the hand is about 80 DIPs wide
        const double LiftGrowth = 0.2; // how much bigger the hand looks at full hover height
        static readonly Vector LiftShadow = new Vector(14, 22);

        static readonly Lazy<Slices> Sprite = new Lazy<Slices>(() => new Slices("pointer-stick.png"));
        static readonly Lazy<Slices> Shadow = new Lazy<Slices>(() => new Slices("pointer-stick-shadow.png"));
        static readonly Brush Ink = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x1A)));
        static readonly Pen MarkHalo = Freeze(new Pen(Brushes.White, 7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        static readonly Pen Mark = Freeze(new Pen(Ink, 3.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        // Drawn lines: red marker with a white edge so they read on dark pages too; faded in 24 steps.
        const int TrailLevels = 24;
        static readonly Pen[] TrailInk = TrailPens(Color.FromRgb(0xFF, 0x3B, 0x30), 5, 1);
        static readonly Pen[] TrailEdges = TrailPens(Colors.White, 9, 0.9);

        PointerStickMotion motion;

        public PointerStickVisual()
        {
            IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        }

        public void Show(PointerStickMotion m)
        {
            motion = m;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var m = motion;
            if (m == null) return;
            DrawTrails(dc, m);
            if (m.Presence <= 0) return;
            Vector toHolder = m.Anchor - m.Tip;
            double reach = toHolder.Length;
            if (reach < 1) return;
            double hidden = 1 - m.Presence;
            double back = hidden * hidden * (reach + 160); // slides back out along its own axis
            double age = m.ImpactAge;
            bool hit = age < PointerStickMotion.ImpactLife && m.Presence > 0.9;
            // On impact the stick rattles around the pinned finger and the hand squashes for a moment.
            double rattle = hit ? 2.4 * Math.Sin(age * 2 * Math.PI * 24) * Math.Exp(-age / 0.07) : 0;
            double squash = hit ? 0.07 * Math.Exp(-age / 0.035) : 0;
            double angle = Math.Atan2(-toHolder.X, toHolder.Y) * 180 / Math.PI;
            double grown = Scale * (1 + LiftGrowth * m.Lift) * (1 - squash);

            dc.PushOpacity(0.42 - 0.1 * m.Lift);
            DrawStick(dc, Shadow.Value, m.Tip + LiftShadow * m.Lift + new Vector(2, 3), angle, back, reach, Scale);
            dc.Pop();
            if (hit) DrawShockwave(dc, m.ImpactAt, age / PointerStickMotion.ImpactLife);
            DrawStick(dc, Sprite.Value, m.Tip, angle + rattle, back, reach, grown);
            if (hit) DrawMarks(dc, m.ImpactAt, -toHolder / reach, age / PointerStickMotion.ImpactLife);
        }

        // All white edges first, then the red, so the joins between differently faded runs don't show notches.
        static void DrawTrails(DrawingContext dc, PointerStickMotion m)
        {
            foreach (var pens in new[] { TrailEdges, TrailInk })
                foreach (var trail in m.Trails)
                    for (int i = 0; i < trail.Count - 1;)
                    {
                        int level = TrailLevel(m.Clock - trail[i].Time);
                        int j = i + 1;
                        while (j < trail.Count - 1 && TrailLevel(m.Clock - trail[j].Time) == level) j++;
                        if (level > 0) dc.DrawGeometry(null, pens[level], Smooth(trail, i, j));
                        i = j;
                    }
        }

        static int TrailLevel(double age) => (int)Math.Ceiling(PointerStickMotion.TrailAlpha(age) * TrailLevels);

        // Quadratic curves through the midpoints keep fast strokes from looking like polygons.
        static Geometry Smooth(List<PointerStickMotion.TrailPoint> t, int from, int to)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(t[from].Position, false, false);
                for (int k = from + 1; k < to; k++)
                {
                    Point p = t[k].Position, next = t[k + 1].Position;
                    c.QuadraticBezierTo(p, new Point((p.X + next.X) / 2, (p.Y + next.Y) / 2), true, true);
                }
                c.LineTo(t[to].Position, true, true);
            }
            g.Freeze();
            return g;
        }

        static Pen[] TrailPens(Color color, double width, double maxAlpha)
        {
            var pens = new Pen[TrailLevels + 1];
            for (int i = 1; i <= TrailLevels; i++)
            {
                var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * maxAlpha * i / TrailLevels), color.R, color.G, color.B));
                pens[i] = Freeze(new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
            }
            return pens;
        }

        static void DrawStick(DrawingContext dc, Slices s, Point pad, double angle, double back, double reach, double scale)
        {
            dc.PushTransform(new TranslateTransform(pad.X, pad.Y));
            dc.PushTransform(new RotateTransform(angle));
            dc.PushTransform(new TranslateTransform(0, back));
            dc.PushTransform(new ScaleTransform(scale, scale));
            // Each tube is lengthened so the grip always reaches the holder's hand.
            double extend = Math.Max(0, reach / scale - (GripMiddle - PadY)) / 2;
            double x = -PadX, y = -PadY;
            const double seam = 1; // overlap neighbouring slices so no hairline shows between them
            void Draw(BitmapSource slice, double height)
            {
                dc.DrawImage(slice, new Rect(x, y, slice.PixelWidth, height + seam));
                y += height;
            }
            Draw(s.Hand, HandEnd);
            Draw(s.Rod, RodEnd - HandEnd + extend);
            Draw(s.Collar, TubeStart - RodEnd);
            Draw(s.Tube, TubeEnd - TubeStart + extend);
            Draw(s.Grip, s.Grip.PixelHeight);
            dc.Pop(); dc.Pop(); dc.Pop(); dc.Pop();
        }

        static void DrawShockwave(DrawingContext dc, Point pad, double t)
        {
            double grow = 1 - (1 - t) * (1 - t);
            double r = 18 + 46 * grow;
            dc.PushOpacity((1 - t) * 0.9);
            dc.DrawEllipse(null, new Pen(Brushes.White, 6 * (1 - t) + 1), pad, r, r);
            dc.DrawEllipse(null, new Pen(Ink, 3 * (1 - t) + 0.5), pad, r, r);
            dc.Pop();
        }

        // Comic impact lines bursting out around the finger.
        static void DrawMarks(DrawingContext dc, Point pad, Vector pointing, double t)
        {
            double grow = 1 - (1 - t) * (1 - t) * (1 - t);
            dc.PushOpacity(1 - t * t);
            for (int i = -3; i <= 3; i++)
            {
                double a = i * 36 * Math.PI / 180;
                var dir = new Vector(pointing.X * Math.Cos(a) - pointing.Y * Math.Sin(a), pointing.X * Math.Sin(a) + pointing.Y * Math.Cos(a));
                double r0 = 30 + 22 * grow, r1 = r0 + 20 * (1 - 0.6 * grow);
                dc.DrawLine(MarkHalo, pad + dir * r0, pad + dir * r1);
                dc.DrawLine(Mark, pad + dir * r0, pad + dir * r1);
            }
            dc.Pop();
        }

        sealed class Slices
        {
            public readonly BitmapSource Hand, Rod, Collar, Tube, Grip;

            public Slices(string file)
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri("pack://application:,,,/StashClipboard;component/Assets/" + file);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                Hand = Slice(image, 0, HandEnd);
                Rod = Slice(image, HandEnd, RodEnd);
                Collar = Slice(image, RodEnd, TubeStart);
                Tube = Slice(image, TubeStart, TubeEnd);
                Grip = Slice(image, TubeEnd, image.PixelHeight);
            }

            static BitmapSource Slice(BitmapSource image, double top, double bottom) =>
                Freeze(new CroppedBitmap(image, new Int32Rect(0, (int)top, image.PixelWidth, (int)bottom - (int)top)));
        }

        static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
    }

    /// <summary>
    /// Covers the recorded area while the pointer stick is out. Unlike the frame and pill it is NOT excluded from capture,
    /// so the stick appears in the GIF/MP4. It takes the mouse: pressing the left button slams the finger down (with a tap
    /// sound), it stays down while held and dragging draws a fading line, releasing lifts it, and right click puts it away.
    /// </summary>
    internal sealed class PointerStickWindow : Window
    {
        readonly Int32Rect region;
        readonly PointerStickVisual art = new PointerStickVisual();
        readonly PointerStickMotion motion = new PointerStickMotion();
        IntPtr hwnd;
        TimeSpan lastFrame;
        bool running;
        TapSound sound;
        int heardTaps;

        public event Action PutAway;

        public PointerStickWindow(Int32Rect region)
        {
            this.region = region;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            // Fully transparent pixels of a layered window let clicks fall through; 1/255 keeps them ours and is invisible.
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Cursor = Cursors.None; // the hand is the cursor, live and in the recording
            Content = art;
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                Fit();
            };
            Loaded += (s, e) => Fit();
            DpiChanged += (s, e) => Dispatcher.BeginInvoke(new Action(Fit));
            IsVisibleChanged += (s, e) => Run(IsVisible);
            Closed += (s, e) => Run(false);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            CaptureMouse();
            motion.Press();
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            motion.Release();
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e) => motion.Release();

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            e.Handled = true;
            PutAway?.Invoke();
        }

        void Fit()
        {
            if (hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, region.X, region.Y, region.Width, region.Height, Native.SWP_NOACTIVATE);
        }

        void Run(bool on)
        {
            if (on == running) return;
            running = on;
            if (on)
            {
                motion.Reset();
                heardTaps = motion.Taps;
                lastFrame = TimeSpan.Zero;
                try { sound = new TapSound(); }
                catch (Exception ex) { Log.Error(ex, "opening tap sound"); }
                CompositionTarget.Rendering += OnRendering;
            }
            else
            {
                CompositionTarget.Rendering -= OnRendering;
                sound?.Dispose();
                sound = null;
                motion.Reset();
                art.Show(motion);
            }
        }

        void OnRendering(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            // Rendering fires at the monitor's refresh rate (up to 240 Hz here); ~80 updates/s is plenty for 30 fps recordings.
            if (lastFrame != TimeSpan.Zero && (now - lastFrame).TotalMilliseconds < 12) return;
            double dt = lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min(0.1, (now - lastFrame).TotalSeconds);
            lastFrame = now;

            Native.GetCursorPos(out var p);
            var dpi = VisualTreeHelper.GetDpi(this);
            var cursor = new Point((p.X - region.X) / dpi.DpiScaleX, (p.Y - region.Y) / dpi.DpiScaleY);
            bool inBounds = p.X >= region.X && p.Y >= region.Y && p.X < region.X + region.Width && p.Y < region.Y + region.Height;
            bool inside = IsMouseCaptured || (IsMouseOver && inBounds);
            if (motion.Step(dt, cursor, inside, new Size(ActualWidth, ActualHeight))) art.Show(motion);
            if (motion.Taps != heardTaps)
            {
                heardTaps = motion.Taps;
                try { sound?.Play(); }
                catch (Exception ex) { Log.Error(ex, "playing tap sound"); }
            }
        }
    }
}
