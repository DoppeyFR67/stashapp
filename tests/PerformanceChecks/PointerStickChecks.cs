extern alias app;

using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Motion = app::Stash.Capture.PointerStickMotion;

/// <summary>Pointer-stick motion timing, sprite rendering and tap sound, with scripted input (no real mouse, screen or audio device).</summary>
internal static class PointerStickChecks
{
    const double Dt = 1 / 60.0;
    static readonly Size Area = new Size(800, 450);
    static readonly Point Target = new Point(400, 220);

    public static void Run()
    {
        var m = new Motion();
        Check(!m.Step(Dt, Target, false, Area) && m.Presence == 0, "Hidden stick changed the picture");
        Advance(m, 0.6, inside: true);
        Check(m.Presence == 1 && m.Lift == 1 && m.Taps == 0, "Stick did not come out and hover");
        Check(!m.Step(Dt, Target, true, Area), "Settled stick keeps redrawing");

        // A quick click: one hit, fast, held down long enough for a 30 fps frame, then lifted again.
        m.Press();
        m.Release();
        double untilHit = 0, contact = 0;
        for (int i = 0; i < 60; i++)
        {
            m.Step(Dt, Target, true, Area);
            if (m.Taps == 0) untilHit += Dt;
            if (m.Lift == 0) contact += Dt;
        }
        Check(m.Taps == 1 && m.Lift == 1, $"Single click gave {m.Taps} taps, lift {m.Lift:F2}");
        Check(untilHit <= 0.06, $"Hit took {untilHit * 1000:F0} ms");
        Check(contact >= 1 / 30.0, $"Contact lasted {contact * 1000:F0} ms");

        // Holding is not automatic: one hit, and the finger stays down until release.
        m.Press();
        Advance(m, 1.0, inside: true);
        Check(m.Taps == 2 && m.Down && m.Lift == 0, $"Holding gave {m.Taps - 1} taps or lifted");
        m.Release();
        Advance(m, 0.3, inside: true);
        Check(!m.Down && m.Lift == 1, "Release did not lift the finger");

        // Every click is its own tap, even mid-lift.
        for (int i = 0; i < 4; i++)
        {
            m.Press();
            m.Step(Dt, Target, true, Area);
            m.Release();
            Advance(m, 0.12, inside: true);
        }
        Check(m.Taps == 6, $"Four quick clicks gave {m.Taps - 2} taps");

        // Taps that don't move leave no line. Dragging while held draws one from the hit point that holds, then fades out.
        Check(m.Trails.Count == 0, "Taps without movement drew a line");
        m.Press();
        Advance(m, 0.1, inside: true);
        var dragTo = new Point(Target.X + 150, Target.Y + 40);
        for (int i = 1; i <= 30; i++) m.Step(Dt, Target + (dragTo - Target) * (i / 30.0), true, Area);
        m.Release();
        Check(m.Trails.Count == 1 && m.Trails[0].Count > 20 && m.Trails[0][0].Position == Target, "Drag did not draw a line from the hit point");
        Advance(m, 0.3, inside: true);
        Check(Motion.TrailAlpha(m.Clock - m.Trails[0][0].Time) == 1, "Line started fading too early");
        Check(Math.Abs(Motion.TrailAlpha(Motion.TrailHold + Motion.TrailFade / 2) - 0.5) < 1e-9, "Fade is not linear");
        Advance(m, Motion.TrailHold + Motion.TrailFade, inside: true);
        Check(m.Trails.Count == 0 && !m.Step(Dt, Target, true, Area), "Faded line kept redrawing");

        // Leaving the area slides it away completely.
        Advance(m, 0.6, inside: false);
        Check(m.Presence == 0, "Stick did not go away");

        // The sprite renders with the finger pad on the target and the stick running off the bottom edge.
        var visual = new app::Stash.Capture.PointerStickVisual();
        var shown = new Motion();
        Advance(shown, 0.6, inside: true);
        visual.Show(shown);
        visual.Measure(Area);
        visual.Arrange(new Rect(Area));
        var bmp = new RenderTargetBitmap((int)Area.Width, (int)Area.Height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        Check(Alpha(bmp, (int)Target.X, (int)Target.Y) > 200, "Finger pad not drawn on the target");
        Check(Alpha(bmp, (int)Target.X, (int)Target.Y - 45) == 0, "Pixels drawn beyond the fingertip");
        var holder = Motion.AnchorFor(Target, Area);
        var nearEdge = Target + (holder - Target) * ((Area.Height - 5 - Target.Y) / (holder.Y - Target.Y));
        Check(MaxAlphaAround(bmp, nearEdge, 16) > 200, "Stick does not reach the bottom edge");

        // A drawn line renders red along the drag, away from the stick.
        var lineFrom = new Point(150, 100);
        for (int i = 0; i < 8; i++) shown.Step(Dt, lineFrom, true, Area);
        shown.Press();
        for (int i = 0; i < 8; i++) shown.Step(Dt, lineFrom, true, Area);
        for (int i = 1; i <= 20; i++) shown.Step(Dt, lineFrom + new Vector(10 * i, 0), true, Area);
        shown.Release();
        for (int i = 0; i < 10; i++) shown.Step(Dt, Target, true, Area);
        visual.Show(shown);
        visual.UpdateLayout(); // OnRender runs in the layout pass; RenderTargetBitmap alone would capture the old frame
        bmp = new RenderTargetBitmap((int)Area.Width, (int)Area.Height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var px = new byte[4];
        bmp.CopyPixels(new Int32Rect(250, 100, 1, 1), px, 4, 0); // BGRA
        Check(px[2] > 200 && px[1] < 120 && px[0] < 120 && px[3] > 200, $"Line not red at its middle (BGRA {px[0]},{px[1]},{px[2]},{px[3]})");

        for (int take = 1; take <= app::Stash.Capture.TapSound.Takes; take++)
        {
            var (tap, rate) = app::Stash.Capture.TapSound.Load(take);
            float peak = tap.Max(Math.Abs);
            Check(rate == 48000 && peak > 0.5f && tap.Length > rate / 50 && tap.Length < rate / 4, $"Tap {take}: {rate} Hz, peak {peak:F2}, {tap.Length} samples");
        }
        Console.WriteLine($"PASS: pointer stick slides in/out, click-driven slam ({untilHit * 1000:F0} ms to hit, {contact * 1000:F0} ms contact), hold stays down, fading drawn lines, sprite and tap sound.");
    }

    static void Advance(Motion m, double seconds, bool inside)
    {
        for (double t = 0; t < seconds; t += Dt) m.Step(Dt, Target, inside, Area);
    }

    static byte Alpha(BitmapSource b, int x, int y)
    {
        var px = new byte[4];
        b.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
        return px[3];
    }

    static byte MaxAlphaAround(BitmapSource b, Point p, int r)
    {
        byte max = 0;
        for (int x = (int)p.X - r; x <= (int)p.X + r; x++)
            if (x >= 0 && x < b.PixelWidth) max = Math.Max(max, Alpha(b, x, (int)p.Y));
        return max;
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Pointer stick: " + message);
    }
}
