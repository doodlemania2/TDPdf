using PdfSharpCore.Pdf;

namespace TDPdf.Services
{
    /// <summary>
    /// Keeps form fields alive across a merge. Importing a page copies its /Annots, so the widgets
    /// arrive, but the source /AcroForm does not: the widgets were then in no /Fields array (viewers
    /// that build the form from /AcroForm ignore or mis-handle them) and the /DR fonts their /DA
    /// strings name were gone.
    /// </summary>
    internal static class PdfFormMerge
    {
        internal sealed record Result(int FieldsAdopted, int FieldsRenamed, int FontsAdded, IReadOnlyList<string> Notes)
        {
            /// <summary>The top-level fields this pass registered.</summary>
            internal IReadOnlyList<PdfDictionary> Roots { get; init; } = [];
        }

        private const int MaxParentDepth = 64;

        /// <summary>
        /// Registers the fields of pages <paramref name="pageOffset"/> onwards (the ones just
        /// imported from <paramref name="source"/>) in <paramref name="target"/>'s /AcroForm.
        /// </summary>
        /// <remarks>
        /// Different fields that share a fully-qualified name share one value in a PDF, so two
        /// unrelated forms merged together would silently tie their boxes. An incoming top-level
        /// field whose name is already used in the target is renamed with a numeric suffix
        /// ("Name" becomes "Name_2"); incoming fields that shared a name with each other keep sharing.
        /// /NeedAppearances is left exactly as the target has it. A /DR font whose resource name the
        /// target already uses for a different font is not copied (reported in the notes), because
        /// widgets of the target depend on that name. Where the two forms' default /DA or /Q differ, the
        /// incoming fields that relied on theirs get it written on themselves.
        /// </remarks>
        internal static Result AdoptImportedWidgets(PdfDocument target, int pageOffset, PdfDocument? source) =>
            AdoptImportedWidgets(target, pageOffset, int.MaxValue, source);

        /// <summary>
        /// The same for <paramref name="pageCount"/> pages from <paramref name="firstPage"/>, which may
        /// sit anywhere in the document (a duplicated page is inserted after its original).
        /// </summary>
        internal static Result AdoptImportedWidgets(PdfDocument target, int firstPage, int pageCount, PdfDocument? source)
        {
            var notes = new List<string>();
            if (target is null) return new Result(0, 0, 0, notes);

            // Top-level fields of the imported pages' widgets, in page order, each once.
            int first = Math.Max(0, firstPage);
            int end = (int)Math.Min(target.PageCount, (long)first + pageCount);
            var roots = RootsOnPages(target, first, end);

            var srcForm = source?.Internals.Catalog.Elements.GetDictionary("/AcroForm");
            if (roots.Count == 0 && srcForm is null) return new Result(0, 0, 0, notes);

            var acro = target.Internals.Catalog.Elements.GetDictionary("/AcroForm");
            bool newForm = acro is null;
            if (acro is null && roots.Count > 0)
            {
                acro = new PdfDictionary(target);
                target.Internals.AddObject(acro);
                target.Internals.Catalog.Elements["/AcroForm"] = acro.Reference!;
            }
            if (acro is null) return new Result(0, 0, 0, notes);

            var fields = acro.Elements.GetArray("/Fields");
            if (fields is null)
            {
                fields = new PdfArray(target);
                acro.Elements["/Fields"] = fields;
            }

            // Names already taken by fields that were in the target before this merge: the registered
            // ones, and those only a page knows about (a file whose /Fields list is incomplete).
            var registered = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            var taken = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < fields.Elements.Count; i++)
                if (PdfItems.DerefDict(fields.Elements[i]) is { } f)
                {
                    registered.Add(f);
                    if (f.Elements["/T"] is PdfString t) taken.Add(t.Value);
                }
            if (roots.Count > 0)
            {
                var incoming = new HashSet<PdfDictionary>(roots, ReferenceEqualityComparer.Instance);
                foreach (var other in RootsOnPages(target, 0, first).Concat(RootsOnPages(target, end, target.PageCount)))
                    if (!incoming.Contains(other) && other.Elements["/T"] is PdfString t) taken.Add(t.Value);
            }

            int renamed = 0;
            var adopted = new List<PdfDictionary>();
            var renames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var root in roots)
            {
                if (registered.Contains(root)) continue;

                if (root.Elements["/T"] is PdfString name && taken.Contains(name.Value))
                {
                    if (!renames.TryGetValue(name.Value, out var fresh))
                    {
                        int n = 2;
                        do fresh = $"{name.Value}_{n++}"; while (taken.Contains(fresh));
                        renames[name.Value] = fresh;
                        taken.Add(fresh);
                    }
                    root.Elements["/T"] = new PdfString(fresh, name.Encoding);   // a name can be in any script
                    renamed++;
                    notes.Add($"field \"{name.Value}\" already existed, merged copy is \"{fresh}\"");
                }
                fields.Elements.Add(root.Reference ?? (PdfItem)root);
                registered.Add(root);
                adopted.Add(root);
            }

