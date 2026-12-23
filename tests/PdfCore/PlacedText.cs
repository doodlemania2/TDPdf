using System.Globalization;
using System.Text;

/// <summary>
/// A PDF whose text is placed glyph by glyph, so a test decides what a real producer decides: the
/// order the glyphs are painted in, and the direction the line runs on the page. Fixed-width, with a
/// character map, so any script can be written without a font that has it.
/// </summary>
internal sealed class PlacedText
{
    internal const double Size = 12, Advance = 7.2;
    private readonly Dictionary<char, char> _codes = new();
    private readonly List<StringBuilder> _pages = new() { new() };

    /// <summary>
    /// Paints a line as it LOOKS, left to right in its own frame, starting at (x, y) and running at
    /// <paramref name="angle"/>. With <paramref name="fromRight"/> the glyphs go into the file from
    /// the right end, as producers that write Hebrew in reading order do.
    /// </summary>
    internal PlacedText Line(string visual, double x, double y, double angle = 0, bool fromRight = false)
    {
        var glyphs = visual.Select((c, i) => (c, (double)i));
        return Glyphs(fromRight ? glyphs.Reverse() : glyphs, x, y, angle);
    }

    /// <summary>Paints glyphs in the order given, each at its own column of the line.</summary>
    internal PlacedText Glyphs(IEnumerable<(char Value, double Column)> glyphs, double x, double y, double angle = 0)
    {
        double a = angle * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
        foreach (var (value, i) in glyphs)
        {
            if (value == ' ') continue;
            if (!_codes.TryGetValue(value, out char code))
                _codes[value] = code = (char)(_codes.Count < 26 ? 'A' + _codes.Count : 'a' + _codes.Count - 26);
            _pages[^1].Append(CultureInfo.InvariantCulture,
                $"BT /F1 {Size} Tf {cos:F5} {sin:F5} {-sin:F5} {cos:F5} {x + cos * i * Advance:F3} {y + sin * i * Advance:F3} Tm ({code}) Tj ET\n");
        }
        return this;
    }

    /// <summary>What follows goes on another page.</summary>
    internal PlacedText NextPage() { _pages.Add(new()); return this; }

    /// <param name="catalog">Adds objects after the last page's content, whose number it is given; the pages come straight after those.</param>
    internal void Save(string path, int rotate = 0, Func<RawPdf, int, string>? catalog = null, int height = 800)
    {
        if (_codes.Count > 52) throw new InvalidOperationException("too many different characters for the fixture");
        var pdf = new RawPdf();
        var cmap = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /T def /CMapType 2 def\n" +
                                     "1 begincodespacerange <00> <FF> endcodespacerange\n");
        cmap.Append(CultureInfo.InvariantCulture, $"{_codes.Count} beginbfchar\n");
        foreach (var (ch, code) in _codes) cmap.Append(CultureInfo.InvariantCulture, $"<{(int)code:X2}> <{(int)ch:X4}>\n");
        cmap.Append("endbfchar endcmap CMapName currentdict /CMap defineresource pop end end");
        int map = pdf.Stream("", cmap.ToString());
        // Not one of the standard fonts: PdfPig would ignore the character map of those.
        int descriptor = pdf.Add("<< /Type /FontDescriptor /FontName /TestMono /Flags 33 /FontBBox [0 -200 600 800] " +
                                 "/Ascent 800 /Descent -200 /CapHeight 700 /ItalicAngle 0 /StemV 80 >>");
        int font = pdf.Add("<< /Type /Font /Subtype /TrueType /BaseFont /TestMono /FirstChar 65 /LastChar 122 " +
                           $"/FontDescriptor {descriptor} 0 R /Widths [{string.Join(" ", Enumerable.Repeat("600", 58))}] /ToUnicode {map} 0 R >>");
        var contents = _pages.Select(p => pdf.Stream("", p.ToString())).ToList();
        if (catalog is not null) pdf.Catalog = catalog(pdf, contents[^1]);
        pdf.Save(path, contents.Select(c =>
            $"/MediaBox [0 0 600 {height}] /Rotate {rotate} /Resources << /Font << /F1 {font} 0 R >> >> /Contents {c} 0 R").ToArray());
    }
}
