using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using TDPdf.Services;

/// <summary>Page labels stay on their pages through every page edit, merge, extract and undo.</summary>
internal static class PageLabelTests
{
    /// <summary>
    /// A document whose pages are told apart by width (first + index), with label ranges given as
    /// "start:style:prefix:number". An empty style is a prefix alone.
    /// </summary>
    private static PdfDocument Make(int pages, int first, params string[] ranges)
    {
        var d = new PdfDocument();
        for (int i = 0; i < pages; i++) d.AddPage().Width = first + i;
        if (ranges.Length == 0) return Reopen(d);
        var nums = new PdfArray(d);
        foreach (var r in ranges)
        {
            var p = r.Split(':');
            var l = new PdfDictionary(d);
            if (p[1].Length > 0) l.Elements["/S"] = new PdfName("/" + p[1]);
            if (p[2].Length > 0) l.Elements["/P"] = new PdfString(p[2], p[2].Any(c => c > 255) ? PdfStringEncoding.Unicode : PdfStringEncoding.RawEncoding);
            if (p[3].Length > 0) l.Elements["/St"] = new PdfInteger(int.Parse(p[3]));
            nums.Elements.Add(new PdfInteger(int.Parse(p[0])));
            nums.Elements.Add(l);
        }
        // One level of /Kids, all of it indirect, as large files store it.
        var leaf = new PdfDictionary(d); leaf.Elements["/Nums"] = nums; d.Internals.AddObject(leaf);
        var kids = new PdfArray(d); kids.Elements.Add(leaf.Reference!);
        var root = new PdfDictionary(d); root.Elements["/Kids"] = kids; d.Internals.AddObject(root);
        d.Internals.Catalog.Elements["/PageLabels"] = root.Reference!;
        return Reopen(d);
    }

    private static byte[] Bytes(PdfDocument d) { var ms = new MemoryStream(); d.Save(ms, false); return ms.ToArray(); }
    private static PdfDocument Reopen(PdfDocument d, PdfDocumentOpenMode mode = PdfDocumentOpenMode.Modify) =>
        PdfReader.Open(new MemoryStream(Bytes(d)), mode);

    /// <summary>"width=label" per page, read back from the saved file.</summary>
    private static string Show(PdfDocument doc)
    {
        using var d = Reopen(doc);
        var labels = PdfPageLabels.Read(d);
        return string.Join(" ", Enumerable.Range(0, d.PageCount).Select(i => $"{d.Pages[i].Width.Point:0}={(labels is null ? "none" : Text(labels[i]))}"));
    }

    private static string Text(PdfPageLabels.Label l) => l.Prefix + l.Style switch
    {
        "/D" => l.Number.ToString(),
        "/r" => new[] { "", "i", "ii", "iii", "iv", "v" }[l.Number],
        _ => "",
    };

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nPage labels follow their pages");
        void Same(string name, PdfDocument d, string want) { string got = Show(d); Check(name, got == want, got); }
        PdfDocument Book() => Make(6, 101, "0:r::", "2:D::", "5:D:A-:4");
        const string BookLabels = "101=i 102=ii 103=1 104=2 105=3 106=A-4";
        string Save(PdfDocument d, string name) { string p = Path.Combine(tmp, name); d.Save(p); return p; }

        using (var d = Book()) Same("control: labels read through a tree with /Kids", d, BookLabels);
        using (var d = Book())
        {
            PdfPageLabels.Write(d, PdfPageLabels.Read(d)!);
            Same("writing them back changes nothing", d, BookLabels);
            int ranges = d.Internals.Catalog.Elements.GetDictionary("/PageLabels")!.Elements.GetArray("/Nums")!.Elements.Count / 2;
            Check("and keeps them as three ranges", ranges == 3, $"{ranges}");
        }

        // The page edits, as the window makes them.
        using (var d = Book())
        {
            byte[] undo = Bytes(d);
            var map = PageIndexRemap.ForDelete(d.PageCount, [1, 3]);
            d.Pages.RemoveAt(3); d.Pages.RemoveAt(1);
            PdfPageLabels.ApplyMap(d, map);
            Same("delete: the pages that stay keep their labels", d, "101=i 103=1 105=3 106=A-4");
            using var back = PdfReader.Open(new MemoryStream(undo), PdfDocumentOpenMode.Modify);
            Same("undo: the restored document has its labels", back, BookLabels);
        }
        using (var d = Book())
        {
            var map = PageIndexRemap.ForInsert(d.PageCount, 3, 1);
            d.Pages.Insert(3, new PdfPage { Width = 500 });
            PdfPageLabels.ApplyMap(d, map);
            Same("insert: a blank page has no label and disturbs none", d, "101=i 102=ii 103=1 500= 104=2 105=3 106=A-4");
            map = PageIndexRemap.ForDelete(d.PageCount, [3]);
            d.Pages.RemoveAt(3);
            PdfPageLabels.ApplyMap(d, map);
            Same("insert: deleting it again puts everything back", d, BookLabels);
        }
        using (var d = Book())
        {
            var plan = PageBlockMove.Compute(d.PageCount, [0, 1], 6);
            var map = PageIndexRemap.ForOrder(d.PageCount, PageBlockMove.Apply(d.PageCount, plan));
            var moving = plan.From.Select(i => d.Pages[i]).ToList();
            for (int k = plan.From.Length - 1; k >= 0; k--) d.Pages.RemoveAt(plan.From[k]);
            for (int k = 0; k < moving.Count; k++) d.Pages.Insert(plan.InsertAt + k, moving[k]);
            PdfPageLabels.ApplyMap(d, map);
            Same("move: labels move with their pages", d, "103=1 104=2 105=3 106=A-4 101=i 102=ii");
        }
        using (var d = Book())
        {
            PdfPageDuplicate.Duplicate(d, [0, 2]);
            Same("duplicate: a copy carries its original's label", d, "101=i 102=ii 103=1 101=i 103=1 104=2 105=3 106=A-4");
        }

