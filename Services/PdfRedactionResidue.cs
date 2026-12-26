using System.Text.RegularExpressions;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using PdfPigDoc = UglyToad.PdfPig.PdfDocument;

namespace TDPdf.Services
{
    /// <summary>
    /// The places outside the page content that keep a second copy of what a mark covered:
    /// private editor data, page thumbnails, structure-tree descriptions and bookmark titles.
    /// </summary>
    /// <remarks>
    /// Same rule as the rest of the pipeline: fail closed. A structure tree or outline too deep to
    /// walk with a bounded stack is refused with a message rather than half cleaned.
    ///
    /// What is deliberately NOT altered: named destinations (they name a place, not text),
    /// document-level JavaScript, link addresses and embedded files (whole-document features the
    /// user did not mark; they are outside what a positional mark can address), and the ParentTree /
    /// IDTree (object references and ids only, no text). Link addresses, JavaScript and, when the
    /// user chose to keep the metadata, the Info dictionary and XMP packet are not rewritten either,
    /// but they are CHECKED: if a redacted word survives in one, the save is refused and the message
    /// says where, so the user can remove it themselves (see <see cref="FindResidue"/>).
    /// </remarks>
    internal static partial class PdfRedaction
    {
        /// <summary>Deepest structure-tree or outline nesting that will be walked.</summary>
        private const int MaxResidueDepth = 256;

        /// <summary>Most nodes of a structure tree or outline that will be walked.</summary>
        private const int MaxResidueNodes = 1_000_000;

        private static readonly string[] StructTextKeys = { "/Alt", "/ActualText", "/E", "/T" };

        // ── Removed text ───────────────────────────────────────────────────────────────

        /// <summary>
        /// The words (and runs of adjacent words) that sit under a mark in the SOURCE file.
        /// </summary>
        /// <remarks>
        /// Read before anything is removed, with the same centre-inside test and the same frame
        /// conversion as <see cref="FindSurvivingText"/>. This is what lets a bookmark title be
        /// cleaned of the text that was redacted without guessing at which title "mentions" it.
        /// Words are trimmed of edge punctuation; anything under three characters is dropped, since
        /// matching "a" or "of" in titles would wreck them for nothing.
        ///
        /// Hebrew and Arabic are often stored in the order they are painted, and the words of turned
        /// text come out of the default extractor scrambled, while a bookmark title is written the way
        /// it is read. A page with either is read a second time, in reading order; both spellings count.
        /// </remarks>
        /// <param name="unread">Receives the marked pages whose text could not be read.</param>
        internal static IReadOnlyList<string> CollectRemovedTerms(
            string srcPath, IReadOnlyDictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> rectsByPage,
            ICollection<int>? unread = null)
        {
            var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Kept apart until the end: each has its own limit, so these can never crowd out a plain word.
            var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var doc = PdfPigDoc.Open(srcPath);
            using var geometry = PdfReader.Open(srcPath, PdfDocumentOpenMode.Import);

            foreach (var (pageIndex, rects) in rectsByPage)
            {
                if (rects is null || rects.Count == 0) continue;
                if (pageIndex < 0 || pageIndex >= doc.NumberOfPages || pageIndex >= geometry.PageCount) continue;
                try
                {
                    var framed = rects.Select(r => PdfPageGeometry.PdfToTextFrame(geometry.Pages[pageIndex], r)).ToList();

                    bool Inside(double left, double bottom, double right, double top) =>
                        framed.Any(r => PdfPageGeometry.ContainsCenter(r, left, bottom, right, top));
                    var page = doc.GetPage(pageIndex + 1);
                    AddTermsInReadingOrder(read, page, Inside);

                    var run = new List<string>();
                    void Flush()
                    {
                        if (run.Count > 1) AddTerm(terms, string.Join(" ", run));
                        run.Clear();
                    }
                    foreach (var word in page.GetWords())
                    {
                        bool inside = word.Letters.Any(letter =>
                        {
                            var b = letter.BoundingBox;
                            // As in the check afterwards: a font with no heights has its box on the baseline.
                            return Inside(b.Left, b.Bottom, b.Right, b.Top)
                                || SearchCoverage.BoxOf(letter) is { } s && Inside(s.Left, s.Bottom, s.Right, s.Top);
                        });
                        if (!inside) { Flush(); continue; }
                        string w = TrimTerm(word.Text);
                        AddTerm(terms, w);
                        run.Add(w);
                        if (terms.Count > 5000) break;   // a whole page redacted; the structure clearing covers it
                    }
                    Flush();
                }
                catch when (unread is not null) { unread.Add(pageIndex); }
            }
            terms.UnionWith(read);
            return terms.ToList();
        }

