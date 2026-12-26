using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace TDPdf.Services
{
    /// <summary>
    /// Takes pages of one PDF into another together with what the pages need from the document around
    /// them, which importing a page leaves behind: the registration of its form fields and their fonts,
    /// its page label, and the targets of links that name a destination. Every merge, split and extract outside
    /// File > Merge Files (<see cref="PdfMerger"/>) goes through here.
    /// </summary>
    internal static class PdfPageAssembly
    {
        internal sealed record Appended(int Pages, int FieldsRenamed, bool Repaired = false);

        /// <summary>
        /// Appends every page of the PDF at <paramref name="path"/> to <paramref name="target"/>. With
        /// <paramref name="newWorkPath"/> a damaged file is appended from a repaired copy
        /// (<see cref="PdfSourceRepair"/>); without it, or when the repair lost something, it throws. A
        /// file that throws adds no pages.
        /// </summary>
        internal static Appended AppendFile(PdfDocument target, string path, Func<string>? newWorkPath = null)
        {
            if (newWorkPath is null) return AppendFileCore(target, path);
            var result = PdfSourceRepair.Read(path, newWorkPath, p => AppendFileCore(target, p), out string? copy);
            if (copy is null) return result;
            TempFilePolicy.TryDelete(copy);
            return result with { Repaired = true };
        }

        private static Appended AppendFileCore(PdfDocument target, string path)
        {
            // Open twice: Import mode for the pages, read-only for the names.
            using var read = PdfReader.Open(path, PdfDocumentOpenMode.ReadOnly);
            using var import = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            var names = PdfNamedDestinations.BuildMap(read);
            int offset = target.PageCount;
            try
            {
                var result = Append(target, import, Enumerable.Range(0, import.PageCount));
                if (names.Count > 0) PdfNamedDestinations.RewriteLinks(target, offset, names);
                return result;
            }
            catch
            {
                while (target.PageCount > offset) target.Pages.RemoveAt(target.PageCount - 1);
                throw;
            }
        }

        /// <summary>Appends the given pages of <paramref name="import"/> (opened in Import mode).</summary>
        internal static Appended Append(PdfDocument target, PdfDocument import, IEnumerable<int> pages)
        {
            int offset = target.PageCount;
            var labels = PdfPageLabels.Read(import);
            var taken = new List<PdfPageLabels.Label>();
            foreach (int p in pages)
            {
                target.AddPage(import.Pages[p]);
                if (labels is not null) taken.Add(labels[p]);
            }
            PdfSaveNormalizer.ScrubNullContents(target, offset);
            PdfPageLabels.Append(target, offset, labels is null ? null : taken);
            var form = PdfFormMerge.AdoptImportedWidgets(target, offset, import);
            return new Appended(target.PageCount - offset, form.FieldsRenamed);
        }

        /// <summary>A new document holding only the given pages of <paramref name="import"/>, ready to save.</summary>
        internal static PdfDocument Extract(PdfDocument import, IEnumerable<int> pages)
        {
            var part = new PdfDocument();
            Append(part, import, pages);
            PdfFormMerge.DropWidgetsOffPages(part);
            // A signature covers the whole file it was made in, never a part of it.
            PdfSaveNormalizer.ScrubDeadSignatures(part);
            return part;
        }
    }
}
