using System.Text;

/// <summary>
/// Writes a small PDF object by object, for fixtures the drawing library cannot make: forms inside
/// forms with chosen matrices, stamps, and text in an exact order with an exact character map.
/// </summary>
internal sealed class RawPdf
{
    private readonly List<byte[]> _objects = new();

    /// <summary>Adds an object and returns its number.</summary>
    public int Add(string body) { _objects.Add(Encoding.Latin1.GetBytes(body)); return _objects.Count; }

    /// <summary>Adds a stream; <paramref name="dict"/> is the dictionary's content without the brackets or /Length.</summary>
    public int Stream(string dict, string content)
    {
        byte[] data = Encoding.Latin1.GetBytes(content);
        return Add($"<< {dict} /Length {data.Length} >>\nstream\n{content}\nendstream");
    }

    /// <summary>A solid-colour RGB image.</summary>
    public int Image(int w, int h, byte r, byte g, byte b)
    {
        var sb = new StringBuilder(w * h * 3);
        for (int i = 0; i < w * h; i++) sb.Append((char)r).Append((char)g).Append((char)b);
        return Stream($"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB /BitsPerComponent 8", sb.ToString());
    }

    public int Form(string bbox, string resources, string content, string extra = "") =>
        Stream($"/Type /XObject /Subtype /Form /BBox [{bbox}] /Resources << {resources} >> {extra}", content);

    /// <summary>Writes a document of the given pages; each entry is a page dictionary's content without /Type or /Parent.</summary>
    public void Save(string path, params string[] pages)
    {
        int pagesNo = _objects.Count + pages.Length + 1;
        var kids = pages.Select(p => Add($"<< /Type /Page /Parent {pagesNo} 0 R {p} >>")).ToList();
        Add($"<< /Type /Pages /Count {kids.Count} /Kids [{string.Join(" ", kids.Select(k => $"{k} 0 R"))}] >>");
        int root = Add($"<< /Type /Catalog /Pages {pagesNo} 0 R {Catalog} >>");

        using var ms = new MemoryStream();
        void W(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        W("%PDF-1.7\n");
        var offsets = new List<long>();
        for (int i = 0; i < _objects.Count; i++)
        {
            offsets.Add(ms.Position);
            W($"{i + 1} 0 obj\n"); ms.Write(_objects[i]); W("\nendobj\n");
        }
        long xref = ms.Position;
        W($"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n");
        foreach (long o in offsets) W($"{o:0000000000} 00000 n \n");
        W($"trailer\n<< /Size {_objects.Count + 1} /Root {root} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, ms.ToArray());
    }

    /// <summary>Extra catalog entries, for example an outline.</summary>
    public string Catalog { get; set; } = "";
}
