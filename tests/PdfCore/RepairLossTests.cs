using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using TDPdf.Services;

/// <summary>
/// A damaged file is used from its repaired copy only when the copy still has everything: whatever PDFium
/// left out is named and the file refused. A page that was blank to begin with is not a loss.
/// </summary>
internal static class RepairLossTests
{
    /// <summary>A six-page file with one of each thing a page can lose, and where each object lies in it.</summary>
    private sealed class Fixture
    {
        internal readonly Dictionary<int, (int From, int To)> At = [];
        internal readonly byte[] Bytes;

        internal const int PageOne = 3, Font = 9, FirstContents = 10, SecondHalf = 16, Image = 17, Stamp = 18,
            Look = 19, Field = 20, Unused = 21, Free = 22, Shared = 23, Orphan = 24;

        internal Fixture(string lastPage = "/Contents 15 0 R")
        {
            var sb = new StringBuilder("%PDF-1.4\n");
            void Obj(int n, string body)
            {
                int from = sb.Length;
                sb.Append($"{n} 0 obj\n{body}\nendobj\n");
                At[n] = (from, sb.Length);
            }
            void Stream(int n, string dict, string data) => Obj(n, $"<< {dict} /Length {data.Length} >>\nstream\n{data}\nendstream");
            Obj(1, $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{Field} 0 R] >> >>");
            Obj(2, $"<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R 6 0 R 7 0 R 8 0 R] /Count 6 /Resources {Shared} 0 R /MediaBox [0 0 200 200] >>");
            string[] page =
            [
                $"/Contents 10 0 R /Resources << /Font << /F1 {Font} 0 R >> /XObject << /X1 {Image} 0 R >> >>",
                $"/Contents [11 0 R {SecondHalf} 0 R]",
                "/Contents 12 0 R",
                $"/Contents 13 0 R /Annots [{Stamp} 0 R]",
                $"/Contents 14 0 R /Annots [{Field} 0 R]",
                lastPage,
            ];
            for (int i = 0; i < 6; i++) Obj(PageOne + i, $"<< /Type /Page /Parent 2 0 R {page[i]} >>");
            Obj(Font, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
            for (int i = 0; i < 6; i++) Stream(FirstContents + i, "", $"BT /F1 12 Tf 20 100 Td (PAGE{i + 1}) Tj ET");
            Stream(SecondHalf, "", "BT /F1 12 Tf 20 60 Td (MORE) Tj ET");
            Stream(Image, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /BitsPerComponent 8 /ColorSpace /DeviceGray", "abcd");
            Obj(Stamp, $"<< /Type /Annot /Subtype /Stamp /Rect [10 10 50 50] /AP << /N {Look} 0 R >> >>");
            Stream(Look, "/Type /XObject /Subtype /Form /BBox [0 0 40 40]", "0 0 40 40 re f");
            Obj(Field, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /V (Ann) /Rect [10 10 90 30] /P 7 0 R >>");
            Obj(Unused, "<< /Nobody /Needs /This true >>");
            Obj(Shared, $"<< /Font << /F1 {Font} 0 R >> >>");
            Stream(Orphan, "", "");
            int xref = sb.Length;
            sb.Append("xref\n0 25\n0000000000 65535 f \n");
            for (int n = 1; n <= 24; n++)
                sb.Append(At.TryGetValue(n, out var at) ? $"{at.From:0000000000} 00000 n \n" : "0000000000 00001 f \n");
            sb.Append($"trailer\n<< /Size 25 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            Bytes = Encoding.ASCII.GetBytes(sb.ToString());
        }

        internal byte[] Wipe(byte fill, params int[] objects) => Fill(fill, [.. objects.Select(n => At[n])]);

        internal byte[] Fill(byte fill, params (int From, int To)[] holes)
        {
            byte[] b = (byte[])Bytes.Clone();
            foreach (var (from, to) in holes) b.AsSpan(from, to - from).Fill(fill);
            return b;
        }

        /// <summary>Overwrites a piece of one object's text, the same length.</summary>
        internal byte[] Within(int n, string text, char fill)
        {
            int at = Bytes.AsSpan(At[n].From, At[n].To - At[n].From).IndexOf(Encoding.ASCII.GetBytes(text));
            if (at < 0) throw new InvalidOperationException($"fixture: {text}");
            return Fill((byte)fill, (At[n].From + at, At[n].From + at + text.Length));
        }
    }

    /// <summary>One page, a cross-reference stream, and the font packed in object stream 6; object 5 is unused.</summary>
    private static byte[] Modern(out Dictionary<int, (int From, int To)> at)
    {
        var sb = new StringBuilder("%PDF-1.5\n");
        var places = at = [];
        void Obj(int n, string body)
        {
            int from = sb.Length;
            sb.Append($"{n} 0 obj\n{body}\nendobj\n");
            places[n] = (from, sb.Length);
        }
        const string Text = "BT /F1 12 Tf 20 100 Td (HELLO) Tj ET", Packed = "7 0 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 7 0 R >> >> >>");
        Obj(4, $"<< /Length {Text.Length} >>\nstream\n{Text}\nendstream");
        Obj(5, "<< /Nobody /Needs /This true >>");
        Obj(6, $"<< /Type /ObjStm /N 1 /First 4 /Length {Packed.Length} >>\nstream\n{Packed}\nendstream");
        int xref = sb.Length;
        var rows = new StringBuilder("00 00000000 00 ");
        for (int n = 1; n <= 6; n++) rows.Append($"01 {places[n].From:X8} 00 ");
        rows.Append($"02 {6:X8} 00 ").Append($"01 {xref:X8} 00>");
        sb.Append($"8 0 obj\n<< /Type /XRef /Size 9 /W [1 4 1] /Root 1 0 R /Filter /ASCIIHexDecode /Length {rows.Length} >>\nstream\n{rows}\nendstream\nendobj\n");
        sb.Append($"startxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static string TextOf(string path)
    {
        try
        {
            using var d = UglyToad.PdfPig.PdfDocument.Open(path);
            return string.Join("|", d.GetPages().Select(p => p.Text.Trim()));
        }
        catch (Exception ex) { return "UNREADABLE " + ex.Message; }
    }

    private static Exception? Error(Action a) { try { a(); return null; } catch (Exception ex) { return ex; } }

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nA repair that loses something is refused");
        int n = 0;
        var made = new List<string>();
        string Work() { string p = Path.Combine(tmp, $"loss-work-{++n}.pdf"); made.Add(p); return p; }
        string In(byte[] bytes) { string p = Path.Combine(tmp, $"loss-in-{++n}.pdf"); File.WriteAllBytes(p, bytes); return p; }
        string outp = Path.Combine(tmp, "loss-out.pdf");
        const string All = "PAGE1|PAGE2MORE|PAGE3|PAGE4|PAGE5|PAGE6";

        var f = new Fixture();
        Check("control: the sound file reads whole", TextOf(In(f.Bytes)) == All, TextOf(In(f.Bytes)));

        void Refused(string name, byte[] bytes, params string[] says)
        {
            string path = In(bytes);
            Check($"{name}: control, the reader refuses the file and PDFium takes it",
                Error(() => PdfReader.Open(path, PdfDocumentOpenMode.Import).Dispose()) is not null
                && PdfiumInterop.TryPdfiumRepair(path, Path.Combine(tmp, "loss-control.pdf")), "");
            using var target = new PdfDocument();
            target.AddPage();
            var ex = Error(() => PdfPageAssembly.AppendFile(target, path, Work));
            Check($"{name}: refused, saying what is gone", ex is PdfContentLostException && says.All(s => ex.Message.Contains(s)), ex?.Message ?? "accepted");
            Check($"{name}: nothing was added or left behind, and the file is untouched",
                target.PageCount == 1 && !File.Exists(made[^1]) && bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{target.PageCount}");
        }

        // The reviewer's file: the content of pages 3 to 5 overwritten, the rest intact.
        foreach (var (name, fill) in new[] { ("zeros", (byte)0), ("spaces", (byte)' '), ("junk", (byte)'x') })
            Refused($"pages 3 to 5 overwritten with {name}", f.Wipe(fill, 12, 13, 14), "page content on pages 3-5");

        Refused("one part of a page's content", f.Wipe(0, Fixture.SecondHalf), "page content on page 2");
        Refused("a font", f.Wipe(0, Fixture.Font), "a font on page");
        Refused("a picture", f.Wipe(0, Fixture.Image), "a picture or drawing on page 1");
        Refused("an annotation", f.Wipe(0, Fixture.Stamp), "annotations or form fields on page 4");
        Refused("an annotation's appearance", f.Wipe(0, Fixture.Look), "annotations or form fields on page 4");
        Refused("a form field", f.Wipe(0, Fixture.Field), "annotations or form fields on page 5");
        Refused("resources the pages share", f.Wipe(0, Fixture.Shared), "a resource on pages");
        Refused("a page", f.Wipe(0, 5), "the whole page on page 3");
        Refused("a key inside a page", f.Within(7, "/Contents", 'x'), "page data on page 5");
        Refused("a reference inside a page", f.Within(4, "11 0 R", 'x'), "page data on page 2");
        Refused("a field's value", f.Within(Fixture.Field, "/V (Ann)", 'x'), "form fields on page 5");
        int mid = f.At[12].From + f.At[12].To >> 1;
        Refused("the end of one page's content and the start of the next", f.Fill(0, (mid, f.At[13].From + 12)), "page content on pages 3-4");
        // On its own the reader takes this one, so it needs other damage to come here at all.
        Refused("the end of one page's content", f.Fill(0, (mid, f.At[12].To), f.At[Fixture.Unused]), "page content on page 3");

        // The two other ways in: the command line's open, and Merge Files.
        string gone = In(f.Wipe(0, 12, 13, 14));
        foreach (var mode in new[] { PdfDocumentOpenMode.Import, PdfDocumentOpenMode.Modify })
        {
            var ex = Error(() => PdfSourceRepair.Open(gone, mode, Work, out _).Dispose());
            Check($"extract, split, flatten and OCR ({mode}): refused", ex is PdfContentLostException, ex?.Message ?? "accepted");
        }
        var loaded = MergeSourceLoader.Load(1, gone, "gone", null, Work);
        Check("Merge Files: refused, with the reason", loaded.Outcome == MergeSourceLoader.Outcome.Failed && loaded.Error!.Contains("pages 3-5"), loaded.Error ?? "accepted");

        // Damage that costs nothing is still repaired: an object no page uses.
        void Accepted(string name, Fixture file, string text)
        {
            string path = In(file.Wipe((byte)'x', Fixture.Unused));
            string? lost = null;
            var ex = Error(() =>
            {
                using var target = new PdfDocument();
                var added = PdfPageAssembly.AppendFile(target, path, Work);
                target.Save(outp);
                if (!added.Repaired || added.Pages != 6) lost = $"{added}";
            });
            Check($"{name}: accepted from a repaired copy", ex is null && lost is null, ex?.Message ?? lost ?? "");
            Check($"{name}: the result can be searched on every page", TextOf(outp) == text, TextOf(outp));
        }
        Accepted("nothing lost", f, All);
        const string Blank = "PAGE1|PAGE2MORE|PAGE3|PAGE4|PAGE5|";
        Accepted("a page with no content entry", new Fixture(""), Blank);
        Accepted("a page whose content is null", new Fixture("/Contents null"), Blank);
        Accepted("a page whose content is an empty list", new Fixture("/Contents []"), Blank);
        Accepted("a page whose content is an empty stream", new Fixture($"/Contents {Fixture.Orphan} 0 R"), Blank);
        Accepted("a page whose content the file says was deleted", new Fixture($"/Contents {Fixture.Free} 0 R"), Blank);
        Accepted("a content list with an entry the file says was deleted", new Fixture($"/Contents [15 0 R {Fixture.Free} 0 R]"), All);

        // A blank page of a sound file, saved again, must not stop the search either.
        using (var target = new PdfDocument())
        {
            PdfPageAssembly.AppendFile(target, In(new Fixture("/Contents null").Bytes));
            target.Save(outp);
            Check("a sound file's blank page can be searched too", TextOf(outp) == Blank, TextOf(outp));
        }
        PdfMerger.Merge([new MergeSource(1, "blank", In(new Fixture("/Contents null").Bytes), 6)],
            [.. Enumerable.Range(0, 6).Select(i => new MergePage(1, i))], outp, null, CancellationToken.None);
        Check("and through Merge Files", TextOf(outp) == Blank, TextOf(outp));

        // The modern layout: the table is a stream, and the font sits inside an object stream.
        byte[] modern = Modern(out var damage);
        Check("control: the modern file reads whole", TextOf(In(modern)) == "HELLO", TextOf(In(modern)));
        byte[] With(params (int From, int To)[] holes)
        {
            byte[] b = (byte[])modern.Clone();
            foreach (var (from, to) in holes) b.AsSpan(from, to - from).Fill((byte)'x');
            return b;
        }
        var fine = Error(() =>
        {
            using var target = new PdfDocument();
            PdfPageAssembly.AppendFile(target, In(With(damage[5])), Work);
            target.Save(outp);
        });
        Check("a modern file with harmless damage is accepted", fine is null && TextOf(outp) == "HELLO", fine?.Message ?? TextOf(outp));
        Refused("a modern file's object stream", With(damage[6]), "a font on page 1");
        Refused("a modern file's page content", With(damage[4]), "page content on page 1");

        // What the combined drop says.
        var report = new CombineReport();
        Check("combined drop: nothing to say when all went well", report.Text() is null, "");
        report.Repaired(Path.Combine(tmp, "mended.pdf"));
        Check("combined drop: a repaired copy is mentioned", report.Text()!.Contains("mended.pdf") && report.Text()!.Contains("repaired copy") && report.Skipped == 0, report.Text()!);
        report.Skip(Path.Combine(tmp, "gone.pdf"), Error(() => PdfSourceRepair.Open(gone, PdfDocumentOpenMode.Import, Work, out _))!);
        report.Skip("locked.pdf", new InvalidOperationException("A password is required."));
        string said = report.Text()!;
        Check("combined drop: a refused file is named with its reason", said.Contains("gone.pdf: ") && said.Contains("page content on pages 3-5"), said);
        Check("combined drop: so is a protected one", said.Contains("locked.pdf: It is protected with a password.") && report.Skipped == 2, said);
    }
}
