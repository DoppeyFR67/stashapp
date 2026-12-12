using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Stash.Capture
{
    /// <summary>
    /// One frozen-screen overlay per monitor. Selection is kept in this monitor's physical
    /// pixels; everything drawn on screen is in DIPs, converted through <see cref="K"/>.
    /// </summary>
    public partial class OverlayWindow : Window
    {
        public enum Tool { Select, Pen, Highlighter, Arrow, Rect, Text, Pixelate }
        enum DragMode { None, Pending, Selecting, Moving, Resizing, Drawing }

        static readonly double[] PenSizes = { 2.5, 4, 7 };
        static readonly double[] HighlighterSizes = { 12, 20, 30 };
        static readonly double[] TextSizes = { 18, 26, 38 };
        static readonly int[] PixelBlocks = { 8, 14, 22 };

        readonly CaptureSession session;
        BitmapSource shot;
        readonly byte[] loupePixel = new byte[4];
        readonly Ellipse[] handleDots = new Ellipse[8];
        readonly List<Action> undo = new List<Action>();

        public ScreenMonitor Monitor { get; }
        public IntPtr Handle { get; private set; }
        public bool HasSelection { get; private set; }
        public Int32Rect Selection => sel;
        public bool IsEditingText => editing != null;

        Tool tool = Tool.Select;
        DragMode drag;
        Int32Rect sel, selAtDown;
        Int32Rect? hover;
        Point downAt;
        int activeHandle = -1;
        Color color = Color.FromRgb(0xFF, 0x45, 0x3A);
        int size = 1;
        FrameworkElement shape;
        Point shapeStart;
        TextBox editing;

        int W => shot.PixelWidth;
        int H => shot.PixelHeight;
        double K => shot.PixelWidth / Math.Max(1.0, Root.ActualWidth); // physical px per DIP

        public OverlayWindow(CaptureSession session, ScreenMonitor monitor, BitmapSource shot)
        {
            InitializeComponent();
            this.session = session;
            Monitor = monitor;
            this.shot = shot;
            Shot.Source = shot;
            ToolbarBlurBrush.ImageSource = shot;
            LoupeBrush.ImageSource = shot;
            RenderOptions.SetBitmapScalingMode(LoupeBrush, BitmapScalingMode.NearestNeighbor);

            for (int i = 0; i < handleDots.Length; i++)
            {
                var dot = new Ellipse { Width = 10, Height = 10, Fill = Brushes.White, Stroke = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), StrokeThickness = 1 };
                handleDots[i] = dot;
                Handles.Children.Add(dot);
            }

            Ink.StrokeCollected += (s, e) =>
            {
                var stroke = e.Stroke;
                undo.Add(() => Ink.Strokes.Remove(stroke));
            };

            SourceInitialized += (s, e) =>
            {
                Handle = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(Handle, Native.WS_EX_TOOLWINDOW);
                FitToMonitor();
            };
            Loaded += (s, e) => { FitToMonitor(); ApplyTool(); Refresh(); };
            DpiChanged += (s, e) => Dispatcher.BeginInvoke(new Action(() => { FitToMonitor(); Refresh(); }));
            SizeChanged += (s, e) => { Refresh(); if (HasSelection) PlaceToolbar(); };

            Root.MouseLeftButtonDown += Root_Down;
            Root.MouseMove += Root_Move;
            Root.MouseLeftButtonUp += Root_Up;
            Root.MouseRightButtonUp += Root_RightUp;
            Root.MouseLeave += (s, e) =>
            {
                if (HasSelection || drag != DragMode.None) return;
                hover = null;
                Loupe.Visibility = Visibility.Collapsed;
                Refresh();
            };
            PreviewKeyDown += (s, e) => session.HandleKey(this, e);
        }

        protected override void OnClosed(EventArgs e)
        {
            HasSelection = false;
            Handle = IntPtr.Zero;
            Shot.Source = null;
            ToolbarBlurBrush.ImageSource = null;
            LoupeBrush.ImageSource = null;
            shot = null;
            undo.Clear();
            Ink.Children.Clear();
            Ink.Strokes.Clear();
            editing = null;
            shape = null;
            base.OnClosed(e);
        }

        void FitToMonitor()
        {
            if (Handle == IntPtr.Zero) return;
            var b = Monitor.Bounds;
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, Native.SWP_NOACTIVATE);
        }

        // ---- coordinates ------------------------------------------------------

        (int x, int y) ToPx(Point p) => ((int)Math.Round(p.X * K), (int)Math.Round(p.Y * K));

        Rect ToDip(Int32Rect r)
        {
            double k = K;
            return new Rect(r.X / k, r.Y / k, r.Width / k, r.Height / k);
        }

        Point ClampToWindow(Point p) => new Point(Math.Clamp(p.X, 0, Root.ActualWidth), Math.Clamp(p.Y, 0, Root.ActualHeight));

        Point ClampToSelection(Point p)
        {
            var r = ToDip(sel);
            return new Point(Math.Clamp(p.X, r.Left, r.Right), Math.Clamp(p.Y, r.Top, r.Bottom));
        }

        bool Inside(int x, int y) => x >= sel.X && y >= sel.Y && x < sel.X + sel.Width && y < sel.Y + sel.Height;

        Int32Rect Normalize(int x0, int y0, int x1, int y1)
        {
            int l = Math.Clamp(Math.Min(x0, x1), 0, W), r = Math.Clamp(Math.Max(x0, x1), 0, W);
            int t = Math.Clamp(Math.Min(y0, y1), 0, H), b = Math.Clamp(Math.Max(y0, y1), 0, H);
            return new Int32Rect(l, t, Math.Max(1, r - l), Math.Max(1, b - t));
        }

        static Point[] HandlePoints(Rect r) => new[]
        {
            new Point(r.Left, r.Top), new Point(r.Left + r.Width / 2, r.Top), new Point(r.Right, r.Top),
            new Point(r.Right, r.Top + r.Height / 2), new Point(r.Right, r.Bottom), new Point(r.Left + r.Width / 2, r.Bottom),
            new Point(r.Left, r.Bottom), new Point(r.Left, r.Top + r.Height / 2),
        };

        int HitHandle(Point p)
        {
            if (!HasSelection || tool != Tool.Select) return -1;
            var pts = HandlePoints(ToDip(sel));
            for (int i = 0; i < pts.Length; i++) if ((pts[i] - p).Length <= 9) return i;
            return -1;
        }

        bool FromToolbar(object source)
        {
            for (var d = source as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d == Toolbar) return true;
            return false;
        }

        // ---- mouse --------------------------------------------------------------

        void Root_Down(object sender, MouseButtonEventArgs e)
        {
            if (FromToolbar(e.OriginalSource)) return;
            var p = e.GetPosition(Root);
            if (editing != null)
            {
                CommitText();
                e.Handled = true;
                return;
            }
            Activate();

            if (!HasSelection)
            {
                BeginPending(p);
                return;
            }

            var (px, py) = ToPx(p);
            if (tool == Tool.Select)
            {
                int h = HitHandle(p);
                if (h >= 0)
                {
                    drag = DragMode.Resizing;
                    activeHandle = h;
                    selAtDown = sel;
                    downAt = p;
                    Root.CaptureMouse();
                    return;
                }
                if (Inside(px, py))
                {
                    if (e.ClickCount == 2) { session.Copy(this); return; }
                    drag = DragMode.Moving;
                    selAtDown = sel;
                    downAt = p;
                    Root.CaptureMouse();
                    return;
                }
                ResetSelection();
                session.ClearOthers(this);
                BeginPending(p);
                return;
            }

            if (!Inside(px, py)) return;
            if (tool == Tool.Text)
            {
                BeginText(p);
                e.Handled = true;
                return;
            }
            if (tool is Tool.Arrow or Tool.Rect or Tool.Pixelate)
            {
                BeginShape(p);
                drag = DragMode.Drawing;
                Root.CaptureMouse();
            }
        }

        void BeginPending(Point p)
        {
            drag = DragMode.Pending;
            downAt = p;
            Root.CaptureMouse();
        }

        void Root_Move(object sender, MouseEventArgs e)
        {
            var p = e.GetPosition(Root);
            switch (drag)
            {
                case DragMode.None:
                    if (!HasSelection)
                    {
                        UpdateHover(p);
                        UpdateLoupe(p);
                    }
                    else UpdateCursor(p);
                    break;

                case DragMode.Pending:
                    if ((p - downAt).Length < 4) break;
                    drag = DragMode.Selecting;
                    hover = null;
                    session.ClearOthers(this);
                    Hint.Visibility = Visibility.Collapsed;
                    goto case DragMode.Selecting;

                case DragMode.Selecting:
                {
                    var (x0, y0) = ToPx(downAt);
                    var (x1, y1) = ToPx(ClampToWindow(p));
                    sel = Normalize(x0, y0, x1, y1);
                    Refresh();
                    UpdateLoupe(p);
                    break;
                }

                case DragMode.Moving:
                {
                    int dx = (int)Math.Round((p.X - downAt.X) * K), dy = (int)Math.Round((p.Y - downAt.Y) * K);
                    int x = Math.Clamp(selAtDown.X + dx, 0, W - selAtDown.Width);
                    int y = Math.Clamp(selAtDown.Y + dy, 0, H - selAtDown.Height);
                    sel = new Int32Rect(x, y, selAtDown.Width, selAtDown.Height);
                    Refresh();
                    PlaceToolbar();
                    break;
                }

                case DragMode.Resizing:
                {
                    int dx = (int)Math.Round((p.X - downAt.X) * K), dy = (int)Math.Round((p.Y - downAt.Y) * K);
                    int l = selAtDown.X, t = selAtDown.Y, r = l + selAtDown.Width, b = t + selAtDown.Height;
                    if (activeHandle is 0 or 6 or 7) l += dx;
                    if (activeHandle is 2 or 3 or 4) r += dx;
                    if (activeHandle is 0 or 1 or 2) t += dy;
                    if (activeHandle is 4 or 5 or 6) b += dy;
                    sel = Normalize(l, t, r, b);
                    Refresh();
                    PlaceToolbar();
                    break;
                }

                case DragMode.Drawing:
                    UpdateShape(p);
                    break;
            }
        }

        void Root_Up(object sender, MouseButtonEventArgs e)
        {
            var mode = drag;
            drag = DragMode.None;
            if (Root.IsMouseCaptured) Root.ReleaseMouseCapture();
            var p = e.GetPosition(Root);
            switch (mode)
            {
                case DragMode.Pending:
                    // A click without dragging takes the window under the cursor, or the whole screen.
                    sel = hover ?? new Int32Rect(0, 0, W, H);
                    session.ClearOthers(this);
                    SelectionDone();
                    break;
                case DragMode.Selecting:
                    if (sel.Width < 3 || sel.Height < 3) { Refresh(); break; }
                    SelectionDone();
                    break;
                case DragMode.Moving:
                case DragMode.Resizing:
                    Refresh();
                    PlaceToolbar();
                    break;
                case DragMode.Drawing:
                    FinishShape(p);
                    break;
            }
        }

        void Root_RightUp(object sender, MouseButtonEventArgs e)
        {
            if (editing != null) { CancelText(); return; }
            if (HasSelection || drag != DragMode.None)
            {
                drag = DragMode.None;
                if (Root.IsMouseCaptured) Root.ReleaseMouseCapture();
                ResetSelection();
                Hint.Visibility = Visibility.Visible;
                UpdateHover(e.GetPosition(Root));
                return;
            }
            session.Close();
        }

        void Toolbar_Mouse(object sender, MouseButtonEventArgs e) => e.Handled = true;

        void SelectionDone()
        {
            HasSelection = true;
            hover = null;
            Loupe.Visibility = Visibility.Collapsed;
            Hint.Visibility = Visibility.Collapsed;
            session.SelectionOwner = this;
            Refresh();
            PlaceToolbar();
            Focus();
        }

        public void ResetSelection()
        {
            CancelText();
            Ink.Strokes.Clear();
            Ink.Children.Clear();
            undo.Clear();
            HasSelection = false;
            drag = DragMode.None;
            sel = default;
            Toolbar.Visibility = Visibility.Collapsed;
            Refresh();
        }

        void UpdateHover(Point p)
        {
            var (px, py) = ToPx(p);
            int gx = Monitor.Bounds.X + px, gy = Monitor.Bounds.Y + py;
            Int32Rect? found = null;
            foreach (var w in session.Windows)
            {
                if (gx < w.X || gy < w.Y || gx >= w.X + w.Width || gy >= w.Y + w.Height) continue;
                int l = Math.Max(w.X, Monitor.Bounds.X), t = Math.Max(w.Y, Monitor.Bounds.Y);
                int r = Math.Min(w.X + w.Width, Monitor.Bounds.X + Monitor.Bounds.Width), b = Math.Min(w.Y + w.Height, Monitor.Bounds.Y + Monitor.Bounds.Height);
                if (r > l && b > t) found = new Int32Rect(l - Monitor.Bounds.X, t - Monitor.Bounds.Y, r - l, b - t);
                break;
            }
            if (!Nullable.Equals(found, hover))
            {
                hover = found;
                Refresh();
            }
        }

        void UpdateLoupe(Point p)
        {
            var (px, py) = ToPx(ClampToWindow(p));
            px = Math.Clamp(px, 0, W - 1);
            py = Math.Clamp(py, 0, H - 1);
            const int span = 15;
            double bs = shot.DpiX / 96.0; // bitmap pixels per bitmap DIP
            LoupeBrush.Viewbox = new Rect((px - span / 2) / bs, (py - span / 2) / bs, span / bs, span / bs);

            shot.CopyPixels(new Int32Rect(px, py, 1, 1), loupePixel, 4, 0);
            byte b = loupePixel[0], g = loupePixel[1], r = loupePixel[2];
            LoupeSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
            LoupeText.Text = $"{px}, {py}   #{r:X2}{g:X2}{b:X2}";

            Loupe.Visibility = Visibility.Visible;
            Loupe.UpdateLayout();
            double lw = 128, lh = Loupe.ActualHeight > 0 ? Loupe.ActualHeight : 160;
            double x = p.X + 26, y = p.Y + 26;
            if (x + lw > Root.ActualWidth - 4) x = p.X - 26 - lw;
            if (y + lh > Root.ActualHeight - 4) y = p.Y - 26 - lh;
            Canvas.SetLeft(Loupe, x);
            Canvas.SetTop(Loupe, y);
        }

        void UpdateCursor(Point p)
        {
            var (px, py) = ToPx(p);
            Cursor c = Cursors.Cross;
            if (tool == Tool.Select)
            {
                int h = HitHandle(p);
                c = h switch
                {
                    0 or 4 => Cursors.SizeNWSE,
                    2 or 6 => Cursors.SizeNESW,
                    1 or 5 => Cursors.SizeNS,
                    3 or 7 => Cursors.SizeWE,
                    _ => Inside(px, py) ? Cursors.SizeAll : Cursors.Cross,
                };
            }
            else if (tool == Tool.Text) c = Inside(px, py) ? Cursors.IBeam : Cursors.Arrow;
            if (Root.Cursor != c) Root.Cursor = c;
        }

        // ---- visuals ------------------------------------------------------------

        void Refresh()
        {
            if (shot == null) return;
            double w = Root.ActualWidth, h = Root.ActualHeight;
            if (w <= 0 || h <= 0) return;
            bool showSel = HasSelection || drag == DragMode.Selecting;

            Rect? hole = showSel ? ToDip(sel) : hover.HasValue ? ToDip(hover.Value) : (Rect?)null;
            var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
            dim.Children.Add(new RectangleGeometry(new Rect(0, 0, w, h)));
            if (hole is Rect hr && hr.Width > 0 && hr.Height > 0) dim.Children.Add(new RectangleGeometry(hr));
            dim.Freeze();
            Dim.Data = dim;

            if (!showSel && hover is Int32Rect hv)
            {
                var r = ToDip(hv);
                Place(HoverRect, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
                HoverRect.Visibility = Visibility.Visible;
            }
            else HoverRect.Visibility = Visibility.Collapsed;

            if (showSel)
            {
                var r = ToDip(sel);
                Place(SelRect, r.X - 0.5, r.Y - 0.5, r.Width + 1, r.Height + 1);
                SelRect.Visibility = Visibility.Visible;

                SizeText.Text = $"{sel.Width} × {sel.Height}";
                SizeLabel.Visibility = Visibility.Visible;
                SizeLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double ly = r.Y - SizeLabel.DesiredSize.Height - 8;
                if (ly < 6) ly = r.Y + 8;
                Canvas.SetLeft(SizeLabel, Math.Clamp(r.X, 6, Math.Max(6, w - SizeLabel.DesiredSize.Width - 6)));
                Canvas.SetTop(SizeLabel, ly);

                Ink.Clip = new RectangleGeometry(r);

                bool showHandles = HasSelection && tool == Tool.Select && drag != DragMode.Selecting;
                Handles.Visibility = showHandles ? Visibility.Visible : Visibility.Collapsed;
                if (showHandles)
                {
                    var pts = HandlePoints(r);
                    for (int i = 0; i < pts.Length; i++)
                    {
                        Canvas.SetLeft(handleDots[i], pts[i].X - 5);
                        Canvas.SetTop(handleDots[i], pts[i].Y - 5);
                    }
                }
            }
            else
            {
                SelRect.Visibility = Visibility.Collapsed;
                SizeLabel.Visibility = Visibility.Collapsed;
                Handles.Visibility = Visibility.Collapsed;
                Ink.Clip = Geometry.Empty;
            }
        }

        static void Place(FrameworkElement el, double x, double y, double w, double h)
        {
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            el.Width = Math.Max(0, w);
            el.Height = Math.Max(0, h);
        }

        void PlaceToolbar()
        {
            if (!HasSelection) return;
            Toolbar.Visibility = Visibility.Visible;
            Toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double tw = Toolbar.DesiredSize.Width, th = Toolbar.DesiredSize.Height;
            double w = Root.ActualWidth, h = Root.ActualHeight;
            var r = ToDip(sel);
            const double gap = 14;
            double x = r.X + r.Width / 2 - tw / 2;
            double y = r.Bottom + gap;
            if (y + th > h - 10)
            {
                y = r.Y - gap - th;
                if (y < 10) y = r.Bottom - th - gap;
            }
            x = Math.Clamp(x, 10, Math.Max(10, w - tw - 10));
            y = Math.Clamp(y, 10, Math.Max(10, h - th - 10));
            Canvas.SetLeft(Toolbar, x);
            Canvas.SetTop(Toolbar, y);

            // Frosted glass: blur the part of the frozen screenshot that sits behind the toolbar.
            double bk = shot.PixelWidth / (shot.DpiX / 96.0) / w;
            const double pad = 40;
            ToolbarBlurBrush.Viewbox = new Rect((x - pad) * bk, (y - pad) * bk, (tw + 2 * pad) * bk, (th + 2 * pad) * bk);
            Glass.Clip = new RectangleGeometry(new Rect(0, 0, tw, th), 12, 12);
        }

        // ---- tools --------------------------------------------------------------

        void Tool_Checked(object sender, RoutedEventArgs e)
        {
            if (Ink == null) return;
            tool = Enum.Parse<Tool>((string)((FrameworkElement)sender).Tag);
            CommitText();
            ApplyTool();
            Refresh();
        }

        void Color_Checked(object sender, RoutedEventArgs e)
        {
            color = ((SolidColorBrush)((Control)sender).Background).Color;
            if (Ink == null) return;
            if (editing != null)
            {
                editing.Foreground = new SolidColorBrush(color);
                editing.CaretBrush = editing.Foreground;
            }
            ApplyTool();
        }

        void Size_Checked(object sender, RoutedEventArgs e)
        {
            size = int.Parse((string)((FrameworkElement)sender).Tag);
            if (Ink == null) return;
            if (editing != null) editing.FontSize = TextSizes[size];
            ApplyTool();
        }

        void ApplyTool()
        {
            bool ink = tool is Tool.Pen or Tool.Highlighter;
            Ink.IsHitTestVisible = ink;
            Ink.EditingMode = ink ? InkCanvasEditingMode.Ink : InkCanvasEditingMode.None;
            if (tool == Tool.Pen)
                Ink.DefaultDrawingAttributes = new DrawingAttributes
                {
                    Color = color, Width = PenSizes[size], Height = PenSizes[size],
                    FitToCurve = true, IgnorePressure = true, StylusTip = StylusTip.Ellipse,
                };
            else if (tool == Tool.Highlighter)
                Ink.DefaultDrawingAttributes = new DrawingAttributes
                {
                    Color = color, Width = HighlighterSizes[size] * 0.4, Height = HighlighterSizes[size],
                    IsHighlighter = true, IgnorePressure = true, StylusTip = StylusTip.Rectangle,
                };
            Root.Cursor = tool == Tool.Text ? Cursors.IBeam : Cursors.Cross;
        }

        public bool HandleToolKey(Key key)
        {
            RadioButton target = key switch
            {
                Key.V => ToolSelect,
                Key.P => ToolPen,
                Key.H => ToolHighlighter,
                Key.A => ToolArrow,
                Key.R => ToolRect,
                Key.T => ToolText,
                Key.B => ToolPixelate,
                _ => null,
            };
            if (target != null)
            {
                target.IsChecked = true;
                return true;
            }
            if (key == Key.G || key == Key.M)
            {
                session.Record(this, video: key == Key.M);
                return true;
            }
            return false;
        }

        static Effect Shadow() => new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1.5, Direction = 270, Opacity = 0.35, Color = Colors.Black };

        void BeginShape(Point p)
        {
            shapeStart = ClampToSelection(p);
            var brush = new SolidColorBrush(color);
            shape = tool switch
            {
                Tool.Arrow => new Path { Fill = brush, Stroke = brush, StrokeThickness = 1, StrokeLineJoin = PenLineJoin.Round, Effect = Shadow() },
                Tool.Rect => new Rectangle { Stroke = brush, StrokeThickness = PenSizes[size] + 0.5, RadiusX = 3, RadiusY = 3, Effect = Shadow() },
                _ => new Rectangle
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 3 }, Fill = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
                },
            };
            shape.IsHitTestVisible = false;
            Ink.Children.Add(shape);
            UpdateShape(p);
        }

        void UpdateShape(Point p)
        {
            if (shape == null) return;
            p = ClampToSelection(p);
            if (shape is Path path)
            {
                path.Data = ArrowGeometry(shapeStart, p, PenSizes[size] + 1);
                InkCanvas.SetLeft(path, 0);
                InkCanvas.SetTop(path, 0);
            }
            else
            {
                var r = new Rect(shapeStart, p);
                InkCanvas.SetLeft(shape, r.X);
                InkCanvas.SetTop(shape, r.Y);
                shape.Width = r.Width;
                shape.Height = r.Height;
            }
        }

        void FinishShape(Point p)
        {
            if (shape == null) return;
            UpdateShape(p);
            var el = shape;
            shape = null;
            var end = ClampToSelection(p);
            if ((end - shapeStart).Length < 4)
            {
                Ink.Children.Remove(el);
                return;
            }
            if (tool == Tool.Pixelate)
            {
                Ink.Children.Remove(el);
                el = Pixelate(new Rect(shapeStart, end));
                if (el == null) return;
                Ink.Children.Add(el);
            }
            var added = el;
            undo.Add(() => Ink.Children.Remove(added));
        }

        // A tapered arrow: thin at the tail, widening into a solid head.
        static Geometry ArrowGeometry(Point a, Point b, double t)
        {
            var v = b - a;
            double len = v.Length;
            if (len < 1) return Geometry.Empty;
            v /= len;
            var n = new Vector(-v.Y, v.X);
            double head = Math.Min(len * 0.6, Math.Max(15, t * 4.2));
            double halfHead = head * 0.6, tail = t * 0.3, neck = t * 0.7;
            var neckPoint = b - v * head * 0.85;
            var headBase = b - v * head;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(a + n * tail, true, true);
                ctx.PolyLineTo(new[]
                {
                    neckPoint + n * neck, headBase + n * halfHead, b,
                    headBase - n * halfHead, neckPoint - n * neck, a - n * tail,
                }, true, true);
            }
            g.Freeze();
            return g;
        }

        FrameworkElement Pixelate(Rect r)
        {
            double k = K;
            int x0 = Math.Clamp((int)Math.Floor(r.X * k), 0, W), y0 = Math.Clamp((int)Math.Floor(r.Y * k), 0, H);
            int x1 = Math.Clamp((int)Math.Ceiling(r.Right * k), 0, W), y1 = Math.Clamp((int)Math.Ceiling(r.Bottom * k), 0, H);
            int pw = x1 - x0, ph = y1 - y0;
            if (pw < 2 || ph < 2) return null;
            int block = PixelBlocks[size];
            int cw = (pw + block - 1) / block, ch = (ph + block - 1) / block;
            var px = new byte[cw * ch * 4];
            int stride = pw * 4;
            var strip = new byte[stride * Math.Min(block, ph)];
            for (int cy = 0; cy < ch; cy++)
            {
                int sy0 = y0 + cy * block, sy1 = Math.Min(sy0 + block, y1);
                shot.CopyPixels(new Int32Rect(x0, sy0, pw, sy1 - sy0), strip, stride, 0);
                for (int cx = 0; cx < cw; cx++)
                {
                    int sx0 = cx * block, sx1 = Math.Min(sx0 + block, pw);
                    long sb = 0, sg = 0, sr = 0;
                    int n = 0;
                    for (int y = 0; y < sy1 - sy0; y++)
                    {
                        int o = y * stride + sx0 * 4;
                        for (int x = sx0; x < sx1; x++, o += 4)
                        {
                            sb += strip[o];
                            sg += strip[o + 1];
                            sr += strip[o + 2];
                            n++;
                        }
                    }
                    int d = (cy * cw + cx) * 4;
                    n = Math.Max(1, n);
                    px[d] = (byte)(sb / n);
                    px[d + 1] = (byte)(sg / n);
                    px[d + 2] = (byte)(sr / n);
                    px[d + 3] = 255;
                }
            }
            var bmp = BitmapSource.Create(cw, ch, 96, 96, PixelFormats.Bgra32, null, px, cw * 4);
            bmp.Freeze();
            var img = new Image
            {
                Source = bmp, Stretch = Stretch.Fill, IsHitTestVisible = false,
                Width = cw * block / k, Height = ch * block / k,
                Clip = new RectangleGeometry(new Rect(0, 0, pw / k, ph / k)),
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            InkCanvas.SetLeft(img, x0 / k);
            InkCanvas.SetTop(img, y0 / k);
            return img;
        }

        void BeginText(Point p)
        {
            var brush = new SolidColorBrush(color);
            var tb = new TextBox
            {
                Style = (Style)FindResource("BareTextBox"),
                Foreground = brush,
                CaretBrush = brush,
                FontSize = TextSizes[size],
                FontFamily = (FontFamily)FindResource("UiFontDisplay"),
                FontWeight = FontWeights.SemiBold,
                AcceptsReturn = true,
                MinWidth = 10,
                Effect = Shadow(),
            };
            InkCanvas.SetLeft(tb, p.X);
            InkCanvas.SetTop(tb, p.Y - TextSizes[size] * 0.7);
            tb.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape || (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0))
                {
                    CommitText();
                    e.Handled = true;
                }
            };
            Ink.Children.Add(tb);
            editing = tb;
            Dispatcher.BeginInvoke(new Action(() => { tb.Focus(); Keyboard.Focus(tb); }), DispatcherPriority.Input);
        }

        void CommitText()
        {
            var tb = editing;
            if (tb == null) return;
            editing = null;
            Ink.Children.Remove(tb);
            if (!string.IsNullOrWhiteSpace(tb.Text))
            {
                var block = new TextBlock
                {
                    Text = tb.Text, Foreground = tb.Foreground, FontSize = tb.FontSize, FontFamily = tb.FontFamily,
                    FontWeight = tb.FontWeight, Effect = Shadow(), IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0),
                };
                InkCanvas.SetLeft(block, InkCanvas.GetLeft(tb));
                InkCanvas.SetTop(block, InkCanvas.GetTop(tb));
                Ink.Children.Add(block);
                undo.Add(() => Ink.Children.Remove(block));
            }
            Focus();
        }

        void CancelText()
        {
            if (editing == null) return;
            Ink.Children.Remove(editing);
            editing = null;
            Focus();
        }

        public void Undo()
        {
            if (editing != null || undo.Count == 0) return;
            var last = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            last();
        }

        // ---- output ---------------------------------------------------------------

        public BitmapSource RenderSelection()
        {
            CommitText();
            if (Ink.Strokes.Count == 0 && Ink.Children.Count == 0) return BitmapTools.CopyRegion(shot, sel);
            var crop = new CroppedBitmap(shot, sel);
            crop.Freeze();

            // Composite at physical resolution: rendering DIPs at 96*K dpi maps one DIP to K pixels.
            double k = K;
            var r = ToDip(sel);
            var bounds = new Rect(0, 0, r.Width, r.Height);
            var dv = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(crop, bounds);
                dc.DrawRectangle(new VisualBrush(Ink)
                {
                    Stretch = Stretch.None,
                    ViewboxUnits = BrushMappingMode.Absolute, Viewbox = r,
                    ViewportUnits = BrushMappingMode.Absolute, Viewport = bounds,
                    AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                }, null, bounds);
            }
            var rtb = new RenderTargetBitmap(sel.Width, sel.Height, 96 * k, 96 * k, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        void Copy_Click(object sender, RoutedEventArgs e) => session.Copy(this);
        void Save_Click(object sender, RoutedEventArgs e) => session.Save(this);
        void Record_Click(object sender, RoutedEventArgs e) => session.Record(this);
        void RecordVideo_Click(object sender, RoutedEventArgs e) => session.Record(this, video: true);
        void Close_Click(object sender, RoutedEventArgs e) => session.Close();
        void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    }
}
