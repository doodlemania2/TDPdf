using System.IO;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Util;

namespace TDPdf.Services
{
    /// <summary>
    /// One selectable character on a page, in reading order. Coordinates are PDF space (points,
    /// bottom-left origin) — the same space the search-highlight and region-extraction paths work
    /// in, so a selection quad lands exactly where a search highlight for the same word lands. On a
    /// turned line they are in that line's own frame (<see cref="RunLine.Angle"/>).
    /// </summary>
    internal readonly struct RunChar
    {
        /// <summary>PdfPig letters can be multi-character (ligatures), so this is a string.</summary>
        public readonly string Value;
        public readonly double Left;
        public readonly double Right;
        /// <summary>Ordinal of the word this character belongs to (drives spacing + word counts).</summary>
        public readonly int Word;
        /// <summary>Index into <see cref="PageTextRuns.Lines"/> of the line this character sits on.</summary>
        public readonly int Line;
        /// <summary>True when the character is read right to left, whatever its line does.</summary>
        public readonly bool RightToLeft;

        public RunChar(string value, double left, double right, int word, int line, bool rightToLeft = false)
        {
            Value = value; Left = left; Right = right; Word = word; Line = line; RightToLeft = rightToLeft;
        }
    }

    /// <summary>
    /// A visual line of text: a contiguous slice of the page's flattened character list plus its
    /// vertical band. Caret positions run 0..N over the flattened characters; a line's End caret is
    /// the next line's Start, so a selection ending at End stops cleanly at the line break.
    /// </summary>
    internal sealed class RunLine
    {
        /// <summary>Caret index of the line's first character.</summary>
        public int Start;
        public int Count;
        /// <summary>PDF space, so Top &gt; Bottom.</summary>
        public double Top;
        public double Bottom;
        public double Left;
        public double Right;
        /// <summary>
        /// True when this line reads right-to-left (Hebrew / Arabic / …). Detected per line, so a
        /// page that mixes scripts gets each line's own direction without a document-wide setting.
        /// </summary>
        public bool RightToLeft;
        /// <summary>True when part of the line runs the other way (a number in a Hebrew line, a Hebrew name in an English one), so reading order is not left-to-right order.</summary>
        public bool Mixed;
        /// <summary>
        /// The direction the line is read in, in degrees counter-clockwise; 0 for upright text. Left,
        /// Right, Top and Bottom, and the line's characters, are in the frame turned by it
        /// (<see cref="TextAngle.ToFrame"/>), where the line reads straight across.
        /// </summary>
        public int Angle;
        public int End => Start + Count;
    }

    /// <summary>Reading-order text geometry for one page.</summary>
    internal sealed class PageTextRuns
    {
        public double PdfWidth;
        public double PdfHeight;
        public List<RunChar> Chars = new();
        public List<RunLine> Lines = new();
    }

    /// <summary>
    /// Builds and caches per-page reading-order character runs, the geometry behind flowing text
    /// selection and the line-hugging markup tools (upstream KillerPDF v1.6.5, #127).
    ///
    /// Word geometry comes from PdfPig's <c>GetWords()</c> — the same source the search and the
    /// rectangle region extractor already use — so nothing can drift between the three. Words are
    /// grouped into lines by vertical overlap and ordered top-to-bottom, then in each line's own
    /// detected reading direction; each word's <c>Letters</c> supply the per-character boxes the
    /// caret model needs.
    ///
    /// Performance: <c>GetWords()</c> means opening and parsing the page with PdfPig, which is far
    /// too slow to do on every mouse-move. Everything is therefore cached per page, keyed by the
    /// working file's path AND its last-write timestamp — see <see cref="GetPage"/>.
    ///
    /// Multi-column pages are handled: the raw vertical bands are re-ordered column-aware before the
    /// characters are flattened, so a drag down the left column of a two-column page no longer sweeps
    /// its right-hand neighbour and the copied text comes out column by column (#185).
    ///
    /// Text that is turned on the page (a rotated page, a label up the side of a drawing) is read in
    /// its own direction: letters are first sorted by that direction, each direction's lines are built
    /// in the frame turned to it, and the direction most of the page uses comes first.
    ///
    /// Known limitations, shared with the search highlights this deliberately mirrors:
    /// • In-memory page rotation is not applied to the boxes.
    /// </summary>
    internal sealed class TextRunService
    {
        // Keyed by (working path, last-write ticks, page). TDPdf repoints the working path at a
        // fresh %TEMP% copy after every structural edit (rotate / delete / reorder / crop /
        // transform / OCR / repair — see SaveTempAndReload) and on document reload, so the path
        // alone already invalidates those; the timestamp additionally covers an in-place save that
        // rewrites the same path. A null result is cached too: a file PdfPig cannot open must not
        // be re-parsed on every click.
        private readonly Dictionary<(string Path, long Ticks, int Page), PageTextRuns?> _cache = new();

        // Last-write ticks as of the most recent successful GetPage for each working path. Exists
        // only so TryGetCached can rebuild a cache key without a file stat — see that method.
        private readonly Dictionary<string, long> _ticksByPath = new();

        /// <summary>Drops everything. Called from the same places that clear the render cache.</summary>
        public void Clear()
        {
            _cache.Clear();
            _ticksByPath.Clear();
        }

