using TDPdf.Services;

/// <summary>
/// Redacting inside forms within forms, and part of a scan placed as a stamp.
/// </summary>
/// <remarks>
/// Both used to delete the whole scan without a word: a nested form was removed whole on any partial
/// overlap, and a stamp went as "1 annotation removed", which left black boxes on blank paper. The
/// checks look at the RENDERED page as well as the structure, because a scan that is gone leaves
/// nothing behind for a structural check to notice.
///
/// Colours: the scan is green, so "the scan is still there" is a green pixel away from the mark.
/// </remarks>
internal static class RedactNested
{
    private const string Font = "/Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >>";
    private const string Box = "/MediaBox [0 0 600 800]";

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nRedaction inside nested forms and stamps");
        NestedScan(Check, tmp);
        FormText(Check, tmp);
        Stamps(Check, tmp);
    }

    private static Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> Mark(double l, double b, double r, double t) =>
        new() { [0] = new[] { new PdfiumInterop.PdfRect(l, b, r, t) } };

    private static PdfRedaction.Result Apply(string src, string dest,
        IReadOnlyDictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> rects, params int[] raster)
    {
        if (File.Exists(dest)) File.Delete(dest);
        return PdfRedaction.Apply(src, dest, new PdfRedaction.Request { RectsByPage = rects, RasterizePages = raster });
    }

    /// <summary>The colour at a point given in PDF points, y up.</summary>
    private static string At(string path, double x, double y)
    {
        var (px, w, h) = Geometry.RenderFirstPage(path, 1);   // 1 = draw annotations
        int i = ((h - 1 - (int)y) * w + (int)x) * 4;
        int b = px[i], g = px[i + 1], r = px[i + 2];
        return g > 150 && r < 100 && b < 100 ? "green" : r > 240 && g > 240 && b > 240 ? "white"
             : r < 60 && g < 60 && b < 60 ? "black" : r > 150 && g < 100 && b < 100 ? "red" : $"rgb {r},{g},{b}";
    }

    private static void NestedScan(Action<string, bool, string> Check, string tmp)
    {
        // page -> outer form (moved) -> inner form (scaled by 2) -> the scan, 500 x 700 on the page.
        string src = Path.Combine(tmp, "nested-scan.pdf"), dest = Path.Combine(tmp, "nested-scan-out.pdf");
        var pdf = new RawPdf();
        int img = pdf.Image(20, 28, 0, 200, 0);
        int inner = pdf.Form("0 0 250 350", $"/XObject << /Im {img} 0 R >>", "q 250 0 0 350 0 0 cm /Im Do Q");
        int outer = pdf.Form("0 0 500 700", $"/XObject << /In {inner} 0 R >>", "q 2 0 0 2 0 0 cm /In Do Q");
        int c = pdf.Stream("", "q 1 0 0 1 50 50 cm /Out Do Q");
        pdf.Save(src, $"{Box} /Resources << /XObject << /Out {outer} 0 R >> >> /Contents {c} 0 R");
        Check("nested scan: the fixture shows the scan", At(src, 300, 400) == "green" && At(src, 20, 20) == "white", At(src, 300, 400));

        var mark = Mark(200, 300, 260, 330);
        var res = Apply(src, dest, mark);
        Check("nested scan: a partly covered scan two forms deep asks to rasterise",
              !res.Ok && res.PagesNeedingRaster.SequenceEqual(new[] { 0 }), res.Error ?? "reported success");
        Check("nested scan: nothing is removed and nothing is written",
              res.ObjectsRemoved == 0 && !File.Exists(dest), $"{res.ObjectsRemoved} removed");

        res = Apply(src, dest, mark, 0);
        Check("nested scan: rasterising succeeds", res.Ok, res.Error ?? "");
        if (!res.Ok) return;
        Check("nested scan: the marked part is black", At(dest, 230, 315) == "black", At(dest, 230, 315));
        Check("nested scan: the rest of the scan is still there",
              At(dest, 300, 400) == "green" && At(dest, 100, 700) == "green", At(dest, 300, 400));
    }

    /// <summary>
    /// Text and line art inside forms. The engine cannot take one object out of a form (it reports
    /// success and leaves the words in the file), so the page has to be offered for rasterising. What
    /// decides is where the content SHOWS: a form drawn moved or scaled used to be judged by its own
    /// coordinates, which asked about the wrong things and missed the right ones.
    /// </summary>
    private static void FormText(Action<string, bool, string> Check, string tmp)
    {
        const string content =
            "BT /F1 10 Tf 20 300 Td (FORMSECRET) Tj ET\nBT /F1 10 Tf 20 100 Td (FORMKEEP) Tj ET\n" +
            "1 0 0 rg 150 300 50 10 re f\n1 0 0 rg 150 100 50 10 re f\n";
        foreach (var (name, nested) in new[] { ("one deep", false), ("two deep", true) })
        {
            // Inner (x, y) shows at (1.5x + 40, 1.5y + 45): the first line and bar at y 495 to 510,
            // the second at 195 to 210.
            string src = Path.Combine(tmp, $"form-text-{nested}.pdf"), dest = Path.Combine(tmp, $"form-text-{nested}-out.pdf");
            var pdf = new RawPdf();
            int inner = pdf.Form("0 0 300 400", Font, content);
            int c;
            if (nested)
            {
                int outer = pdf.Form("0 0 600 800", $"/XObject << /In {inner} 0 R >>", "q 1.5 0 0 1.5 30 40 cm /In Do Q");
                c = pdf.Stream("", "q 1 0 0 1 10 5 cm /Fm Do Q BT /F1 12 Tf 60 700 Td (PAGETEXT) Tj ET");
                pdf.Save(src, $"{Box} /Resources << {Font} /XObject << /Fm {outer} 0 R >> >> /Contents {c} 0 R");
            }
            else
            {
                c = pdf.Stream("", "q 1.5 0 0 1.5 40 45 cm /Fm Do Q BT /F1 12 Tf 60 700 Td (PAGETEXT) Tj ET");
                pdf.Save(src, $"{Box} /Resources << {Font} /XObject << /Fm {inner} 0 R >> >> /Contents {c} 0 R");
            }
            Check($"form text, {name}: the fixture draws both bars",
                  At(src, 300, 502) == "red" && At(src, 300, 202) == "red", At(src, 300, 502));

            foreach (var (what, mark) in new[] { ("text", Mark(60, 490, 200, 515)), ("line art", Mark(260, 490, 350, 515)) })
            {
                var res = Apply(src, dest, mark);
                Check($"form text, {name}: a mark on {what} asks to rasterise and writes nothing",
                      !res.Ok && res.PagesNeedingRaster.SequenceEqual(new[] { 0 }) && !File.Exists(dest),
                      res.Ok ? "reported success" : res.Error ?? "");
                res = Apply(src, dest, mark, 0);
                Check($"form text, {name}: rasterising clears the mark on {what} and keeps the rest",
                      res.Ok && At(dest, 300, 502) == (what == "text" ? "red" : "black") && At(dest, 300, 202) == "red"
                      && Streams.TextShowingOps(dest) == 0, res.Error ?? "");
            }

            // y 300 is where the first line sits in the form's OWN space; on the page nothing shows there.
            var clear = Apply(src, dest, Mark(10, 290, 250, 320));
            Check($"form text, {name}: a mark where the form shows nothing asks nothing and removes nothing",
                  clear.Ok && clear.ObjectsRemoved == 0 && At(dest, 300, 502) == "red", clear.Error ?? "");
            // The page's own text is still redacted object by object, beside the form.
            var own = Apply(src, dest, Mark(50, 690, 200, 720));
            Check($"form text, {name}: the page's own text still goes without rasterising",
                  own.Ok && own.ObjectsRemoved == 1 && own.Rasterized.Count == 0 && At(dest, 300, 502) == "red", own.Error ?? "");
            // A form covered whole goes whole.
            var whole = Apply(src, dest, Mark(5, 5, 595, 680));
            Check($"form text, {name}: a form covered whole is removed without asking",
                  whole.Ok && At(dest, 300, 502) == "white" && At(dest, 300, 202) == "white", whole.Error ?? "");
        }
    }

    private static void Stamps(Action<string, bool, string> Check, string tmp)
    {
        // A page whose whole scan is a stamp, with the picture one form down as scanners write it.
        string Stamp(string name, string flags, bool picture)
        {
            string path = Path.Combine(tmp, name);
            var pdf = new RawPdf();
            int img = pdf.Image(20, 28, 0, 200, 0);
            int inner = pdf.Form("0 0 500 700", $"/XObject << /Im {img} 0 R >>", "q 500 0 0 700 0 0 cm /Im Do Q");
            int ap = picture
                ? pdf.Form("0 0 500 700", $"/XObject << /In {inner} 0 R >>", "/In Do")
                : pdf.Form("0 0 500 700", Font, "0 0.8 0 rg 0 0 500 700 re f");
            int annot = pdf.Add($"<< /Type /Annot /Subtype /Stamp /Rect [50 50 550 750] /Contents (STAMPNOTE) {flags} /AP << /N {ap} 0 R >> >>");
            int c = pdf.Stream("", "BT /F1 12 Tf 60 770 Td (HEADING) Tj ET");
            pdf.Save(path, $"{Box} /Resources << {Font} >> /Contents {c} 0 R /Annots [{annot} 0 R]");
            return path;
        }
        string dest = Path.Combine(tmp, "stamp-scan-out.pdf");
        var mark = Mark(200, 300, 260, 330);

        string src = Stamp("stamp-scan.pdf", "/F 4", picture: true);
        Check("stamp: the fixture shows the scan", At(src, 300, 400) == "green", At(src, 300, 400));
        var res = Apply(src, dest, mark);
        Check("stamp: a partly covered scan in a stamp asks to rasterise",
              !res.Ok && res.PagesNeedingRaster.SequenceEqual(new[] { 0 }) && !File.Exists(dest), res.Error ?? "reported success");
        res = Apply(src, dest, mark, 0);
        Check("stamp: rasterising succeeds", res.Ok, res.Error ?? "");
        if (res.Ok)
        {
            Check("stamp: the marked part is black", At(dest, 230, 315) == "black", At(dest, 230, 315));
            Check("stamp: the rest of the scan is still there",
                  At(dest, 300, 400) == "green" && At(dest, 100, 700) == "green", At(dest, 300, 400));
            Check("stamp: the stamp itself, and its note, are not in the file",
                  !System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(dest)).Contains("STAMPNOTE")
                  && PdfRedaction.FindSurvivingAnnotations(dest, mark).Count == 0, "");
            Check("stamp: it is counted as removed, because the document no longer has it", res.AnnotationsRemoved == 1, $"{res.AnnotationsRemoved}");
            using var d = PdfSharpCore.Pdf.IO.PdfReader.Open(dest, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Import);
            Check("stamp: the original picture is not in the file, only the page image",
                  Streams.Images(dest).Count == 1, $"{Streams.Images(dest).Count} images");
        }

        // Covered whole, hidden, or not a picture: removed as before, no question.
        res = Apply(src, dest, Mark(40, 40, 560, 760));
        Check("stamp: one covered whole is removed without asking", res.Ok && res.AnnotationsRemoved == 1, res.Error ?? "");
        res = Apply(Stamp("stamp-hidden.pdf", "/F 2", picture: true), dest, mark);
        Check("stamp: a hidden one is removed without asking", res.Ok && res.AnnotationsRemoved == 1, res.Error ?? "");
        res = Apply(Stamp("stamp-drawn.pdf", "/F 4", picture: false), dest, mark);
        Check("stamp: one without a picture is removed without asking", res.Ok && res.AnnotationsRemoved == 1, res.Error ?? "");
        Streamed(Check, tmp);
    }

    /// <summary>A stamp whose drawing instructions decide it: an image written into them, or instructions nobody can read.</summary>
    private static void Streamed(Action<string, bool, string> Check, string tmp)
    {
        bool Asks(string filter, string content)
        {
            string path = Path.Combine(tmp, "stamp-streamed.pdf");
            var pdf = new RawPdf();
            int ap = pdf.Form("0 0 500 700", Font, content, filter);
            int annot = pdf.Add($"<< /Type /Annot /Subtype /Stamp /Rect [50 50 550 750] /F 4 /AP << /N {ap} 0 R >> >>");
            int c = pdf.Stream("", "BT /F1 12 Tf 60 770 Td (HEADING) Tj ET");
            pdf.Save(path, $"{Box} /Resources << {Font} >> /Contents {c} 0 R /Annots [{annot} 0 R]");
            return PdfRedaction.FindPartlyCoveredPictures(path, Mark(200, 300, 260, 330)).Count == 1;
        }
        const string image = "/W 1 /H 1 /BPC 8 /CS /G ID x EI Q";
        Check("stamp: an image written into its instructions is seen",
              Asks("", "q 500 0 0 700 0 0 cm\nBI " + image) && Asks("", "BI " + image) && Asks("", "[1 2]BI/W 1 /H 1 ID x EI"), "");
        Check("stamp: BI and ID that are not operators, or are the wrong way round, are not an image",
              !Asks("", "/BI gs /ID gs 0 0 5 5 re f") && !Asks("", "q ID x BI Q") && !Asks("", "ABI IDE BID "), "");
        Check("stamp: instructions that cannot be read count as a picture",
              Asks("/Filter /RunLengthDecode", "xx") && Asks("/Filter /NoSuchFilter", "xx") && Asks("/Filter /FlateDecode", "not packed")
              && Asks("/Filter [/ASCIIHexDecode] /DecodeParms [null null]", "4249>"), "");

        // 300 KB of BI with nothing to end them: a search that starts over at each takes a minute.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool asked = Asks("", string.Concat(Enumerable.Repeat("BI ", 100_000)));
        Check("stamp: any number of BI without an ID is read in one pass", !asked && clock.Elapsed.TotalSeconds < 15, $"{clock.Elapsed.TotalSeconds:F1} s");
    }
}
