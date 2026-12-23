using System.IO;

namespace TDPdf.Services
{
    /// <summary>
    /// What a combined drop has to tell the user: the files it left out and why, and the damaged ones it
    /// read from a repaired copy. Pure, so tests/PdfCore can pin that neither goes unsaid.
    /// </summary>
    internal sealed class CombineReport
    {
        /// <summary>Files listed by name before the rest are summed up as "and N more".</summary>
        internal const int MaxListed = 10;

        private readonly List<string> _skipped = [];
        private readonly List<string> _repaired = [];

        internal int Skipped => _skipped.Count;

        internal void Skip(string path, Exception why) => _skipped.Add($"{Path.GetFileName(path)}: " + why switch
        {
            PdfContentLostException => why.Message,
            _ when PdfSourceRepair.IsPassword(why) => "It is protected with a password.",
            _ => "It could not be read. It may be damaged or of another type.",
        });

        internal void Repaired(string path) => _repaired.Add(Path.GetFileName(path));

        /// <summary>The message, or null when every file went in as it was.</summary>
        internal string? Text()
        {
            var parts = new List<string>();
            if (_skipped.Count > 0) parts.Add("These files are not in the combined PDF:\n\n" + List(_skipped));
            if (_repaired.Count > 0) parts.Add("These files are damaged, so a repaired copy was used. The files themselves were not changed:\n\n" + List(_repaired));
            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }

        private static string List(List<string> lines) =>
            string.Join("\n", lines.Take(MaxListed)) + (lines.Count > MaxListed ? $"\nand {lines.Count - MaxListed} more" : "");
    }
}