        /// <summary>
        /// Cache-only peek: true when this page's geometry is already built, false when it is not.
        /// NEVER parses, opens the file, or even stats it, so it is safe to call from a mouse-move
        /// handler — which is exactly why it exists (the Select tool's hover cursor, #135 item 5).
        ///
        /// The stat is skipped by keying off the last-write time <see cref="GetPage"/> already
        /// resolved for this path. That value can in principle go stale between an in-place save and
        /// the next GetPage, in which case this answers from the pre-save geometry. That is a
        /// deliberate trade: the only consumer is a cursor shape, so the worst case is an I-beam a
        /// few pixels off for a moment, and every path that rewrites the working file calls
        /// <see cref="Clear"/> anyway — after which this simply reports "not cached" until the
        /// geometry is rebuilt.
        /// </summary>
        public bool TryGetCached(string? path, int pageIdx, out PageTextRuns? runs)
        {
            runs = null;
            if (string.IsNullOrEmpty(path) || pageIdx < 0) return false;
            if (!_ticksByPath.TryGetValue(path, out long ticks)) return false;
            return _cache.TryGetValue((path, ticks, pageIdx), out runs);
        }

        public PageTextRuns? GetPage(string? path, int pageIdx)
        {
            if (string.IsNullOrEmpty(path) || pageIdx < 0) return null;
            long ticks;
            try { ticks = File.GetLastWriteTimeUtc(path).Ticks; }
            catch { return null; }
            _ticksByPath[path] = ticks;

            var key = (path, ticks, pageIdx);
            if (_cache.TryGetValue(key, out var hit)) return hit;
            // Entries are small (a few hundred chars per page) but unbounded is unbounded: on a
            // 5,000-page document a full scroll-through would otherwise hold every page's geometry.
            if (_cache.Count > 512) { _cache.Clear(); _ticksByPath.Clear(); _ticksByPath[path] = ticks; }

            PageTextRuns? runs = null;
            try
            {
                runs = ReadPage(path, pageIdx);
            }
            catch
            {
                // Encrypted / malformed: flowing selection simply isn't offered on this page and
                // the caller falls back to the classic rectangle marquee. Also the case where
                // Windows will not load PdfPig at all (application control, antivirus — upstream
                // #441), which is why the PdfPig calls live in ReadPage: see there.
            }

            _cache[key] = runs;
            return runs;
        }

        /// <summary>
        /// The PdfPig half of <see cref="GetPage"/>, kept in its own never-inlined method so that a
        /// PdfPig assembly Windows refuses to load fails HERE, inside GetPage's try. The runtime
        /// loads an assembly when it compiles the first method that uses its types; were these
        /// calls written inline, that would be GetPage itself, and the load failure would be thrown
        /// at the call into GetPage — past its catch, out of a mouse-move handler, on every hover.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static PageTextRuns? ReadPage(string path, int pageIdx)
        {
            using var doc = PdfDocument.Open(path);
            return pageIdx < doc.NumberOfPages
                ? Build(doc.GetPage(pageIdx + 1))   // PdfPig is 1-based
                : null;
        }

        /// <summary>
        /// Splits one vertical band's words into horizontal segments at column-gutter-sized gaps
        /// (#185). The threshold is derived from the band's own average character width — roughly
        /// three characters — with a 10pt floor, which sits well past a word space (~0.25em) but
        /// below any real column gutter, so ordinary prose comes back as a single segment.
        /// </summary>
        /// <param name="words">The band's words. Sorted left-to-right in place by this method.</param>
        internal static List<List<UglyToad.PdfPig.Content.Word>> SplitAtColumnGaps(
            List<UglyToad.PdfPig.Content.Word> words) =>
            SplitAtColumnGaps(words, w => LeftOf(w.BoundingBox), w => RightOf(w.BoundingBox), w => w.Text);

        private static List<List<T>> SplitAtColumnGaps<T>(
            List<T> words, Func<T, double> leftOf, Func<T, double> rightOf, Func<T, string> textOf)
        {
            var segments = new List<List<T>>();
            if (words.Count == 0) return segments;

            words.Sort((a, b) => leftOf(a).CompareTo(leftOf(b)));

            double totalWidth = 0;
            int totalChars = 0;
            foreach (var w in words)
            {
                totalWidth += rightOf(w) - leftOf(w);
                totalChars += Math.Max(1, textOf(w).Length);
            }
            double gapThreshold = Math.Max(10, (totalChars > 0 ? totalWidth / totalChars : 5) * 3);

            segments.Add([words[0]]);
            for (int i = 1; i < words.Count; i++)
            {
                if (leftOf(words[i]) - rightOf(words[i - 1]) > gapThreshold)
                    segments.Add([]);
                segments[^1].Add(words[i]);
            }
            return segments;
        }

        /// <summary>A letter of a <see cref="PlacedWord"/>, in the same frame.</summary>
        private readonly record struct PlacedLetter(string Value, double Left, double Right);

        /// <summary>A word in the frame of the direction it is read in.</summary>
        private sealed class PlacedWord
        {
            public readonly string Text;
            public readonly List<PlacedLetter> Letters;
            public readonly double Left, Bottom, Right, Top;
            /// <summary>The word as the page has it.</summary>
            public readonly UglyToad.PdfPig.Content.Word Source;

