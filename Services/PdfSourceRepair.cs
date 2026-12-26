using System.IO;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace TDPdf.Services
{
    /// <summary>
    /// Reads a PDF that is only a source of pages (merge, extract, split and the other command-line jobs)
    /// the way opening it does: a file the strict reader refuses is rewritten by PDFium into a working
    /// copy, and the job runs on that. The user's file is never written to.
    /// </summary>
    /// <remarks>
    /// Only the lossless half of the open path is here. Opening can also fall back to pictures of the
    /// pages, and says so; pages turned into pictures in the middle of a merge would go unnoticed.
    /// An encrypted file is never repaired, because the copy would have lost its protection: whatever the
    /// reader said about it (usually that it needs a password) stands.
    /// </remarks>
    internal static class PdfSourceRepair
    {
        /// <summary>
        /// Runs <paramref name="read"/> on <paramref name="path"/>, and once more on a repaired copy when
        /// the file is damaged. The copy is at <paramref name="newWorkPath"/>'s path and stays there for
        /// the caller to delete; its path is <paramref name="repairedPath"/>, null when none was needed.
        /// A file that cannot be repaired either throws the reader's first error, and one that lost
        /// something on the way (<see cref="PdfRepairLoss"/>) a <see cref="PdfContentLostException"/>.
        /// </summary>
        internal static T Read<T>(string path, Func<string> newWorkPath, Func<string, T> read, out string? repairedPath)
        {
            repairedPath = null;
            try { return read(path); }
            catch (Exception ex) when (IsDamage(ex) && !PdfEncryptionScan.SourceMayBeProtected(path))
            {
                string copy = newWorkPath();
                bool ours = !File.Exists(copy);
                try
                {
                    if (PdfiumInterop.TryPdfiumRepair(path, copy, refuseProtected: true))
                    {
                        if (PdfRepairLoss.Find(path, copy) is { } lost) throw new PdfContentLostException(lost, ex);
                        T result = read(copy);
                        repairedPath = copy;
                        return result;
                    }
                }
                catch (PdfContentLostException)
                {
                    if (ours) TempFilePolicy.TryDelete(copy);
                    throw;
                }
                catch (Exception again) when (again is not OperationCanceledException) { /* the first error says more */ }
                if (ours) TempFilePolicy.TryDelete(copy);
                throw;
            }
        }

        internal enum RepairOutcome { Repaired, Protected, Failed }

        /// <summary>
        /// Writes a repaired copy of <paramref name="path"/> for a caller that only takes pages from it.
        /// Nothing is written for a file that is, or may be, protected.
        /// </summary>
        internal static RepairOutcome RepairCopy(string path, string destPath)
        {
            if (PdfEncryptionScan.SourceMayBeProtected(path)) return RepairOutcome.Protected;
            return PdfiumInterop.TryPdfiumRepair(path, destPath, refuseProtected: true) ? RepairOutcome.Repaired : RepairOutcome.Failed;
        }

        /// <summary>Opens the PDF, repaired if need be. See <see cref="Read"/>.</summary>
        internal static PdfDocument Open(string path, PdfDocumentOpenMode mode, Func<string> newWorkPath, out string? repairedPath) =>
            Read(path, newWorkPath, p => PdfReader.Open(p, mode), out repairedPath);

        /// <summary>
        /// False for an error a repair has no business answering: a password that is missing, a file that
        /// is not there or not ours to read, a cancelled job.
        /// </summary>
        internal static bool IsDamage(Exception ex) =>
            ex is not (OperationCanceledException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
            && !IsPassword(ex);

        /// <summary>True when the reader's error is about a password or protection.</summary>
        internal static bool IsPassword(Exception ex) =>
            ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("protected", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("encrypted", StringComparison.OrdinalIgnoreCase);
    }
}
