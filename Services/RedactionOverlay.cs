namespace TDPdf.Services
{
    /// <summary>
    /// Which of the marks a person added (text boxes, highlights, drawings, signatures, stamps) survive a
    /// redaction. They live in the window, not in the file being redacted, and every save writes them into
    /// the page again.
    /// </summary>
    /// <remarks>
    /// One that touches a redacted area goes, whole: kept, the next save would put its text straight back
    /// into an area the person was told is empty. All others stay. Before, every one of them was dropped,
    /// saved or not, under a message that called them unsaved.
    /// </remarks>
    internal static class RedactionOverlay
    {
        internal readonly record struct Box(double X, double Y, double Width, double Height)
        {
            /// <summary>False for an empty or non-finite box, which cannot be placed anywhere.</summary>
            internal bool IsUsable => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) && double.IsFinite(Height)
                                      && Width >= 0 && Height >= 0;

            /// <summary>Whether the two boxes overlap or share an edge.</summary>
            internal bool Touches(Box o) =>
                X <= o.X + o.Width && o.X <= X + Width && Y <= o.Y + o.Height && o.Y <= Y + Height;
        }

        /// <summary>The marks that have to go. One whose place is not known counts as touching.</summary>
        /// <param name="marks">Every added mark, by 0-based page.</param>
        /// <param name="redacted">The areas to redact, by page, in the same canvas coordinates.</param>
        /// <param name="boxOf">Everything a mark can draw on, line width included.</param>
        internal static List<PageAnnotation> Touching(
            IEnumerable<KeyValuePair<int, List<PageAnnotation>>> marks,
            IReadOnlyDictionary<int, IReadOnlyList<Box>> redacted,
            Func<PageAnnotation, Box> boxOf)
        {
            var hit = new List<PageAnnotation>();
            foreach (var (page, list) in marks)
            {
                if (!redacted.TryGetValue(page, out var areas) || areas.Count == 0) continue;
                foreach (var mark in list)
                {
                    var box = boxOf(mark);
                    if (!box.IsUsable || areas.Any(a => !a.IsUsable || a.Touches(box))) hit.Add(mark);
                }
            }
            return hit;
        }

        /// <summary>
        /// The height of <paramref name="lines"/> lines of text as the save draws them, generously: the
        /// step is 1.2 em unless the mark has its own, and the last line needs room for its descenders.
        /// </summary>
        internal static double TextHeight(int lines, double step, double fontSize) =>
            Math.Max(0, lines - 1) * (step > 0 ? step : fontSize * 1.2) + fontSize * 1.4 + 4;

        /// <summary>What the confirmation adds about them; empty when none is touched.</summary>
        internal static string Note(IReadOnlyCollection<PageAnnotation> touching)
        {
            if (touching.Count == 0) return "";
            bool one = touching.Count == 1;
            string note = $"\n\n{touching.Count} item{(one ? "" : "s")} you added (text, highlight, drawing, signature or stamp) " +
                          $"touch{(one ? "es" : "")} a marked area and will be removed completely.";
            if (touching.Any(a => a is TextEditAnnotation or ImageEditAnnotation))
                note += " Where you had replaced text or a picture, the original shows again outside the marked area.";
            return note;
        }
    }
}
