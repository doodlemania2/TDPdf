using TDPdf.Services;
using UglyToad.PdfPig.Content;

/// <summary>
/// Hebrew and Arabic stored in the order they are painted: search, find-and-redact and the bookmark
/// clean-up have to find the word as it is READ, and files stored in reading order must go on working.
/// </summary>
/// <remarks>
/// The visual lines are written out by <see cref="RtlTextLayout"/>, the app's own bidi for the way
/// out, so these fixtures do not depend on the code under test.
/// </remarks>
internal static class RtlSearch
{
    private const string Shalom = "\u05E9\u05DC\u05D5\u05DD", Olam = "\u05E2\u05D5\u05DC\u05DD", Sofi = "\u05E1\u05D5\u05E4\u05D9";

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nRight-to-left text: search, redaction and copy, however it is stored");
        foreach (bool logical in new[] { false, true })
            foreach (int rotate in new[] { 0, 90, 180, 270 })
                Hebrew(Check, tmp, logical, rotate);
        Turned(Check, tmp);
        Arabic(Check, tmp);
        LeftToRightPage(Check, tmp);
        Redacted(Check, tmp);
    }

    private static List<PdfTextSearch.Match> Find(string path, string query)
    {
        using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
        return PdfTextSearch.FindMatches(pig.GetPage(1), query);
    }

    /// <summary>The page's letters whose centre a match's boxes cover, sorted.</summary>
    private static string Covered(string path, IEnumerable<PdfTextSearch.Match> matches)
    {
        using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
        var boxes = matches.SelectMany(m => m.Boxes).ToList();
        return Sorted(string.Concat(pig.GetPage(1).Letters.Where(l =>
        {
            var b = PdfBoxExtent.Of(l.BoundingBox);
            return boxes.Any(r => PdfPageGeometry.ContainsCenter(r, b.Left, b.Bottom, b.Right, b.Top));
        }).Select(l => l.Value)));
    }

    private static string Sorted(string s) => string.Concat(s.Where(c => c != ' ').OrderBy(c => c));

    // The marks must cover the word's own letters and nothing else. A bracket is stored as the shape drawn.
    private static void Finds(Action<string, bool, string> Check, string label, string path, string query, int times = 1)
    {
        var found = Find(path, query);
        string covered = Covered(path, found);
        string expected = Sorted(string.Concat(Enumerable.Repeat(query, times)));
        Check($"{label}: \"{query}\" is found {times} time(s), and only its letters are covered",
              found.Count == times && covered == expected, $"{found.Count} found, covered {covered}");
    }

    private static void Hebrew(Action<string, bool, string> Check, string tmp, bool logical, int rotate)
    {
        string label = $"{(logical ? "reading" : "painted")} order, /Rotate {rotate}";
        string path = Path.Combine(tmp, $"rtl-{logical}-{rotate}.pdf");
        string first = $"{Sofi} {Shalom} 4521 {Olam} ({Sofi}) Acme 7 ltd";
        string second = $"{Olam} 12/05/2024 {Shalom}";
        new PlacedText()
            .Line(RtlTextLayout.VisualText(first, true), 100, 600, fromRight: logical)
            .Line(RtlTextLayout.VisualText(second, true), 100, 570, fromRight: logical)
            .Save(path, rotate);

        Finds(Check, label, path, Shalom, 2);
        Finds(Check, label, path, $"{Shalom} 4521 {Olam}");
        Finds(Check, label, path, $"{Olam} ({Sofi})");
        Finds(Check, label, path, "4521");
        Finds(Check, label, path, "Acme 7 ltd");
        Finds(Check, label, path, $"{Olam} 12/05/2024");
        Finds(Check, label, path, "\u05D5\u05DC", 2);   // inside a word, and not where its letters stand the other way round
        Check($"{label}: a word that is not there is not found", Find(path, "\u05D0\u05D1\u05D2").Count == 0, "");

        using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
        var runs = TextRunService.Build(pig.GetPage(1));
        string copied = TextRunService.TextForRange(runs, 0, runs.Chars.Count, out _).Replace("\r\n", "\n");
        Check($"{label}: copying gives the text as it is read", copied == first + "\n" + second, copied.Replace("\n", " | "));
    }

    private static void Turned(Action<string, bool, string> Check, string tmp)
    {
        string path = Path.Combine(tmp, "rtl-turned.pdf");
        new PlacedText().Line(RtlTextLayout.VisualText($"{Shalom} 77 {Olam}", true), 200, 300, angle: 90)
            .Line("Plan of the site", 100, 700).Save(path);
        Finds(Check, "up the side of the page", path, $"{Shalom} 77");
        Finds(Check, "up the side of the page", path, Olam);
    }

    private static void Arabic(Action<string, bool, string> Check, string tmp)
    {
        // "salam" as Word paints it: joined shapes, the lam-alef in one glyph, from the left.
        const string salam = "\u0633\u0644\u0627\u0645", shapes = "\uFEE1\uFEFC\uFEB3";
        string path = Path.Combine(tmp, "rtl-arabic.pdf");
        new PlacedText().Line("\u0661\u0662 " + shapes, 100, 600).Save(path);
        Check("Arabic in joined shapes is found by its letters", Find(path, salam).Count == 1, "");
        Check("Arabic with a number, whose digits may be typed either way",
              Find(path, salam + " \u0661\u0662").Count == 1 && Find(path, salam + " 12").Count == 1, "");
        Check("a pointed spelling finds the plain one", Find(path, "\u0633\u064E\u0644\u0627\u0645").Count == 1, "");
    }

    private static void LeftToRightPage(Action<string, bool, string> Check, string tmp)
    {
        // An English line with a Hebrew name of two words in it, and a number each side.
        string line = $"Paid 300 to {Shalom} {Olam} on 12 May";
        string path = Path.Combine(tmp, "rtl-inline.pdf");
        new PlacedText().Line(RtlTextLayout.VisualText(line), 100, 600).Save(path);
        Finds(Check, "Hebrew name in an English line", path, $"{Shalom} {Olam}");
        Finds(Check, "Hebrew name in an English line", path, "300");
        Finds(Check, "Hebrew name in an English line", path, "on 12 May");
        Finds(Check, "Hebrew name in an English line", path, $"to {Shalom}");
        using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
        var runs = TextRunService.Build(pig.GetPage(1));
        string copied = TextRunService.TextForRange(runs, 0, runs.Chars.Count, out _);
        Check("Hebrew name in an English line: copying keeps the order it is read in", copied == line, copied);
    }

    private static void Redacted(Action<string, bool, string> Check, string tmp)
    {
        static string Hex(string s) => "<FEFF" + string.Concat(s.Select(c => ((int)c).ToString("X4"))) + ">";
        foreach (bool logical in new[] { false, true })
        {
            string label = logical ? "redact, reading order" : "redact, painted order";
            string src = Path.Combine(tmp, $"rtl-redact-{logical}.pdf"), dest = Path.Combine(tmp, $"rtl-redact-{logical}-out.pdf");
            string line = $"{Sofi} {Shalom} {Olam} 4521";
            new PlacedText().Line(RtlTextLayout.VisualText(line, true), 100, 600, fromRight: logical).Save(src, 0, (pdf, _) =>
            {
                // The page is the tenth object: map, descriptor, font, content, then these five.
                string[] titles = { $"{Sofi} {Shalom}", "\u05E9\u05B8\u05C1\u05DC\u05D5\u05B9\u05DD", $"{Olam}", "Appendix" };
                for (int i = 0; i < titles.Length; i++)
                    pdf.Add($"<< /Title {Hex(titles[i])} /Parent 9 0 R /Dest [10 0 R /Fit] " +
                            $"{(i > 0 ? $"/Prev {4 + i} 0 R" : "")} {(i < 3 ? $"/Next {6 + i} 0 R" : "")} >>");
                int root = pdf.Add("<< /Type /Outlines /First 5 0 R /Last 8 0 R /Count 4 >>");
                return $"/Outlines {root} 0 R";
            });

            var matches = Find(src, Shalom);
            var rects = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = matches.SelectMany(m => m.Boxes).ToList() };
            Check($"{label}: the word is found", matches.Count == 1, $"{matches.Count}");
            if (matches.Count == 0) continue;
            var terms = PdfRedaction.CollectRemovedTerms(src, rects);
            Check($"{label}: the removed word is collected as it is read", terms.Contains(Shalom), string.Join(",", terms));

            if (File.Exists(dest)) File.Delete(dest);
            var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request { RectsByPage = rects, RemovePartialOverlaps = true, ScrubMetadata = true });
            Check($"{label}: succeeds", res.Ok, res.Error ?? "");
            if (!res.Ok) continue;
            Check($"{label}: the word is gone and its neighbours are not",
                  Find(dest, Shalom).Count == 0 && Find(dest, Sofi).Count == 1 && Find(dest, Olam).Count == 1 && Find(dest, "4521").Count == 1, "");
            using var o = PdfSharpCore.Pdf.IO.PdfReader.Open(dest, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Import);
            var left = o.Outlines.Cast<PdfSharpCore.Pdf.PdfOutline>().Select(x => x.Title).ToList();
            Check($"{label}: bookmarks naming it are cleaned, with vowel points or without, and the others kept",
                  left.Count == 4 && left[0] == $"{Sofi} [redacted]" && left[1] == "[redacted]" && left[2] == Olam && left[3] == "Appendix",
                  string.Join(" | ", left));
        }
    }
}
