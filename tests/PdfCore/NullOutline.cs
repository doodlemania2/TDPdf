using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

/// <summary>A catalog whose /Outlines entry is empty is a document without bookmarks, not a broken one.</summary>
internal static class NullOutline
{
    private static byte[] Build(string entry, string extra)
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        var at = new List<int>();
        void Obj(int n, string body) { at.Add(sb.Length); sb.Append($"{n} 0 obj\n{body}\nendobj\n"); }
        Obj(1, $"<< /Type /Catalog /Pages 2 0 R {entry} >>");
        Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>");
        Obj(4, extra);
        int xref = sb.Length;
        sb.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (int o in at) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nA bookmark can be added when /Outlines is empty");
        foreach (var (name, entry, extra) in new[]
        {
            ("control: no entry", "", "null"),
            ("null", "/Outlines null", "null"),
            ("a reference to a null object", "/Outlines 4 0 R", "null"),
            ("a reference to nothing", "/Outlines 9 0 R", "null"),
            ("a number", "/Outlines 0", "null"),
            ("control: an empty outline", "/Outlines 4 0 R", "<< /Type /Outlines >>"),
        })
        {
            string got;
            try
            {
                using var doc = PdfReader.Open(new MemoryStream(Build(entry, extra)), PdfDocumentOpenMode.Modify);
                int before = doc.Outlines.Count;
                doc.Outlines.Add("Page 1", doc.Pages[0], true);
                var ms = new MemoryStream();
                doc.Save(ms, false);
                using var again = PdfReader.Open(new MemoryStream(ms.ToArray()), PdfDocumentOpenMode.Modify);
                got = $"{before} then {again.Outlines.Count} \"{(again.Outlines.Count > 0 ? again.Outlines[0].Title : "")}\"";
            }
            catch (Exception ex) { got = $"{ex.GetType().Name}: {ex.Message}"; }
            Check($"{name}: the bookmark is added and saved", got == "0 then 1 \"Page 1\"", got);
        }
    }
}
