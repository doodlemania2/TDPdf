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
        Orders(Check, tmp);
        PlainTermsKept(Check, tmp);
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

    // ── Every way of storing a line against every way of painting it ─────────────────────

    /// <summary>
    /// Each line as typed, painted properly and painted from the left by a program that knows nothing
    /// of right-to-left text, each stored as typed, from the left and from the right.
    /// </summary>
    private static void Orders(Action<string, bool, string> Check, string tmp)
    {
        const string moshe = "\u05DE\u05E9\u05D4", cohen = "\u05DB\u05D4\u05DF", muhammad = "\u0645\u062D\u0645\u062F", ali = "\u0639\u0644\u064A";
        var lines = new (string Text, bool RightToLeft, string[] Queries)[]
        {
            (Shalom, true, new[] { Shalom }),
            ($"Name: {moshe} {cohen} paid", false, new[] { $"{moshe} {cohen}", cohen, moshe }),
            ($"{muhammad} {ali}", true, new[] { muhammad, $"{muhammad} {ali}" }),
            ($"{Shalom} 4521 {Olam} Acme", true, new[] { $"{Shalom} 4521", Olam, "4521", "Acme" }),
        };
        int n = 0, plainTotal = 0;
        foreach (var (text, rtl, queries) in lines)
            foreach (bool naive in new[] { false, true })
                foreach (string stored in new[] { "as typed", "from the left", "from the right" })
                {
                    var glyphs = Painted(text, rtl, naive);
                    if (stored != "as typed") glyphs = glyphs.OrderBy(g => stored == "from the left" ? g.Column : -g.Column).ToList();
                    string label = $"\"{text}\" painted {(naive ? "from the left as typed" : "properly")}, stored {stored}";
                    foreach (var query in queries)
                    {
                        string src = Path.Combine(tmp, $"rtl-order-{n}.pdf"), dest = Path.Combine(tmp, $"rtl-order-{n++}-out.pdf");
                        WithCopies(new PlacedText().Glyphs(glyphs, 100, 600), src, text);
                        var found = Find(src, query);
                        var (plain, missed) = StoredOrder(src, query, found);
                        plainTotal += plain;
                        Check($"{label}: \"{query}\" is marked everywhere the plain stored order has it", missed == 0, $"{missed} of {plain} letters lost");

                        // Painted from the left and stored from the right, the file is, to the byte,
                        // the one that holds the word backward and paints it properly. Nobody can
                        // read the word on that page, so nothing has to find it.
                        if (naive && stored == "from the right" && RtlReadingOrder.HasRightToLeft(query)) continue;
                        Check($"{label}: \"{query}\" is found", found.Count > 0, "");
                        if (found.Count == 0) continue;

                        var rects = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = found.SelectMany(m => m.Boxes).ToList() };
                        if (File.Exists(dest)) File.Delete(dest);
                        var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request { RectsByPage = rects, RemovePartialOverlaps = true, ScrubMetadata = true });
                        var (title, spoken) = res.Ok ? Copies(dest) : ("", "");
                        Check($"{label}: \"{query}\" is redacted, and cleaned from the bookmark and the structure text",
                              res.Ok && Find(dest, query).Count == 0 && title.Length > 0 && spoken.Length > 0
                              && !title.Contains(query) && !spoken.Contains(query), $"{res.Error} {title} | {spoken}");
                    }
                }
        Check("the plain stored order did find something to compare with", plainTotal > 100, $"{plainTotal} letters");
    }

    /// <summary>The line's characters as typed, each with the column it is painted at.</summary>
    private static List<(char Value, double Column)> Painted(string text, bool rtl, bool naive)
    {
        if (naive) return text.Select((c, i) => (c, (double)i)).ToList();
        // The app's own layout leaves Arabic alone; a line of nothing else simply runs from the right.
        if (!RtlTextLayout.IsHebrewRightToLeftLine(text)) return text.Select((c, i) => (c, (double)(text.Length - 1 - i))).ToList();
        return RtlTextLayout.Layout(text, 0, text.Length, 0, _ => 1, rtl).Select(g => (g.Cluster[0], g.X)).ToList();
    }

    /// <summary>
    /// The search as it was before lines were put into reading order: the words as the page stores
    /// them. Returns the letters it finds, and how many of those <paramref name="found"/> does not cover.
    /// </summary>
    private static (int Letters, int Missed) StoredOrder(string path, string query, List<PdfTextSearch.Match> found)
    {
        using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
        var text = new System.Text.StringBuilder();
        var source = new List<PdfTextSearch.SearchLetter?>();
        foreach (var word in PdfTextSearch.ExtractWords(pig.GetPage(1)).Where(w => w.Letters.Any(l => l.Value.Trim().Length > 0)))
        {
            if (text.Length > 0) { text.Append(' '); source.Add(null); }
            foreach (var letter in word.Letters)
                foreach (char c in letter.Value) { text.Append(char.ToLowerInvariant(c)); source.Add(letter); }
        }
        var boxes = found.SelectMany(m => m.Boxes).ToList();
        int letters = 0, missed = 0;
        string hay = text.ToString(), needle = query.ToLowerInvariant();
        for (int at = hay.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = hay.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            foreach (var l in source.GetRange(at, needle.Length).OfType<PdfTextSearch.SearchLetter>())
            {
                letters++;
                if (!boxes.Any(b => PdfPageGeometry.ContainsCenter(b, l.Left, l.Bottom, l.Right, l.Top))) missed++;
            }
        return (letters, missed);
    }

    private static string Hex(string s) => "<FEFF" + string.Concat(s.Select(c => ((int)c).ToString("X4"))) + ">";

    /// <summary>Saves with the text repeated in a bookmark and in the structure text of a second, unmarked page.</summary>
    private static void WithCopies(PlacedText text, string path, string copy) => text.NextPage().Save(path, 0, (pdf, n) =>
    {
        pdf.Add($"<< /Title {Hex(copy)} /Parent {n + 2} 0 R /Dest [{n + 5} 0 R /Fit] >>");
        int outlines = pdf.Add($"<< /Type /Outlines /First {n + 1} 0 R /Last {n + 1} 0 R /Count 1 >>");
        int element = pdf.Add($"<< /Type /StructElem /S /P /P {n + 4} 0 R /Pg {n + 6} 0 R /K 0 /ActualText {Hex(copy)} >>");
        int tree = pdf.Add($"<< /Type /StructTreeRoot /K [{element} 0 R] >>");
        return $"/Outlines {outlines} 0 R /StructTreeRoot {tree} 0 R";
    });

    private static (string Title, string Spoken) Copies(string path)
    {
        using var doc = PdfSharpCore.Pdf.IO.PdfReader.Open(path, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Import);
        string spoken = string.Concat(doc.Internals.GetAllObjects().OfType<PdfSharpCore.Pdf.PdfDictionary>()
            .Where(d => d.Elements.ContainsKey("/ActualText")).Select(d => d.Elements.GetString("/ActualText")));
        return (string.Concat(doc.Outlines.Cast<PdfSharpCore.Pdf.PdfOutline>().Select(x => x.Title)), spoken);
    }

    /// <summary>The words read in reading order come on top of the plain ones and never push one out.</summary>
    private static void PlainTermsKept(Action<string, bool, string> Check, string tmp)
    {
        // A first page of 2,600 different Hebrew words, all marked, gives more spellings than the limit
        // on terms; the plain words of the second page still have to be collected.
        const string letters = "\u05D0\u05D1\u05D2\u05D3\u05D4\u05D5\u05D6\u05D7\u05D8\u05D9\u05DB\u05DC\u05DE\u05E0";
        const string last = "\u05DD\u05DF\u05E3\u05E5\u05DA\u05E1\u05E2\u05E4\u05E6\u05E7\u05E8\u05E9\u05EA\u05F0";   // others, so that no word is another one backward
        var text = new PlacedText();
        for (int line = 0, k = 0; line < 130; line++)
        {
            var words = Enumerable.Range(0, 20).Select(_ => { int i = k++; return $"{letters[i % 14]}{letters[i / 14 % 14]}{last[i / 196]}"; });
            text.Line(string.Join(" ", words), 10, 1960 - 15 * line);
        }
        text.NextPage().Line("ZEBRA QUILL VIOLET", 100, 600);
        string path = Path.Combine(tmp, "rtl-many-terms.pdf");
        text.Save(path, height: 2000);
        var all = new[] { new PdfiumInterop.PdfRect(0, 0, 600, 2000) };
        var terms = PdfRedaction.CollectRemovedTerms(path, new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = all, [1] = all });
        Check("many marked Hebrew words do not push out the plain words of the next page",
              terms.Count > 5000 && new[] { "ZEBRA", "QUILL", "VIOLET" }.All(w => terms.Contains(w)), $"{terms.Count} terms");

        // Two terms that overlap in a title: both go, whole.
        string src = Path.Combine(tmp, "rtl-overlap.pdf"), dest = Path.Combine(tmp, "rtl-overlap-out.pdf");
        WithCopies(new PlacedText().Line("page", 100, 600), src, "Fees: a zebraquill bill");
        bool ok = PdfRedaction.TryScrubResidue(src, dest, new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = all },
                                              new[] { "quill", "a zebraq" }, out _, out bool wrote, out string? error);
        var (title, spoken) = ok && wrote ? Copies(dest) : ("", "");
        Check("terms that overlap in a title both go, whole", title == "Fees: [redacted] bill" && spoken == title, $"{error} {title} | {spoken}");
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
        Finds(Check, label, path, Sofi[1..4], 2);   // inside a word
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
