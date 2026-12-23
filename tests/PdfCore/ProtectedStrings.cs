using System.Security.Cryptography;
using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

/// <summary>
/// A password-protected PDF gives back its text and its page content exactly, whichever password
/// opened it and however its objects are stored.
/// </summary>
/// <remarks>
/// The files are encrypted here rather than by the library, so a fault the library makes the same way
/// when writing and when reading still shows.
/// </remarks>
internal static class ProtectedStrings
{
    private const string Content = "0 0 m 10 10 l S";

    private static readonly byte[] Pad =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++) { j = (j + s[i] + key[i % key.Length]) & 255; (s[i], s[j]) = (s[j], s[i]); }
        var o = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 255; j = (j + s[i]) & 255; (s[i], s[j]) = (s[j], s[i]);
            o[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 255]);
        }
        return o;
    }

    private static byte[] Padded(string password) => [.. Encoding.ASCII.GetBytes(password), .. Pad.Take(32 - password.Length)];

    /// <summary>One page, 40-bit RC4, user password "user", owner password "owner".</summary>
    private static byte[] Build(bool packed)
    {
        byte[] id = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
        byte[] owner = Rc4(MD5.HashData(Padded("owner"))[..5], Padded("user"));
        byte[] key = MD5.HashData([.. Padded("user"), .. owner, .. BitConverter.GetBytes(-4), .. id])[..5];
        byte[] Seal(int num, byte[] data) => Rc4(MD5.HashData([.. key, (byte)num, 0, 0, 0, 0])[..10], data);

        var ms = new MemoryStream();
        void Raw(byte[] b) => ms.Write(b, 0, b.Length);
        void Ascii(string s) => Raw(Encoding.ASCII.GetBytes(s));
        static string Hex(byte[] b) => $"<{Convert.ToHexString(b)}>";
        var entries = new List<(int num, int type, long f2, int f3)>();
        void Begin(int num) { entries.Add((num, 1, ms.Position, 0)); Ascii($"{num} 0 obj\n"); }
        void StreamObject(int num, string keys, string data)
        {
            byte[] sealedData = Seal(num, Encoding.ASCII.GetBytes(data));
            Begin(num);
            Ascii($"<< {keys} /Length {sealedData.Length} >>\nstream\n"); Raw(sealedData); Ascii("\nendstream\nendobj\n");
        }

        Ascii("%PDF-1.5\n");
        Begin(1); Ascii("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Begin(2); Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        StreamObject(4, "", Content);
        // The last string follows the array, which must leave the key alone.
        string Page(Func<string, string> text) =>
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 300] /Contents 4 0 R /T {text("Hello")} /Opt [{text("One")} {text("Two")}] /Z {text("Last")} >>";
        if (packed)
        {
            StreamObject(5, "/Type /ObjStm /N 1 /First 4", "3 0 " + Page(s => $"({s})"));
            entries.Add((3, 2, 5, 0));
        }
        else
        {
            Begin(3); Ascii(Page(s => Hex(Seal(3, Encoding.ASCII.GetBytes(s)))) + "\nendobj\n");
        }
        Begin(7); Ascii($"<< /Filter /Standard /V 1 /R 2 /O {Hex(owner)} /U {Hex(Rc4(key, Pad))} /P -4 >>\nendobj\n");

        long at = ms.Position;
        entries.Add((6, 1, at, 0));
        entries.Sort((a, b) => a.num.CompareTo(b.num));
        var table = new List<byte>();
        foreach (var e in entries)
            table.AddRange([(byte)e.type, (byte)(e.f2 >> 24), (byte)(e.f2 >> 16), (byte)(e.f2 >> 8), (byte)e.f2, (byte)(e.f3 >> 8), (byte)e.f3]);
        Ascii($"6 0 obj\n<< /Type /XRef /Size 8 /Index [{string.Join(" ", entries.Select(e => $"{e.num} 1"))}] /W [1 4 2] /Root 1 0 R /Encrypt 7 0 R /ID [{Hex(id)} {Hex(id)}] /Length {table.Count} >>\nstream\n");
        Raw([.. table]);
        Ascii($"\nendstream\nendobj\nstartxref\n{at}\n%%EOF\n");
        return ms.ToArray();
    }

    private static string Read(PdfDocument doc)
    {
        var page = doc.Pages[0];
        var opt = page.Elements.GetArray("/Opt");
        string content = Encoding.ASCII.GetString(page.Contents.CreateSingleContent().Stream.UnfilteredValue).Trim();
        return $"{page.Elements.GetString("/T")} {opt?.Elements.GetString(0)} {opt?.Elements.GetString(1)} {page.Elements.GetString("/Z")} | {content}";
    }

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine();
        Console.WriteLine("── password-protected PDFs: text and content come back intact ──");
        const string want = $"Hello One Two Last | {Content}";

        void Expect(string name, Func<PdfDocument> open)
        {
            string got;
            try
            {
                using var doc = open();
                got = Read(doc);
                doc.SecuritySettings.DocumentSecurityLevel = PdfSharpCore.Pdf.Security.PdfDocumentSecurityLevel.None;
                var saved = new MemoryStream();
                doc.Save(saved, false);
                using var again = PdfReader.Open(new MemoryStream(saved.ToArray()), PdfDocumentOpenMode.Modify);
                if (Read(again) != got) got += $", then {Read(again)}";
            }
            catch (Exception ex) { got = $"{ex.GetType().Name}: {ex.Message}"; }
            Check(name, got == want, new string([.. got.Select(c => c is >= ' ' and <= '~' ? c : '?')]));
        }

        foreach (bool packed in new[] { false, true })
        {
            byte[] file = Build(packed);
            string how = packed ? "page in an object stream" : "plain page";
            foreach (string password in new[] { "user", "owner" })
            {
                Expect($"40-bit, {how}, {password} password", () =>
                {
                    string path = Path.Combine(Path.GetTempPath(), $"tdpdf-strings-{Guid.NewGuid():N}.pdf");
                    File.WriteAllBytes(path, file);
                    try { return PdfReader.OpenAllowingUserPassword(path, password); }
                    finally { File.Delete(path); }
                });
            }
        }

        // 128-bit, written by the library from the same page.
        using var source = PdfReader.Open(new MemoryStream(Unprotected()), PdfDocumentOpenMode.Modify);
        source.SecuritySettings.DocumentSecurityLevel = PdfSharpCore.Pdf.Security.PdfDocumentSecurityLevel.Encrypted128Bit;
        source.SecuritySettings.UserPassword = "user";
        source.SecuritySettings.OwnerPassword = "owner";
        var strong = new MemoryStream();
        source.Save(strong, false);
        Expect("128-bit, plain page, owner password", () => PdfReader.Open(new MemoryStream(strong.ToArray()), "owner", PdfDocumentOpenMode.Modify));
    }

    private static byte[] Unprotected()
    {
        var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Contents.AppendContent().CreateStream(Encoding.ASCII.GetBytes(Content));
        page.Elements.SetString("/T", "Hello");
        page.Elements["/Opt"] = new PdfArray(doc, new PdfString("One"), new PdfString("Two"));
        page.Elements.SetString("/Z", "Last");
        var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }
}
