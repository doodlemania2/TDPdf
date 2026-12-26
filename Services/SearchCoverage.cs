using UglyToad.PdfPig.Content;

namespace TDPdf.Services
{
    /// <summary>Why a search may have missed something on a page.</summary>
    [Flags]
    internal enum SearchGap
    {
        None = 0,
        /// <summary>The page's text could not be extracted at all.</summary>
        Unreadable = 1,
        /// <summary>The page draws something but has no text, as a scan does.</summary>
        NoText = 2,
        /// <summary>Some of its text has no readable characters or no usable position.</summary>
        Unlocatable = 4,
    }

    /// <summary>
    /// A box for every letter, and an account of the pages where that was not possible: "Redact
    /// matches" must not leave text behind without saying where it could not look.
    /// </summary>
    internal static class SearchCoverage
    {
        // A side thinner than this share of the letter's size is a font that did not say. Real glyphs are thin
        // too (a dash or underscore is 3.6% to 5% high), and a made-up box there would mark the lines around it.
        private const double MissingSide = 0.005;
        private const double SmallestSize = 0.5;   // points; below this there is no telling where it is
        private const double Ascent = 1.0, Descent = 0.3, NoAdvanceWidth = 0.7;
        private const int MaxListedRanges = 30;

        /// <summary>
        /// The area <paramref name="letter"/> shows in: its glyph box, or, when the font reports no
        /// height or no width, a generous one worked out from the baseline and the size. Null when
        /// neither gives a place for it.
        /// </summary>
        internal static (double Left, double Bottom, double Right, double Top)? BoxOf(Letter letter)
        {
            var r = letter.BoundingBox;
            return Box(PdfBoxExtent.Of(r),
                (letter.StartBaseLine.X, letter.StartBaseLine.Y), (letter.EndBaseLine.X, letter.EndBaseLine.Y),
                (r.TopLeft.X - r.BottomLeft.X, r.TopLeft.Y - r.BottomLeft.Y), letter.PointSize);
        }

        internal static (double Left, double Bottom, double Right, double Top)? Box(
            (double Left, double Bottom, double Right, double Top) glyph,
            (double X, double Y) start, (double X, double Y) end, (double X, double Y) glyphUp, double pointSize)
        {
            bool finite = double.IsFinite(glyph.Left) && double.IsFinite(glyph.Bottom)
                       && double.IsFinite(glyph.Right) && double.IsFinite(glyph.Top);
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double advance = Math.Sqrt(dx * dx + dy * dy);
            if (!double.IsFinite(advance)) advance = 0;
            // A Type3 font's matrix can make the stated size far smaller than what is drawn.
            double size = Math.Max(double.IsFinite(pointSize) ? Math.Abs(pointSize) : 0, advance);

            if (finite && glyph.Right - glyph.Left > size * MissingSide && glyph.Top - glyph.Bottom > size * MissingSide)
                return glyph;
            if (size < SmallestSize || !double.IsFinite(start.X) || !double.IsFinite(start.Y)) return null;

            double up = Math.Sqrt(glyphUp.X * glyphUp.X + glyphUp.Y * glyphUp.Y);
            double alongX, alongY;
            if (advance > 1e-6) { alongX = dx / advance; alongY = dy / advance; }
            else if (double.IsFinite(up) && up > 1e-6) { alongX = glyphUp.Y / up; alongY = -glyphUp.X / up; }
            else
                // No direction at all: cover a square all round the origin.
                return (start.X - size, start.Y - size, start.X + size, start.Y + size);

            double acrossX = -alongY, acrossY = alongX;
            if (acrossX * glyphUp.X + acrossY * glyphUp.Y < 0) { acrossX = -acrossX; acrossY = -acrossY; }
            double width = Math.Max(advance, size * NoAdvanceWidth);

            double left = finite ? glyph.Left : start.X, right = finite ? glyph.Right : start.X;
            double bottom = finite ? glyph.Bottom : start.Y, top = finite ? glyph.Top : start.Y;
            foreach (double along in new[] { 0, width })
                foreach (double across in new[] { -Descent * size, Ascent * size })
                {
                    double x = start.X + alongX * along + acrossX * across;
                    double y = start.Y + alongY * along + acrossY * across;
                    left = Math.Min(left, x); right = Math.Max(right, x);
                    bottom = Math.Min(bottom, y); top = Math.Max(top, y);
                }
            return (left, bottom, right, top);
        }

