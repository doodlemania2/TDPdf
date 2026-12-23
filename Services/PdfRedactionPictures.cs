using System.Text;
using System.Text.RegularExpressions;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace TDPdf.Services
{
    /// <summary>
    /// Annotations that ARE a picture: a scan placed as a stamp.
    /// </summary>
    /// <remarks>
    /// An annotation under a mark is removed whole, which is right for a comment or a filled field.
    /// Some scanners and fax programs, though, put the whole scanned page in a stamp. A mark over one
    /// name in it then took the entire scan and left black boxes on blank paper, reported as "1
    /// annotation removed". Such a stamp follows the rule for an image on the page itself: a partial
    /// overlap is never settled by deleting it, the page is rasterised with the user's agreement.
    /// </remarks>
    internal static partial class PdfRedaction
    {
        /// <summary>
        /// 0-based pages where a mark covers part, but not all, of an annotation that draws a
        /// picture. Such a page can only be redacted by rasterising it.
        /// </summary>
        internal static IReadOnlyList<int> FindPartlyCoveredPictures(
            string path, IReadOnlyDictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> rectsByPage)
        {
            var pages = new List<int>();
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            foreach (int i in MarkedPages(rectsByPage, doc.PageCount))
            {
                if (Resolve(doc.Pages[i].Elements["/Annots"]) is not PdfArray annots) continue;
                for (int k = 0; k < annots.Elements.Count; k++)
                    if (Resolve(annots.Elements[k]) is PdfDictionary a && IsPartlyCoveredPicture(a, rectsByPage[i]))
                    {
                        pages.Add(i);
                        break;
                    }
            }
            return pages;
        }

        /// <summary>
        /// True for an annotation a mark touches without covering it whole, that is shown on the
        /// page, and whose appearance draws an image. One that is hidden, or covered whole, is simply
        /// removed. So is a form field whatever it draws: its value has to go from every place that
        /// shows it, which a picture of the page could not promise.
        /// </summary>
        private static bool IsPartlyCoveredPicture(PdfDictionary annot, IReadOnlyList<PdfiumInterop.PdfRect> rects)
        {
            const int hidden = 2, noView = 32;
            if (!TryReadRect(annot, out double l, out double b, out double r, out double t)) return false;
            if (!IsUnder(annot, rects) || rects.Any(m => m.Contains(l, b, r, t))) return false;
            if ((annot.Elements.GetInteger("/F") & (hidden | noView)) != 0) return false;
            if (annot.Elements.GetName("/Subtype") is "/Popup" or "/Widget") return false;
            return Resolve(annot.Elements["/AP"]) is PdfDictionary ap
                && DrawsImage(Resolve(ap.Elements["/N"]), new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance), 0);
        }

        /// <summary>
        /// Whether an appearance (a stream, or a dictionary of them by state) holds an image at any
        /// depth. One that cannot be read counts: an extra question costs less than a lost scan.
        /// </summary>
        private static bool DrawsImage(PdfItem? item, HashSet<PdfDictionary> seen, int depth)
        {
            if (item is not PdfDictionary d || !seen.Add(d)) return false;
            if (depth > MaxFormDepth) return true;
            try
            {
                if (d.Stream is null)
                    return d.Elements.Keys.ToList().Any(k => DrawsImage(Resolve(d.Elements[k]), seen, depth + 1));
                if (d.Elements.GetName("/Subtype") == "/Image") return true;

                if (Resolve(d.Elements["/Resources"]) is PdfDictionary res &&
                    Resolve(res.Elements["/XObject"]) is PdfDictionary xo &&
                    xo.Elements.Keys.ToList().Any(k => DrawsImage(Resolve(xo.Elements[k]), seen, depth + 1)))
                    return true;
                return HasInlineImage(d.Stream.UnfilteredValue);
            }
            catch { return true; }
        }

        /// <summary>
        /// A BI operator with its ID after it, as whole tokens. Text that merely contains both is
        /// taken for an image too, which only costs the question.
        /// </summary>
        private static bool HasInlineImage(byte[] content) =>
            Regex.IsMatch(Encoding.Latin1.GetString(content), @"(^|[\s\0])BI[\s\0/].*?[\s\0]ID[\s\0]", RegexOptions.Singleline);
    }
}
