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
    }
}