            public PlacedWord(UglyToad.PdfPig.Content.Word word, int angle)
            {
                Source = word;
                Letters = word.Letters.Select(l =>
                {
                    var (left, _, right, _) = TextAngle.BoxToFrame(angle, l.BoundingBox);
                    return new PlacedLetter(l.Value, left, right);
                }).ToList();
                if (angle == 0)
                {
                    Text = word.Text;
                    (Left, Bottom, Right, Top) = PdfBoxExtent.Of(word.BoundingBox);
                    return;
                }
                // The word's own box and text are only right for text that reads across the page.
                Text = string.Concat(Letters.OrderBy(l => l.Left).Select(l => l.Value));
                var boxes = word.Letters.Select(l => TextAngle.BoxToFrame(angle, l.BoundingBox)).ToList();
                Left = boxes.Min(b => b.Left); Right = boxes.Max(b => b.Right);
                Bottom = boxes.Min(b => b.Bottom); Top = boxes.Max(b => b.Top);
            }
        }

        /// <summary>
        /// The page's words, one group per direction text is read in, the most used direction first.
        /// A page of upright text is one group holding exactly what <c>GetWords()</c> returns.
        /// </summary>
        /// <remarks>
        /// The default extractor reads the page in rows, which takes turned lines apart letter by
        /// letter, so turned text goes to the nearest-neighbour one, as in <see cref="PdfTextSearch"/>.
        /// Lines at odd angles rarely agree to the degree; those within three degrees go together.
        /// </remarks>
        private static List<(int Angle, List<PlacedWord> Words)> WordsByDirection(UglyToad.PdfPig.Content.Page page)
        {
            var groups = LettersByDirection(page.Letters);
            if (groups.All(g => g.Angle == 0 && !Leans(g.Letters)))
                return new() { (0, page.GetWords().Select(w => new PlacedWord(w, 0)).ToList()) };

            return groups.OrderByDescending(g => g.Letters.Count).ThenBy(g => g.Angle).Select(g =>
            {
                IWordExtractor extractor = g.Angle == 0 && !Leans(g.Letters) ? DefaultWordExtractor.Instance : NearestNeighbourWordExtractor.Instance;
                return (g.Angle, extractor.GetWords(g.WithSpaces)
                    .Where(w => !string.IsNullOrWhiteSpace(w.Text)).Select(w => new PlacedWord(w, g.Angle)).ToList());
            }).ToList();
        }

        /// <summary>
        /// A page's letters by the direction they are read in, in the page's order: once without the
        /// spaces, and once with them, because they are what separates words set without a gap.
        /// </summary>
        internal static List<(int Angle, List<UglyToad.PdfPig.Content.Letter> Letters, List<UglyToad.PdfPig.Content.Letter> WithSpaces)>
            LettersByDirection(IReadOnlyList<UglyToad.PdfPig.Content.Letter> all)
        {
            const int alike = 3;
            var groups = new List<(int Angle, List<UglyToad.PdfPig.Content.Letter> Letters, List<UglyToad.PdfPig.Content.Letter> WithSpaces)>();
            var groupOf = new int[all.Count];
            for (int i = 0; i < all.Count; i++)
            {
                groupOf[i] = -1;
                if (string.IsNullOrWhiteSpace(all[i].Value)) continue;
                int angle = TextAngle.Of(all[i]);
                int at = groups.FindIndex(g => g.Angle == angle || angle % 90 != 0 && g.Angle % 90 != 0 && Math.Abs(g.Angle - angle) <= alike);
                if (at < 0) { at = groups.Count; groups.Add((angle, new(), new())); }
                groups[at].Letters.Add(all[i]);
                groupOf[i] = at;
            }
            for (int i = 0; i < all.Count; i++)
            {
                int at = groupOf[i];
                if (at < 0)
                {
                    int angle = TextAngle.Of(all[i]);
                    at = groups.FindIndex(g => g.Angle == angle);
                }
                if (at >= 0) groups[at].WithSpaces.Add(all[i]);
            }
            return groups;
        }

        /// <summary>True when most of the letters climb or fall along their line, as on a scan fed in crooked: too much for the row-by-row extractor.</summary>
        private static bool Leans(List<UglyToad.PdfPig.Content.Letter> letters) =>
            letters.Count(l => Math.Abs(l.EndBaseLine.Y - l.StartBaseLine.Y) > 0.01 * Math.Abs(l.EndBaseLine.X - l.StartBaseLine.X)) * 2 > letters.Count;

        /// <summary>The steps of a line that holds right-to-left letters, or null for any other line.</summary>
        private static List<RtlReadingOrder.Step>? ReadingOrder(IReadOnlyList<PlacedWord> words, bool rtl, out List<PlacedLetter> letters)
        {
            letters = new List<PlacedLetter>();
            if (!words.Any(w => w.Letters.Any(l => RtlReadingOrder.HasRightToLeft(l.Value)))) return null;
            var glyphs = new List<RtlReadingOrder.Glyph>();
            for (int w = 0; w < words.Count; w++)
                foreach (var l in words[w].Letters)
                {
                    letters.Add(l);
                    glyphs.Add(new RtlReadingOrder.Glyph(l.Value, l.Left, l.Right, w));
                }
            return RtlReadingOrder.Order(glyphs, rtl);
        }

