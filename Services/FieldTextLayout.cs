namespace TDPdf.Services
{
    /// <summary>
    /// The lines a form field's saved appearance draws for a value: broken where they have to be, and
    /// with Hebrew in the order it is painted.
    /// </summary>
    /// <remarks>
    /// The PDF library paints characters left to right in the order it is given them, so a Hebrew value
    /// handed over as it was typed came out backward on paper, in a flattened copy and in every other
    /// viewer. The box it is typed into is a left-to-right one that does the reordering itself, and
    /// <see cref="RtlTextLayout"/> gives the same result. Only what is DRAWN changes: the field's /V
    /// keeps the value as typed. Arabic also needs its letters joined, which nothing here does, so a
    /// value with Arabic in it is left as it was.
    /// </remarks>
    internal static class FieldTextLayout
    {
        /// <summary>True when the value has a line that is drawn in another order than it is stored.</summary>
        internal static bool IsReordered(string value) =>
            value.Split('\r', '\n').Any(RtlTextLayout.IsHebrewRightToLeftLine);

        /// <summary>A single-line field's value as drawn: line breaks become spaces.</summary>
        internal static string SingleLine(string value) => Visual(Flat(value));

        /// <summary>
        /// A comb field's value as drawn, one character to a cell. What does not fit is cut from the
        /// end of the value as typed, not from whichever end is painted last.
        /// </summary>
        internal static string Comb(string value, int cells)
        {
            string line = Flat(value);
            return Visual(line.Length > cells ? line[..cells] : line);
        }

        /// <summary>
        /// A multiline field's value as drawn. Lines are broken in the order they are read, so the
        /// first words of a paragraph stay on its first line, and only then reordered, each with the
        /// directions its whole paragraph gives it.
        /// </summary>
        internal static List<string> Lines(string value, double innerWidth, Func<string, double> measure)
        {
            var lines = new List<string>();
            foreach (var para in value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string current = "";
                foreach (var word in para.Split(' '))
                {
                    string candidate = current.Length == 0 ? word : current + " " + word;
                    // A word wider than the field cannot be broken further: it runs on and is clipped.
                    if (current.Length > 0 && measure(candidate) > innerWidth) { lines.Add(current); current = word; }
                    else current = candidate;
                }
                lines.Add(current);
            }
            if (!IsReordered(value)) return lines;

            var located = RtlTextLayout.LocateWrappedLines(value, lines);
            return lines.Select((line, i) => !RtlTextLayout.IsHebrewRightToLeftLine(line) ? line
                : located is null ? RtlTextLayout.VisualText(line)
                : RtlTextLayout.VisualText(located[i].Paragraph, located[i].Start, line.Length)).ToList();
        }

        private static string Flat(string value) => value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

        private static string Visual(string line) =>
            RtlTextLayout.IsHebrewRightToLeftLine(line) ? RtlTextLayout.VisualText(line) : line;
    }
}
