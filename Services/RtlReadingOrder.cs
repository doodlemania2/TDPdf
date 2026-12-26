using System.Globalization;
using System.Text;

namespace TDPdf.Services
{
    /// <summary>
    /// Puts the glyphs of a line that holds Hebrew or Arabic back into reading order.
    /// </summary>
    /// <remarks>
    /// A PDF stores glyphs where they are painted, not what was typed. Word and LibreOffice paint a
    /// Hebrew line from its left edge, so extraction hands back every word spelled backward and a
    /// search for the word misses it; other programs paint the same line
    /// from the right and come out in reading order. What both have in common is where the glyphs
    /// SIT, so that is all this looks at: the glyphs are taken left to right as they appear, and the
    /// bidirectional reordering a screen applies (UAX #9) is undone. Numbers and Latin words inside
    /// the line keep their own left-to-right order.
    ///
    /// Undoing it is not always unique. "12" to the left of a Hebrew word may have been typed before
    /// it or after it, depending on the paragraph's direction, which the page does not record. A
    /// caller that copies takes the likeliest reading; a caller that searches tries every reading,
    /// because a missed word there is a missed redaction.
    ///
    /// Nothing here references PdfPig or WPF. <see cref="RtlTextLayout"/> is the other direction,
    /// from typed text to where its glyphs go.
    /// </remarks>
    internal static class RtlReadingOrder
    {
        /// <summary>A glyph as it sits on its line: its extent along the line and the word it was grouped into.</summary>
        internal readonly record struct Glyph(string Value, double Start, double End, int Word);

        /// <summary>
        /// One step of a line in reading order: the glyph at <paramref name="Index"/> of the input, or
        /// a space when that is -1. <paramref name="Value"/> is the text to copy, with a bracket turned
        /// round where the page shows its mirror image.
        /// </summary>
        internal readonly record struct Step(int Index, string Value, bool RightToLeft);

        private enum Kind { Right, Left, Number, Separator, Terminator, Neutral }

        /// <summary>True when any character belongs to a right-to-left script.</summary>
        internal static bool HasRightToLeft(string? text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char c in text)
                if (c >= '\u0590' && IsRightToLeft(c)) return true;
            return false;
        }

        // Hebrew through Arabic Extended-A, the presentation forms, and (by surrogate) the
        // supplementary right-to-left blocks U+10800-10FFF and U+1E800-1EFFF.
        private static bool IsRightToLeft(char c) =>
            c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFE'
                or >= '\uD802' and <= '\uD803' or >= '\uD83A' and <= '\uD83B';

        /// <summary>The line's glyphs in reading order.</summary>
        /// <param name="glyphs">The glyphs of one line, in any order. White space is ignored; a change of word is the space.</param>
        /// <param name="rightToLeftLine">The direction the line as a whole is read in.</param>
        /// <param name="attachNumbers">
        /// The other reading of numbers where two are possible: numbers with only spaces between them
        /// read left to right as one, and in a left-to-right line a number beside Hebrew belongs to it.
        /// </param>
        internal static List<Step> Order(IReadOnlyList<Glyph> glyphs, bool rightToLeftLine, bool attachNumbers = false)
        {
            var cells = Cells(glyphs);
            int n = cells.Count;
            var kinds = new Kind[n];
            for (int i = 0; i < n; i++) kinds[i] = cells[i].Space ? Kind.Neutral : Classify(glyphs[cells[i].Glyphs[0]].Value);
            JoinNumbers(kinds);

            var levels = rightToLeftLine ? RightToLeftLevels(kinds, attachNumbers) : LeftToRightLevels(kinds, attachNumbers);
            var order = Enumerable.Range(0, n).ToArray();
            for (int level = 2; level >= 1; level--)
                for (int i = 0; i < n; i++)
                {
                    if (levels[order[i]] < level) continue;
                    int end = i;
                    while (end < n && levels[order[end]] >= level) end++;
                    Array.Reverse(order, i, end - i);
                    i = end - 1;
                }

            var steps = new List<Step>(glyphs.Count + n / 4);
            foreach (int c in order)
            {
                bool rtl = (levels[c] & 1) == 1;
                if (cells[c].Space) steps.Add(new Step(-1, " ", rtl));
                else foreach (int g in cells[c].Glyphs) steps.Add(new Step(g, glyphs[g].Value, rtl));
            }
            TurnBrackets(steps);
            return steps;
        }

        // One position on the line: a glyph with the marks sitting on it, or the space between two words.
        private readonly record struct Cell(List<int> Glyphs, bool Space);

