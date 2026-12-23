using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

/// <summary>
/// A PDF updated in place carries two versions of the same object, and the newest one must win
/// whichever way each version is stored: as a plain object or inside an object stream.
/// </summary>
/// <remarks>
/// The reader used to load every object stream entry of every revision over whatever was there, so
/// a page saved into an object stream and later rewritten as a plain object came back as the old
/// page, and the next save wrote the old page over the user's newer work.
/// </remarks>
internal static class XrefRevisions
{
    private enum Store { Plain, Packed }

    /// <summary>
    /// A one-page file whose page is 200pt wide, then an update making it 400pt wide.
    /// <paramref name="newXref"/> is the object number of the update's own xref stream.
    /// </summary>
    private static byte[] Build(Store first, Store? second, int newXref = 9, bool tableUpdate = false)
    {
        var ms = new MemoryStream();
        void Ascii(string s) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); }
        static string Page(int w) => $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} 300] >>";

        // Writes the page, returning its xref entries.
        List<(int num, int type, long f2, int f3)> WritePage(Store how, int width, int holder)
        {
            long at = ms.Position;
            if (how == Store.Plain)
            {
                Ascii($"3 0 obj\n{Page(width)}\nendobj\n");
                return [(3, 1, at, 0)];
            }
            string head = "3 0 ", body = Page(width);
            Ascii($"{holder} 0 obj\n<< /Type /ObjStm /N 1 /First {head.Length} /Length {head.Length + body.Length} >>\nstream\n{head}{body}\nendstream\nendobj\n");
            return [(holder, 1, at, 0), (3, 2, holder, 0)];
        }

        long WriteXref(int num, List<(int num, int type, long f2, int f3)> entries, long prev)
        {
            long at = ms.Position;
            entries.Add((num, 1, at, 0));
            entries.Sort((a, b) => a.num.CompareTo(b.num));
            var data = new List<byte>();
            foreach (var e in entries)
            {
                data.Add((byte)e.type);
                for (int k = 3; k >= 0; k--) data.Add((byte)(e.f2 >> (8 * k)));
                data.Add((byte)(e.f3 >> 8)); data.Add((byte)e.f3);
            }
            string index = string.Join(" ", entries.Select(e => $"{e.num} 1"));
            Ascii($"{num} 0 obj\n<< /Type /XRef /Size 12 /Index [{index}] /W [1 4 2] /Root 1 0 R{(prev > 0 ? $" /Prev {prev}" : "")} /Length {data.Count} >>\nstream\n");
            ms.Write(data.ToArray(), 0, data.Count);
            Ascii($"\nendstream\nendobj\nstartxref\n{at}\n%%EOF\n");
            return at;
        }

        Ascii("%PDF-1.5\n");
        long o1 = ms.Position; Ascii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        long o2 = ms.Position; Ascii("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        var entries = new List<(int, int, long, int)> { (1, 1, o1, 0), (2, 1, o2, 0) };
        entries.AddRange(WritePage(first, 200, holder: 5));
        long xref1 = WriteXref(6, entries, prev: 0);
        if (second is null) return ms.ToArray();

        var update = WritePage(second.Value, 400, holder: 8);
        if (!tableUpdate) { WriteXref(newXref, update, xref1); return ms.ToArray(); }

        long table = ms.Position;
        Ascii($"xref\n3 1\n{update[0].f2:0000000000} 00000 n \ntrailer\n<< /Size 12 /Root 1 0 R /Prev {xref1} >>\nstartxref\n{table}\n%%EOF\n");
        return ms.ToArray();
    }

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine();
        Console.WriteLine("── an updated PDF opens at its newest revision ───────────────");

        static string Widths(byte[] bytes)
        {
            try
            {
                using var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Modify);
                double opened = doc.Pages[0].Elements.GetArray("/MediaBox")!.Elements.GetReal(2);
                var saved = new MemoryStream();
                doc.Save(saved, false);
                using var again = PdfReader.Open(new MemoryStream(saved.ToArray()), PdfDocumentOpenMode.Modify);
                return $"{opened:0} then {again.Pages[0].Elements.GetArray("/MediaBox")!.Elements.GetReal(2):0}";
            }
            catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
        }

        void Expect(string name, string want, byte[] bytes)
        {
            string got = Widths(bytes);
            Check(name, got == want, got);
        }

        Expect("control: one revision, page in an object stream", "200 then 200", Build(Store.Packed, null));
        Expect("control: plain page, updated as plain", "400 then 400", Build(Store.Plain, Store.Plain));
        Expect("packed page, updated as a plain object", "400 then 400", Build(Store.Packed, Store.Plain));
        Expect("packed page, updated through a classic xref table", "400 then 400", Build(Store.Packed, Store.Plain, tableUpdate: true));
        Expect("plain page, updated inside an object stream", "400 then 400", Build(Store.Plain, Store.Packed));
        Expect("packed page, updated inside a newer object stream", "400 then 400", Build(Store.Packed, Store.Packed));
        Expect("packed twice, the newer xref stream numbered lower", "400 then 400", Build(Store.Packed, Store.Packed, newXref: 4));

        // Hand-numbered files: what a number means may change from one update to the next.
        const string Cat = "<< /Type /Catalog /Pages 2 0 R >>";
        static string Pages(string kid = "3 0 R") => $"<< /Type /Pages /Kids [{kid}] /Count 1 >>";
        static string Page(int w, string extra = "") => $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} 300] {extra}>>";
        static Revision PackedPage(int xref = 6) => new() { Plain = { (1, 0, Cat), (2, 0, Pages()) }, Stms = { (5, [(3, Page(200)), (4, "<< /Old 1 >>")]) }, Xref = xref };
        static Revision PlainPage(int xref) => new() { Plain = { (1, 0, Cat), (2, 0, Pages()), (3, 0, Page(200)) }, Xref = xref };
        void File(string name, RevisedPdf pdf, string want = "400 then 400") => Expect(name, want, pdf.Bytes());

        File("everything packed, both xref streams share a number", new RevisedPdf()
            .Add(new() { Stms = { (5, [(1, Cat), (2, Pages()), (3, Page(200))]) }, Xref = 6 })
            .Add(new() { Plain = { (3, 0, Page(400)) }, Xref = 6 }));
        File("three updates: packed, plain, packed", new RevisedPdf().Add(PackedPage())
            .Add(new() { Plain = { (3, 0, Page(300)) }, Xref = 7 })
            .Add(new() { Stms = { (8, [(3, Page(400))]) }, Xref = 9 }));
        File("object stream rewritten under its own number, reordered", new RevisedPdf().Add(PackedPage())
            .Add(new() { Stms = { (5, [(4, "<< /New 1 >>"), (3, Page(400))]) }, Xref = 9 }));
        File("object stream rewritten without the page, now plain", new RevisedPdf().Add(PackedPage())
            .Add(new() { Plain = { (3, 0, Page(400)) }, Stms = { (5, [(4, "<< /New 1 >>")]) }, Xref = 9 }));
        File("object stream's number reused for a dictionary", new RevisedPdf().Add(PackedPage())
            .Add(new() { Plain = { (3, 0, Page(400)), (4, 0, "<< /New 1 >>"), (5, 0, "<< /NotAStream true >>") }, Xref = 9 }));
        File("the same, with a packed object freed", new RevisedPdf().Add(PackedPage())
            .Add(new() { Plain = { (3, 0, Page(400)), (5, 0, "<< /NotAStream true >>") }, Free = { 4 }, Xref = 9 }));
        File("packed page freed and replaced by a new one", new RevisedPdf().Add(PackedPage())
            .Add(new() { Plain = { (2, 0, Pages("7 0 R")), (7, 0, Page(400)) }, Free = { 3 }, Xref = 9 }));
        File("hybrid file: the page is only in /XRefStm", new RevisedPdf().Hybrid());

        // Files the unpatched reader opened, which must keep opening.
        File("/Index one too low, everything packed", new RevisedPdf()
            .Add(new() { Stms = { (5, [(1, Cat), (2, Pages()), (3, Page(400))]) }, Xref = 6, LabelShift = -1 }));
        File("/Index one too low, only the page packed", new RevisedPdf()
            .Add(new() { Plain = { (1, 0, Cat), (2, 0, Pages()) }, Stms = { (5, [(3, Page(400)), (4, "<< /A 1 >>")]) }, Xref = 6, LabelShift = -1 }));
        File("/Index one too low, then a plain update", new RevisedPdf()
            .Add(new() { Plain = { (1, 0, Cat), (2, 0, Pages()) }, Stms = { (5, [(3, Page(200)), (4, "<< /A 1 >>")]) }, Xref = 6, LabelShift = -1 })
            .Add(new() { Plain = { (3, 0, Page(400)) }, Xref = 9 }));
        const string holder = "<< /Type /ObjStm /N 1 /First 4 /Length 12 >>\nstream\n7 0 << /A 1 >>\nendstream";
        const string badEntry = "<< /Type /XRef /Size 9 /Index [7 1] /W [1 4 2] /Filter /ASCIIHexDecode /Length 15 >>\nstream\n02000000050063>\nendstream";
        File("hybrid file with a bad /XRefStm entry", new RevisedPdf()
            .Add(new() { Plain = { (1, 0, Cat), (2, 0, Pages()), (3, 0, Page(400, "/Foo 7 0 R ")), (5, 0, holder.Replace("/Length 12", "/Length 14")), (6, 0, badEntry) }, XRefStmAt = 6 }));

        {
            string got;
            try
            {
                var stale = new Revision { Plain = { (1, 0, Cat), (2, 0, Pages()), (3, 0, Page(400, "/Contents 4 0 R ")), (4, 0, "<< /Length 10 >>\nstream\n0 0 9 9 re\nendstream") }, XRefStmAt = 4 };
                using var doc = PdfReader.Open(new MemoryStream(new RevisedPdf().Add(stale).Bytes()), PdfDocumentOpenMode.Modify);
                var saved = new MemoryStream();
                doc.Save(saved, false);
                using var again = PdfReader.Open(new MemoryStream(saved.ToArray()), PdfDocumentOpenMode.Modify);
                got = Encoding.ASCII.GetString(again.Pages[0].Contents.CreateSingleContent().Stream.UnfilteredValue).Trim();
            }
            catch (Exception ex) { got = $"{ex.GetType().Name}: {ex.Message}"; }
            Check("a stale /XRefStm on the page's content leaves the content alone", got.Contains("0 0 9 9 re"), got);
        }

        foreach (int stm in new[] { 0, 8 })
        {
            var next = new Revision { Plain = { (3, 0, Page(400, "/Foo 6 0 R ")) }, Xref = 9 };
            if (stm == 0) next.Plain.Add((6, 0, "<< /Marker 77 >>")); else next.Stms.Add((stm, [(6, "<< /Marker 77 >>")]));
            string got;
            try
            {
                using var doc = PdfReader.Open(new MemoryStream(new RevisedPdf().Add(PlainPage(6)).Add(next).Bytes()), PdfDocumentOpenMode.Modify);
                var saved = new MemoryStream();
                doc.Save(saved, false);
                using var again = PdfReader.Open(new MemoryStream(saved.ToArray()), PdfDocumentOpenMode.Modify);
                got = $"{again.Pages[0].Elements.GetDictionary("/Foo")?.Elements.GetInteger("/Marker")}";
            }
            catch (Exception ex) { got = $"{ex.GetType().Name}: {ex.Message}"; }
            Check($"old xref stream's number reused for a {(stm == 0 ? "plain" : "packed")} object", got == "77", got);
        }

        foreach (int xref in new[] { 6, 0 })
        {
            var looped = PlainPage(xref);
            looped.PrevSelf = true;
            byte[] bytes = new RevisedPdf().Add(looped).Bytes();
            var open = Task.Run(() => Widths(bytes));
            bool ended = open.Wait(TimeSpan.FromSeconds(60));
            Check($"/Prev pointing at its own {(xref == 0 ? "table" : "xref stream")} ends", ended && open.Result == "200 then 200", ended ? open.Result : "still reading");
        }
    }
}

