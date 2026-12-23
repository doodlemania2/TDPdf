using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using TDPdf.Services;

/// <summary>
/// Form fields through merge, split, extract and page duplication: each keeps its value and stays
/// registered, and no two unrelated fields end up sharing one name (which is sharing one value).
/// </summary>
internal static class PageFormsTests
{
    private static PdfDictionary Dict(PdfDocument d, params (string Key, PdfItem Value)[] entries)
    {
        var r = new PdfDictionary(d);
        foreach (var (k, v) in entries) r.Elements[k] = v;
        d.Internals.AddObject(r);
        return r;
    }

    private static PdfArray Arr(PdfDocument d, params PdfItem[] items)
    {
        var a = new PdfArray(d);
        foreach (var i in items) a.Elements.Add(i);
        return a;
    }

    /// <summary>Puts a widget on a page; with a parent it is one of that field's kids.</summary>
    private static PdfDictionary Widget(PdfDocument d, PdfPage page, PdfDictionary? parent, params (string, PdfItem)[] entries)
    {
        var w = Dict(d, entries);
        w.Elements["/Type"] = new PdfName("/Annot");
        w.Elements["/Subtype"] = new PdfName("/Widget");
        w.Elements["/Rect"] = Arr(d, new PdfInteger(50), new PdfInteger(50), new PdfInteger(150), new PdfInteger(70));
        w.Elements["/P"] = page.Reference!;
        if (parent is not null)
        {
            w.Elements["/Parent"] = parent.Reference!;
            if (parent.Elements.GetArray("/Kids") is null) parent.Elements["/Kids"] = new PdfArray(d);
            parent.Elements.GetArray("/Kids")!.Elements.Add(w.Reference!);
        }
        if (page.Elements.GetArray("/Annots") is null) page.Elements["/Annots"] = new PdfArray(d);
        page.Elements.GetArray("/Annots")!.Elements.Add(w.Reference!);
        return w;
    }

    private static readonly PdfName Tx = new("/Tx");

    /// <summary>
    /// Three pages: "Name" on page 1, "Total" shown on pages 1 and 2, "City" on page 3 without a /DA of
    /// its own, so it relies on the form's.
    /// </summary>
    private static string Form(string path, string who, string da)
    {
        using var d = new PdfDocument();
        var pages = new[] { d.AddPage(), d.AddPage(), d.AddPage() };
        var name = Widget(d, pages[0], null, ("/FT", Tx), ("/T", new PdfString("Name")), ("/V", new PdfString(who)), ("/DA", new PdfString("/F9 9 Tf 0 g")));
        var total = Dict(d, ("/FT", Tx), ("/T", new PdfString("Total")), ("/V", new PdfString(who + "-total")));
        Widget(d, pages[0], total);
        Widget(d, pages[1], total);
        var city = Widget(d, pages[2], null, ("/FT", Tx), ("/T", new PdfString("City")), ("/V", new PdfString(who + "-city")));
        var font = Dict(d, ("/Type", new PdfName("/Font")), ("/Subtype", new PdfName("/Type1")), ("/BaseFont", new PdfName("/Courier")));
        var fonts = new PdfDictionary(d); fonts.Elements["/F9"] = font.Reference!;
        var dr = new PdfDictionary(d); dr.Elements["/Font"] = fonts;
        var form = Dict(d, ("/Fields", Arr(d, name.Reference!, total.Reference!, city.Reference!)), ("/DA", new PdfString(da)), ("/DR", dr));
        d.Internals.Catalog.Elements["/AcroForm"] = form.Reference!;
        d.Save(path);
        return path;
    }

    /// <summary>"1:Name=Ann 1:Total=Ann-total ...": every widget by page, name and value.</summary>
    private static string Widgets(PdfDocument d)
    {
        var res = new List<string>();
        for (int p = 0; p < d.PageCount; p++)
        {
            var annots = d.Pages[p].Elements.GetArray("/Annots");
            for (int i = 0; i < (annots?.Elements.Count ?? 0); i++)
            {
                var w = PdfItems.DerefDict(annots!.Elements[i])!;
                string v = PdfItems.Ancestors(w).Select(n => n.Elements["/V"] as PdfString).FirstOrDefault(s => s is not null)?.Value ?? "";
                res.Add($"{p + 1}:{FormFieldSiblings.QualifiedName(w)}={v}");
            }
        }
        return string.Join(" ", res);
    }

    private static string Registered(PdfDocument d)
    {
        var fields = d.Internals.Catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetArray("/Fields");
        return fields is null ? "" : string.Join(" ", fields.Elements.Select(f => (PdfItems.DerefDict(f)?.Elements["/T"] as PdfString)?.Value ?? "?"));
    }

    private static string? Font(PdfDocument d) =>
        PdfItems.DerefDict(d.Internals.Catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetDictionary("/DR")?.Elements.GetDictionary("/Font")?.Elements["/F9"])
            ?.Elements.GetName("/BaseFont");