        /// <summary>
        /// Re-orders the vertical bands into column reading order (#185); see the call site comment
        /// in <see cref="Build"/> for what the ordering is for. Bands arrive top-to-bottom and the
        /// result is the same tuple shape, reordered so the flattened character list reads one
        /// column at a time.
        /// </summary>
        private static List<(List<PlacedWord> Words, double Top, double Bottom)>
            OrderColumnAware(List<(List<PlacedWord> Words, double Top, double Bottom)> bands)
        {
            if (bands.Count < 2) return bands;

            // The horizontal extent of everything on the page, which is what "spans most of the
            // width" is measured against — a page-relative threshold would misfire on a document
            // with generous margins.
            double textL = double.MaxValue, textR = double.MinValue;
            foreach (var (ws, _, _) in bands)
                foreach (var w in ws)
                {
                    if (w.Left < textL) textL = w.Left;
                    if (w.Right > textR) textR = w.Right;
                }
            double wideW = (textR - textL) * 0.62;   // spans most of the text width = not a column line

            var reordered = new List<(List<PlacedWord>, double, double)>();
            // Segments waiting to be grouped into columns: everything since the last wide segment.
            var pending = new List<(List<PlacedWord> Words, double Top, double Bottom, double L, double R, int Band)>();
            // How many bands in the open group actually held two or more side-by-side segments —
            // the only direct evidence that a gutter exists. See the guard inside Flush.
            int gutterBands = 0;

            // The "this group is not columns after all" exit: hand the pending segments back as the
            // bands they were cut from, so a rejected group is byte-for-byte what pre-#185 built.
            // Segments of one band are always consecutive in pending, and merging them left-to-right
            // rebuilds the band's word order and its Top/Bottom exactly.
            void EmitAsBands()
            {
                int i = 0;
                while (i < pending.Count)
                {
                    int band = pending[i].Band;
                    var merged = pending[i].Words;   // a fresh list from SplitAtColumnGaps, safe to grow
                    double top = pending[i].Top, bottom = pending[i].Bottom;
                    int j = i + 1;
                    while (j < pending.Count && pending[j].Band == band)
                    {
                        merged.AddRange(pending[j].Words);
                        if (pending[j].Top > top) top = pending[j].Top;
                        if (pending[j].Bottom < bottom) bottom = pending[j].Bottom;
                        j++;
                    }
                    reordered.Add((merged, top, bottom));
                    i = j;
                }
                pending.Clear();
                gutterBands = 0;
            }

            void Flush()
            {
                if (pending.Count == 0) return;

                // DELIBERATE DIVERGENCE from upstream, which clusters unconditionally. Clustering
                // narrow segments that came from bands with no gutter in them reorders perfectly
                // ordinary single-column pages: a letter whose head is a right-aligned date, a
                // centred title and a short salutation has three narrow lines that overlap each
                // other in X not at all, so they cluster as three "columns" and come back out
                // left-to-right as salutation / title / date. Nothing on such a page is a column,
                // and the words themselves say so — no band was ever split. Require two bands with
                // a real gutter before believing in columns; one stray split (a form row, a header
                // with a right-aligned date) is not a layout. Below that bar the group goes back out
                // as the bands it came in as, i.e. exactly the pre-#185 result.
                if (gutterBands < 2) { EmitAsBands(); return; }

                // Cluster the pending segments into columns by X-interval overlap (at least half the
                // narrower range). Walking left-to-right means a cluster only ever grows rightward,
                // so a slightly ragged column still collects into one entry.
                var cols = new List<(double L, double R, List<int> Idx)>();
                var byLeft = Enumerable.Range(0, pending.Count).OrderBy(i => pending[i].L).ToList();
                foreach (int i in byLeft)
                {
                    var seg = pending[i];
                    int hit = -1;
                    for (int c = 0; c < cols.Count && hit < 0; c++)
                    {
                        double ov = Math.Min(cols[c].R, seg.R) - Math.Max(cols[c].L, seg.L);
                        double minW = Math.Min(cols[c].R - cols[c].L, seg.R - seg.L);
                        if (minW > 0 && ov >= minW * 0.5) hit = c;
                    }
                    if (hit < 0) cols.Add((seg.L, seg.R, [i]));
                    else
                    {
                        var c0 = cols[hit];
                        c0.Idx.Add(i);
                        cols[hit] = (Math.Min(c0.L, seg.L), Math.Max(c0.R, seg.R), c0.Idx);
                    }
                }
                // Second guard, also a divergence from upstream: a table row splits at its cell
                // gaps exactly like a column gutter, and reading an invoice column-major ("every
                // name, then every quantity, then every price") is far worse than the row-major
                // order this started with. Real text columns are WIDE — half the text width in a
                // two-column layout, a third in a three-column one — while grid cells are not. If
                // the widest cluster does not reach a quarter of the text width, this is a grid,
                // so leave the rows alone. Being wrong here only ever falls back to the pre-#185
                // order, never to something new.
                double widest = 0;
                foreach (var c in cols) if (c.R - c.L > widest) widest = c.R - c.L;
                if (widest < (textR - textL) * 0.25) { EmitAsBands(); return; }

                // Whole columns left-to-right, top-to-bottom inside each. OrderByDescending is a
                // stable sort, so segments that share a Top keep the order the band sort gave them —
                // which is what makes a single-column page come back byte-for-byte unchanged.
                foreach (var col in cols.OrderBy(c => c.L))
                    foreach (int i in col.Idx.OrderByDescending(i => pending[i].Top))
                        reordered.Add((pending[i].Words, pending[i].Top, pending[i].Bottom));
                pending.Clear();
                gutterBands = 0;
            }

            for (int bi = 0; bi < bands.Count; bi++)
            {
                var segments = SplitAtColumnGaps(bands[bi].Words, w => w.Left, w => w.Right, w => w.Text);
                foreach (var sws in segments)
                {
                    double sT = double.MinValue, sB = double.MaxValue, sL = double.MaxValue, sR = double.MinValue;
                    foreach (var w in sws)
                    {
                        var (bl, bb, br, bt) = (w.Left, w.Bottom, w.Right, w.Top);
                        if (bt > sT) sT = bt;
                        if (bb < sB) sB = bb;
                        if (bl < sL) sL = bl;
                        if (br > sR) sR = br;
                    }
                    // A wide segment is a title, a full-measure line of body text or a footer: it closes the
                    // open column section and emits in place, so the sections above and below a
                    // two-column block never get interleaved with it.
                    if (sR - sL >= wideW) { Flush(); reordered.Add((sws, sT, sB)); }
                    else pending.Add((sws, sT, sB, sL, sR, bi));
                }
                // Credited after the band's segments, so a band whose wide segment closed the
                // previous group counts toward the group its narrow remainder landed in.
                if (segments.Count > 1) gutterBands++;
            }
            Flush();
            return reordered;
        }

