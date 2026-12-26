using System.Text;
using System.Windows;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using TDPdf;
using TDPdf.Services;

/// <summary>
/// What is done to a page AFTER it was redacted: a second redaction, and every kind of mark TDPdf
/// draws. Each is compared with the same step on the file that was never redacted.
/// </summary>
/// <remarks>
/// PDFium rewrites a redacted page as "q ... Q" followed by whatever transform the original left
/// standing at the end of its stream. PdfSharpCore took the leading "q" as proof that the page restores
/// its own state and drew straight after it, so a signature came out upside down, a quarter of the size
/// and in the wrong corner. Positions are judged from pixels, because operators cannot show that.
/// </remarks>
internal static class RedactThenAdd
{
    private const int W = 612, H = 792;

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\n== After a redaction: a second one, and new marks ==");
        Wrapping(Check);
        KeptMarks(Check);
        Check("the demo agreement is found", Demo().Any(), "");
        foreach (var (name, src, first, second) in Fixtures(tmp).Concat(Demo()))
        {
            string once = Redact(tmp, src, name + "-1", first, Check, out _);
            if (once.Length == 0) continue;

            // Straight on (the window redacts its own rewritten working copy), and after a save and reopen.
            string saved = Path.Combine(tmp, name + "-1-saved.pdf");
            using (var d = PdfReader.Open(once, PdfDocumentOpenMode.Modify)) d.Save(saved);
            foreach (var (how, from) in new[] { ("at once", once), ("after save and reopen", saved) })
            {
                string twice = Redact(tmp, from, name + (from == once ? "-2" : "-2s"), second, Check, out var rects);
                if (twice.Length == 0) continue;
                Check($"{name}, second redaction {how}: both words are gone from the file",
                      !Holds(twice, first) && !Holds(twice, second), $"first there: {Holds(twice, first)}, second there: {Holds(twice, second)}");
                Check($"{name}, control {how}: the check does see the second word before that", Holds(from, second), "");
                var stray = Box(Pixels(from), Pixels(twice), rects);
                Check($"{name}, second redaction {how}: nothing outside the marks changed", stray is null, $"{stray}");
                Check($"{name}, control {how}: the removed word itself is seen as a change", Box(Pixels(from), Pixels(twice), []) is not null, "");
            }

            // The same second redaction, turning the page into an image: a black box, in the right place.
            string image = Redact(tmp, saved, name + "-2i", second, Check, out var boxes, asImage: true);
            if (image.Length > 0)
            {
                var px = Pixels(image);
                var b = boxes[0];
                bool Dark(double x, double y) { int i = ((int)(H - y) * W + (int)x) * 4; return px[i] < 40 && px[i + 1] < 40 && px[i + 2] < 40; }
                Check($"{name}, second redaction as an image: the box is black from corner to corner, and the word is gone",
                      Dark(b.Left + 2, b.Bottom + 2) && Dark(b.Right - 2, b.Top - 2) && Dark(b.Left + 2, b.Top - 2) && Dark(b.Right - 2, b.Bottom + 2)
                      && !Holds(image, second) && !Holds(image, first), "");
                // A picture of text differs from the text at every edge, so neighbourhoods are compared.
                byte[] before = Soft(Pixels(saved)), after = Soft(px);
                var stray = Box(before, after, boxes);
                Check($"{name}, second redaction as an image: nothing else moved", stray is null, $"{stray}");
                var moved = new byte[px.Length];
                Array.Copy(px, 0, moved, 3 * 4, px.Length - 3 * 4);
                Check($"{name}, control: a shift of 3 pixels would be seen", Box(before, Soft(moved), boxes) is not null, "");
            }

            foreach (var (kind, add) in Kinds())
            {
                var plain = Footprint(tmp, src, name + "-plain", add);
                foreach (var (how, from) in new[] { ("one redaction", once), ("two redactions", Path.Combine(tmp, name + "-2.pdf")) })
                {
                    var after = Footprint(tmp, from, name + "-after", add);
                    Check($"{name}, {kind} after {how}: same place and size as without",
                          plain is { } p && after is { } a && Math.Abs(p.L - a.L) <= 2 && Math.Abs(p.T - a.T) <= 2
                          && Math.Abs(p.R - a.R) <= 2 && Math.Abs(p.B - a.B) <= 2, $"without {plain}, after {after}");
                }
            }
        }
    }

    /// <summary>A page is wrapped before anything is drawn on it, unless it is certain that it restores its own state.</summary>
    private static void Wrapping(Action<string, bool, string> Check)
    {
        foreach (var (content, isolated) in new[]
                 {
                     ("q\n1 0 0 1 5 5 cm\nQ\n", true), ("q\nq 1 g Q\n(a \\) Q ( ) q) Tj /Q gs [<51> 2] 0 d Q", true), ("q\n% Q\n1 g Q ", true),
                     ("q\n1 g Q\n.24 0 0 -.24 0 792 cm\n", false), ("q\n1 g Q\nq 1 g Q\n", false), ("q\n1 g\n", false),
                     ("1 g q Q", false), ("q\nBI /W 1 ID Q EI Q", false), ("q\n(open Q", false), ("q\nQ Q", false), ("", false),
                 })
        {
            using var doc = new PdfDocument();
            var page = doc.AddPage();
            page.Contents.AppendContent().CreateStream(Encoding.Latin1.GetBytes(content));
            using (var fresh = new MemoryStream())
            {
                doc.Save(fresh, false);
                using var re = PdfReader.Open(new MemoryStream(fresh.ToArray()), PdfDocumentOpenMode.Modify);
                re.Pages[0].Contents.AppendContent().CreateStream("0 g\n"u8.ToArray());
                string now = Encoding.Latin1.GetString(re.Pages[0].Contents.Elements.GetDictionary(0)!.Stream.UnfilteredValue);
                bool wrapped = now.TrimEnd() != content.TrimEnd();
                Check($"before drawing, \"{content.Replace("\n", " ")}\" is {(isolated || content.Length == 0 ? "left alone" : "wrapped")}",
                      wrapped == !(isolated || content.Length == 0), now.Replace("\n", " "));
            }
        }
    }

    /// <summary>The user's own marks: those touching a redacted area go, all others stay.</summary>
    private static void KeptMarks(Action<string, bool, string> Check)
    {
        static RedactionOverlay.Box BoxOf(PageAnnotation a) => a switch
        {
            HighlightAnnotation h => new(h.Bounds.X, h.Bounds.Y, h.Bounds.Width, h.Bounds.Height),
            TextEditAnnotation t => new(t.OriginalBounds.X, t.OriginalBounds.Y, t.OriginalBounds.Width, t.OriginalBounds.Height),
            _ => new(double.NaN, 0, 0, 0),
        };
        HighlightAnnotation At(double x, double y) => new() { Bounds = new Rect(x, y, 50, 10) };
        var under = At(110, 105); var edge = At(200, 100); var beside = At(201, 100); var otherPage = At(110, 105);
        var lost = new TextAnnotation { Content = "place unknown" };
        var replaced = new TextEditAnnotation { OriginalBounds = new Rect(90, 100, 20, 10) };
        var marks = new Dictionary<int, List<PageAnnotation>> { [0] = [under, edge, beside, lost, replaced], [1] = [otherPage] };
        var areas = new Dictionary<int, IReadOnlyList<RedactionOverlay.Box>> { [0] = [new(100, 100, 100, 20)] };
        var hit = RedactionOverlay.Touching(marks, areas, BoxOf);
        Check("a mark under or at the edge of a redacted area goes, and one whose place is unknown",
              hit.Contains(under) && hit.Contains(edge) && hit.Contains(lost) && hit.Contains(replaced), $"{hit.Count}");
        Check("marks beside it and on other pages stay", !hit.Contains(beside) && !hit.Contains(otherPage), $"{hit.Count}");
        Check("lines past the end of a text box count: height grows by the line step the save uses",
              RedactionOverlay.TextHeight(1, 0, 10) == 18 && RedactionOverlay.TextHeight(4, 0, 10) == 54 && RedactionOverlay.TextHeight(3, 20, 10) == 58, "");
        Check("nothing is said when no mark is touched", RedactionOverlay.Note([]) == "", "");
        Check("the count is said, and that replaced text shows its original again",
              RedactionOverlay.Note([under]).Contains("1 item you added") && !RedactionOverlay.Note([under]).Contains("original")
              && RedactionOverlay.Note(hit).Contains("4 items") && RedactionOverlay.Note(hit).Contains("the original shows again"), RedactionOverlay.Note(hit));

        string main = HandTestFaults.Source("MainWindow.xaml.cs");
        string apply = HandTestFaults.Body(main, "ApplyRedactionsAsync"), adopt = HandTestFaults.Body(main, "AdoptRedactedFile");
        Check("the window keeps the untouched marks, and no longer calls saved ones unsaved",
              adopt.Contains("list.RemoveAll(touched.Contains)") && !adopt.Contains("_annotations.Clear()")
              && apply.Contains("RedactionOverlay.Note(touched)") && !apply.Contains("unsaved annotation"), "");
        Check("typed form values are written before the redaction reads the file",
              apply.IndexOf("WriteFormValuesToDocument();", StringComparison.Ordinal) is > 0 and var w && w < apply.IndexOf("_doc!.Save(source)", StringComparison.Ordinal), "");
        Check("the search bar moves clear of every tool bar",
              HandTestFaults.Body(HandTestFaults.Source("MainWindow.Search.cs"), "KeepSearchBarClear").Contains("_redactSettingsBar"), "");
    }

    private readonly record struct Px(int L, int T, int R, int B);

    private static IEnumerable<(string Name, string Path, string First, string Second)> Fixtures(string tmp)
    {
        const string F = "/Font << /F1 1 0 R >>";
        string Make(string file, params string[] streams)
        {
            var pdf = new RawPdf();
            pdf.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
            var ids = streams.Select(s => pdf.Stream("", s)).ToList();
            string path = Path.Combine(tmp, file);
            pdf.Save(path, $"/MediaBox [0 0 {W} {H}] /Resources << {F} >> /Contents [{string.Join(" ", ids.Select(i => i + " 0 R"))}]");
            return path;
        }
        // Text drawn upright under a flipped, scaled page transform, as browsers write it.
        static string T(string s, int x, int y) => $"q BT /F1 80 Tf 1 0 0 -1 {x} {y} Tm ({s}) Tj ET Q\n";
        const string flip = ".25 0 0 -.25 0 792 cm\n";
        yield return ("flipped page", Make("rta-flip.pdf",
            flip + T("ALPHAWORD", 300, 400) + T("BRAVOWORD", 300, 700) + T("Kept line", 300, 1000)), "ALPHAWORD", "BRAVOWORD");
        yield return ("flipped page in parts", Make("rta-parts.pdf",
            flip + T("ALPHAWORD", 300, 400), T("BRAVOWORD", 300, 700), T("Kept line", 300, 1000)), "ALPHAWORD", "BRAVOWORD");
        yield return ("open q in parts", Make("rta-openq.pdf",
            "q\n" + flip, T("ALPHAWORD", 300, 400) + "1 0 0 1 100 0 cm\n", T("BRAVOWORD", 300, 700) + T("Kept line", 300, 1000), "Q\n"), "ALPHAWORD", "BRAVOWORD");
        yield return ("plain page", Make("rta-plain.pdf",
            "BT /F1 20 Tf 75 700 Td (ALPHAWORD) Tj ET\nBT /F1 20 Tf 75 600 Td (BRAVOWORD) Tj ET\nBT /F1 20 Tf 75 500 Td (Kept line) Tj ET\n"), "ALPHAWORD", "BRAVOWORD");
    }

    private static IEnumerable<(string Name, string Path, string First, string Second)> Demo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string at = Path.Combine(dir.FullName, "build/screenshots/demo/services-agreement.pdf");
            if (File.Exists(at)) { yield return ("the demo agreement", at, "Harbor", "Confidentiality"); yield break; }
        }
    }

    private static IEnumerable<(string Kind, Action<PdfDocument> Add)> Kinds()
    {
        var layout = new AnnotationTextLayout(_ => (100, 28), (ta, _) => ta.Content.Split('\n').ToList());
        Action<PdfDocument> Mark(PageAnnotation a) => d => AnnotationBaker.Bake(d,
            new Dictionary<int, List<PageAnnotation>> { [0] = [a] }, _ => (W, H), layout);

        yield return ("a signature", Mark(new SignatureAnnotation
        {
            Position = new Point(330, 560), SourceWidth = 200, SourceHeight = 80,
            Strokes = [[new Point(5, 70), new Point(60, 5), new Point(190, 40)]],
        }));
        yield return ("a text box", Mark(new TextAnnotation { Position = new Point(330, 560), Content = "Added text", FontSize = 24 }));
        yield return ("a highlight", Mark(new HighlightAnnotation { Bounds = new Rect(330, 560, 150, 30) }));
        yield return ("a drawing", Mark(new InkAnnotation { Points = [new Point(330, 560), new Point(480, 600)], StrokeWidth = 4 }));
        yield return ("a stamp", Mark(new StampAnnotation { Position = new Point(330, 560), SourceWidth = 200, SourceHeight = 60, StampId = "Approved", Label = "APPROVED" }));
        yield return ("a page number", d => WatermarkWriter.Apply(d, new WatermarkSpec { HasWatermark = false, PageNumbers = true, NumberFontSize = 20, Pages = [0] }));
        yield return ("a watermark in front", d => WatermarkWriter.Apply(d, new WatermarkSpec { Layer = WatermarkLayer.Over, Opacity = 1, Pages = [0] }));
        yield return ("a watermark behind", d => WatermarkWriter.Apply(d, new WatermarkSpec { Layer = WatermarkLayer.Behind, Opacity = 1, Pages = [0] }));
    }

    private static string Redact(string tmp, string src, string name, string word, Action<string, bool, string> Check,
                                 out List<PdfiumInterop.PdfRect> rects, bool asImage = false)
    {
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(src))
            rects = pig.GetPage(1).GetWords().Where(w => w.Text.Trim('.', ',') == word)
                .Select(w => new PdfiumInterop.PdfRect(w.BoundingBox.Left - 3, w.BoundingBox.Bottom - 6, w.BoundingBox.Right + 3, w.BoundingBox.Top + 6)).ToList();
        string dest = Path.Combine(tmp, name + ".pdf");
        File.Delete(dest);
        var r = PdfRedaction.Apply(src, dest, new PdfRedaction.Request
        {
            RectsByPage = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = rects },
            RemovePartialOverlaps = true,
            RasterizePages = asImage ? [0] : [],
        });
        Check($"{name}: {word} is found and redacted", rects.Count == 1 && r.Ok, $"{rects.Count} found; {r.Error}");
        return r.Ok ? dest : "";
    }

    private static bool Holds(string path, string word)
    {
        using var d = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
        // PDFium writes the text it keeps as hex strings, so the word is looked for both ways.
        string hex = Convert.ToHexString(Encoding.Latin1.GetBytes(word));
        foreach (var o in d.Internals.GetAllObjects())
            if (o is PdfDictionary { Stream: { } s })
            {
                string text = Encoding.Latin1.GetString(s.UnfilteredValue);
                if (text.Contains(word, StringComparison.Ordinal) || text.Contains(hex, StringComparison.OrdinalIgnoreCase)) return true;
            }
        using (var pig = UglyToad.PdfPig.PdfDocument.Open(path))
            if (pig.GetPage(1).Text.Contains(word, StringComparison.Ordinal)) return true;
        return File.ReadAllText(path, Encoding.Latin1).Contains(word, StringComparison.Ordinal);
    }

    private static byte[] Pixels(string path) => PdfiumInterop.RenderPageWithAnnotations(path, 0, W, H)!;

    /// <summary>Each pixel as the average of its 5 by 5 neighbourhood.</summary>
    private static byte[] Soft(byte[] a)
    {
        var o = new byte[a.Length];
        for (int y = 2; y < H - 2; y++)
            for (int x = 2; x < W - 2; x++)
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int dy = -2; dy <= 2; dy++)
                        for (int dx = -2; dx <= 2; dx++) sum += a[((y + dy) * W + x + dx) * 4 + c];
                    o[(y * W + x) * 4 + c] = (byte)(sum / 25);
                }
        return o;
    }

    /// <summary>The box, in pixels, of everything that differs between two renders, leaving out <paramref name="except"/>.</summary>
    private static Px? Box(byte[] a, byte[] b, IReadOnlyList<PdfiumInterop.PdfRect> except)
    {
        int l = W, t = H, r = -1, bo = -1;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                if (Math.Abs(a[i] - b[i]) <= 40 && Math.Abs(a[i + 1] - b[i + 1]) <= 40 && Math.Abs(a[i + 2] - b[i + 2]) <= 40) continue;
                if (except.Any(e => x >= e.Left - 3 && x <= e.Right + 3 && H - y >= e.Bottom - 3 && H - y <= e.Top + 3)) continue;
                l = Math.Min(l, x); r = Math.Max(r, x); t = Math.Min(t, y); bo = Math.Max(bo, y);
            }
        return r < 0 ? null : new Px(l, t, r, bo);
    }

    private static Px? Footprint(string tmp, string src, string name, Action<PdfDocument> add)
    {
        string dest = Path.Combine(tmp, name + ".pdf");
        using (var d = PdfReader.Open(src, PdfDocumentOpenMode.Modify)) { add(d); d.Save(dest); }
        return Box(Pixels(src), Pixels(dest), []);
    }
}
