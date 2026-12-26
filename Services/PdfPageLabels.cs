using PdfSharpCore.Pdf;

namespace TDPdf.Services
{
    /// <summary>
    /// Keeps page labels ("iii", "A-4") on the pages they belong to. The file stores them as ranges keyed
    /// by page INDEX in the catalog, so inserting, deleting or moving a page moved every later label onto
    /// another page, and importing pages into another document left them behind.
    /// </summary>
    /// <remarks>
    /// A structural edit reads the ranges into one label per page, rearranges those with the pages and
    /// writes ranges back. The rules: a page keeps the label it has; a duplicated page carries its
    /// original's; a new blank page has none; and in a document put together from several, pages of a
    /// source without labels get their page number in the result, which is what a viewer showed for them.
    /// A document with no labels stays without. The labels live in the document, so an undo that brings
    /// the document's bytes back brings them back too.
    /// </remarks>
    internal static class PdfPageLabels
    {
        /// <summary>One page's label. <see cref="Style"/> is /D, /R, /r, /A, /a, or null for a prefix alone.</summary>
        internal readonly record struct Label(string? Style, string Prefix, PdfStringEncoding Encoding, int Number)
        {
            /// <summary>No label: neither a number nor a prefix.</summary>
            internal static Label None => new(null, "", PdfStringEncoding.RawEncoding, 1);

            /// <summary>The page's plain number, as shown when a document says nothing about labels.</summary>
            internal static Label Position(int index) => new("/D", "", PdfStringEncoding.RawEncoding, index + 1);

            /// <summary>True when a range starting at <paramref name="previous"/>'s page already gives this label.</summary>
            internal bool Continues(Label previous) =>
                Style == previous.Style && Prefix == previous.Prefix && (Style is null || Number == previous.Number + 1L);
        }

        private const string Key = "/PageLabels";
        private const int MaxDepth = 32;
        private const int MaxNodes = 100_000;

        /// <summary>
        /// The labels of the first <paramref name="pageCount"/> pages (all of them by default), or null
        /// when the document has none that can be read.
        /// </summary>
        internal static Label[]? Read(PdfDocument doc, int pageCount = -1)
        {
            if (pageCount < 0) pageCount = doc.PageCount;
            var starts = new SortedDictionary<int, PdfDictionary>();
            try
            {
                if (PdfItems.DerefDict(doc.Internals.Catalog.Elements[Key]) is not { } root) return null;
                int budget = MaxNodes;
                Collect(root, 0, ref budget, starts);
            }
            catch (Exception) { return null; }   // a damaged tree is left as it is
            if (starts.Count == 0) return null;

            var labels = new Label[pageCount];
            for (int i = 0; i < pageCount; i++) labels[i] = Label.Position(i);   // pages before the first range
            var ranges = starts.ToList();
            for (int r = 0; r < ranges.Count; r++)
            {
                var (start, dict) = ranges[r];
                int end = Math.Min(pageCount, r + 1 < ranges.Count ? ranges[r + 1].Key : pageCount);
                string style = (PdfItems.Deref(dict.Elements["/S"]) as PdfName)?.Value ?? "";
                var prefix = PdfItems.Deref(dict.Elements["/P"]) as PdfString;
                long first = Math.Max(1, (PdfItems.Deref(dict.Elements["/St"]) as PdfInteger)?.Value ?? 1);
                for (int i = start; i < end; i++)
                    labels[i] = new Label(style.Length > 1 ? style : null, prefix?.Value ?? "",
                        prefix?.Encoding ?? PdfStringEncoding.RawEncoding, (int)Math.Min(int.MaxValue, first + i - start));
            }
            return labels;
        }

        private static void Collect(PdfDictionary node, int depth, ref int budget, SortedDictionary<int, PdfDictionary> starts)
        {
            if (depth > MaxDepth) return;
            if (PdfItems.Deref(node.Elements["/Nums"]) is PdfArray nums)
                for (int i = 0; i + 1 < nums.Elements.Count && --budget > 0; i += 2)
                    if (PdfItems.Deref(nums.Elements[i]) is PdfInteger { Value: >= 0 } at && PdfItems.DerefDict(nums.Elements[i + 1]) is { } label)
                        starts[at.Value] = label;
            if (PdfItems.Deref(node.Elements["/Kids"]) is PdfArray kids)
                for (int i = 0; i < kids.Elements.Count && --budget > 0; i++)
                    if (PdfItems.DerefDict(kids.Elements[i]) is { } kid) Collect(kid, depth + 1, ref budget, starts);
        }

        /// <summary>Replaces the document's labels with these, one per page.</summary>
        internal static void Write(PdfDocument doc, IReadOnlyList<Label> labels)
        {
            var nums = new PdfArray(doc);
            for (int i = 0; i < labels.Count; i++)
            {
                var l = labels[i];
                if (i > 0 && l.Continues(labels[i - 1])) continue;
                var range = new PdfDictionary(doc);
                if (l.Style is not null) range.Elements["/S"] = new PdfName(l.Style);
                if (l.Prefix.Length > 0) range.Elements["/P"] = new PdfString(l.Prefix, l.Encoding);
                if (l.Style is not null && l.Number != 1) range.Elements["/St"] = new PdfInteger(l.Number);
                nums.Elements.Add(new PdfInteger(i));
                nums.Elements.Add(range);
            }
            var tree = new PdfDictionary(doc);
            tree.Elements["/Nums"] = nums;
            doc.Internals.Catalog.Elements[Key] = tree;
        }

        /// <summary>
        /// Moves the labels with their pages after a structural edit. Call it once the pages have moved.
        /// <paramref name="map"/> is the edit's <see cref="PageIndexRemap"/> map; a page nothing maps to
        /// is new and has no label, unless <paramref name="copyOf"/> names the old index it is a copy of.
        /// </summary>
        internal static void ApplyMap(PdfDocument doc, int[] map, Func<int, int>? copyOf = null)
        {
            if (Read(doc, map.Length) is not { } before) return;
            var after = new Label[doc.PageCount];
            var known = new bool[after.Length];
            for (int old = 0; old < map.Length; old++)
                if (map[old] >= 0 && map[old] < after.Length) { after[map[old]] = before[old]; known[map[old]] = true; }
            for (int i = 0; i < after.Length; i++)
                if (!known[i])
                    after[i] = copyOf?.Invoke(i) is int source && source >= 0 && source < before.Length ? before[source] : Label.None;
            Write(doc, after);
        }

        /// <summary>
        /// Labels the pages just added at the end, from <paramref name="firstNew"/> on: with
        /// <paramref name="incoming"/>, one per new page, or by page number when their source had none.
        /// </summary>
        internal static void Append(PdfDocument doc, int firstNew, IReadOnlyList<Label>? incoming)
        {
            if (doc.PageCount <= firstNew) return;
            var before = Read(doc, firstNew);
            if (before is null && incoming is null) return;
            var all = new Label[doc.PageCount];
            for (int i = 0; i < all.Length; i++)
                all[i] = (i < firstNew ? before?[i] : i - firstNew < incoming?.Count ? incoming[i - firstNew] : null) ?? Label.Position(i);
            Write(doc, all);
        }
    }
}