    /// <summary>The /DA a widget ends up with: its own chain's, else the form's.</summary>
    private static string DaOf(PdfDocument d, int page, int index)
    {
        var w = PdfItems.DerefDict(d.Pages[page].Elements.GetArray("/Annots")!.Elements[index])!;
        return (PdfItems.Ancestors(w).Select(n => n.Elements["/DA"]).FirstOrDefault(x => x is not null) as PdfString)?.Value
            ?? d.Internals.Catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetString("/DA") ?? "";
    }

    private static PdfDocument Reopen(PdfDocument d)
    {
        var ms = new MemoryStream();
        d.Save(ms, false);
        return PdfReader.Open(new MemoryStream(ms.ToArray()), PdfDocumentOpenMode.Modify);
    }

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nForm fields through merge, split, extract and duplicate");
        void Same(string name, string got, string want) => Check(name, got == want, got);
        const string DaA = "/F9 11 Tf 0 g", DaB = "/F9 7 Tf 1 g";
        string a = Form(Path.Combine(tmp, "pf-a.pdf"), "Ann", DaA), b = Form(Path.Combine(tmp, "pf-b.pdf"), "Bob", DaB);

        using (var built = new PdfDocument())
        {
            PdfPageAssembly.AppendFile(built, a);
            int renamed = PdfPageAssembly.AppendFile(built, b).FieldsRenamed;
            using var merged = Reopen(built);
            Same("merge: the second file's fields keep their values under new names", Widgets(merged),
                "1:Name=Ann 1:Total=Ann-total 2:Total=Ann-total 3:City=Ann-city 4:Name_2=Bob 4:Total_2=Bob-total 5:Total_2=Bob-total 6:City_2=Bob-city");
            Same("merge: every field is registered once", Registered(merged), "Name Total City Name_2 Total_2 City_2");
            Check("merge: the renames are counted", renamed == 3, $"{renamed}");
            Same("merge: the form's font is there", Font(merged) ?? "none", "/Courier");
            Same("merge: a field that used the first form's default font keeps it", DaOf(merged, 2, 0), DaA);
            Same("merge: a field that used the second form's default font keeps it", DaOf(merged, 5, 0), DaB);
        }

        using (var import = PdfReader.Open(a, PdfDocumentOpenMode.Import))
        {
            using var one = PdfPageAssembly.Extract(import, [1]);
            using var part = Reopen(one);
            Same("extract: the field keeps its value", Widgets(part), "1:Total=Ann-total");
            Same("extract: only the fields of that page are registered", Registered(part), "Total");
            Same("extract: the form's font and default come along", $"{Font(part)} {DaOf(part, 0, 0)}", "/Courier " + DaA);
            var kids = PdfItems.DerefDict(part.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements[0])!.Elements.GetArray("/Kids");
            Check("extract: the field forgets its widget on the page left behind", kids?.Elements.Count == 1, $"{kids?.Elements.Count}");
            int pages = part.Internals.GetAllObjects().Count(o => o is PdfDictionary x && x.Elements.GetName("/Type") == "/Page");
            Check("extract: the pages left behind are not hidden in the file", pages == 1, $"{pages}");

            using var both = PdfPageAssembly.Extract(import, [0, 1]);
            using var pair = Reopen(both);
            Same("extract: a field on two pages stays one field", Widgets(pair) + " | " + Registered(pair), "1:Name=Ann 1:Total=Ann-total 2:Total=Ann-total | Name Total");
        }

        using (var doc = PdfReader.Open(a, PdfDocumentOpenMode.Modify))
        {
            PdfPageDuplicate.Duplicate(doc, [0]);
            using var dup = Reopen(doc);
            Same("duplicate: the copy keeps the values under names of its own", Widgets(dup),
                "1:Name=Ann 1:Total=Ann-total 2:Name_2=Ann 2:Total_2=Ann-total 3:Total=Ann-total 4:City=Ann-city");
            Same("duplicate: the copy's fields are registered", Registered(dup), "Name Total City Name_2 Total_2");
            int pages = dup.Internals.GetAllObjects().Count(o => o is PdfDictionary x && x.Elements.GetName("/Type") == "/Page");
            Check("duplicate: no hidden page comes with the copy", pages == 4, $"{pages}");

            // Typing in the copy, as the save path writes it.
            var copy = PdfItems.DerefDict(dup.Pages[1].Elements.GetArray("/Annots")!.Elements[0])!;
            FormFieldSiblings.SetValue(copy, new PdfString("Cid"));
            Check("duplicate: typing in the copy leaves the original alone", Widgets(dup).StartsWith("1:Name=Ann ") && Widgets(dup).Contains("2:Name_2=Cid"), Widgets(dup));
            Check("duplicate: the two are not one name group",
                FormFieldSiblings.GroupIdOf(copy) != FormFieldSiblings.GroupIdOf(PdfItems.DerefDict(dup.Pages[0].Elements.GetArray("/Annots")!.Elements[0])!), "");

            PdfPageDuplicate.Duplicate(dup, [0]);
            using var again = Reopen(dup);
            Check("duplicate: a second copy gets the next free name", Registered(again).Contains("Name_3") && Widgets(again).Contains("2:Name_3=Ann"), Registered(again));
        }

