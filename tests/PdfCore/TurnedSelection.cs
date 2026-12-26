using TDPdf.Services;

/// <summary>
/// The marquee copy, the caret under the pointer and the boxes a selection paints, on turned text and
/// on right-to-left lines.
/// </summary>
internal static class TurnedSelection
{
    private const string Shalom = "\u05E9\u05DC\u05D5\u05DD", Olam = "\u05E2\u05D5\u05DC\u05DD";

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nMarquee, caret and selection boxes on turned and right-to-left text");
        var all = new PdfiumInterop.PdfRect(-1000, -1000, 2000, 2000);

        foreach (int rotate in new[] { 0, 90, 180, 270 })
        {
            string path = Path.Combine(tmp, $"marquee-page-{rotate}.pdf");
            new PlacedText().Line(TurnedText.One, 100, 600).Line(TurnedText.Two, 100, 580).Save(path, rotate);
            Same($"/Rotate {rotate}", path);
        }
        foreach (double angle in new[] { 90.0, 180, 270, 45, 30 })
        {
            string path = Path.Combine(tmp, $"marquee-text-{angle}.pdf");
            TurnedText.Pair(angle).Save(path);
            Same($"text at {angle} degrees", path);
        }

        void Same(string label, string path)
        {
            using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
            var page = pig.GetPage(1);
            string got = TextRunService.TextInRegion(page, all, out int words);
            Check($"{label}: the marquee copies both lines in order", got == TurnedText.One + "\n" + TurnedText.Two && words == 8,
                  $"{words} words: {got.Replace("\n", " | ")}");
            RoundTrip(label, page);
        }

        string mixedPath = Path.Combine(tmp, "marquee-rtl.pdf");
        string line = $"{Shalom} 4521 {Olam} Acme ltd";
        new PlacedText().Line(RtlTextLayout.VisualText(line, true), 100, 600).Line("Plain words", 100, 560).Save(mixedPath);
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(mixedPath))
        {
            var page = pig.GetPage(1);
            string got = TextRunService.TextInRegion(page, all, out _);
            Check("right-to-left line: the marquee copies it as it is read", got == line + "\nPlain words", got.Replace("\n", " | "));
            RoundTrip("right-to-left line", page);

            // The word and the number after it are apart on the page only if something lies between.
            var runs = TextRunService.Build(page);
            var one = TextRunService.SelectionBoxes(runs, 0, 4, true, false);
            Check("right-to-left line: a selected word is one box", one.Count == 1, $"{one.Count}");
            // From inside the first word to inside the number: the number's digits run the other way.
            var two = TextRunService.SelectionBoxes(runs, 2, 6, true, false);
            Check("right-to-left line: half a word and half a number are two boxes", two.Count == 2, $"{two.Count}");
        }

        // A mark drawn as a rule gets a box per letter on turned text, and none of it on upright text.
        string rule = Path.Combine(tmp, "marquee-text-90.pdf");
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(rule))
        {
            var runs = TextRunService.Build(pig.GetPage(1));
            Check("turned text: a rule gets a box per letter, a highlight one per line",
                  TextRunService.SelectionBoxes(runs, 0, 5, true, true).Count == 5
                  && TextRunService.SelectionBoxes(runs, 0, 5, true, false).Count == 1, "");
        }

        // Every letter: its box is under the pointer, the caret goes to its two sides, and a selection
        // of one letter covers that letter's centre and no other's.
        void RoundTrip(string label, UglyToad.PdfPig.Content.Page page)
        {
            var runs = TextRunService.Build(page);
            int off = 0, wrongCaret = 0, wrongBox = 0;
            var centres = runs.Chars.Select(c =>
            {
                var l = runs.Lines[c.Line];
                var b = TextAngle.BoxToPage(l.Angle, c.Left, l.Bottom, c.Right, l.Top);
                return ((b.Left + b.Right) / 2, (b.Bottom + b.Top) / 2);
            }).ToList();
            for (int i = 0; i < runs.Chars.Count; i++)
            {
                var (x, y) = centres[i];
                if (!TextRunService.IsOverText(runs, x, y)) off++;
                int caret = TextRunService.CaretFromPoint(runs, x, y);
                if (caret != i && caret != i + 1) wrongCaret++;
                var boxes = TextRunService.SelectionBoxes(runs, i, i + 1, true, false);
                bool Covers((double X, double Y) p) => boxes.Any(b => p.X >= b.Left && p.X <= b.Right && p.Y >= b.Bottom && p.Y <= b.Top);
                // At an odd angle the upright box around a letter may reach into its neighbours.
                bool square = runs.Lines[runs.Chars[i].Line].Angle % 90 == 0;
                if (!Covers(centres[i]) || square && centres.Where((_, k) => k != i).Any(Covers)) wrongBox++;
            }
            Check($"{label}: every letter is hit, gets the caret and is boxed where it is",
                  runs.Chars.Count > 0 && off == 0 && wrongCaret == 0 && wrongBox == 0,
                  $"{runs.Chars.Count} letters, {off} missed, {wrongCaret} carets, {wrongBox} boxes");
        }

        Check("angles: quarter turns are snapped, others kept",
              TextAngle.Snap(88) == 90 && TextAngle.Snap(-91) == 270 && TextAngle.Snap(359) == 0 && TextAngle.Snap(45) == 45 && TextAngle.Snap(-30) == 330, "");
        foreach (int angle in new[] { 0, 90, 180, 270, 45 })
        {
            var (x, y) = TextAngle.ToFrame(angle, 12, 34);
            var (bx, by) = TextAngle.ToFrame((360 - angle) % 360, x, y);
            Check($"angles: {angle} there and back", Math.Abs(bx - 12) < 1e-9 && Math.Abs(by - 34) < 1e-9, $"{bx},{by}");
        }
    }
}