        // The library's default writes one byte per character, which turns what is left of a Hebrew
        // title into noise.
        private static PdfString TextString(string s) =>
            s.All(c => c < 128) ? new PdfString(s) : new PdfString(s, PdfStringEncoding.Unicode);

        private static string TrimTerm(string word) =>
            word.Trim().Trim('.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '[', ']', '{', '}');

        /// <summary>
        /// The marked words of a page with right-to-left or turned text on it, as they are read.
        /// Nothing on any other page, where the plain extraction already says it.
        /// </summary>
        private static void AddTermsInReadingOrder(
            HashSet<string> terms, UglyToad.PdfPig.Content.Page page, Func<double, double, double, double, bool> inside)
        {
            if (!page.Letters.Any(l => RtlReadingOrder.HasRightToLeft(l.Value) || TextAngle.Of(l) != 0)) return;
            var words = PdfTextSearch.ExtractWords(page)
                .Where(w => w.Letters.Any(l => !string.IsNullOrWhiteSpace(l.Value))).ToList();
            var marked = words.Select(w => w.Letters.Any(l => inside(l.Left, l.Bottom, l.Right, l.Top))).ToList();
            if (!marked.Contains(true)) return;

            void Add(IEnumerable<(string Text, bool Marked)> read)
            {
                var run = new List<string>();
                void Flush() { if (run.Count > 1) AddTerm(terms, string.Join(" ", run)); run.Clear(); }
                foreach (var (text, isMarked) in read)
                {
                    if (terms.Count > 5000) return;
                    if (!isMarked) { Flush(); continue; }
                    string w = TrimTerm(text);
                    AddTerm(terms, w);
                    run.Add(w);
                }
                Flush();
            }

            Add(words.Select((w, i) => (string.Concat(w.Letters.Select(l => l.Value)), marked[i])));
            foreach (var reading in PdfTextSearch.RightToLeftReadings(words))
            {
                var read = new List<(string, bool)>();
                var text = new System.Text.StringBuilder();
                bool any = false;
                foreach (var l in reading)
                {
                    if (l.Word >= 0) { text.Append(l.Value); any |= marked[l.Word]; continue; }
                    if (text.Length > 0) read.Add((text.ToString(), any));
                    text.Clear();
                    any = false;
                }
                if (text.Length > 0) read.Add((text.ToString(), any));
                Add(read);
            }
        }

        private static void AddTerm(HashSet<string> terms, string t)
        {
            if (t.Length >= 3) terms.Add(t);
        }

        /// <summary>Case-insensitive match / replace of a set of removed strings, longest first.</summary>
        /// <remarks>
        /// Hebrew and Arabic are also compared in folded form (<see cref="RtlReadingOrder.Fold"/>),
        /// since the page often spells with presentation forms or vowel points what a title does not.
        /// Such a match has no exact place in the title, so the title goes whole.
        ///
        /// Matches that overlap are all taken out. The same words are listed in more than one spelling
        /// and a plain replace would let one of them use up the start of another and leave its end.
        /// </remarks>
        private sealed class TermMatcher
        {
            private readonly Regex? _re;
            private readonly List<string> _folded = new();
            private readonly bool _any;
            internal TermMatcher(IReadOnlyList<string>? terms, bool anyTextMatches = false)
            {
                _any = anyTextMatches;
                if (terms is null || terms.Count == 0) return;
                var parts = terms.OrderByDescending(t => t.Length).Select(t => Regex.Escape(t).Replace("\\ ", "\\s+"));
                _re = new Regex("(?=(" + string.Join("|", parts) + "))",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
                _folded = terms.Where(RtlReadingOrder.HasRightToLeft).Select(RtlReadingOrder.FoldPhrase)
                    .Where(f => f.Length >= 3).Distinct().ToList();
            }
            internal bool IsMatch(string s) =>
                _any && !string.IsNullOrWhiteSpace(s) || _re is not null && _re.IsMatch(s) || IsFoldedMatch(s);
            internal string Replace(string s)
            {
                string replaced = _re is null ? s : ReplaceAll(_re, s);
                return IsFoldedMatch(replaced) ? "[redacted]" : replaced;
            }
            // The expression looks ahead, so it reports the longest term at every position.
            private static string ReplaceAll(Regex re, string s)
            {
                var sb = new System.Text.StringBuilder();
                int start = -1, end = 0;   // the stretch being taken out, and how far the text is dealt with
                foreach (System.Text.RegularExpressions.Match m in re.Matches(s))
                {
                    var g = m.Groups[1];
                    if (start < 0 || g.Index >= end)
                    {
                        if (start >= 0) sb.Append("[redacted]");
                        sb.Append(s, end, g.Index - end);
                        start = g.Index;
                    }
                    end = Math.Max(end, g.Index + g.Length);
                }
                if (start >= 0) sb.Append("[redacted]");
                return sb.Append(s, end, s.Length - end).ToString();
            }
            private bool IsFoldedMatch(string s)
            {
                if (_folded.Count == 0 || !RtlReadingOrder.HasRightToLeft(s)) return false;
                string folded = RtlReadingOrder.FoldPhrase(s);
                return _folded.Any(f => folded.Contains(f, StringComparison.Ordinal));
            }
        }

        // ── Structure tree ─────────────────────────────────────────────────────────────

        private sealed class StructWalk
        {
            internal readonly List<PdfDictionary> Nodes = new();
            internal readonly HashSet<PdfDictionary> Touched = new(ReferenceEqualityComparer.Instance);
        }

        /// <summary>
        /// Walks the whole structure tree. Throws when it is nested or sized beyond the bounds.
        /// </summary>
        /// <remarks>
        /// An element "touches" a marked page when it has marked content (an MCID, an MCR or an OBJR)
        /// on one, or has no page it can be pinned to. Every ancestor of a touching element touches
        /// too, since a Div's description can summarise its children. Mapping MCIDs to the actual
        /// mark rectangles is not attempted: it needs the content stream's marked-content spans,
        /// which PDFium has already rewritten by this point. This is the conservative choice, and
        /// it costs descriptions on elements of a marked page that the marks did not cover.
        /// </remarks>
        private static StructWalk WalkStructure(PdfDocument doc, IReadOnlyCollection<int> markedPages)
        {
            var walk = new StructWalk();
            if (doc.Internals.Catalog.Elements.GetDictionary("/StructTreeRoot") is not PdfDictionary root) return walk;

            var marked = markedPages.Where(i => i >= 0 && i < doc.PageCount).Select(i => (PdfDictionary)doc.Pages[i]).ToList();
            bool IsMarked(PdfDictionary? pg) => pg is not null && marked.Any(m => Same(m, pg));

            var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            var parentsOf = new Dictionary<PdfDictionary, List<PdfDictionary>>(ReferenceEqualityComparer.Instance);
            var touching = new List<PdfDictionary>();
            var stack = new Stack<(PdfDictionary Node, PdfDictionary? Pg, int Depth)>();
            stack.Push((root, null, 0));
            seen.Add(root);

            while (stack.Count > 0)
            {
                var (node, inherited, depth) = stack.Pop();
                if (depth > MaxResidueDepth)
                    throw new InvalidOperationException(
                        $"the document's structure tree is nested more than {MaxResidueDepth} levels deep, " +
                        "so its descriptions could not be cleaned completely");
                if (walk.Nodes.Count >= MaxResidueNodes)
                    throw new InvalidOperationException(
                        "the document's structure tree is too large to clean completely");
                walk.Nodes.Add(node);

                var pg = Resolve(node.Elements["/Pg"]) as PdfDictionary ?? inherited;
                bool touches = false;
                foreach (var kid in KidsOf(node))
                {
                    if (kid is PdfInteger || kid is PdfIntegerObject)
                    {
                        if (pg is null || IsMarked(pg)) touches = true;
                    }
                    else if (kid is PdfDictionary kd)
                    {
                        string type = kd.Elements.GetName("/Type");
                        if (type == "/MCR" || type == "/OBJR")
                        {
                            var kpg = Resolve(kd.Elements["/Pg"]) as PdfDictionary ?? pg;
                            if (kpg is null || IsMarked(kpg)) touches = true;
                        }
                        else
                        {
                            if (!parentsOf.TryGetValue(kd, out var list)) parentsOf[kd] = list = new();
                            list.Add(node);
                            if (seen.Add(kd)) stack.Push((kd, pg, depth + 1));
                        }
                    }
                }
                if (touches) touching.Add(node);
            }

            // Propagate upward to every ancestor.
            var queue = new Queue<PdfDictionary>(touching);
            foreach (var t in touching) walk.Touched.Add(t);
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                if (!parentsOf.TryGetValue(n, out var ps)) continue;
                foreach (var p in ps)
                    if (walk.Touched.Add(p)) queue.Enqueue(p);
            }
            return walk;
        }

        private static IEnumerable<PdfItem> KidsOf(PdfDictionary node)
        {
            var k = Resolve(node.Elements["/K"]);
            if (k is PdfArray arr)
            {
                for (int i = 0; i < arr.Elements.Count; i++)
                    if (Resolve(arr.Elements[i]) is PdfItem item) yield return item;
            }
            else if (k is not null) yield return k;
        }

        private static string? StringOf(PdfItem? item) => Resolve(item) is PdfString s ? s.Value : null;

        // ── Outlines ───────────────────────────────────────────────────────────────────

        /// <summary>Every bookmark item. Throws when nesting or size is beyond the bounds.</summary>
        private static List<PdfDictionary> WalkOutlines(PdfDocument doc)
        {
            var items = new List<PdfDictionary>();
            if (doc.Internals.Catalog.Elements.GetDictionary("/Outlines") is not PdfDictionary root) return items;
            var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance) { root };
            var stack = new Stack<(PdfDictionary Node, int Depth)>();
            if (Resolve(root.Elements["/First"]) is PdfDictionary first && seen.Add(first)) stack.Push((first, 1));
            while (stack.Count > 0)
            {
                var (node, depth) = stack.Pop();
                if (depth > MaxResidueDepth)
                    throw new InvalidOperationException(
                        $"the bookmarks are nested more than {MaxResidueDepth} levels deep, " +
                        "so their titles could not be cleaned completely");
                if (items.Count >= MaxResidueNodes)
                    throw new InvalidOperationException("the bookmark tree is too large to clean completely");
                items.Add(node);
                if (Resolve(node.Elements["/First"]) is PdfDictionary c && seen.Add(c)) stack.Push((c, depth + 1));
                if (Resolve(node.Elements["/Next"]) is PdfDictionary n && seen.Add(n)) stack.Push((n, depth));
            }
            return items;
        }

