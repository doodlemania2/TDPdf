using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using TDPdf.Services;

/// <summary>Print pixels: blended onto white, then stripped of alpha, on both print paths.</summary>
internal static class OpaquePixelsTests
{
    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nPrint pixels without transparency");

        // Clear, opaque, half black, a sliver of blue, almost opaque white.
        byte[] px = [0, 0, 0, 0, 10, 20, 30, 255, 0, 0, 0, 128, 255, 0, 0, 1, 255, 255, 255, 254];
        OpaquePixels.FlattenOnWhite(px);
        Check("a clear pixel prints as white paper, not black", px[0] == 255 && px[1] == 255 && px[2] == 255, $"{px[0]},{px[1]},{px[2]}");
        Check("an opaque pixel is untouched", px[4] == 10 && px[5] == 20 && px[6] == 30, "");
        Check("half-transparent black is mid grey", px[8] == 127 && px[9] == 127 && px[10] == 127, px[8].ToString());
        Check("a faint pixel stays faint", px[12] == 255 && px[13] == 254 && px[14] == 254, $"{px[12]},{px[13]},{px[14]}");
        Check("white stays white at any alpha", px[16] == 255 && px[17] == 255 && px[18] == 255, "");
        Check("every pixel ends opaque", px[3] == 255 && px[7] == 255 && px[11] == 255 && px[15] == 255 && px[19] == 255, "");

        OpaquePixels.PackBgr24(px);
        Check("packing keeps every pixel in order at 3 bytes each",
              px[..15].SequenceEqual(new byte[] { 255, 255, 255, 10, 20, 30, 127, 127, 127, 255, 254, 254, 255, 255, 255 }),
              string.Join(",", px[..15]));

        // A real page: what PDFium leaves clear, flattened, is what PDFium draws on white.
        string pdf = Path.Combine(tmp, "opaque.pdf");
        using (var doc = new PdfDocument())
        {
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(100);
            page.Height = XUnit.FromPoint(60);
            using (var g = XGraphics.FromPdfPage(page))
            {
                g.DrawRectangle(new XSolidBrush(XColor.FromArgb(255, 200, 30, 30)), 10, 10, 30, 30);
                g.DrawEllipse(new XSolidBrush(XColor.FromArgb(100, 0, 0, 200)), 30, 15, 40, 30);
            }
            doc.Save(pdf);
        }
        byte[] onWhite = PdfiumInterop.RenderPageWithAnnotations(pdf, 0, 200, 120)!;
        byte[] clear = PdfiumInterop.RenderPageWithAnnotations(pdf, 0, 200, 120, transparentBackground: true)!;
        bool hadAlpha = false;
        for (int i = 3; i < clear.Length; i += 4) hadAlpha |= clear[i] != 255;
        OpaquePixels.FlattenOnWhite(clear);
        int worst = 0;
        for (int i = 0; i < clear.Length; i++) worst = Math.Max(worst, Math.Abs(clear[i] - onWhite[i]));
        Check("a page rendered clear and flattened matches the page rendered on white", hadAlpha && worst <= 3, $"worst difference {worst}");

        // The two print paths are WPF, so their use of it is pinned in the source.
        string raster = File.ReadAllText(FindRepoFile("Services/PageRaster.cs")!);
        string box = raster[raster.IndexOf("BitmapSource? RenderBoxBitmap", StringComparison.Ordinal)..];
        int flatten = box.IndexOf("OpaquePixels.FlattenOnWhite(bgra!)", StringComparison.Ordinal);
        int colour = box.IndexOf("colorTransform.ApplyBgra", StringComparison.Ordinal);
        int wrap = box.IndexOf("return ToOpaqueBitmap(", StringComparison.Ordinal);
        Check("the print window flattens, then converts colour, then drops alpha", flatten > 0 && flatten < colour && colour < wrap, $"{flatten} {colour} {wrap}");
        Check("the print bitmap has no alpha channel", box.Contains("PixelFormats.Bgr24") && !box.Contains("PixelFormats.Bgra32"), "");

        string cli = File.ReadAllText(FindRepoFile("MainWindow.Cli.cs")!);
        string print = cli[cli.IndexOf("static int CliPrint(", StringComparison.Ordinal)..cli.IndexOf("static int CliOcr(", StringComparison.Ordinal)];
        Check("--print does the same", print.Contains("OpaquePixels.FlattenOnWhite(raw)") && print.Contains("PageRaster.ToOpaqueBitmap(raw")
              && !print.Contains("Bgra32"), "");
    }

    private static string? FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
