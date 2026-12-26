using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using TDPdf.Services;

/// <summary>
/// A damaged file that opening repairs can also be merged, extracted from and split, and a protected
/// one is never repaired, because the repaired copy would have no protection.
/// </summary>
internal static class SourceRepairTests
{
    /// <summary>A two-page file. The font object (6) can carry another generation number or not parse at all.</summary>
    private static byte[] Build(string fontHeader = "6 0 obj", string font = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        var at = new List<int>();
        void Obj(string head, string body) { at.Add(sb.Length); sb.Append($"{head}\n{body}\nendobj\n"); }
        string Page(int contents) => $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents {contents} 0 R /Resources << /Font << /F1 6 0 R >> >> >>";
        const string Text = "BT /F1 12 Tf 20 100 Td (HELLO) Tj ET";
        Obj("1 0 obj", "<< /Type /Catalog /Pages 2 0 R >>");
        Obj("2 0 obj", "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        Obj("3 0 obj", Page(5));
        Obj("4 0 obj", Page(5));
        Obj("5 0 obj", $"<< /Length {Text.Length} >>\nstream\n{Text}\nendstream");
        Obj(fontHeader, font);
        int xref = sb.Length;
        sb.Append("xref\n0 7\n0000000000 65535 f \n");
        foreach (int o in at) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size 7 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static string TextOf(string path)
    {
        using var d = UglyToad.PdfPig.PdfDocument.Open(path);
        return string.Join("|", d.GetPages().Select(p => p.Text.Trim()));
    }

    private static string? Error(Action a)
    {
        try { a(); return null; } catch (Exception ex) { return ex.Message; }
    }

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nDamaged source files are repaired, protected ones are not");
        string In(string name, byte[] bytes) { string p = Path.Combine(tmp, name); File.WriteAllBytes(p, bytes); return p; }
        int n = 0;
        var made = new List<string>();
        string Work() { string p = Path.Combine(tmp, $"repair-work-{++n}.pdf"); made.Add(p); return p; }

        string sound = In("rep-sound.pdf", Build());
        var damaged = new (string Name, string Path)[]
        {
            ("wrong generation number", In("rep-gen.pdf", Build(fontHeader: "6 3 obj"))),
            ("an object that does not parse", In("rep-obj.pdf", Build(font: "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica ] >>"))),
        };

        using (PdfSourceRepair.Open(sound, PdfDocumentOpenMode.Import, Work, out string? none))
            Check("a sound file is read as it is", none is null && n == 0, $"{none}");

        foreach (var (name, path) in damaged)
        {
            byte[] before = File.ReadAllBytes(path);
            string? refused = Error(() => PdfReader.Open(path, PdfDocumentOpenMode.Import).Dispose());
            Check($"{name}: control, the reader refuses it", refused is not null, refused ?? "opened");

            string? error = Error(() =>
            {
                using var merged = new PdfDocument();
                PdfPageAssembly.AppendFile(merged, sound, Work);
                var added = PdfPageAssembly.AppendFile(merged, path, Work);
                string outp = Path.Combine(tmp, "rep-merged.pdf");
                merged.Save(outp);
                Check($"{name}: merge keeps its pages and text", added is { Pages: 2, Repaired: true } && TextOf(outp) == "HELLO|HELLO|HELLO|HELLO", TextOf(outp));
                Check($"{name}: the working copy is gone afterwards", !File.Exists(made[^1]), made[^1]);

                using var import = PdfSourceRepair.Open(path, PdfDocumentOpenMode.Import, Work, out string? copy);
                using var part = PdfPageAssembly.Extract(import, [1]);
                part.Save(outp);
                Check($"{name}: extract works on the repaired copy", copy is not null && TextOf(outp) == "HELLO", TextOf(outp));

                var loaded = MergeSourceLoader.Load(1, path, "bad", null, Work);
                Check($"{name}: Merge Files takes it, from a copy it will delete",
                    loaded.Source is { IsTemporary: true, IsRepaired: true, PageCount: 2 } s && s.WorkPath != path, loaded.Error ?? "");
                var report = PdfMerger.Merge([loaded.Source!], [new MergePage(1, 0)], outp, null, CancellationToken.None);
                Check($"{name}: and says so", report.Notes.Any(x => x.Contains("repaired copy")), string.Join("; ", report.Notes));
            });
            Check($"{name}: nothing throws", error is null, error ?? "");
            Check($"{name}: the file itself is untouched", before.AsSpan().SequenceEqual(File.ReadAllBytes(path)), "");
        }

        // Not a PDF at all: the reader's own error, no pages, no leftovers.
        string junk = In("rep-junk.pdf", Encoding.ASCII.GetBytes("this is not a pdf"));
        using (var target = new PdfDocument())
        {
            string? first = Error(() => PdfReader.Open(junk, PdfDocumentOpenMode.ReadOnly).Dispose());
            string? said = Error(() => PdfPageAssembly.AppendFile(target, junk, Work));
            Check("a file nothing can read keeps the reader's error and adds no page", said is not null && said == first && target.PageCount == 0, said ?? "no error");
            Check("and leaves no working copy", !File.Exists(made[^1]), "");
        }

        // Protected files, sound and damaged.
        string Locked(string name, string user)
        {
            string p = Path.Combine(tmp, name);
            using var d = PdfReader.Open(sound, PdfDocumentOpenMode.Modify);
            d.SecuritySettings.UserPassword = user;
            d.SecuritySettings.OwnerPassword = "owner";
            d.Save(p);
            return p;
        }
        string locked = Locked("rep-locked.pdf", "secret");
        string ownerOnly = Locked("rep-owner.pdf", "");
        n = 0;
        string? needs = Error(() => PdfSourceRepair.Open(locked, PdfDocumentOpenMode.Import, Work, out _).Dispose());
        Check("a file that needs a password still asks for it", needs is not null && needs.Contains("password", StringComparison.OrdinalIgnoreCase) && n == 0, needs ?? "opened");

        // Break an object header of each: the reader now fails for a reason that is not the password.
        foreach (string p in new[] { locked, ownerOnly })
        {
            string text = Encoding.Latin1.GetString(File.ReadAllBytes(p));
            int head = text.IndexOf(" 0 obj", StringComparison.Ordinal);
            string broken = In("rep-broken-" + Path.GetFileName(p), Encoding.Latin1.GetBytes(text[..head] + " 7 obj" + text[(head + 6)..]));
            string copy = Path.Combine(tmp, "rep-stripped.pdf");
            n = 0;
            string? said = Error(() => PdfSourceRepair.Open(broken, PdfDocumentOpenMode.Import, Work, out _).Dispose());
            Check($"{Path.GetFileName(p)}, damaged: refused, not stripped of its protection", said is not null && n == 0, said ?? "opened");
            Check($"{Path.GetFileName(p)}: PDFium itself is told to refuse it", !PdfiumInterop.TryPdfiumRepair(p, copy, refuseProtected: true) && !File.Exists(copy), "");
        }
        Check("control: PDFium would have removed the owner password", PdfiumInterop.TryPdfiumRepair(ownerOnly, Path.Combine(tmp, "rep-control.pdf")), "");

        // Appending from the page sidebar: an undamaged restricted file goes in without PDFium, a damaged one
        // must never be rewritten without its restrictions (the copy was appended and could be saved).
        using (var target = new PdfDocument())
        {
            string? said = Error(() => PdfPageAssembly.AppendFile(target, ownerOnly));
            Check("an undamaged restricted file is appended as it is", said is null && target.PageCount == 2, said ?? $"{target.PageCount}");
        }

        string Repair(string source, out bool wrote)
        {
            string copy = Path.Combine(tmp, $"rep-drop-{++n}.pdf");
            var outcome = PdfSourceRepair.RepairCopy(source, copy);
            wrote = File.Exists(copy);
            return outcome.ToString();
        }

        string ownerText = Encoding.Latin1.GetString(File.ReadAllBytes(ownerOnly));
        int at = ownerText.IndexOf(" 0 obj", StringComparison.Ordinal);
        string brokenOwner = ownerText[..at] + " 7 obj" + ownerText[(at + 6)..];
        bool written;
        string result = Repair(In("rep-drop-owner.pdf", Encoding.Latin1.GetBytes(brokenOwner)), out written);
        Check("dropped, damaged and restricted: not repaired, no copy", result == "Protected" && !written, result);
        result = Repair(locked, out written);
        Check("dropped, needs a password: said to be protected", result == "Protected" && !written, result);

        // The trailer far from both ends and from startxref, where the quick scan does not look.
        var far = Encoding.Latin1.GetBytes(brokenOwner + "\n%" + new string('x', 200_000) + "\n");
        result = Repair(In("rep-drop-far.pdf", far), out written);
        Check("dropped, /Encrypt out of the quick scan's reach: not repaired", result == "Protected" && !written, result);

        // No trailer left at all: only the security handler's dictionary says the file is encrypted.
        int trailerAt = brokenOwner.LastIndexOf("trailer", StringComparison.Ordinal);
        if (trailerAt < 0) trailerAt = brokenOwner.LastIndexOf("startxref", StringComparison.Ordinal);
        result = Repair(In("rep-drop-cut.pdf", Encoding.Latin1.GetBytes(brokenOwner[..trailerAt].Replace("/Encrypt", "/Encrypz"))), out written);
        Check("dropped, trailer gone: not repaired", result == "Protected" && !written, result);

        result = Repair(Path.Combine(tmp, "rep-not-there.pdf"), out written);
        Check("dropped, unreadable: treated as protected", result == "Protected" && !written, result);
        result = Repair(damaged[0].Path, out written);
        Check("dropped, damaged and open to all: repaired", result == "Repaired" && written, result);
        result = Repair(junk, out written);
        Check("dropped, not a PDF: says it failed", result == "Failed" && !written, result);

        Check("a missing file is not damage", !PdfSourceRepair.IsDamage(new FileNotFoundException("x")) && !PdfSourceRepair.IsDamage(new OperationCanceledException()), "");
    }
}
