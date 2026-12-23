using PdfSharpCore.Drawing;
using TDPdf.Services;

/// <summary>
/// What a form field's saved appearance draws (<see cref="FieldTextLayout"/>): Hebrew in the order it
/// is painted, everything else as it always was.
/// </summary>
/// <remarks>
/// The drawing itself is in <c>MainWindow.Forms.cs</c>, which does not run here, so this pins what is
/// handed to it: every branch there (single line, comb, several lines, several fonts) draws exactly
/// what these return, left to right.
/// </remarks>
internal static class FieldTextLayoutTests
{
    private const string Sh = "\u05E9\u05DC\u05D5\u05DD", Ol = "\u05E2\u05D5\u05DC\u05DD";
    private static string Back(string s) => string.Concat(s.Reverse());

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nForm field appearance: Hebrew in the order it is painted");
        void Eq(string what, string got, string want) => Check(what, got == want, got);

        Eq("a Hebrew value is painted from its last letter", FieldTextLayout.SingleLine(Sh), Back(Sh));
        Eq("two words change places", FieldTextLayout.SingleLine($"{Sh} {Ol}"), $"{Back(Ol)} {Back(Sh)}");
        Eq("a number keeps its digits in order", FieldTextLayout.SingleLine($"{Sh} 123 {Ol}"), $"{Back(Ol)} 123 {Back(Sh)}");
        Eq("Latin beside Hebrew is as the box shows it", FieldTextLayout.SingleLine($"{Sh} Acme"), $"{Back(Sh)} Acme");
        Eq("a line break in a one-line field is a space", FieldTextLayout.SingleLine($"a\r\n{Sh}"), $"a {Back(Sh)}");
        foreach (var same in new[] { "", "plain", "\u0441\u043B\u043E\u0432\u043E 12", "\u0633\u0644\u0627\u0645" })
            Check($"\"{same}\" is drawn as before", FieldTextLayout.SingleLine(same) == same && FieldTextLayout.Comb(same, 50) == same
                  && !FieldTextLayout.IsReordered(same), "");

        Eq("comb: one letter to a cell, last letter first", FieldTextLayout.Comb(Sh, 9), Back(Sh));
        Eq("comb: what does not fit is cut from the end of the value", FieldTextLayout.Comb(Sh, 2), Back(Sh[..2]));

        // Ten characters to a line.
        List<string> Wrap(string s) => FieldTextLayout.Lines(s, 10, t => t.Length);
        void Lines(string what, string value, params string[] want) =>
            Check(what, Wrap(value).SequenceEqual(want), string.Join(" | ", Wrap(value)));
        Lines("several lines: the first words stay on the first line", $"{Sh} {Ol} {Sh}", $"{Back(Ol)} {Back(Sh)}", Back(Sh));
        Lines("several lines: a wrapped number keeps its paragraph's side", $"{Sh} {Ol} 123 {Ol}", $"{Back(Ol)} {Back(Sh)}", $"{Back(Ol)} 123");
        Lines("several lines: paragraphs are separate", $"{Sh}\r\nabc\n\n{Ol}", Back(Sh), "abc", "", Back(Ol));
        Lines("several lines: spaces at either end do no harm", $" {Sh} \n  ", $"{Back(Sh)} ", "");
        Lines("several lines: Latin wraps as before", "one two three four", "one two", "three four");
        Lines("several lines: a word too long for the line runs on", "a " + new string('b', 14) + " c", "a", new string('b', 14), "c");
    }
}