        private static List<Cell> Cells(IReadOnlyList<Glyph> glyphs)
        {
            double Centre(int i) => (glyphs[i].Start + glyphs[i].End) / 2;
            var bases = new List<int>();
            var marks = new List<int>();
            for (int i = 0; i < glyphs.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(glyphs[i].Value)) continue;
                (IsMark(glyphs[i].Value) ? marks : bases).Add(i);
            }
            if (bases.Count == 0) { bases = marks; marks = new List<int>(); }

            var cells = new List<Cell>();
            int previous = -1;
            foreach (int i in bases.OrderBy(Centre).ThenBy(i => i))
            {
                if (previous >= 0)
                {
                    // Characters that share one box are one glyph's worth of text the page said no
                    // more about: they keep the order they came in.
                    if (glyphs[i].Word == glyphs[previous].Word && glyphs[i].Start == glyphs[previous].Start
                        && glyphs[i].End == glyphs[previous].End)
                    {
                        cells[^1].Glyphs.Add(i);
                        continue;
                    }
                    if (glyphs[i].Word != glyphs[previous].Word) cells.Add(new Cell(new List<int>(), true));
                }
                cells.Add(new Cell(new List<int> { i }, false));
                previous = i;
            }

            // Vowel points and other marks are drawn as glyphs of their own, over or under a letter.
            // They go with that letter whatever the reading order.
            if (marks.Count > 0)
            {
                var hosts = cells.Where(c => !c.Space).ToList();
                var centres = hosts.Select(c => Centre(c.Glyphs[0])).ToArray();
                foreach (int m in marks)
                {
                    double at = Centre(m);
                    int k = Array.BinarySearch(centres, at);
                    if (k < 0) k = ~k;
                    if (k == centres.Length || k > 0 && at - centres[k - 1] <= centres[k] - at) k--;
                    hosts[k].Glyphs.Add(m);
                }
            }
            return cells;
        }

        // W4 and W5 on a visual line: a single separator between two numbers, and terminators that
        // touch one ("1,234.5", "12/05", "50%"), are part of the number.
        private static void JoinNumbers(Kind[] k)
        {
            for (int i = 1; i + 1 < k.Length; i++)
                if (k[i] == Kind.Separator && k[i - 1] == Kind.Number && k[i + 1] == Kind.Number) k[i] = Kind.Number;
            for (int i = 1; i < k.Length; i++)
                if (k[i] == Kind.Terminator && k[i - 1] == Kind.Number) k[i] = Kind.Number;
            for (int i = k.Length - 2; i >= 0; i--)
                if (k[i] == Kind.Terminator && k[i + 1] == Kind.Number) k[i] = Kind.Number;
            for (int i = 0; i < k.Length; i++)
                if (k[i] is Kind.Separator or Kind.Terminator) k[i] = Kind.Neutral;
        }

        // Everything reads right to left except Latin and numbers. What lies between two of those
        // goes with them when one side is Latin ("version 2"), but two numbers a space apart are two
        // numbers.
        private static int[] RightToLeftLevels(Kind[] k, bool attachNumbers)
        {
            var levels = new int[k.Length];
            int last = -1;
            for (int i = 0; i < k.Length; i++)
            {
                levels[i] = k[i] is Kind.Left or Kind.Number ? 2 : 1;
                if (k[i] == Kind.Neutral) continue;
                if (k[i] == Kind.Right) { last = -1; continue; }
                if (last >= 0 && (attachNumbers || k[i] == Kind.Left || k[last] == Kind.Left))
                    for (int j = last + 1; j < i; j++) levels[j] = 2;
                last = i;
            }
            return levels;
        }

        // Only a stretch from one right-to-left letter to the next, with no Latin between them, is
        // turned round.
        private static int[] LeftToRightLevels(Kind[] k, bool attachNumbers)
        {
            var levels = new int[k.Length];
            for (int i = 0; i < k.Length; i++)
            {
                if (k[i] != Kind.Right) continue;
                int first = i, last = i, end = i;
                while (end < k.Length && k[end] != Kind.Left) { if (k[end] == Kind.Right) last = end; end++; }
                if (attachNumbers)
                {
                    for (int j = i - 1; j >= 0 && k[j] != Kind.Left; j--) if (k[j] == Kind.Number) first = j;
                    for (int j = last + 1; j < end; j++) if (k[j] == Kind.Number) last = j;
                }
                for (int j = first; j <= last; j++) levels[j] = k[j] == Kind.Number ? 2 : 1;
                i = end - 1;
            }
            return levels;
        }

        private static Kind Classify(string value)
        {
            Rune.DecodeFromUtf16(value, out Rune rune, out _);
            int v = rune.Value;
            if (v is >= 0x0660 and <= 0x0669 or >= 0x06F0 and <= 0x06F9 or >= '0' and <= '9') return Kind.Number;
            if (v is 0x066B or 0x066C or 0x060C) return Kind.Separator;
            if (v == 0x066A) return Kind.Terminator;
            if (IsRightToLeft(value[0])) return Kind.Right;
            if (v is '.' or ',' or ':' or '/' or '-' or '+' or 0xA0 or 0x2212) return Kind.Separator;
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.DecimalDigitNumber) return Kind.Number;
            if (v is '%' or '#' or 0xB0 or 0x2030 || category == UnicodeCategory.CurrencySymbol) return Kind.Terminator;
            return Rune.IsLetter(rune) || category is UnicodeCategory.SpacingCombiningMark or UnicodeCategory.LetterNumber
                or UnicodeCategory.PrivateUse ? Kind.Left : Kind.Neutral;
        }

        private static bool IsMark(string value)
        {
            foreach (Rune r in value.EnumerateRunes())
                if (Rune.GetUnicodeCategory(r) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)) return false;
            return value.Length > 0;
        }

        // ── Brackets ────────────────────────────────────────────────────────────────────

        private const string Openers = "([{<\u00AB\u2039", Closers = ")]}>\u00BB\u203A";

        /// <summary>
        /// A bracket in right-to-left text is drawn as its mirror image, and files differ on whether
        /// they name the shape or the character. Read as they are, a pair either opens and then closes,
        /// or the other way round; the second means the shapes were named.
        /// </summary>
        private static void TurnBrackets(List<Step> steps)
        {
            int depth = 0, wrong = 0, right = 0;
            foreach (var s in steps)
            {
                if (!s.RightToLeft || s.Value.Length != 1) continue;
                if (Openers.Contains(s.Value[0])) { depth++; if (depth > 0) right++; else wrong++; }
                else if (Closers.Contains(s.Value[0])) { depth--; if (depth < 0) wrong++; else right++; }
            }
            if (wrong <= right) return;
            for (int i = 0; i < steps.Count; i++)
            {
                if (!steps[i].RightToLeft || steps[i].Value.Length != 1) continue;
                int o = Openers.IndexOf(steps[i].Value[0]), c = Closers.IndexOf(steps[i].Value[0]);
                if (o >= 0) steps[i] = steps[i] with { Value = Closers[o].ToString() };
                else if (c >= 0) steps[i] = steps[i] with { Value = Openers[c].ToString() };
            }
        }

        // ── Comparing ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Text reduced to what two spellings of the same right-to-left words have in common, for
        /// searching: presentation forms become plain letters, vowel points and the Arabic stretch
        /// are dropped, Arabic digits become 0-9, a bracket and its mirror image are one, and case goes.
        /// White space is dropped from inside a glyph; the caller puts in the spaces between words.
        /// </summary>
        internal static string Fold(string value)
        {
            string s = value;
            try { s = value.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException) { /* half a surrogate pair: compare it as it is */ }
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c) || c == '\u0640' || PdfTextSearch.IsInvisible(c)) continue;
                var category = CharUnicodeInfo.GetUnicodeCategory(c);
                if (category == UnicodeCategory.Format || category == UnicodeCategory.NonSpacingMark && IsRightToLeft(c)) continue;
                if (c is >= '\u0660' and <= '\u0669') { sb.Append((char)('0' + (c - '\u0660'))); continue; }
                if (c is >= '\u06F0' and <= '\u06F9') { sb.Append((char)('0' + (c - '\u06F0'))); continue; }
                int closer = Closers.IndexOf(c);
                sb.Append(closer >= 0 ? Openers[closer] : char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        /// <summary><see cref="Fold"/> for a phrase: each run of white space stays, as one space.</summary>
        internal static string FoldPhrase(string text)
        {
            var sb = new StringBuilder(text.Length);
            bool space = false;
            foreach (var word in text.Split((char[]?)null, StringSplitOptions.None))
            {
                string f = Fold(word);
                if (space && (sb.Length == 0 || sb[^1] != ' ')) sb.Append(' ');
                sb.Append(f);
                space = true;
            }
            return sb.ToString();
        }
    }
}
