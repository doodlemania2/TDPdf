using TDPdf.Services;

/// <summary>
/// <see cref="RtlReadingOrder"/> on its own: text laid out by <see cref="RtlTextLayout"/> comes back
/// as it was typed.
/// </summary>
internal static class RtlReadingOrderTests
{
    private const string Sh = "\u05E9\u05DC\u05D5\u05DD", Ol = "\u05E2\u05D5\u05DC\u05DD";

    private static List<RtlReadingOrder.Glyph> Glyphs(string visual)
    {
        var glyphs = new List<RtlReadingOrder.Glyph>();
        int word = 0;
        for (int i = 0; i < visual.Length; i++)
            if (visual[i] == ' ') word++;
            else glyphs.Add(new RtlReadingOrder.Glyph(visual[i].ToString(), i * 10, i * 10 + 8, word));
        return glyphs;
    }

    private static string Read(IReadOnlyList<RtlReadingOrder.Glyph> glyphs, bool rtl, bool attach = false) =>
        string.Concat(RtlReadingOrder.Order(glyphs, rtl, attach).Select(s => s.Value));

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nReading order of right-to-left lines");
        foreach (var line in new[]
        {
            Sh, $"{Sh} {Ol}", $"{Sh} 123", $"123 {Sh}", $"{Sh} 1,234.50 {Ol}", $"{Sh} 12/05/2024 {Ol}", $"{Sh} 50% {Ol}",
            $"{Sh} 12 34 {Ol}", $"{Sh} world", $"{Sh} version 2 {Ol}", $"{Sh} Acme ltd {Ol} 7", $"{Sh} ({Ol}) {Sh}",
            $"{Sh}, {Ol}.", $"[{Sh}] {Ol}",
        })
        {
            string got = Read(Glyphs(RtlTextLayout.VisualText(line, true)), true);
            Check($"right-to-left line \"{line}\" reads back", got == line, got);
        }
        foreach (var line in new[]
        {
            "plain text", $"abc {Sh} def", $"abc {Sh} {Ol} def", $"abc {Sh} 12 {Ol} def", $"abc ({Sh}) def", $"pay 300 to {Sh}",
        })
        {
            string got = Read(Glyphs(RtlTextLayout.VisualText(line)), false);
            Check($"left-to-right line \"{line}\" reads back", got == line, got);
        }
        string beside = $"abc {Sh} 12";
        Check("a number beside Hebrew in an English line: the other reading finds it",
              Read(Glyphs(RtlTextLayout.VisualText(beside)), false, attach: true) == beside,
              Read(Glyphs(RtlTextLayout.VisualText(beside)), false, attach: true));

        // Order in the file is irrelevant; a point drawn as its own glyph goes with its letter.
        var shuffled = Glyphs(RtlTextLayout.VisualText($"{Sh} 45 {Ol}", true));
        shuffled.Reverse();
        Check("the order the glyphs are stored in does not matter", Read(shuffled, true) == $"{Sh} 45 {Ol}", Read(shuffled, true));
        var pointed = Glyphs("\u05D1\u05D0");   // reads alef, bet
        pointed.Insert(0, new RtlReadingOrder.Glyph("\u05B8", 12, 16, 0));
        Check("a vowel point stays with the letter it sits under", Read(pointed, true) == "\u05D0\u05B8\u05D1", Read(pointed, true));
        Check("an empty line and a line of spaces", Read(new List<RtlReadingOrder.Glyph>(), true) == ""
              && Read(new List<RtlReadingOrder.Glyph> { new(" ", 0, 5, 0) }, true) == "", "");

        Check("fold: shapes, points, stretch and digits", RtlReadingOrder.Fold("\uFEB3\u0640\u064E\uFEFC\u0661") == "\u0633\u0644\u06271",
              RtlReadingOrder.Fold("\uFEB3\u0640\u064E\uFEFC\u0661"));
        Check("fold: half a surrogate pair does not throw", RtlReadingOrder.Fold("\uD800") == "\uD800", "");
        Check("fold: a phrase keeps one space where it had several", RtlReadingOrder.FoldPhrase($"A  {Sh}") == $"a {Sh}", "");
        Check("Latin has no right-to-left letters", !RtlReadingOrder.HasRightToLeft("Caf\u00E9 12") && RtlReadingOrder.HasRightToLeft("a" + Sh), "");
    }
}