/// <summary>One revision: plain objects, object streams, freed numbers, and its own xref stream number.</summary>
file sealed class Revision
{
    public List<(int num, int gen, string body)> Plain = new();
    public List<(int holder, List<(int num, string body)> items)> Stms = new();
    public List<int> Free = new();
    public List<(int num, int stm, int idx)> Raw2 = new();
    public int Xref;            // 0 = classic table
    public bool PrevSelf;
    public int LabelShift;      // added to the numbers /Index gives objects in object streams
    public int XRefStmAt;       // classic table: /XRefStm points at this plain object
}

/// <summary>Writes a PDF one incremental update at a time.</summary>
file sealed class RevisedPdf
{
    readonly MemoryStream ms = new();
    long prev;
    public RevisedPdf() { A("%PDF-1.5\n"); }
    void A(string s) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); }
    public byte[] Bytes() => ms.ToArray();

    public RevisedPdf Add(Revision r)
    {
        var e = new List<(int num, int type, long f2, int f3)>();
        foreach (var (num, gen, body) in r.Plain) { e.Add((num, 1, ms.Position, gen)); A($"{num} {gen} obj\n{body}\nendobj\n"); }
        foreach (var (holder, items) in r.Stms)
        {
            var head = new StringBuilder(); var data = new StringBuilder();
            foreach (var (num, body) in items) { head.Append($"{num} {data.Length} "); data.Append(body).Append('\n'); }
            e.Add((holder, 1, ms.Position, 0));
            A($"{holder} 0 obj\n<< /Type /ObjStm /N {items.Count} /First {head.Length} /Length {head.Length + data.Length} >>\nstream\n{head}{data}\nendstream\nendobj\n");
            for (int i = 0; i < items.Count; i++) e.Add((items[i].num + r.LabelShift, 2, holder, i));
        }
        foreach (int f in r.Free) e.Add((f, 0, 0, 1));
        foreach (var (num, stm, idx) in r.Raw2) e.Add((num, 2, stm, idx));
        long at = ms.Position;
        long prevValue = r.PrevSelf ? at : prev;
        if (r.Xref > 0)
        {
            e.Add((r.Xref, 1, at, 0));
            e.Sort((a, b) => a.num.CompareTo(b.num));
            var d = new List<byte>();
            foreach (var x in e)
            {
                d.Add((byte)x.type);
                for (int k = 3; k >= 0; k--) d.Add((byte)(x.f2 >> (8 * k)));
                d.Add((byte)(x.f3 >> 8)); d.Add((byte)x.f3);
            }
            string index = string.Join(" ", e.Select(x => $"{x.num} 1"));
            A($"{r.Xref} 0 obj\n<< /Type /XRef /Size 20 /Index [{index}] /W [1 4 2] /Root 1 0 R{(prevValue > 0 ? $" /Prev {prevValue}" : "")} /Length {d.Count} >>\nstream\n");
            ms.Write(d.ToArray(), 0, d.Count);
            A($"\nendstream\nendobj\nstartxref\n{at}\n%%EOF\n");
        }
        else
        {
            A("xref\n");
            foreach (var x in e.OrderBy(x => x.num))
                A($"{x.num} 1\n{(x.type == 1 ? x.f2 : 0):0000000000} {x.f3:00000} {(x.type == 1 ? "n" : "f")} \n");
            A($"trailer\n<< /Size 20 /Root 1 0 R{(prevValue > 0 ? $" /Prev {prevValue}" : "")}{(r.XRefStmAt > 0 ? $" /XRefStm {e.First(x => x.num == r.XRefStmAt).f2}" : "")} >>\nstartxref\n{at}\n%%EOF\n");
        }
        prev = at;
        return this;
    }

    public RevisedPdf Hybrid()
    {
        long o1 = ms.Position; A("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        long o2 = ms.Position; A("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        string head = "3 0 ", body = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] >>";
        long o5 = ms.Position; A($"5 0 obj\n<< /Type /ObjStm /N 1 /First {head.Length} /Length {head.Length + body.Length} >>\nstream\n{head}{body}\nendstream\nendobj\n");
        long xs = ms.Position;
        var d = new List<byte>();
        void E(int t, long f2, int f3) { d.Add((byte)t); for (int k = 3; k >= 0; k--) d.Add((byte)(f2 >> (8 * k))); d.Add((byte)(f3 >> 8)); d.Add((byte)f3); }
        E(2, 5, 0);
        A($"6 0 obj\n<< /Type /XRef /Size 7 /Index [3 1] /W [1 4 2] /Length {d.Count} >>\nstream\n");
        ms.Write(d.ToArray(), 0, d.Count);
        A("\nendstream\nendobj\n");
        long at = ms.Position;
        A($"xref\n0 7\n0000000000 65535 f \n{o1:0000000000} 00000 n \n{o2:0000000000} 00000 n \n0000000000 00000 f \n0000000000 00000 f \n{o5:0000000000} 00000 n \n{xs:0000000000} 00000 n \n");
        A($"trailer\n<< /Size 7 /Root 1 0 R /XRefStm {xs} >>\nstartxref\n{at}\n%%EOF\n");
        return this;
    }
}