        /// <summary>A glyph whose characters the file does not give cannot be matched by any search.</summary>
        internal static bool HasNoCharacters(string value) =>
            value.Length == 0 || value.Any(c => c == '\uFFFD' || (char.IsControl(c) && !char.IsWhiteSpace(c)));

        /// <summary>What a search of this page cannot vouch for.</summary>
        /// <param name="wordLetters">Printing characters the word extractor handed to the search.</param>
        /// <param name="draws">Whether the page paints anything (a picture, a path).</param>
        internal static SearchGap GapOf(IReadOnlyList<Letter> letters, int wordLetters, bool draws)
        {
            var gap = SearchGap.None;
            int printing = 0;
            foreach (var letter in letters)
            {
                string value = letter.Value;
                if (HasNoCharacters(value)) { gap |= SearchGap.Unlocatable; continue; }
                if (string.IsNullOrWhiteSpace(value)) continue;
                printing++;
                if (BoxOf(letter) is null) gap |= SearchGap.Unlocatable;
            }
            if (printing > wordLetters) gap |= SearchGap.Unlocatable;
            if (printing == 0 && draws) gap |= SearchGap.NoText;
            return gap;
        }

        /// <summary>"page 3" or "pages 1-3, 7" for 0-based page indexes.</summary>
        internal static string Pages(IEnumerable<int> pageIndexes)
        {
            var pages = pageIndexes.Distinct().OrderBy(i => i).ToList();
            var ranges = new List<string>();
            int i = 0;
            while (i < pages.Count && ranges.Count < MaxListedRanges)
            {
                int j = i;
                while (j + 1 < pages.Count && pages[j + 1] == pages[j] + 1) j++;
                ranges.Add(j == i ? $"{pages[i] + 1}" : $"{pages[i] + 1}-{pages[j] + 1}");
                i = j + 1;
            }
            string more = i < pages.Count ? $" and {pages.Count - i} more" : "";
            return (pages.Count == 1 ? "page " : "pages ") + string.Join(", ", ranges) + more;
        }

        /// <summary>
        /// The search bar's line for a finished search: the match count, and the pages it cannot vouch for.
        /// </summary>
        internal static string Status(int hits, int pages, IReadOnlyDictionary<int, SearchGap> gaps)
        {
            string count = hits == 0 ? "No matches" : $"{hits} match{(hits == 1 ? "" : "es")} ({pages} page{(pages == 1 ? "" : "s")})";
            string note = Note(gaps);
            return note.Length == 0 ? count : $"{count}. {note}";
        }

        /// <summary>The short note after a search's match count; empty when every page was searched.</summary>
        internal static string Note(IReadOnlyDictionary<int, SearchGap> gaps)
        {
            var noText = gaps.Where(g => g.Value == SearchGap.NoText).Select(g => g.Key).ToList();
            var partly = gaps.Where(g => g.Value != SearchGap.NoText).Select(g => g.Key).ToList();
            var notes = new List<string>();
            if (noText.Count > 0) notes.Add($"No searchable text on {Pages(noText)}");
            if (partly.Count > 0) notes.Add($"Could not fully search {Pages(partly)}");
            return string.Join(". ", notes);
        }

        /// <summary>
        /// What "Redact matches" has to tell the user, or null when nothing was missed.
        /// </summary>
        /// <param name="unplaced">Pages with matches that could not be turned into marks.</param>
        internal static string? Warning(IReadOnlyDictionary<int, SearchGap> gaps, IReadOnlyCollection<int> unplaced)
        {
            var lines = new List<string>();
            void Add(string what, IEnumerable<int> pages)
            {
                var list = pages.ToList();
                if (list.Count > 0) lines.Add($"{what}: {Pages(list)}.");
            }
            Add("No searchable text, for example a scan", gaps.Where(g => g.Value.HasFlag(SearchGap.NoText)).Select(g => g.Key));
            Add("Some text could not be read or located", gaps.Where(g => g.Value.HasFlag(SearchGap.Unlocatable)).Select(g => g.Key));
            Add("The page could not be searched", gaps.Where(g => g.Value.HasFlag(SearchGap.Unreadable)).Select(g => g.Key));
            Add("A match could not be marked", unplaced);
            return lines.Count == 0 ? null
                : "Some matches may not be marked.\n\n" + string.Join("\n", lines) +
                  "\n\nCheck these pages yourself and drag a mark over anything that should be removed.";
        }
    }
}