        // Putting documents together and taking them apart.
        string book = Save(Book(), "labels-book.pdf"), plain = Save(Make(2, 201), "labels-plain.pdf");
        using (var d = new PdfDocument())
        {
            PdfPageAssembly.AppendFile(d, plain);
            PdfPageAssembly.AppendFile(d, book);
            PdfPageAssembly.AppendFile(d, plain);
            Same("merge: each page keeps its label, unlabelled ones show their page number", d,
                "201=1 202=2 101=i 102=ii 103=1 104=2 105=3 106=A-4 201=9 202=10");
            int first = d.PageCount;
            d.AddPage().Width = 300;
            PdfPageLabels.Append(d, first, null);
            Same("merge: a picture's page does too", d, "201=1 202=2 101=i 102=ii 103=1 104=2 105=3 106=A-4 201=9 202=10 300=11");
        }
        using (var d = new PdfDocument())
        {
            PdfPageAssembly.AppendFile(d, plain);
            PdfPageAssembly.AppendFile(d, plain);
            Same("merge: files without labels give a file without labels", d, "201=none 202=none 201=none 202=none");
        }
        string outp = Path.Combine(tmp, "labels-merged.pdf");
        PdfMerger.Merge([new MergeSource(1, "book", book, 6), new MergeSource(2, "plain", plain, 2)],
            [new MergePage(1, 5), new MergePage(2, 0), new MergePage(1, 1), new MergePage(1, 2)], outp, null, CancellationToken.None);
        using (var d = PdfReader.Open(outp, PdfDocumentOpenMode.Modify))
            Same("Merge Files: labels follow a hand-made page order", d, "106=A-4 201=2 102=ii 103=1");
        using (var import = PdfReader.Open(book, PdfDocumentOpenMode.Import))
        using (var part = PdfPageAssembly.Extract(import, [1, 4, 5]))
            Same("extract: the pages keep their labels", part, "102=ii 105=3 106=A-4");
        using (var import = PdfReader.Open(plain, PdfDocumentOpenMode.Import))
        using (var part = PdfPageAssembly.Extract(import, [1]))
            Same("extract: no labels in, no labels out", part, "202=none");

        // Odd and damaged trees.
        using (var d = Make(3, 101, "0::Cover:", "1:D:\u05E2:7"))
        {
            var map = PageIndexRemap.ForDelete(3, [1]);
            d.Pages.RemoveAt(1);
            PdfPageLabels.ApplyMap(d, map);
            Same("a prefix alone and a Hebrew prefix survive", d, "101=Cover 103=\u05E28");
        }
        using (var d = Make(3, 101, "1:r::"))
            Same("pages before the first range count by position", d, "101=1 102=i 103=ii");
        using (var d = Make(2, 101, "0:D::", "40:r::"))
            Same("a range past the last page is ignored", d, "101=1 102=2");
        using (var d = Make(3, 101, "0:D::2147483647"))
            Check("a huge start number does not overflow", PdfPageLabels.Read(d)![2].Number == int.MaxValue, "");
        using (var d = Book())
        {
            var root = d.Internals.Catalog.Elements.GetDictionary("/PageLabels")!;
            root.Elements.GetArray("/Kids")!.Elements.Add(root.Reference!);
            Check("a looped tree ends", PdfPageLabels.Read(d) is { Length: 6 }, "");
        }
        foreach (PdfItem bad in new PdfItem[] { PdfNull.Value, new PdfInteger(3), new PdfArray() })
            using (var d = Make(2, 101))
            {
                d.Internals.Catalog.Elements["/PageLabels"] = bad;
                d.Pages.RemoveAt(0);
                PdfPageLabels.ApplyMap(d, [-1, 0]);
                Check($"an entry that is a {bad.GetType().Name} is left alone", PdfPageLabels.Read(d) is null, "");
            }
    }
}