            int fontsAdded = 0;
            if (srcForm is not null)
            {
                if (PdfItems.Deref(srcForm.Elements["/DA"]) is PdfString da)
                {
                    if (acro.Elements["/DA"] is null) acro.Elements["/DA"] = new PdfString(da.Value);
                    else if ((PdfItems.Deref(acro.Elements["/DA"]) as PdfString)?.Value != da.Value)
                        foreach (var root in adopted)
                            if (root.Elements["/DA"] is null) root.Elements["/DA"] = new PdfString(da.Value);
                }
                int srcQ = (PdfItems.Deref(srcForm.Elements["/Q"]) as PdfInteger)?.Value ?? 0;
                if (newForm)
                {
                    if (srcQ != 0) acro.Elements["/Q"] = new PdfInteger(srcQ);
                }
                else if (srcQ != ((PdfItems.Deref(acro.Elements["/Q"]) as PdfInteger)?.Value ?? 0))
                {
                    foreach (var root in adopted)
                        if (root.Elements["/Q"] is null) root.Elements["/Q"] = new PdfInteger(srcQ);
                }

                var srcFonts = srcForm.Elements.GetDictionary("/DR")?.Elements.GetDictionary("/Font");
                if (srcFonts is not null && roots.Count > 0)
                {
                    var dr = acro.Elements.GetDictionary("/DR");
                    if (dr is null) { dr = new PdfDictionary(target); acro.Elements["/DR"] = dr; }
                    var fonts = dr.Elements.GetDictionary("/Font");
                    if (fonts is null) { fonts = new PdfDictionary(target); dr.Elements["/Font"] = fonts; }

                    foreach (var key in srcFonts.Elements.Keys.ToList())
                    {
                        var srcFont = PdfItems.DerefDict(srcFonts.Elements[key]);
                        if (srcFont is null) continue;
                        var have = PdfItems.DerefDict(fonts.Elements[key]);
                        if (have is not null)
                        {
                            if (!string.Equals(have.Elements.GetName("/BaseFont"), srcFont.Elements.GetName("/BaseFont"), StringComparison.Ordinal))
                                notes.Add($"font {key} differs between the documents; the first document's was kept");
                            continue;
                        }
                        try
                        {
                            fonts.Elements[key] = srcFont.Reference is not null
                                ? target.Pages.ImportExternalObject(srcFont)
                                : srcFont.Clone();
                            fontsAdded++;
                        }
                        catch (Exception ex)
                        {
                            notes.Add($"font {key} could not be carried across ({ex.GetType().Name})");
                        }
                    }
                }
            }
            return new Result(adopted.Count, renamed, fontsAdded, notes) { Roots = adopted };
        }

        /// <summary>
        /// Takes the widgets that are on no page of <paramref name="doc"/> out of the given fields
        /// (every registered field when <paramref name="roots"/> is null). A field shown on several
        /// pages is imported whole, so taking one of those pages leaves widgets that belong to pages
        /// that were not taken, and each of them drags its page's content into the file.
        /// </summary>
        internal static void DropWidgetsOffPages(PdfDocument doc, IEnumerable<PdfDictionary>? roots = null)
        {
            if (roots is null)
            {
                var fields = doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")?.Elements.GetArray("/Fields");
                if (fields is null) return;
                roots = fields.Elements.Select(PdfItems.DerefDict).OfType<PdfDictionary>().ToList();
            }
            var onPages = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            for (int p = 0; p < doc.PageCount; p++)
            {
                var annots = doc.Pages[p].Elements.GetArray("/Annots");
                for (int i = 0; i < (annots?.Elements.Count ?? 0); i++)
                    if (PdfItems.DerefDict(annots!.Elements[i]) is { } w) onPages.Add(w);
            }
            var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            foreach (var root in roots) Prune(root, 0);

            // True when the node still has a place in the document.
            bool Prune(PdfDictionary node, int depth)
            {
                if (depth > MaxParentDepth || !seen.Add(node) || onPages.Contains(node)) return true;
                var kids = node.Elements.GetArray("/Kids");
                if (kids is null || kids.Elements.Count == 0)
                    return !IsWidget(node);   // a field with no widget holds data only
                bool any = false;
                for (int i = kids.Elements.Count - 1; i >= 0; i--)
                {
                    if (PdfItems.DerefDict(kids.Elements[i]) is { } kid && !Prune(kid, depth + 1)) kids.Elements.RemoveAt(i);
                    else any = true;
                }
                return any;
            }
        }

        /// <summary>The top-level fields of the widgets on pages [from, to), in page order, each once.</summary>
        private static List<PdfDictionary> RootsOnPages(PdfDocument doc, int from, int to)
        {
            var roots = new List<PdfDictionary>();
            var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            for (int p = from; p < to; p++)
            {
                var annots = doc.Pages[p].Elements.GetArray("/Annots");
                if (annots is null) continue;
                for (int i = 0; i < annots.Elements.Count; i++)
                {
                    var w = PdfItems.DerefDict(annots.Elements[i]);
                    if (w is null || !IsWidget(w)) continue;
                    if (!PdfItems.Ancestors(w).Any(n => n.Elements["/FT"] is not null)) continue;   // not a field
                    var root = RootOf(w);
                    if (seen.Add(root)) roots.Add(root);
                }
            }
            return roots;
        }

        private static bool IsWidget(PdfDictionary d) => (PdfItems.Deref(d.Elements["/Subtype"]) as PdfName)?.Value == "/Widget";

        private static PdfDictionary RootOf(PdfDictionary widget)
        {
            var cur = widget;
            for (int depth = 0; depth < MaxParentDepth; depth++)
            {
                var parent = PdfItems.ParentOf(cur);
                if (parent is null || ReferenceEquals(parent, cur)) break;
                cur = parent;
            }
            return cur;
        }
    }
}
