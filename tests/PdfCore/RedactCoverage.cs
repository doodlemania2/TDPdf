using TDPdf.Services;

/// <summary>
/// Redaction must never miss text or a page without saying so: fonts that report no letter height
/// or width.
/// </summary>
internal static class RedactCoverage
{
    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nRedaction coverage: letters with no height or width, and pages that cannot be read");
        DegenerateLetters(Check, tmp);
        Boxes(Check);
        SearchGaps(Check, tmp);
        MissingPages(Check, tmp);
        UnreadableText(Check, tmp);
        UnwalkableResources(Check, tmp);
        RemovedWordsOfFlatFonts(Check, tmp);
        ThinGlyphs(Check, tmp);
        DrawnFonts(Check, tmp);
    }

    /// <summary>
    /// PDFium drops all Type 3 text of a content stream it rewrites, so such a page is redacted as a
    /// picture: only the marked line may go.
    /// </summary>
    private static void DrawnFonts(Action<string, bool, string> Check, string tmp)
    {
        static int Times(RawPdf p) => p.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Times-Roman /Encoding /WinAnsiEncoding >>");
        ContentHazard Inspect(string path)
        {
            using var doc = PdfSharpCore.Pdf.IO.PdfReader.Open(path, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Modify);
            return PdfContentInspector.Inspect(doc.Pages[0]);
        }
        const string content = "BT /F1 40 Tf 100 700 Td (AAAA) Tj ET BT /F1 40 Tf 100 500 Td (BBBB) Tj ET";
        string src = Path.Combine(tmp, "drawn.pdf"), sound = Path.Combine(tmp, "drawn-not.pdf"), dest = Path.Combine(tmp, "drawn-out.pdf");
        Write(src, p => FlatType3(p), content);
        Write(sound, Times, content);
        Check("drawn font: the page is flagged", Inspect(src) == ContentHazard.DrawnFont, Inspect(src).ToString());
        Check("drawn font: a page in an ordinary font is not", Inspect(sound) == ContentHazard.None, Inspect(sound).ToString());

        foreach (var (mode, want) in new[] { ("0", ContentHazard.None), ("3", ContentHazard.None), ("7", ContentHazard.TextClip), ("4", ContentHazard.TextClip) })
        {
            // The letters let only their own shape of the bar behind them show; rewritten, the whole bar would.
            string p = Path.Combine(tmp, $"textclip-{mode}.pdf");
            Write(p, Times, $"q BT /F1 90 Tf {mode} Tr 72 450 Td (CLIP) Tj ET 0 g 50 400 400 60 re f Q");
            Check($"text mode {mode}: {(want == ContentHazard.None ? "not flagged" : "flagged as a clip")}", Inspect(p) == want, Inspect(p).ToString());
        }

        // How dark the line at height y is, 0 to 1.
        double Ink(string path, int y)
        {
            byte[] px = PdfiumInterop.RenderPageWithAnnotations(path, 0, 600, 800)!;
            int dark = Enumerable.Range(100, 96).Count(x => px[((800 - y) * 600 + x) * 4] < 128);
            return dark / 96.0;
        }
        var mark = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = new[] { new PdfiumInterop.PdfRect(95, 690, 210, 740) } };
        PdfRedaction.Result Redact(params int[] raster)
        {
            if (File.Exists(dest)) File.Delete(dest);
            return PdfRedaction.Apply(src, dest, new PdfRedaction.Request { RectsByPage = mark, RasterizePages = raster });
        }
        Check("drawn font: both lines show before", Ink(src, 712) > 0.5 && Ink(src, 512) > 0.5, $"{Ink(src, 712)}, {Ink(src, 512)}");
        var res = Redact();
        Check("drawn font: control, removing objects also loses the unmarked line", res.Ok && Ink(dest, 512) < 0.1, res.Error ?? $"{Ink(dest, 512)}");
        res = Redact(0);
        using var after = res.Ok ? UglyToad.PdfPig.PdfDocument.Open(dest) : null;
        Check("drawn font: as a picture, the unmarked line still shows", res.Ok && Ink(dest, 512) > 0.5, res.Error ?? $"{Ink(dest, 512)}");
        Check("drawn font: and the marked word is gone", res.Ok && !after!.GetPage(1).Text.Contains('A'), res.Error ?? "");
    }

    /// <summary>A dash or an underscore is a thin glyph, not one without a height: only it is under the mark.</summary>
    private static void ThinGlyphs(Action<string, bool, string> Check, string tmp)
    {
        static int Times(RawPdf p) => p.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Times-Roman /Encoding /WinAnsiEncoding >>");
        (PdfRedaction.Result Result, string Left) Redact(string name, string content, string query)
        {
            string src = Path.Combine(tmp, $"thin-{name}.pdf"), dest = Path.Combine(tmp, $"thin-{name}-out.pdf");
            Write(src, Times, content);
            if (File.Exists(dest)) File.Delete(dest);
            List<PdfiumInterop.PdfRect> marks;
            using (var pig = UglyToad.PdfPig.PdfDocument.Open(src))
                marks = PdfTextSearch.Flatten(PdfTextSearch.FindMatches(pig.GetPage(1), query))
                    .Select(r => new PdfiumInterop.PdfRect(r.left, r.bottom, r.right, r.top)).ToList();
            if (marks.Count == 0) return (new PdfRedaction.Result { Error = "no match" }, "");
            var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request
            {
                RectsByPage = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = marks },
            });
            if (!res.Ok) return (res, "");
            using var after = UglyToad.PdfPig.PdfDocument.Open(dest);
            return (res, after.GetPage(1).Text);
        }

        foreach (var (dash, code) in new[] { ("\u2013", "\\226"), ("\u2014", "\\227"), ("-", "-"), ("_", "_") })
        {
            // Word's single spacing at 12 points, each line its own text object.
            var (res, left) = Redact("dash" + code.Length + (int)dash[0],
                $"BT /F1 12 Tf 72 700 Td (The line above) Tj ET BT /F1 12 Tf 72 686.2 Td (4471{code}9920) Tj ET BT /F1 12 Tf 72 672.4 Td (and the line below) Tj ET",
                $"4471{dash}9920");
            Check($"thin: redacting 4471{dash}9920 keeps the lines above and below",
                  res.Ok && left.Contains("above") && left.Contains("below") && !left.Contains("4471"), res.Error ?? left);
        }
        foreach (int size in new[] { 9, 10, 11, 12, 13, 14 })
        {
            var (res, left) = Redact("rule" + size,
                $"BT /F1 {size} Tf 110 700 Td (____________________) Tj ET BT /F1 {size - 1} Tf 114 701.5 Td (Jane Roe) Tj ET", "Jane Roe");
            Check($"thin: a value typed on a {size} point underscore rule can be redacted", res.Ok && !left.Contains("Jane"), res.Error ?? left);
        }
    }

    /// <summary>
    /// A mark drawn round what shows does not reach the baseline, where such a letter's own box is.
    /// The words under it must still count as removed, or a bookmark that repeats them is kept.
    /// </summary>
    private static void RemovedWordsOfFlatFonts(Action<string, bool, string> Check, string tmp)
    {
        foreach (var (name, font) in new (string, Func<RawPdf, int>)[] { ("flat Type3", p => FlatType3(p)), ("no height and no width", Flat) })
        {
            string src = Path.Combine(tmp, "cover-terms.pdf");
            Write(src, font, "BT /F1 12 Tf 100 600 Td (ABAB) Tj ET");
            var marks = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = new[] { new PdfiumInterop.PdfRect(98, 601, 135, 610) } };
            var terms = PdfRedaction.CollectRemovedTerms(src, marks);
            Check($"{name}: a word marked above its baseline counts as removed", terms.Contains("ABAB"), string.Join(",", terms));
        }
    }

    private const string Unicode =
        "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /T def /CMapType 2 def " +
        "1 begincodespacerange <00> <FF> endcodespacerange 2 beginbfchar <41> <0041> <42> <0042> endbfchar " +
        "endcmap CMapName currentdict /CMap defineresource pop end end";

    /// <summary>A Type3 font that draws real boxes and declares a flat FontBBox.</summary>
    private static int FlatType3(RawPdf pdf, string widths = "600 600")
    {
        int map = pdf.Stream("", Unicode);
        int glyph = pdf.Stream("", "600 0 d0 50 0 500 700 re f");
        return pdf.Add("<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 0] /FontMatrix [.001 0 0 .001 0 0] " +
                       $"/CharProcs << /a {glyph} 0 R /b {glyph} 0 R >> /Encoding << /Differences [65 /a /b] >> " +
                       $"/FirstChar 65 /LastChar 66 /Widths [{widths}] /ToUnicode {map} 0 R >>");
    }

    /// <summary>A font with no program, no heights and no widths.</summary>
    private static int Flat(RawPdf pdf)
    {
        int map = pdf.Stream("", Unicode);
        int descriptor = pdf.Add("<< /Type /FontDescriptor /FontName /NoHeight /Flags 33 /FontBBox [0 0 0 0] /ItalicAngle 0 /StemV 80 >>");
        return pdf.Add("<< /Type /Font /Subtype /TrueType /BaseFont /NoHeight /FirstChar 65 /LastChar 66 " +
                       $"/FontDescriptor {descriptor} 0 R /Widths [0 0] /ToUnicode {map} 0 R >>");
    }

    internal static void Write(string path, Func<RawPdf, int> font, string content, int rotate = 0)
    {
        var pdf = new RawPdf();
        int f = font(pdf);
        int c = pdf.Stream("", content);
        pdf.Save(path, $"/MediaBox [0 0 600 800] /Rotate {rotate} /Resources << /Font << /F1 {f} 0 R >> >> /Contents {c} 0 R");
    }

    private static void DegenerateLetters(Action<string, bool, string> Check, string tmp)
    {
        const string straight = "BT /F1 12 Tf 100 600 Td (ABAB) Tj ET";
        var cases = new (string Name, Func<RawPdf, int> Font, string Content)[]
        {
            ("flat Type3", p => FlatType3(p), straight),
            ("flat Type3, no widths", p => FlatType3(p, "0 0"), straight),
            ("no height and no width", Flat, straight),
            ("flat Type3, turned text", p => FlatType3(p), "BT /F1 12 Tf 0 1 -1 0 100 600 Tm (ABAB) Tj ET"),
        };
        int n = 0;
        foreach (var (name, font, content) in cases)
            foreach (int rotate in new[] { 0, 90, 180, 270 })
            {
                string label = $"{name}, /Rotate {rotate}";
                string src = Path.Combine(tmp, $"cover-{n}.pdf"), dest = Path.Combine(tmp, $"cover-{n++}-out.pdf");
                Write(src, font, content, rotate);
                if (File.Exists(dest)) File.Delete(dest);

                List<PdfTextSearch.Match> matches;
                using (var pig = UglyToad.PdfPig.PdfDocument.Open(src))
                    matches = PdfTextSearch.FindMatches(pig.GetPage(1), "abab");
                Check($"{label}: the word is found", matches.Count == 1, $"{matches.Count} matches");
                if (matches.Count != 1) continue;

                using var sharp = PdfSharpCore.Pdf.IO.PdfReader.Open(src, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Import);
                var marks = matches[0].Boxes.Select(b => PdfPageGeometry.TextFrameToPdf(sharp.Pages[0], b)).ToList();
                // The first glyph is drawn from 0.6 to 6.6 along the line and 0 to 8.4 across it.
                bool turned = content.Contains("0 1 -1 0");
                var ink = turned ? new PdfiumInterop.PdfRect(91.6, 600.6, 100, 606.6)
                                 : new PdfiumInterop.PdfRect(100.6, 600, 106.6, 608.4);
                if (name.StartsWith("flat"))
                    Check($"{label}: the mark covers the glyph that shows",
                          marks.Any(m => m.Contains(ink.Left, ink.Bottom, ink.Right, ink.Top)),
                          string.Join(" ", marks));

                var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request
                {
                    RectsByPage = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = marks },
                });
                bool gone = false;
                if (res.Ok)
                    using (var pig = UglyToad.PdfPig.PdfDocument.Open(dest)) gone = pig.GetPage(1).Text.Trim().Length == 0;
                Check($"{label}: redacting removes the text", res.Ok && gone, res.Error ?? "text left");
            }
    }

    private static void Boxes(Action<string, bool, string> Check)
    {
        var glyph = (10.0, 10.0, 16.0, 18.0);
        Check("box: a usable glyph box is kept as it is",
              SearchCoverage.Box(glyph, (10, 10), (17, 10), (0, 8), 12) == glyph, "");

        var flat = SearchCoverage.Box((10, 10, 16, 10), (10, 10), (17, 10), (0, 0), 12);
        Check("box: no height is filled from the size, below and above the baseline",
              flat is { } f && f.Left <= 10 && f.Right >= 16 && f.Bottom <= 7 && f.Top >= 22, $"{flat}");
        var narrow = SearchCoverage.Box((10, 10, 10, 22), (10, 10), (10, 10), (0, 12), 12);
        Check("box: no width gets one, to the right of an upright glyph",
              narrow is { } w && w.Right >= 18 && w.Left <= 10, $"{narrow}");
        var turned = SearchCoverage.Box((10, 10, 10, 10), (10, 10), (10, 17), (0, 0), 12);
        Check("box: text running up the page is measured across it",
              turned is { } t && t.Left <= -2 && t.Right >= 13 && t.Top >= 17, $"{turned}");
        var mirrored = SearchCoverage.Box((10, 10, 16, 10), (10, 10), (17, 10), (0, -0.01), 12);
        Check("box: the glyph's own up side wins", mirrored is { } m && m.Bottom <= -2 && m.Top >= 13, $"{mirrored}");
        var square = SearchCoverage.Box((10, 10, 10, 10), (10, 10), (10, 10), (0, 0), 12);
        Check("box: with no direction at all, the square round the origin", square == (-2, -2, 22, 22), $"{square}");
        Check("box: no size and no box is nowhere", SearchCoverage.Box((10, 10, 10, 10), (10, 10), (10, 10), (0, 0), 0) is null, "");
        Check("box: a box that is not a number is rebuilt",
              SearchCoverage.Box((double.NaN, 0, 0, 0), (10, 10), (17, 10), (0, 0), 12) is { Left: 10 }, "");
        Check("box: an origin that is not a number is nowhere",
              SearchCoverage.Box((0, 0, 0, 0), (double.NaN, 10), (17, 10), (0, 0), 12) is null, "");

        Check("characters: none, a replacement character and a control character do not count",
              SearchCoverage.HasNoCharacters("") && SearchCoverage.HasNoCharacters("\uFFFD")
              && SearchCoverage.HasNoCharacters("\u0001") && !SearchCoverage.HasNoCharacters("a")
              && !SearchCoverage.HasNoCharacters("\t"), "");

        Check("pages: one, a run and a list", SearchCoverage.Pages(new[] { 2 }) == "page 3"
              && SearchCoverage.Pages(new[] { 6, 0, 1, 2, 2 }) == "pages 1-3, 7", SearchCoverage.Pages(new[] { 6, 0, 1, 2 }));
        string many = SearchCoverage.Pages(Enumerable.Range(0, 100).Select(i => i * 2));
        Check("pages: a very long list is cut and counted", many.EndsWith("59 and 70 more"), many);
    }

    private static void SearchGaps(Action<string, bool, string> Check, string tmp)
    {
        var pdf = new RawPdf();
        int font = FlatType3(pdf), unplaced = Flat(pdf);
        string res = $"/MediaBox [0 0 600 800] /Resources << /Font << /F1 {font} 0 R /F2 {unplaced} 0 R >> >>";
        int Content(string s) => pdf.Stream("", s);
        int words = Content("BT /F1 12 Tf 100 600 Td (ABAB) Tj ET");
        int scan = Content("0 0 0 rg 100 600 200 100 re f");
        int blank = Content("q Q");
        int sizeless = Content("BT /F1 12 Tf 100 600 Td (ABAB) Tj ET BT /F1 0 Tf 100 500 Td (AB) Tj ET");
        int noCharacters = Content("BT /F1 12 Tf 100 600 Td (ABAB) Tj <00> Tj ET");
        string src = Path.Combine(tmp, "cover-gaps.pdf");
        pdf.Save(src, new[] { words, scan, blank, sizeless, noCharacters }.Select(c => $"{res} /Contents {c} 0 R").ToArray());

        var outcome = PdfTextSearch.Index.For(null, src).Search("abab", CancellationToken.None);
        string got = string.Join(" ", outcome.Gaps.OrderBy(g => g.Key).Select(g => $"{g.Key + 1}:{g.Value}"));
        Check("gaps: the page with only a drawing and the pages with unplaceable text are named, no other",
              got == "2:NoText 4:Unlocatable 5:Unlocatable", got);
        Check("gaps: the matches on those pages are still found", string.Join(",", outcome.Pages) == "0,3,4",
              string.Join(",", outcome.Pages));
        var again = PdfTextSearch.Index.For(null, src);
        again.Search("zz", CancellationToken.None);
        Check("gaps: a cached page keeps its gap", again.Search("abab", CancellationToken.None).Gaps.Count == 3, "");

        WriteUnreadable(Path.Combine(tmp, "cover-unreadable.pdf"));
        outcome = PdfTextSearch.Index.For(null, Path.Combine(tmp, "cover-unreadable.pdf")).Search("abab", CancellationToken.None);
        Check("gaps: a page that cannot be read is named and the next one is still searched",
              outcome.Gaps.TryGetValue(0, out var g0) && g0 == SearchGap.Unreadable && outcome.Pages.SequenceEqual(new[] { 1 }),
              $"{outcome.Gaps.Count} gaps, pages {string.Join(",", outcome.Pages)}");

        var gaps = new Dictionary<int, SearchGap>
        {
            [1] = SearchGap.NoText, [3] = SearchGap.Unlocatable, [4] = SearchGap.Unlocatable, [6] = SearchGap.Unreadable,
        };
        string warning = SearchCoverage.Warning(gaps, new[] { 8 }) ?? "";
        Check("warning: each reason names its pages",
              warning.Contains("scan: page 2.") && warning.Contains("located: pages 4-5.")
              && warning.Contains("searched: page 7.") && warning.Contains("marked: page 9."), warning);
        Check("warning: nothing missed, nothing said",
              SearchCoverage.Warning(new Dictionary<int, SearchGap>(), Array.Empty<int>()) is null
              && SearchCoverage.Note(new Dictionary<int, SearchGap>()) == "", "");
        Check("note: the pages are named", SearchCoverage.Note(gaps) == "No searchable text on page 2. Could not fully search pages 4-5, 7",
              SearchCoverage.Note(gaps));
    }

    /// <summary>Page 1 uses a composite font with no descendant, which the text reader gives up on; page 2 is sound.</summary>
    internal static void WriteUnreadable(string path, string catalog = "")
    {
        var pdf = new RawPdf();
        int font = FlatType3(pdf);
        int broken = pdf.Add("<< /Type /Font /Subtype /Type0 /BaseFont /Broken /Encoding /Identity-H >>");
        int first = pdf.Stream("", "BT /F1 12 Tf 100 600 Td (ABAB) Tj /F2 12 Tf 0 -40 Td <0041> Tj ET");
        int second = pdf.Stream("", "BT /F1 12 Tf 100 600 Td (ABAB) Tj ET");
        pdf.Catalog = catalog;
        pdf.Save(path,
            $"/MediaBox [0 0 600 800] /Resources << /Font << /F1 {font} 0 R /F2 {broken} 0 R >> >> /Contents {first} 0 R",
            $"/MediaBox [0 0 600 800] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {second} 0 R");
    }

    private static void MissingPages(Action<string, bool, string> Check, string tmp)
    {
        string src = Path.Combine(tmp, "cover-missing.pdf"), dest = Path.Combine(tmp, "cover-missing-out.pdf");
        Write(src, p => FlatType3(p), "BT /F1 12 Tf 100 600 Td (ABAB) Tj ET");
        var mark = new[] { new PdfiumInterop.PdfRect(90, 590, 140, 620) };
        var rects = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = mark, [3] = mark };
        if (File.Exists(dest)) File.Delete(dest);

        var outcome = PdfiumInterop.RemoveObjectsIntersecting(src, Path.Combine(tmp, "cover-missing-pdfium.pdf"), rects, true);
        Check("a page that will not load stops the object pass", !outcome.Ok, outcome.Error ?? "reported success");

        var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request { RectsByPage = rects });
        Check("a mark on a page that is not there refuses the whole redaction", !res.Ok && !File.Exists(dest), res.Error ?? "written");
        Check("the refusal names the page", res.Error?.Contains("page 4") == true, res.Error ?? "no error");
    }

    private static void UnreadableText(Action<string, bool, string> Check, string tmp)
    {
        // A second copy of the word in a link address: only knowing the page's words can find it.
        const string link = "/OpenAction << /S /URI /URI (https://example.test/abab) >>";
        var mark = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>>
        {
            [0] = new[] { new PdfiumInterop.PdfRect(90, 590, 140, 620) },
        };
        (bool Written, PdfRedaction.Result Result) Redact(string name, string catalog, bool raster)
        {
            string src = Path.Combine(tmp, $"cover-{name}.pdf"), dest = Path.Combine(tmp, $"cover-{name}-out.pdf");
            WriteUnreadable(src, catalog);
            if (File.Exists(dest)) File.Delete(dest);
            var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request
            {
                RectsByPage = mark,
                RasterizePages = raster ? new[] { 0 } : Array.Empty<int>(),
            });
            return (File.Exists(dest), res);
        }

        var (written, res) = Redact("unread-objects", link, raster: false);
        Check("unread words are not taken to be absent from a link address", !res.Ok && !written,
              res.Error ?? "written with the link unchecked");
        Check("and the refusal names the page", res.Error?.Contains("page 1") == true, res.Error ?? "no error");

        (written, res) = Redact("unread-link", link, raster: true);
        Check("rasterized: unread words are not taken to be absent from a link address", !res.Ok && !written,
              res.Error ?? "written with the link unchecked");
        Check("rasterized: that refusal names the page too", res.Error?.Contains("page 1") == true, res.Error ?? "no error");

        (written, res) = Redact("unread-bookmark", "/Outlines << /First << /Title (abab) >> >>", raster: true);
        Check("rasterized: unread words are not taken to be absent from a bookmark", !res.Ok && !written
              && res.Error?.Contains("page 1") == true, res.Error ?? "written");

        (written, res) = Redact("unread-plain", "", raster: true);
        Check("rasterized: with nowhere else for the words to be, the page is still redacted", res.Ok && written, res.Error ?? "");
    }

    /// <summary>
    /// A marked picture beside forms nested too deep to follow: what the page still uses cannot be
    /// worked out, so the removed picture would stay in the file.
    /// </summary>
    private static void UnwalkableResources(Action<string, bool, string> Check, string tmp)
    {
        var pdf = new RawPdf();
        int picture = pdf.Image(4, 4, 200, 10, 10);
        int form = pdf.Form("0 0 1 1", "", "q Q");
        for (int i = 0; i < 40; i++) form = pdf.Form("0 0 1 1", $"/XObject << /F {form} 0 R >>", "/F Do");
        int content = pdf.Stream("", "q 50 0 0 50 100 600 cm /Im Do Q q 1 0 0 1 400 100 cm /F Do Q");
        string src = Path.Combine(tmp, "cover-deep.pdf"), dest = Path.Combine(tmp, "cover-deep-out.pdf");
        pdf.Save(src, $"/MediaBox [0 0 600 800] /Resources << /XObject << /Im {picture} 0 R /F {form} 0 R >> >> /Contents {content} 0 R");
        if (File.Exists(dest)) File.Delete(dest);

        var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request
        {
            RectsByPage = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>>
            {
                [0] = new[] { new PdfiumInterop.PdfRect(90, 590, 160, 660) },
            },
        });
        Check("a page whose use of pictures cannot be followed is not saved with the removed one inside",
              !res.Ok && !File.Exists(dest), res.Error ?? $"written, {res.ObjectsRemoved} removed");
        Check("that refusal names the page too", res.Error?.Contains("page 1") == true, res.Error ?? "no error");
    }
}
