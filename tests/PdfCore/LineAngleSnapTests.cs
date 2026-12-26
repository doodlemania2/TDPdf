using TDPdf.Services;

/// <summary>Shift while drawing a line: 45 degree steps, and an end that stays on the page.</summary>
internal static class LineAngleSnapTests
{
    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nLine angle snapping");
        const double W = 600, H = 800;

        void Ends(string name, (double, double) start, (double, double) pointer, (double X, double Y) want)
        {
            var got = LineAngleSnap.End(start, pointer, W, H);
            Check(name, Math.Abs(got.X - want.X) < 1e-6 && Math.Abs(got.Y - want.Y) < 1e-6, $"{got.X:0.###},{got.Y:0.###}");
        }

        Ends("nearly level becomes level, as long as the pointer went", (100, 100), (300, 120), (300, 100));
        Ends("nearly upright becomes upright", (100, 100), (90, 400), (100, 400));
        Ends("near the diagonal becomes 45 degrees", (100, 100), (200, 180), (190, 190));
        Ends("leftwards and up works the same", (300, 300), (200, 220), (210, 210));
        Ends("just under 22.5 degrees is level", (0, 0), (100, 41), (100, 0));
        Ends("just over 22.5 degrees is diagonal", (0, 0), (100, 42), (71, 71));
        Ends("a click without a drag stays put", (50, 50), (50, 50), (50, 50));

        var level = LineAngleSnap.End((10, 33.3), (500, 40), W, H);
        Check("a level line is exactly level", level.Y == 33.3, level.Y.ToString("R"));

        // The pointer has left the page: the line is shortened, never bent.
        Ends("off the right edge: a diagonal is cut where it meets the edge", (500, 100), (900, 480), (600, 200));
        Ends("off the bottom edge", (100, 700), (420, 1000), (200, 800));
        Ends("off the top left corner stops at the nearer edge", (50, 200), (-400, -260), (0, 150));
        Ends("off the left edge, level", (50, 200), (-90, 210), (0, 200));
        Ends("starting on the edge and pulling outwards goes nowhere", (600, 100), (700, 105), (600, 100));

        bool ok = true;
        string bad = "";
        for (int deg = 0; deg < 360; deg += 7)
            foreach (double len in new[] { 5.0, 250, 2000 })
            {
                (double X, double Y) s = (220, 510);
                var p = (s.X + len * Math.Cos(deg * Math.PI / 180), s.Y + len * Math.Sin(deg * Math.PI / 180));
                var e = LineAngleSnap.End(s, p, W, H);
                double a = Math.Atan2(e.Y - s.Y, e.X - s.X) * 180 / Math.PI / 45;
                bool good = Math.Abs(a - Math.Round(a)) < 1e-6 && e.X >= -1e-6 && e.X <= W + 1e-6 && e.Y >= -1e-6 && e.Y <= H + 1e-6;
                if (!good) { ok = false; bad += $" {deg}/{len}"; }
            }
        Check("every direction and length: on a 45 degree step and on the page", ok, bad);

        string canvas = Source("MainWindow.CanvasTools.cs");
        Check("without Shift the line follows the pointer", canvas.Contains("var end = _linePointer;")
              && canvas.Contains("if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))"), "");
        Check("pressing or releasing Shift with a still mouse redraws the line",
              Source("MainWindow.Keyboard.cs").Contains("OnShiftDuringLineDrag(e);")
              && Source("MainWindow.KeyboardMapOverlay.cs").Contains("OnShiftDuringLineDrag(e);"), "");
    }

    private static string Source(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        return "";
    }
}