        // ── Scrub ──────────────────────────────────────────────────────────────────────

        /// <summary>What <see cref="TryScrubResidue"/> did, for the caller and the tests.</summary>
        internal sealed class ResidueReport
        {
            internal int PieceInfoRemoved { get; set; }
            internal int ThumbnailsRemoved { get; set; }
            internal int StructElementsCleared { get; set; }
            internal int BookmarkTitlesCleaned { get; set; }
        }

        /// <summary>
        /// Removes /PieceInfo (catalog and marked pages), marked pages' /Thumb, the text
        /// descriptions of structure elements on marked pages, and removed strings from bookmark
        /// titles. Writes <paramref name="destPath"/> only when something changed.
        /// </summary>
        /// <param name="removedTerms">
        /// Text taken from under the marks, or null when it could not be read; bookmark titles are
        /// then unverifiable and any existing title makes this fail rather than pass blind.
        /// </param>
        internal static bool TryScrubResidue(
            string srcPath, string destPath,
            IReadOnlyDictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> rectsByPage,
            IReadOnlyList<string>? removedTerms,
            out ResidueReport report, out bool wrote, out string? error)
        {
            report = new ResidueReport();
            wrote = false;
            error = null;
            try
            {
                using var doc = PdfReader.Open(srcPath, PdfDocumentOpenMode.Modify);
                var markedPages = MarkedPages(rectsByPage, doc.PageCount);
                var matcher = new TermMatcher(removedTerms);

                var catalog = doc.Internals.Catalog;
                if (catalog.Elements.ContainsKey("/PieceInfo")) { catalog.Elements.Remove("/PieceInfo"); report.PieceInfoRemoved++; }
                foreach (int i in markedPages)
                {
                    var page = doc.Pages[i];
                    if (page.Elements.ContainsKey("/PieceInfo")) { page.Elements.Remove("/PieceInfo"); report.PieceInfoRemoved++; }
                    if (page.Elements.ContainsKey("/Thumb")) { page.Elements.Remove("/Thumb"); report.ThumbnailsRemoved++; }
                }

                var walk = WalkStructure(doc, markedPages);
                foreach (var node in walk.Nodes)
                {
                    bool touched = walk.Touched.Contains(node);
                    bool changed = false;
                    foreach (var key in StructTextKeys)
                    {
                        if (!node.Elements.ContainsKey(key)) continue;
                        if (touched) { node.Elements.Remove(key); changed = true; continue; }
                        // Elsewhere in the tree: keep the description unless it repeats removed text.
                        var s = StringOf(node.Elements[key]);
                        if (s is not null && matcher.IsMatch(s))
                        {
                            node.Elements[key] = TextString(matcher.Replace(s));
                            changed = true;
                        }
                    }
                    if (changed) report.StructElementsCleared++;
                }

                var outlines = WalkOutlines(doc);
                foreach (var item in outlines)
                {
                    var title = StringOf(item.Elements["/Title"]);
                    if (title is null) continue;
                    if (removedTerms is null)
                    {
                        error = "the bookmark titles could not be checked against the removed text";
                        return false;
                    }
                    if (matcher.IsMatch(title))
                    {
                        item.Elements["/Title"] = TextString(matcher.Replace(title));
                        report.BookmarkTitlesCleaned++;
                    }
                }

                if (report.PieceInfoRemoved + report.ThumbnailsRemoved +
                    report.StructElementsCleared + report.BookmarkTitlesCleaned == 0)
                    return true;

                doc.Save(destPath);
                wrote = System.IO.File.Exists(destPath);
                return wrote;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static List<int> MarkedPages(
            IReadOnlyDictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> rectsByPage, int pageCount) =>
            rectsByPage.Where(kv => kv.Value is not null && kv.Value.Count > 0 && kv.Key >= 0 && kv.Key < pageCount)
                       .Select(kv => kv.Key).OrderBy(i => i).ToList();

        // ── Verification ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Residue still present in <paramref name="path"/>: the same vectors
        /// <see cref="TryScrubResidue"/> clears, checked on the OUTPUT. Empty means clean.
        /// </summary>
        /// <remarks>Anything it cannot walk throws, which <see cref="Apply"/> turns into a refusal.</remarks>
        internal static IReadOnlyList<string> FindResidue(
            string path, IReadOnlyDictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> rectsByPage,
            IReadOnlyList<string>? removedTerms, bool metadataScrubbed = true)
        {
            var found = new List<string>();
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            var markedPages = MarkedPages(rectsByPage, doc.PageCount);
            // Unknown words are not absent words: any text where a copy could sit then counts.
            var matcher = new TermMatcher(removedTerms, anyTextMatches: removedTerms is null);

            if (doc.Internals.Catalog.Elements.ContainsKey("/PieceInfo"))
                found.Add("private editor data (/PieceInfo) on the document");
            foreach (int i in markedPages)
            {
                var page = doc.Pages[i];
                if (page.Elements.ContainsKey("/PieceInfo")) found.Add($"private editor data (/PieceInfo) on page {i + 1}");
                if (page.Elements.ContainsKey("/Thumb")) found.Add($"a thumbnail image of page {i + 1}");
            }

            var walk = WalkStructure(doc, markedPages);
            foreach (var node in walk.Nodes)
            {
                bool touched = walk.Touched.Contains(node);
                foreach (var key in StructTextKeys)
                {
                    if (!node.Elements.ContainsKey(key)) continue;
                    var s = StringOf(node.Elements[key]);
                    if (touched || (s is not null && matcher.IsMatch(s)))
                        found.Add($"a structure element's {key} description");
                }
            }

            foreach (var item in WalkOutlines(doc))
            {
                var title = StringOf(item.Elements["/Title"]);
                if (title is not null && matcher.IsMatch(title)) found.Add("a bookmark title containing redacted text");
            }

            FindTextCopies(doc, matcher, metadataScrubbed, found);
            return found;
        }

        // ── Link addresses, JavaScript and metadata ────────────────────────────────────

        /// <summary>
        /// Looks for a redacted word in the places a positional mark cannot reach: link addresses
        /// anywhere in the document, document and page JavaScript, and, unless the user asked for
        /// the metadata to be scrubbed, the Info dictionary and the XMP packet. Adds one entry per
        /// place, worded for the person who has to go and fix it.
        /// </summary>
        private static void FindTextCopies(PdfDocument doc, TermMatcher matcher, bool metadataScrubbed, List<string> found)
        {
            var cat = doc.Internals.Catalog;
            int budget = MaxResidueNodes;

            bool Hit(string? text) => !string.IsNullOrEmpty(text) && matcher.IsMatch(text);
            bool HitUri(string? text)
            {
                if (!Hit(text)) { return !string.IsNullOrEmpty(text) && Hit(SafeUnescape(text!)); }
                return true;
            }

            // An action and everything chained after it (/Next).
            void Action(PdfItem? item, string where)
            {
                var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
                var queue = new Queue<PdfItem?>();
                queue.Enqueue(item);
                while (queue.Count > 0)
                {
                    if (--budget < 0) throw new InvalidOperationException("the document has too many actions to check for redacted text");
                    if (Resolve(queue.Dequeue()) is not PdfDictionary act || !seen.Add(act)) continue;
                    if (HitUri(StringOf(act.Elements["/URI"])))
                        found.Add($"a link address on {where} contains redacted text");
                    if (Hit(JavaScriptOf(act.Elements["/JS"])))
                        found.Add($"JavaScript in {where} contains redacted text");
                    var next = Resolve(act.Elements["/Next"]);
                    if (next is PdfArray arr) foreach (var n in arr.Elements) queue.Enqueue(n);
                    else queue.Enqueue(next);
                }
            }

            void ActionDictionary(PdfItem? aa, string where)
            {
                if (Resolve(aa) is not PdfDictionary d) return;
                foreach (var key in d.Elements.Keys.ToList()) Action(d.Elements[key], where);
            }

            for (int i = 0; i < doc.PageCount; i++)
            {
                var page = doc.Pages[i];
                string where = $"page {i + 1}";
                ActionDictionary(page.Elements["/AA"], where);
                if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
                {
                    foreach (var a in annots.Elements)
                    {
                        if (--budget < 0) throw new InvalidOperationException("the document has too many annotations to check for redacted text");
                        if (Resolve(a) is not PdfDictionary annot) continue;
                        Action(annot.Elements["/A"], where);
                        ActionDictionary(annot.Elements["/AA"], where);
                    }
                }
            }

            Action(cat.Elements["/OpenAction"], "the document's open action");
            ActionDictionary(cat.Elements["/AA"], "the document's own actions");
            if (HitUri(StringOf(Resolve(cat.Elements["/URI"]) is PdfDictionary uriDict ? uriDict.Elements["/Base"] : null)))
                found.Add("the document's base link address contains redacted text");

            // Document-level JavaScript: /Names /JavaScript, a name tree of (name, action) pairs.
            if (Resolve(cat.Elements["/Names"]) is PdfDictionary names &&
                Resolve(names.Elements["/JavaScript"]) is PdfDictionary jsRoot)
            {
                var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
                var stack = new Stack<(PdfDictionary Node, int Depth)>();
                stack.Push((jsRoot, 1));
                while (stack.Count > 0)
                {
                    var (node, depth) = stack.Pop();
                    if (--budget < 0 || depth > MaxResidueDepth)
                        throw new InvalidOperationException(
                            "the document's JavaScript name tree is too large to check for redacted text");
                    if (!seen.Add(node)) continue;
                    if (Resolve(node.Elements["/Names"]) is PdfArray pairs)
                        for (int k = 1; k < pairs.Elements.Count; k += 2)
                            Action(pairs.Elements[k], "the document's script list");
                    if (Resolve(node.Elements["/Kids"]) is PdfArray kids)
                        foreach (var kid in kids.Elements)
                            if (Resolve(kid) is PdfDictionary kd) stack.Push((kd, depth + 1));
                }
            }

            if (metadataScrubbed) return;

            // The user kept the metadata, so a redacted word still in it is a second copy.
            var info = doc.Info;
            foreach (var key in info.Elements.Keys.ToList())
            {
                if (Hit(StringOf(info.Elements[key])))
                    found.Add($"the document information ({key.TrimStart('/')}) contains redacted text; turn on \"Scrub document metadata\"");
            }
            if (Resolve(cat.Elements["/Metadata"]) is PdfDictionary xmp && xmp.Stream is { } xs)
            {
                byte[] bytes = xs.UnfilteredValue;
                if (Hit(System.Text.Encoding.UTF8.GetString(bytes)) || Hit(System.Text.Encoding.Latin1.GetString(bytes)))
                    found.Add("the document's XMP metadata contains redacted text; turn on \"Scrub document metadata\"");
            }
        }

        private static string SafeUnescape(string s)
        {
            try { return Uri.UnescapeDataString(s); } catch { return s; }
        }

        /// <summary>The text of a /JS entry, which is either a string or a (possibly filtered) stream.</summary>
        private static string? JavaScriptOf(PdfItem? item)
        {
            var r = Resolve(item);
            if (r is PdfString str) return str.Value;
            if (r is PdfDictionary { Stream: { } stm })
            {
                byte[] bytes = stm.UnfilteredValue;
                // A UTF-16 script starts with a byte-order mark.
                if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                return System.Text.Encoding.UTF8.GetString(bytes) + "\n" + System.Text.Encoding.Latin1.GetString(bytes);
            }
            return null;
        }
    }
}
