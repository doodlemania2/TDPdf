using TDPdf.Services;

/// <summary>Copying from rotated pages and from text turned on the page, with the flowing selection.</summary>
internal static class TurnedText
{
    internal const string One = "First line of text", Two = "Second, with 42 words";

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nCopy: rotated pages and turned text");
        foreach (int rotate in new[] { 0, 90, 180, 270 })
        {
            string path = Path.Combine(tmp, $"turned-page-{rotate}.pdf");
            new PlacedText().Line(One, 100, 600).Line(Two, 100, 580).Save(path, rotate);
            string got = Copy(path);
            Check($"/Rotate {rotate}: two lines copy in order", got == One + "\n" + Two, got.Replace("\n", " | "));
        }
        foreach (double angle in new[] { 90.0, 180, 270, 45, 30, 91.5, 3 })
        {
            string path = Path.Combine(tmp, $"turned-text-{angle}.pdf");
            Pair(angle).Save(path);
            string got = Copy(path);
            Check($"text at {angle} degrees: two lines copy in order", got == One + "\n" + Two, got.Replace("\n", " | "));
        }
        string mixed = Path.Combine(tmp, "turned-mixed.pdf");
        new PlacedText().Line("Figure 7", 60, 300, angle: 90).Line(One, 100, 600).Line(Two, 100, 580).Save(mixed);
        string all = Copy(mixed);
        Check("a label up the side of the page comes after the text, whole", all == $"{One}\n{Two}\nFigure 7", all.Replace("\n", " | "));
    }

    /// <summary>The two lines at an angle, the second below the first in their own frame.</summary>
    internal static PlacedText Pair(double angle)
    {
        double a = angle * Math.PI / 180;
        return new PlacedText().Line(One, 300, 400, angle).Line(Two, 300 + 20 * Math.Sin(a), 400 - 20 * Math.Cos(a), angle);
    }

    internal static string Copy(string path)
    {
        using var pig = UglyToad.PdfPig.PdfDocument.Open(path);
        var runs = TextRunService.Build(pig.GetPage(1));
        return TextRunService.TextForRange(runs, 0, runs.Chars.Count, out _).Replace("\r\n", "\n");
    }
}