        // A field the /Fields list does not mention still holds its name.
        using (var doc = PdfReader.Open(a, PdfDocumentOpenMode.Modify))
        {
            doc.Internals.Catalog.Elements.Remove("/AcroForm");
            PdfPageAssembly.AppendFile(doc, b);
            Check("merge: an unregistered field's name counts as taken", Widgets(doc).Contains("4:Name_2=Bob"), Widgets(doc));
        }

        // A name outside Latin-1 survives the rename.
        using (var doc = new PdfDocument())
        {
            const string shem = "\u05E9\u05DD";
            var w = Widget(doc, doc.AddPage(), null, ("/FT", Tx), ("/T", new PdfString(shem, PdfStringEncoding.Unicode)));
            doc.Internals.Catalog.Elements["/AcroForm"] = Dict(doc, ("/Fields", Arr(doc, w.Reference!))).Reference!;
            using var src = Reopen(doc);
            PdfPageDuplicate.Duplicate(src, [0]);
            using var res = Reopen(src);
            Check("duplicate: a Hebrew field name is renamed intact", Registered(res) == $"{shem} {shem}_2", Registered(res));
        }

        // A file with its own text alignment does not change the other one's.
        using (var left = PdfReader.Open(a, PdfDocumentOpenMode.Modify))
        {
            string centred = Path.Combine(tmp, "pf-centred.pdf");
            using (var c = PdfReader.Open(b, PdfDocumentOpenMode.Modify))
            {
                c.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements["/Q"] = new PdfInteger(1);
                c.Save(centred);
            }
            PdfPageAssembly.AppendFile(left, centred);
            var form = left.Internals.Catalog.Elements.GetDictionary("/AcroForm")!;
            var city = PdfItems.DerefDict(left.Pages[5].Elements.GetArray("/Annots")!.Elements[0])!;
            Check("merge: the default alignment stays with each file's own fields", form.Elements["/Q"] is null && city.Elements.GetInteger("/Q") == 1, "");
        }

        Radios(Check);
    }

    private static void Radios(Action<string, bool, string> Check)
    {
        using var d = new PdfDocument();
        var page = d.AddPage();
        // Buyer.Paid and Seller.Paid; the type sits on the shared grandparent.
        var form = Dict(d, ("/T", new PdfString("Form")), ("/FT", new PdfName("/Btn")), ("/Ff", new PdfInteger(1 << 15)));
        PdfDictionary Group(string who)
        {
            var side = Dict(d, ("/T", new PdfString(who)), ("/Parent", form.Reference!));
            return Dict(d, ("/T", new PdfString("Paid")), ("/Parent", side.Reference!));
        }
        var buyer = Group("Buyer");
        var seller = Group("Seller");
        var buyerYes = Widget(d, page, buyer);
        var buyerNo = Widget(d, page, buyer);
        var sellerYes = Widget(d, page, seller);

        Check("radio: groups of one name under two parents are two groups",
            FormFieldSiblings.RadioKey(buyerYes, 1) != FormFieldSiblings.RadioKey(sellerYes, 2), FormFieldSiblings.RadioKey(sellerYes, 2));
        Check("radio: the buttons of one group share its key",
            FormFieldSiblings.RadioKey(buyerYes, 1) == FormFieldSiblings.RadioKey(buyerNo, 1), "");
        var bare = Dict(d);
        Check("radio: a group with no name goes by its own key", FormFieldSiblings.RadioKey(bare, 7) != FormFieldSiblings.RadioKey(bare, 8), "");

        FormFieldSiblings.WriteRadioChoice(buyerYes, "/Yes", "/Yes");
        FormFieldSiblings.WriteRadioChoice(buyerNo, "/Yes", "/No");
        Check("radio: the choice lands on its own group only",
            buyer.Elements.GetName("/V") == "/Yes" && form.Elements["/V"] is null && seller.Elements["/V"] is null, "");
        Check("radio: each button shows its own state",
            buyerYes.Elements.GetName("/AS") == "/Yes" && buyerNo.Elements.GetName("/AS") == "/Off" && sellerYes.Elements["/AS"] is null, "");

        var targets = FormImport.BuildTargets(d);
        Check("radio: importing form data keeps the two groups apart",
            targets.Count == 2 && targets.Select(t => t.RadioName).Distinct().Count() == 2 && targets[0].RadioName == FormFieldSiblings.RadioKey(buyerYes, 1),
            string.Join(" ", targets.Select(t => t.RadioName)));
    }
}