        internal static PageTextRuns Build(UglyToad.PdfPig.Content.Page page)
        {
            var result = new PageTextRuns { PdfWidth = page.Width, PdfHeight = page.Height };
            int wordOrdinal = 0;
            foreach (var (angle, words) in WordsByDirection(page))
                if (words.Count > 0) AddLines(result, words, angle, ref wordOrdinal);
            return result;
        }

        /// <summary>Adds the lines of the words read in one direction, in reading order.</summary>
        private static void AddLines(PageTextRuns result, List<PlacedWord> words, int angle, ref int wordOrdinal)
        {
            // Group words into lines: a word joins a line when its vertical band overlaps the
            // line's band by at least half the smaller of the two heights. Bands grow as members
            // join, so a line assembled left-to-right tolerates mixed font sizes.
            var lineWords = new List<(List<PlacedWord> Words, double Top, double Bottom)>();
            foreach (var w in words)
            {
                // Corner extent, not raw Top/Bottom: upside-down text has Top below Bottom, which
                // made minH negative so its words never joined a line (upstream #437).
                double wBottom = w.Bottom, wTop = w.Top;
                int found = -1;
                for (int i = 0; i < lineWords.Count; i++)
                {
                    var (_, lTop, lBottom) = lineWords[i];
                    double overlap = Math.Min(lTop, wTop) - Math.Max(lBottom, wBottom);
                    double minH = Math.Min(lTop - lBottom, wTop - wBottom);
                    if (minH > 0 && overlap >= minH * 0.5) { found = i; break; }
                }
                if (found < 0)
                {
                    lineWords.Add((new List<PlacedWord> { w }, wTop, wBottom));
                }
                else
                {
                    var entry = lineWords[found];
                    entry.Words.Add(w);
                    lineWords[found] = (entry.Words, Math.Max(entry.Top, wTop), Math.Min(entry.Bottom, wBottom));
                }
            }

            // Reading order: lines top-to-bottom (PDF Y grows upward, so larger Top first). Each
            // line then picks its own horizontal direction, so a page mixing Latin and Hebrew /
            // Arabic paragraphs gets both right without a document-wide setting (#170).
            lineWords.Sort((a, b) => b.Top.CompareTo(a.Top));

            // ---- #185: column-aware reading order ----------------------------------------------
            // A Y band spans the whole page, so on a two-column layout every "line" mixed both
            // columns: a drag down the left column swept its right-hand neighbour, and the copied
            // text came out row-interleaved instead of column by column. Split each band into
            // segments at column-gutter-sized gaps, cluster the narrow segments into columns by X
            // overlap, and emit whole columns left-to-right (top-to-bottom inside each). Wide
            // segments — titles and footers spanning the text width — close the open column
            // section, so a title / two columns / footer page keeps a sane order.
            //
            // Nothing that is not demonstrably a column layout is touched, because a wrong reorder
            // on the single-column pages that are most of what anyone opens would be far worse than
            // the bug: prose bands never split (no gutter-sized gaps), and the two guards inside
            // OrderColumnAware hand a group back unchanged unless at least two of its bands really
            // did hold side-by-side segments AND the resulting columns are column-wide rather than
            // table-cell-wide. Verified against a plain page, a ragged letter head, a
            // title/two-column/footer paper, a three-column layout and an invoice table.
            lineWords = OrderColumnAware(lineWords);

            for (int li = 0; li < lineWords.Count; li++)
            {
                var (ws, top, bottom) = lineWords[li];
                bool rtl = IsRightToLeftText(ws.Select(w => w.Text));
                // The line index stored on each character is the index this line will occupy in
                // result.Lines, which is only the same as li while no line has been skipped.
                int lineIndex = result.Lines.Count;
                var line = new RunLine
                {
                    Start = result.Chars.Count,
                    Top = top,
                    Bottom = bottom,
                    RightToLeft = rtl,
                    Angle = angle,
                };
                if (ReadingOrder(ws, rtl, out var placed) is { } steps)
                {
                    // Right-to-left letters are stored in whatever order the producer painted them,
                    // and a number or a Latin word among them runs the other way, so the whole line
                    // is put into reading order at once.
                    foreach (var step in steps)
                    {
                        if (step.Index < 0) { wordOrdinal++; continue; }
                        var l = placed[step.Index];
                        result.Chars.Add(new RunChar(step.Value, l.Left, l.Right, wordOrdinal, lineIndex, step.RightToLeft));
                        line.Mixed |= step.RightToLeft != rtl;
                    }
                    wordOrdinal++;
                }
                else
                {
                    ws.Sort((a, b) => a.Left.CompareTo(b.Left));
                    foreach (var w in ws)
                    {
                        // Letters arrive in the content stream's order, which need not be the visual
                        // order, so they are re-sorted into the line's reading direction too.
                        var letters = w.Letters.ToList();
                        letters.Sort((a, b) => a.Left.CompareTo(b.Left));
                        foreach (var letter in letters)
                            result.Chars.Add(new RunChar(letter.Value, letter.Left, letter.Right, wordOrdinal, lineIndex));
                        wordOrdinal++;
                    }
                }
                line.Count = result.Chars.Count - line.Start;
                if (line.Count == 0) continue;
                // Physical extremes, not "first char / last char": on an RTL line the first
                // character in reading order is the rightmost one.
                double minLeft = double.MaxValue, maxRight = double.MinValue;
                for (int ci = line.Start; ci < line.End; ci++)
                {
                    if (result.Chars[ci].Left < minLeft) minLeft = result.Chars[ci].Left;
                    if (result.Chars[ci].Right > maxRight) maxRight = result.Chars[ci].Right;
                }
                line.Left = minLeft;
                line.Right = maxRight;
                result.Lines.Add(line);
            }
        }

        // ── The rectangle marquee ───────────────────────────────────────────────────────

        /// <summary>
        /// The text of the words whose centre lies in <paramref name="region"/> (the page as
        /// displayed), line by line in reading order.
        /// </summary>
        /// <remarks>
        /// Deliberately NOT column-aware, unlike the flowing selection (#185). This serves the
        /// rectangle marquee, where the user has already drawn the region by hand: the words are an
        /// arbitrary geometric subset, so there is no page text width to measure "spans most of the
        /// width" against and no way to tell a marquee that deliberately crossed a gutter from one
        /// that did not. Drag inside a single column and a pure row sweep is already the right
        /// answer; to read a whole two-column page in order, use the flowing selection instead.
        /// </remarks>
        internal static string TextInRegion(UglyToad.PdfPig.Content.Page page, PdfiumInterop.PdfRect region, out int wordCount)
        {
            wordCount = 0;
            var parts = new List<string>();
            foreach (var (_, all) in WordsByDirection(page))
            {
                var words = all.Where(w =>
                {
                    var b = PdfBoxExtent.Of(w.Source.BoundingBox);
                    return PdfPageGeometry.ContainsCenter(region, b.Left, b.Bottom, b.Right, b.Top);
                }).ToList();
                if (words.Count == 0) continue;
                wordCount += words.Count;
                parts.Add(LinesToText(words));
            }
            return string.Join("\n", parts);
        }

        /// <summary>
        /// Sorts words top to bottom, groups them into lines by a threshold of about 40% of the
        /// average word height, so words on slightly different baselines still land on one line, and
        /// reads each line in its own direction.
        /// </summary>
        private static string LinesToText(List<PlacedWord> source)
        {
            var words = source.OrderByDescending(w => w.Top).ThenBy(w => w.Left).ToList();
            double thresh = Math.Max(4.0, words.Average(w => w.Top - w.Bottom) * 0.4);

            var lines = new List<List<PlacedWord>>();
            double lineY = double.MaxValue;
            foreach (var w in words)
            {
                if (Math.Abs(w.Top - lineY) > thresh)
                {
                    lines.Add([]);
                    lineY = w.Top;
                }
                lines[^1].Add(w);
            }

            return string.Join("\n", lines.Select(line =>
            {
                if (ReadingOrder(line, IsRightToLeftText(line.Select(w => w.Text)), out _) is { } steps)
                    return string.Concat(steps.Select(s => s.Value));
                // Re-sorted by X, in case the sort by top pulled words out of order within a line.
                return string.Join(" ", line.OrderBy(w => w.Left).Select(w => w.Text));
            }));
        }

        private static double LeftOf(UglyToad.PdfPig.Core.PdfRectangle r) => PdfBoxExtent.LeftOf(r);
        private static double RightOf(UglyToad.PdfPig.Core.PdfRectangle r) => PdfBoxExtent.RightOf(r);

        /// <summary>
        /// Majority vote over a line's characters: RTL when right-to-left letters outnumber the
        /// left-to-right ones. The ranges are Hebrew/Arabic/Syriac/Thaana/NKo/Samaritan and friends
        /// (U+0590–U+08FF) plus the Arabic presentation-form blocks many PDFs actually encode.
        /// Digits and punctuation are neutral and deliberately do not vote either way.
        /// </summary>
        internal static bool IsRightToLeftText(IEnumerable<string> values)
        {
            int rtl = 0, ltr = 0;
            foreach (string value in values)
            {
                if (string.IsNullOrEmpty(value)) continue;
                foreach (char c in value)
                {
                    if ((c >= '\u0590' && c <= '\u08FF') ||
                        (c >= '\uFB1D' && c <= '\uFDFF') ||
                        (c >= '\uFE70' && c <= '\uFEFF')) rtl++;
                    else if (char.IsLetter(c)) ltr++;
                }
            }
            return rtl > ltr;
        }

        /// <summary>
        /// True when the point sits ON text: inside a line's vertical band and within its
        /// horizontal extent (small slop). This is the gate that decides flowing selection versus
        /// the classic marquee — empty page areas must keep the marquee.
        /// </summary>
        public static bool IsOverText(PageTextRuns runs, double x, double y)
        {
            const double slop = 2.0;   // PDF points
            foreach (var line in runs.Lines)
            {
                var (lx, ly) = TextAngle.ToFrame(line.Angle, x, y);
                if (ly <= line.Top + slop && ly >= line.Bottom - slop &&
                    lx >= line.Left - slop && lx <= line.Right + slop)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Caret position (0..Chars.Count) nearest a point, browser-style: above the first line
        /// selects from the page start, below the last line to the page end, between lines snaps to
        /// the closer line, and beyond a line's ends clamps to those ends.
        /// </summary>
        public static int CaretFromPoint(PageTextRuns runs, double x, double y)
        {
            if (runs.Lines.Count == 0) return 0;

            // Text read in different directions: only the direction of the nearest line counts, and
            // the point is put in its frame. On a page of upright text that is every line, unchanged.
            var lines = runs.Lines;
            int angle = lines[0].Angle;
            if (lines.Any(l => l.Angle != angle))
            {
                angle = lines.MinBy(l =>
                {
                    var (lx, ly) = TextAngle.ToFrame(l.Angle, x, y);
                    double dx = Math.Max(0, Math.Max(l.Left - lx, lx - l.Right));
                    double dy = Math.Max(0, Math.Max(l.Bottom - ly, ly - l.Top));
                    return dx * dx + dy * dy;
                })!.Angle;
                lines = lines.Where(l => l.Angle == angle).ToList();
            }
            (x, y) = TextAngle.ToFrame(angle, x, y);

            // Since #185 several lines can share a Y band — that is exactly what a two-column page
            // is — so a vertical hit is no longer enough to identify the line: the first match in
            // reading order is always the LEFT column's, and a click in the right column would
            // otherwise land at the end of the left column's line. Among the lines that contain y,
            // take the one nearest in x (0 when the point is inside its horizontal extent, which
            // short-circuits). On a single-column page at most one line contains y, so this picks
            // the same line the plain break did.
            RunLine? onLine = null;
            double bestDx = double.MaxValue;
            RunLine? nearLine = null;
            double bestDy = double.MaxValue;
            foreach (var line in lines)
            {
                if (y <= line.Top && y >= line.Bottom)
                {
                    double dx = x < line.Left ? line.Left - x : (x > line.Right ? x - line.Right : 0);
                    if (dx < bestDx) { bestDx = dx; onLine = line; }
                    if (dx <= 0) break;
                }
                else if (onLine is null)
                {
                    // Vertical near-misses only matter while nothing has contained y yet, which
                    // keeps the "snap to the closer line" behaviour for clicks between lines.
                    double d = y > line.Top ? y - line.Top : line.Bottom - y;
                    if (d < bestDy) { bestDy = d; nearLine = line; }
                }
            }
            RunLine? target = onLine ?? nearLine;
            if (target is null) return 0;

            // Entirely above the first line -> page start; entirely below the last -> page end.
            var first = lines[0];
            var last = lines[lines.Count - 1];
            if (y > first.Top && ReferenceEquals(target, first) && x < first.Left) return first.Start;
            if (y < last.Bottom && ReferenceEquals(target, last) && x > last.Right) return last.End;

            // Where part of a line runs the other way the carets do not follow x at all: take the
            // character under the point, and the side of it the point is on in that character's own
            // direction. Past either end is still the start or the end of the line.
            if (target.Mixed && x > target.Left && x < target.Right)
            {
                int nearest = target.Start;
                double best = double.MaxValue;
                for (int i = target.Start; i < target.End; i++)
                {
                    var c = runs.Chars[i];
                    double d = Math.Max(0, Math.Max(c.Left - x, x - c.Right));
                    if (d < best) { best = d; nearest = i; }
                }
                var hit = runs.Chars[nearest];
                double mid = (hit.Left + hit.Right) / 2;
                return (hit.RightToLeft ? x > mid : x < mid) ? nearest : nearest + 1;
            }

            // On an RTL line the caret grows leftward, so every comparison mirrors (#170).
            if (target.RightToLeft)
            {
                if (x >= target.Right) return target.Start;
                if (x <= target.Left) return target.End;
                for (int i = target.Start; i < target.End; i++)
                {
                    var c = runs.Chars[i];
                    double mid = (c.Left + c.Right) / 2;
                    if (x > mid) return i;
                }
                return target.End;
            }

            if (x <= target.Left) return target.Start;
            if (x >= target.Right) return target.End;
            for (int i = target.Start; i < target.End; i++)
            {
                var c = runs.Chars[i];
                double mid = (c.Left + c.Right) / 2;
                if (x < mid) return i;
            }
            return target.End;
        }

        /// <summary>
        /// One piece of a selection. Upright text gives the line's own band, unpadded; for turned text
        /// (<paramref name="Angle"/> is not 0) it is the upright box on the page around the piece, with
        /// the breathing room already in it.
        /// </summary>
        internal readonly record struct SelectionBox(int Angle, double Left, double Bottom, double Right, double Top);

        /// <summary>The share of a line's height added above and below a selection box.</summary>
        internal const double SelectionPad = 0.12;

        /// <summary>
        /// What the caret range [start, end) covers on the page: one box per line, or more where the
        /// range is not one stretch of the line (a number inside Hebrew).
        /// </summary>
        /// <param name="clampToGestureBand">
        /// Drop lines outside the band the pointer actually crossed. Caret order is READING order,
        /// and on a two-column layout (a label column and a count column, as on a punch list)
        /// <see cref="Build"/> emits an entire column before starting the next. So a drag between two
        /// points a few pixels apart on screen can walk every row of both columns, and a markup commit
        /// would then paint one band per line it crossed, which reads as "the strikethrough crossed
        /// out multiple lines of text". The gesture the user made runs from the line pressed to the
        /// line released, and clamping to that band means markup can never cover a line the pointer
        /// never crossed, whatever order the carets came back in.
        /// </param>
        /// <param name="perLetterWhenTurned">
        /// One box per character on turned lines, for a mark drawn as a horizontal rule: across the
        /// box of a whole sideways line it would be one short dash.
        /// </param>
        internal static List<SelectionBox> SelectionBoxes(
            PageTextRuns runs, int start, int end, bool clampToGestureBand, bool perLetterWhenTurned)
        {
            var result = new List<SelectionBox>();
            start = Math.Max(0, start);
            end = Math.Min(end, runs.Chars.Count);
            if (start >= end) return result;

            RunLine? a = null, b = null;
            if (clampToGestureBand)
            {
                int first = runs.Chars[start].Line, last = runs.Chars[end - 1].Line;
                if (first >= 0 && first < runs.Lines.Count && last >= 0 && last < runs.Lines.Count)
                    (a, b) = (runs.Lines[first], runs.Lines[last]);
            }

            int i = start;
            while (i < end)
            {
                int lineIdx = runs.Chars[i].Line;
                if (lineIdx < 0 || lineIdx >= runs.Lines.Count) break;
                var line = runs.Lines[lineIdx];
                int from = i, to = Math.Min(end, line.End);
                if (to <= i) break;   // defensive: never spin on malformed geometry
                i = to;
                if (a is not null && b is not null && !InBand(line, a, b)) continue;

                bool perLetter = line.Angle != 0 && (perLetterWhenTurned || line.Angle % 90 != 0);
                double pad = line.Angle == 0 ? 0 : (line.Top - line.Bottom) * SelectionPad;
                foreach (var (left, right) in Stretches(runs, line, from, to, perLetter))
                {
                    var box = TextAngle.BoxToPage(line.Angle, left, line.Bottom - pad, right, line.Top + pad);
                    result.Add(new SelectionBox(line.Angle, box.Left, box.Bottom, box.Right, box.Top));
                }
            }
            return result;
        }

        // Half a line of slack, so a band that clips a descender still counts as crossed.
        private static bool InBand(RunLine line, RunLine a, RunLine b)
        {
            if (a.Angle == b.Angle && line.Angle != a.Angle) return false;
            double top, bottom, aTop, aBottom, bTop, bBottom;
            if (a.Angle == b.Angle)
                (top, bottom, aTop, aBottom, bTop, bBottom) = (line.Top, line.Bottom, a.Top, a.Bottom, b.Top, b.Bottom);
            else
            {
                // Pressed on upright text and released on turned text, or the reverse: the band is on the page.
                (_, bottom, _, top) = TextAngle.BoxToPage(line.Angle, line.Left, line.Bottom, line.Right, line.Top);
                (_, aBottom, _, aTop) = TextAngle.BoxToPage(a.Angle, a.Left, a.Bottom, a.Right, a.Top);
                (_, bBottom, _, bTop) = TextAngle.BoxToPage(b.Angle, b.Left, b.Bottom, b.Right, b.Top);
            }
            double slack = (top - bottom) * 0.5;
            return bottom <= Math.Max(aTop, bTop) + slack && top >= Math.Min(aBottom, bBottom) - slack;
        }

        /// <summary>The extents along a line of its characters [from, to): one, unless something unselected lies between them.</summary>
        private static IEnumerable<(double Left, double Right)> Stretches(
            PageTextRuns runs, RunLine line, int from, int to, bool perLetter)
        {
            if (perLetter)
            {
                for (int i = from; i < to; i++) yield return (runs.Chars[i].Left, runs.Chars[i].Right);
                yield break;
            }
            double left = double.MaxValue, right = double.MinValue;
            // Off a mixed line the slice is one stretch, read from its left or from its right end, so
            // its physical extremes are all there is to know (#170).
            var order = Enumerable.Range(line.Start, line.Count);
            if (line.Mixed) order = order.OrderBy(i => runs.Chars[i].Left + runs.Chars[i].Right);
            foreach (int i in order)
            {
                if (i < from || i >= to)
                {
                    if (line.Mixed && left <= right) { yield return (left, right); left = double.MaxValue; right = double.MinValue; }
                    continue;
                }
                left = Math.Min(left, runs.Chars[i].Left);
                right = Math.Max(right, runs.Chars[i].Right);
            }
            if (left <= right) yield return (left, right);
        }

        /// <summary>
        /// Text for the caret range [start, end): spaces between words, newlines between lines —
        /// i.e. reading order across lines and paragraphs. Also reports how many distinct words the
        /// range touches, for the status line.
        /// </summary>
        public static string TextForRange(PageTextRuns runs, int start, int end, out int wordCount)
        {
            wordCount = 0;
            var sb = new StringBuilder();
            int lastWord = -1, lastLine = -1;
            for (int i = Math.Max(0, start); i < Math.Min(end, runs.Chars.Count); i++)
            {
                var c = runs.Chars[i];
                if (lastLine >= 0 && c.Line != lastLine) sb.Append('\n');
                else if (lastWord >= 0 && c.Word != lastWord) sb.Append(' ');
                if (c.Word != lastWord) wordCount++;
                sb.Append(c.Value);
                lastWord = c.Word;
                lastLine = c.Line;
            }
            return sb.ToString();
        }
    }
}
