using System.IO;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;
using Docnet.Core.Readers;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using PdfSharpCore.Pdf.Security;
using TDPdf.Diagnostics;

using DrawingBitmap = System.Drawing.Bitmap;
using DrawingRectangle = System.Drawing.Rectangle;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace TDPdf.Services
{
    internal sealed class PdfDocumentService
    {
        public Task<PdfOpenResult> OpenAsync(string path, string? password, CancellationToken cancellationToken)
        {
            return Task.Run(() => OpenCore(path, password, cancellationToken), cancellationToken);
        }

        public Task SaveAsync(Action saveAction, CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                saveAction();
                cancellationToken.ThrowIfCancellationRequested();
            }, cancellationToken);
        }

        /// <summary>
        /// Serializes to a sibling temp file and only then moves it into place, so a failure while
        /// writing cannot damage the file the user already has.
        /// </summary>
        /// <remarks>
        /// SAVING STRAIGHT OVER THE DESTINATION IS THE BUG THIS EXISTS TO PREVENT. PdfSharpCore
        /// serializes incrementally into the destination stream, so an exception part-way through —
        /// exactly the #106 class of failure that <c>RunSaveWithRecoveryAsync</c> retries — left the
        /// user's own document truncated, and the retry then ran over the damaged file. The window
        /// is small but the loss is total and silent: the only copy of the document is the one being
        /// written over.
        ///
        /// The temp file is a SIBLING of the destination, not one in %TEMP%, for two reasons: the
        /// move has to stay on one volume to be atomic, and a document big enough to matter should
        /// not be written twice across a network share or a different disk.
        ///
        /// <see cref="File.Replace(string,string,string)"/> is preferred when the destination
        /// exists because it keeps the original file's identity — ACLs, and the alternate data
        /// streams that carry the Mark of the Web. It is not universally supported (some SMB shares
        /// and cloud-sync folders refuse it), so a refusal falls back to a plain overwrite from a
        /// file that is by then complete and closed.
        /// </remarks>
        public Task SaveAtomicAsync(Action<string> saveToPath, string destinationPath, CancellationToken cancellationToken)
        {
            return Task.Run(() => WriteAtomic(saveToPath, destinationPath, cancellationToken), cancellationToken);
        }

        /// <summary>The synchronous body of <see cref="SaveAtomicAsync"/>, for callers already off the UI thread.</summary>
        /// <remarks>
        /// Lives in <see cref="AtomicFileWriter"/> so tests/PdfCore can drive its failure paths. If the
        /// overwrite fallback fails part-way, the complete staged copy is kept beside the destination
        /// and <see cref="SaveRecoveredException"/> names it.
        /// </remarks>
        private static void WriteAtomic(Action<string> saveToPath, string destinationPath, CancellationToken cancellationToken)
            => AtomicFileWriter.Write(saveToPath, destinationPath, cancellationToken);

        public Task<PdfDocument> OpenPdfSharpAsync(string path, PdfDocumentOpenMode mode, CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var document = PdfReader.Open(path, mode);
                cancellationToken.ThrowIfCancellationRequested();
                return document;
            }, cancellationToken);
        }

        public Task SaveFlattenedAsync(string sourcePath, string destinationPath, IReadOnlyList<PdfPageSize> pageSizes, CancellationToken cancellationToken, Action<int, int>? progress = null, double fixedDpi = 0)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                int pageCount = pageSizes.Count;
                progress?.Invoke(1, pageCount);   // visible from the first page, before any raster work
                int started = 0;

                // #366: which pages were ALREADY a JPEG scan, and so lose nothing by going back out
                // as one. Read once, here, before any of the parallel work starts: PdfPig opens the
                // whole document and the answer must not change under the loop, so the array is
                // written on this thread and only READ inside it. A file PdfPig cannot open comes
                // back all-false, which is the old, lossless behaviour.
                bool[] jpegHints = PdfPageImageEncoder.ReadJpegPageHints(sourcePath, pageCount);
                // Upstream #462: each page keeps its own resolution (150 floor, 600 ceiling, pixel-capped).
                double[] pageDpis = FlattenResolution.ReadPageDpis(sourcePath, [.. pageSizes.Select(p => (p.WidthPoint, p.HeightPoint))], fixedDpi);

                // Rasterize pages across CPU cores. Docnet/PDFium (pdfium.dll) is NOT
                // thread-safe, so the page render is serialized behind a lock; the
                // CPU-bound encode runs in parallel. Each page's encoded bytes are
                // stored by index so the PDF can be assembled in order. Nothing in the
                // loop touches PdfSharpCore — that all happens on the single-threaded
                // assembly pass below.
                var encodedPages = new EncodedPageImage?[pageCount];
                var docGate = new object();
                var po = new ParallelOptions
                {
                    // At most four pages in flight: a page can now be up to 60 MP (600 DPI scans), so
                    // one raster per core could reach gigabytes on a many-core machine.
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4),
                    CancellationToken = cancellationToken,
                };

                Parallel.For(0, pageCount, po, i =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    progress?.Invoke(Math.Min(pageCount, Interlocked.Increment(ref started)), pageCount);

                    // Per-page pixel dimensions at this page's own DPI, sized to the page box.
                    double dpi = pageDpis[i];
                    int pw = Math.Max(1, (int)(pageSizes[i].WidthPoint * dpi / 72.0));
                    int ph = Math.Max(1, (int)(pageSizes[i].HeightPoint * dpi / 72.0));
                    // PageDimensions requires dimOne <= dimTwo (short-edge, long-edge).
                    int dimMin = Math.Min(pw, ph);
                    int dimMax = Math.Max(pw, ph);

                    byte[]? bgra; int rw, rh;
                    lock (docGate)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var pageDocReader = DocLib.Instance.GetDocReader(sourcePath, new PageDimensions(dimMin, dimMax));
                        using var pageReader = pageDocReader.GetPageReader(i);
                        rw = pageReader.GetPageWidth();
                        rh = pageReader.GetPageHeight();
                        // #141: with annotations — a flatten builds a NEW document out of these pixels,
                        // so anything Docnet's flag-0 GetImage leaves out (the file's own sticky notes,
                        // highlights, stamps, and filled form values) was silently dropped from the
                        // output. Falls back to the old raster if PDFium can't take the direct path.
                        // Rendered as for print: a flattened copy is the page as it would print, so
                        // screen-only annotations and buttons stay out and print-only ones go in.
                        bgra = PageRaster.RenderBgra(pageReader, sourcePath, i, rw, rh, forPrint: true);
                    }

                    if (bgra == null || bgra.Length == 0 || rw <= 0 || rh <= 0) return;

                    // Encoding happens outside the lock so it parallelizes. Three routes, in
                    // descending order of how much they save:
                    //
                    //   #323 — a page whose every pixel is pure black or pure white packs to 1 bit
                    //   with NO loss at all, typically 20x smaller than the 24-bit RGB below. It is
                    //   checked first because it beats JPEG on size and fidelity at once, and it
                    //   needs no source hint: the rendered pixels themselves are the proof.
                    //
                    //   #366 — a page that was already a JPEG scan goes back out as a JPEG. Gated
                    //   on the source hint, because JPEG-ing a page of text or line art puts
                    //   permanent ringing around every glyph to save space on the one kind of page
                    //   that was not large to begin with.
                    //
                    //   Otherwise the original lossless path: PNG in, 24-bit RGB FlateDecode out.
                    var bitonal = PdfPageImageEncoder.TryEncodeBitonal(bgra, rw, rh);
                    if (bitonal != null)
                        encodedPages[i] = bitonal;
                    else if (jpegHints[i])
                        encodedPages[i] = PdfPageImageEncoder.EncodeJpeg(bgra, rw, rh);
                    else
                        encodedPages[i] = new EncodedPageImage(
                            EncodeBgraToPng(bgra, rw, rh), PageImageEncoding.Png, rw, rh);
                });

                cancellationToken.ThrowIfCancellationRequested();

                // Assemble the output PDF in page order (PdfSharpCore is single-threaded).
                using (var outDoc = new PdfDocument())
                {
                    for (int i = 0; i < pageCount; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var encoded = encodedPages[i];
                        if (encoded == null) continue;

                        var newPage = outDoc.AddPage();
                        newPage.Width = pageSizes[i].WidthPoint;
                        newPage.Height = pageSizes[i].HeightPoint;
                        PdfPageImageEncoder.PaintFullPage(
                            outDoc, newPage, encoded, newPage.Width.Point, newPage.Height.Point);
                    }

                    // Same reason as SaveAtomicAsync: Save As Flattened can be pointed at a file that
                    // already exists, and the user answered an overwrite prompt about a file they
                    // still have — not about one this may truncate on the way out.
                    WriteAtomic(outDoc.Save, destinationPath, cancellationToken);
                }
            }, cancellationToken);
        }

        /// <summary>
        /// Renders the sidebar thumbnails for just the given pages, in the order given, off the UI
        /// thread. One document open serves the whole batch. A page that fails to render comes back
        /// null (the sidebar shows its placeholder and asks again when the entry is next shown); the
        /// call itself only throws if the file cannot be opened or the token is cancelled. Every
        /// PDFium call goes through Docnet's own lock, so this serializes with the viewer's renders.
        /// </summary>
        public Task<BitmapSource?[]> RenderThumbnailsAsync(string path, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var thumbnails = new BitmapSource?[pageIndices.Count];
                using (var docReader = DocLib.Instance.GetDocReader(path, new PageDimensions(256, 256)))
                {
                    for (int i = 0; i < pageIndices.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        thumbnails[i] = RenderPageBitmap(docReader, pageIndices[i]);
                    }
                }
                return thumbnails;
            }, cancellationToken);
        }

        /// <summary>
        /// Side of the square bounding box, in WPF DIPs at layout scale 1, that a page is
        /// rasterized into for on-screen display. PDFium maps the page's LONGEST side to this and
        /// scales the other proportionally, so the resulting tile is NOT the page at its natural
        /// size: it is <c>RenderBoxDip * 72/96 / longestSideInPoints</c> times natural (~1.37x for
        /// A4, ~1.45x for US Letter). <c>MainWindow.DisplayZoomFactor</c> is that ratio, and is
        /// what converts the user-facing zoom into the layout scale applied to this tile.
        /// </summary>
        internal const int RenderBoxDip = 1536;

        public Task<PdfRenderResult> RenderPageAsync(string path, int pageIndex, int dpiX, CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                int safeDpiX = Math.Max(1, dpiX);
                double renderScale = safeDpiX / 96.0;
                int renderMax = Math.Max(1, (int)Math.Round(RenderBoxDip * renderScale));
                using (var docReader = DocLib.Instance.GetDocReader(path, new PageDimensions(renderMax, renderMax)))
                using (var pageReader = docReader.GetPageReader(pageIndex))
                {
                    int width = pageReader.GetPageWidth();
                    int height = pageReader.GetPageHeight();
                    // #141: with annotations, so the viewer shows the markup the file carries the way
                    // Firefox and SumatraPDF do. White background matches the page's white Border.
                    //
                    // Form fields excluded (upstream KillerPDF 1.7.2): this is the PRIMARY tile, the
                    // one surface MainWindow.RenderFormFields covers with live WPF TextBox/ComboBox/
                    // check/radio overlays. Those overlays sit on a partly transparent field fill, so
                    // a baked field appearance underneath showed through as a second, slightly offset
                    // copy of the same text. The secondary tiles and the Continuous strip get NO
                    // overlays in TDPdf, so they deliberately keep their fields baked — see the
                    // includeFormFields docs on RenderPageWithAnnotations.
                    var rawBytes = PageRaster.RenderBgra(pageReader, path, pageIndex, width, height,
                                       includeFormFields: false);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (width <= 0 || height <= 0 || rawBytes == null || rawBytes.Length == 0)
                    {
                        return new PdfRenderResult(null, width, height, 0, 0);
                    }

                    // Round DIP dims once and derive bitmap DPI from them so the displayed
                    // canvas width is exactly dipW/dipH DIPs. Without this, PDFium's per-zoom
                    // pixel-rounding makes pixel/renderScale drift by ±1 DIP between zoom
                    // levels and placed annotations creep on every re-render.
                    int dipW = Math.Max(1, (int)Math.Round(width / renderScale));
                    int dipH = Math.Max(1, (int)Math.Round(height / renderScale));
                    double bitmapDpiX = 96.0 * width / dipW;
                    double bitmapDpiY = 96.0 * height / dipH;

                    var bitmap = PageRaster.ToFrozenBitmap(rawBytes, width, height, bitmapDpiX, bitmapDpiY);
                    return new PdfRenderResult(bitmap, width, height, dipW, dipH);
                }
            }, cancellationToken);
        }

        private static PdfOpenResult OpenCore(string path, string? password, CancellationToken cancellationToken)
        {
            PdfDocument? document = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (password is null)
                {
                    try
                    {
                        document = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
                        PreloadDocnet(path, cancellationToken);
                        // A file encrypted with an EMPTY user password opens without a prompt but is
                        // still protected, so the trailer scan is the only reliable signal here.
                        return new PdfOpenResult(document, path, path, false,
                            wasProtected: FileHasEncryption(path),
                            protection: ReapplicableProtection(document));
                    }
                    catch (Exception ex) when (IsOwnerPasswordException(ex))
                    {
                        document?.Close();
                        document = null;

                        // An EMPTY user password opens the file while the owner password still forbids
                        // modification. Preferred outcome (unchanged): reopen through PdfSharpCore's
                        // ReadOnly parser so the restriction is honoured and the UI can say so.
                        //
                        // Upstream v1.7.1: that retry is NOT safe on a malformed linearized file — it
                        // reaches a broken hint table and throws an array-index error. Because the
                        // throw happens INSIDE this catch clause, the sibling catch clauses of the same
                        // try cannot see it: the exception escaped OpenCore entirely, the raster
                        // recovery net never ran, and the user got "Failed to open PDF". Contain it
                        // here so the same fallbacks every other parse failure gets still apply.
                        try
                        {
                            document = PdfReader.Open(path, PdfDocumentOpenMode.ReadOnly);
                            PreloadDocnet(path, cancellationToken);
                            return new PdfOpenResult(document, path, path, true, wasProtected: true);
                        }
                        catch (OperationCanceledException)
                        {
                            document?.Close();
                            document = null;   // already closed; keep the outer handler off it
                            throw;
                        }
                        catch
                        {
                            document?.Close();
                            document = null;
                        }

                        // PDFium's tolerant parser can rewrite the file, repairing the tables
                        // PdfSharpCore choked on. That copy is necessarily DECRYPTED, so it is reported
                        // as editable rather than read-only — see TryOpenViaPdfiumRepair.
                        PdfOpenResult? unlocked = TryOpenViaPdfiumRepair(path, ownerRestricted: true, cancellationToken);
                        if (unlocked is not null)
                            return unlocked;

                        // Last resort, same as any other unparseable file: rasterize through PDFium.
                        PdfOpenResult? rasterized = TryRecoverByRaster(path, ex, cancellationToken);
                        if (rasterized is not null)
                            return rasterized;

                        throw;   // nothing worked - surface the original owner-password error
                    }
                    catch (Exception ex) when (!IsPasswordException(ex))
                    {
                        // PdfSharpCore is a strict parser and rejects files
                        // that PDFium can still render — typically scanner /
                        // MFP output with minor spec deviations. Rather than
                        // hard-failing with "not a valid PDF document", try to
                        // recover through PDFium. Re-throw the original error if
                        // PDFium can't read it either (genuinely corrupt / not a PDF).
                        document?.Close();
                        document = null;

                        // Lossless first (upstream KillerPDF #406): PDFium's tolerant parser
                        // rebuilds a damaged cross-reference table — an undersized /Size, bad
                        // offsets — and rewrites a well-formed copy, keeping text, vectors and
                        // fonts. This used to be offered only to owner-restricted files, so a
                        // merely malformed one went straight to the raster net below and lost
                        // its text layer when nothing but its bookkeeping was wrong.
                        PdfOpenResult? repaired = TryOpenViaPdfiumRepair(path, ownerRestricted: false, cancellationToken);
                        if (repaired is not null)
                            return repaired;

                        // Lossy last resort: rasterize every page through PDFium into a fresh,
                        // well-formed document the user can view, print and annotate.
                        PdfOpenResult? recovered = TryRecoverByRaster(path, ex, cancellationToken);
                        if (recovered is not null)
                            return recovered;
                        throw;
                    }
                }

                // Upstream #470: a file whose USER password forbids editing used to dead-end here
                // (the reader demanded the owner password, and the prompt only ever asks for one).
                // TDPdf does not gate editing on /P, so a user-password open decrypts a working copy
                // like any other; the protection travels on the result and is written back on save.
                document = PdfReader.OpenAllowingUserPassword(path, password ?? string.Empty);
                PdfProtection? protection = ReapplicableProtection(document);
                var tempDec = TempFilePolicy.NewPath("dec");
                document.Save(tempDec);
                document.Close();
                document = PdfReader.Open(tempDec, PdfDocumentOpenMode.Modify);
                PreloadDocnet(tempDec, cancellationToken);
                // The working copy is DECRYPTED, and PdfSharpCore writes no /Encrypt unless a
                // password is set on the document. When the original protection can be reproduced
                // (protection != null) the save paths re-apply it; when it cannot, every
                // save of this session is unprotected and WasProtected lets the UI say so.
                return new PdfOpenResult(document, path, tempDec, false, wasProtected: true, protection: protection);
            }
            catch
            {
                document?.Close();
                throw;
            }
        }

        /// <summary>
        /// True if the PDF file has an /Encrypt entry in a trailer or cross-reference stream
        /// dictionary. See <see cref="PdfEncryptionScan"/>. Shared with the batch/CLI resave harness —
        /// see <c>BatchMode.BatchResaveOne</c>.
        /// </summary>
        internal static bool FileHasEncryption(string path) => PdfEncryptionScan.FileHasEncryption(path);

        /// <summary>
        /// The protection to write back on save, or null if the document was not encrypted or its
        /// user password could not be established (an AES-256 file opened with its owner password).
        /// </summary>
        private static PdfProtection? ReapplicableProtection(PdfDocument document)
        {
            PdfProtection? p = document.OriginalProtection;
            return p is { CanReapply: true } ? p : null;
        }

        // Heuristic: does this look like a password / encryption failure
        // (which the caller handles by prompting) rather than a malformed
        // file (which we try to recover by rasterizing)?
        private static bool IsPasswordException(Exception ex) =>
            ex.Message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("protected", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("encrypted", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Opens a file that PdfSharpCore cannot parse, by way of a PDFium-rewritten working copy in
        /// %TEMP% (<see cref="PdfiumInterop.TryPdfiumRepair"/> — <c>FPDF_SaveWithVersion</c> with
        /// <c>FPDF_REMOVE_SECURITY</c>, the same path CLI <c>--decrypt</c> and the post-save xref
        /// repair use). Unlike the raster fallback this is lossless: text stays selectable.
        /// </summary>
        /// <param name="path">The file the user opened.</param>
        /// <param name="ownerRestricted">
        /// True when PdfSharpCore refused the file over its owner password; false when it simply
        /// could not parse it (upstream KillerPDF #406 — a damaged xref, an undersized /Size).
        /// </param>
        /// <param name="cancellationToken">Cancels the open.</param>
        /// <remarks>
        /// The rewritten copy carries no <c>/Encrypt</c>, so the document really is editable and is
        /// reported that way — <c>OpenedReadOnly: false</c>. Claiming read-only here would be a lie the
        /// save path would immediately contradict. For an owner-restricted source <c>WasProtected</c>
        /// and <c>RestrictionsRemoved</c> are both true so the UI can say the protection is gone
        /// rather than dropping it silently; for a merely malformed one they are true only if the
        /// source carried an <c>/Encrypt</c> entry, which the rewrite has just removed.
        /// <c>RepairedByPdfium</c> is set either way, and <c>RecoveredFromRaster</c> never is — the
        /// pages are the source's own content, not pictures of it.
        /// Returns <c>null</c> — never throws, except on cancellation — when PDFium cannot help either,
        /// leaving the caller to try the raster net and then surface the original error.
        /// </remarks>
        private static PdfOpenResult? TryOpenViaPdfiumRepair(string path, bool ownerRestricted,
                                                             CancellationToken cancellationToken)
        {
            string repairedPath = TempFilePolicy.NewPath(ownerRestricted ? "unlock" : "repair");
            PdfDocument? document = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!PdfiumInterop.TryPdfiumRepair(path, repairedPath))
                {
                    TryDeleteQuiet(repairedPath);
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();
                document = PdfReader.Open(repairedPath, PdfDocumentOpenMode.Modify);
                PreloadDocnet(repairedPath, cancellationToken);

                Telemetry.TrackEvent(ownerRestricted ? "File.OpenUnlockedByPdfium" : "File.OpenRepairedByPdfium");

                // The careful scan: a damaged file can keep /Encrypt where the quick one does not look, and the
                // copy has lost the protection either way, so the save has to say so.
                bool wasProtected = ownerRestricted || PdfEncryptionScan.SourceMayBeProtected(path);
                return new PdfOpenResult(document, path, repairedPath, openedReadOnly: false,
                    wasProtected: wasProtected, restrictionsRemoved: wasProtected,
                    repairedByPdfium: true);
            }
            catch (OperationCanceledException)
            {
                document?.Close();
                TryDeleteQuiet(repairedPath);
                throw;
            }
            catch
            {
                document?.Close();
                TryDeleteQuiet(repairedPath);
                return null;
            }
        }

        /// <summary>
        /// Last-resort open path: PDFium reads the file and we re-emit each
        /// page as a 150-DPI image inside a new PdfSharpCore document. Returns
        /// <c>null</c> (so the caller re-throws the original parse error) when
        /// PDFium also fails to read the file.
        /// </summary>
        private static PdfOpenResult? TryRecoverByRaster(string path, Exception originalError, CancellationToken cancellationToken)
        {
            string? tempPath = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                const double dpi = 150.0;
                double scale = dpi / 72.0;

                tempPath = TempFilePolicy.NewPath("recover");

                using (var outDoc = new PdfDocument())
                using (var docReader = DocLib.Instance.GetDocReader(path, new PageDimensions(scale)))
                {
                    int pageCount = docReader.GetPageCount();
                    if (pageCount <= 0)
                        return null;

                    // #366: same source-hint gate as Save Flattened. Very often all-false here —
                    // PdfSharpCore already refused this file, so PdfPig frequently will too — and
                    // all-false is exactly the old behaviour, so the recovery is never made worse
                    // by asking.
                    bool[] jpegHints = PdfPageImageEncoder.ReadJpegPageHints(path, pageCount);

                    for (int i = 0; i < pageCount; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using (var pageReader = docReader.GetPageReader(i))
                        {
                            int pw = pageReader.GetPageWidth();
                            int ph = pageReader.GetPageHeight();
                            // #141: with annotations — this rebuilds the document from its pixels, so
                            // markup the source carried must survive the recovery.
                            var bgra = PageRaster.RenderBgra(pageReader, path, i, pw, ph);
                            if (bgra == null || bgra.Length == 0 || pw <= 0 || ph <= 0)
                                continue;

                            var encoded = jpegHints[i]
                                ? PdfPageImageEncoder.EncodeJpeg(bgra, pw, ph)
                                : new EncodedPageImage(EncodeBgraToPng(bgra, pw, ph),
                                                       PageImageEncoding.Png, pw, ph);

                            var newPage = outDoc.AddPage();
                            newPage.Width = pw / scale;   // px -> points
                            newPage.Height = ph / scale;
                            PdfPageImageEncoder.PaintFullPage(
                                outDoc, newPage, encoded, newPage.Width.Point, newPage.Height.Point);
                        }
                    }

                    if (outDoc.PageCount == 0)
                        return null;

                    outDoc.Save(tempPath);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var document = PdfReader.Open(tempPath, PdfDocumentOpenMode.Modify);
                PreloadDocnet(tempPath, cancellationToken);

                Telemetry.TrackEvent("File.OpenRecovered", new Dictionary<string, string>
                {
                    ["OriginalError"] = originalError.GetType().Name,
                    ["PageCount"]     = document.PageCount.ToString(),
                });

                return new PdfOpenResult(document, path, tempPath, openedReadOnly: false,
                    recoveredFromRaster: true, wasProtected: FileHasEncryption(path));
            }
            catch (OperationCanceledException)
            {
                TryDeleteQuiet(tempPath);
                throw;
            }
            catch
            {
                // PDFium couldn't read it either — clean up and let the
                // caller surface the original "not a valid PDF" error.
                TryDeleteQuiet(tempPath);
                return null;
            }
        }

        private static void TryDeleteQuiet(string? file)
        {
            if (string.IsNullOrEmpty(file)) return;
            try { if (File.Exists(file)) File.Delete(file); }
            catch { /* best-effort temp cleanup */ }
        }

        private static void PreloadDocnet(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (DocLib.Instance.GetDocReader(path, new PageDimensions(256, 256)))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        /// <summary>
        /// Renders one sidebar thumbnail from an already-open reader.
        /// </summary>
        /// <remarks>
        /// NOT annotation-aware, deliberately (#141) — the one rasterize in the app that still uses
        /// the plain flag-0 <c>GetImage()</c> apart from OCR. <see cref="RenderThumbnailsAsync"/>
        /// renders a small batch of the pages that are on screen, reusing a single reader.
        /// Routing it through <c>PdfiumInterop.RenderPageWithAnnotations</c> would add one
        /// <c>FPDF_LoadDocument</c> plus a form-fill environment init/teardown per page — each
        /// taking <c>PdfiumLock</c> and so contending with the foreground page render — for
        /// file-carried markup on a 256 px thumbnail, where it is barely legible. Markup added in
        /// this session is drawn over the thumbnail by the sidebar itself (it lives in WPF
        /// overlays, not in the file), so do not "fix" the inconsistency with the other rasterize
        /// sites.
        /// </remarks>
        private static BitmapSource? RenderPageBitmap(IDocReader docReader, int pageIndex)
        {
            try
            {
                using (var pageReader = docReader.GetPageReader(pageIndex))
                {
                    int width = pageReader.GetPageWidth();
                    int height = pageReader.GetPageHeight();
                    var pixels = pageReader.GetImage();
                    // Display-only: a thumbnail is shown on the monitor, so it takes the monitor's
                    // profile like the page does. A no-op on an sRGB monitor.
                    DisplayColor.Apply(pixels, width, height);
                    return PageRaster.ToFrozenBitmap(pixels, width, height, 96, 96);
                }
            }
            catch
            {
                return null;
            }
        }


        /// <summary>
        /// Composites a straight-alpha BGRA buffer over opaque white, in place.
        /// </summary>
        /// <remarks>
        /// PDFium leaves every unpainted background pixel at BGRA 0,0,0,0. Handing that
        /// straight to an encoder means JPEG (which has no alpha channel) renders the
        /// background solid BLACK, while PNG and the flatten path carry a needless
        /// full-page alpha channel that PdfSharpCore re-emits as an /SMask.
        ///
        /// PDFium's ARGB buffers are non-premultiplied, so this is plain source-over
        /// against white: out = src * a + 255 * (1 - a), evaluated in fixed point as
        /// (src * a + 255 * (255 - a) + 127) / 255. That is exact at both ends
        /// (a = 0 -> white, a = 255 -> src) and correct for the partial coverage in
        /// between, so it stays right even where a "replace fully transparent pixels"
        /// shortcut would leave anti-aliased edges dark.
        ///
        /// Every pixel ends fully opaque, so callers can hand the same buffer to a
        /// 32-bit alpha-free pixel format (GDI+ Format32bppRgb, WPF Bgr32) and get an
        /// image with no alpha channel at all. Done in place with no second buffer:
        /// a full-page raster is ~100 MB at 1200 dpi.
        /// </remarks>
        internal static void CompositeBgraOverWhite(byte[] bgra)
        {
            for (int i = 0; i + 3 < bgra.Length; i += 4)
            {
                byte a = bgra[i + 3];
                if (a == 255) continue;          // already opaque - the common case
                if (a == 0)
                {
                    bgra[i] = 255; bgra[i + 1] = 255; bgra[i + 2] = 255; bgra[i + 3] = 255;
                    continue;
                }
                int inv = 255 - a;
                bgra[i]     = (byte)((bgra[i]     * a + 255 * inv + 127) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 255 * inv + 127) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 255 * inv + 127) / 255);
                bgra[i + 3] = 255;
            }
        }

        // Encodes a PDFium BGRA page raster to PNG. The buffer is composited over white
        // first and written through Format32bppRgb (same 4-byte layout, alpha ignored),
        // so GDI+ emits a 24-bit PNG with no alpha channel. Mutates <paramref name="bgra"/>.
        private static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
        {
            CompositeBgraOverWhite(bgra);

            using (var bitmap = new DrawingBitmap(width, height, PixelFormat.Format32bppRgb))
            {
                var rect = new DrawingRectangle(0, 0, width, height);
                var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    Marshal.Copy(bgra, 0, data.Scan0, Math.Min(bgra.Length, Math.Abs(data.Stride) * height));
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }

                using (var stream = new MemoryStream())
                {
                    bitmap.Save(stream, ImageFormat.Png);
                    return stream.ToArray();
                }
            }
        }

        internal static bool IsOwnerPasswordException(Exception ex) =>
            ex.Message.IndexOf("owner", StringComparison.OrdinalIgnoreCase) >= 0 &&
            ex.Message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Heuristic for the broken cross-reference / "Unexpected token 'xref'" errors that
        /// PdfSharpCore can throw when it re-saves or re-opens an encrypted (owner-restricted
        /// RC4) PDF after modification — e.g. rotating pages. The save/reload path uses this to
        /// decide when to fall back to a PDFium-based lossless repair.
        /// </summary>
        internal static bool IsXRefException(Exception ex) =>
            ex.Message.IndexOf("xref", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("cross-reference", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("trailer", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("startxref", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("Unexpected token", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("Invalid PDF file", StringComparison.OrdinalIgnoreCase) >= 0 ||
            // #106: "Cannot retrieve stream length." — a stream whose /Length is indirect or broken;
            // "File streams are not yet implemented" — an embedded file stream PdfSharpCore can't
            // round-trip. Both are recoverable by piping the source through the PDFium repair path,
            // which rebuilds clean stream structures. Used at save time as well as reopen time.
            ex.Message.IndexOf("stream length", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("File streams are not yet implemented", StringComparison.OrdinalIgnoreCase) >= 0;

        // Direct pdfium.dll calls (the lossless repair / encryption strip, and the
        // annotation-aware page renderer) live in Services/PdfiumInterop.cs — one home, one lock.
    }

    internal sealed class PdfOpenResult
    {
        public PdfOpenResult(PdfDocument document, string displayPath, string workingPath, bool openedReadOnly,
            bool recoveredFromRaster = false, bool wasProtected = false, bool restrictionsRemoved = false,
            bool repairedByPdfium = false, PdfProtection? protection = null)
        {
            Protection = protection;
            Document = document;
            DisplayPath = displayPath;
            WorkingPath = workingPath;
            OpenedReadOnly = openedReadOnly;
            RecoveredFromRaster = recoveredFromRaster;
            WasProtected = wasProtected;
            RestrictionsRemoved = restrictionsRemoved;
            RepairedByPdfium = repairedByPdfium;
        }

        public PdfDocument Document { get; }
        public string DisplayPath { get; }
        public string WorkingPath { get; }
        public bool OpenedReadOnly { get; }

        /// <summary>
        /// True when the original file could not be parsed by PdfSharpCore
        /// and was recovered by rasterizing each page through PDFium into a
        /// fresh, well-formed document. The pages are images (no selectable
        /// text); the original vector content is not preserved.
        /// </summary>
        public bool RecoveredFromRaster { get; }

        /// <summary>
        /// True when the source file was encrypted: it needed a password to open, it refused
        /// Modify mode because of owner restrictions, or it carries an /Encrypt trailer entry with
        /// an empty user password. TDPdf always rewrites through PdfSharpCore, which cannot
        /// re-encrypt, so any save of such a document produces an UNPROTECTED file — the UI uses
        /// this to say so, and to offer File ▸ Remove Password.
        /// </summary>
        public bool WasProtected { get; }

        /// <summary>
        /// True when an owner-restricted file that PdfSharpCore could not parse was opened through a
        /// PDFium-rewritten, decrypted working copy. The document IS editable — never report it as
        /// read-only — but the restriction the source carried is gone, so the UI says so on open.
        /// Lossless, unlike <see cref="RecoveredFromRaster"/>: the text layer survives.
        /// </summary>
        public bool RestrictionsRemoved { get; }

        /// <summary>
        /// True when PdfSharpCore could not parse the original and the document was opened from a
        /// PDFium-rewritten copy instead (upstream KillerPDF #406). Lossless — the text layer, vectors
        /// and fonts are the source's own — so it must never be reported as rasterized; the UI only
        /// says the file was repaired.
        /// </summary>
        public bool RepairedByPdfium { get; }

        /// <summary>
        /// The encryption of the source (user password, permissions, strength), when it can be written
        /// back. Null for an unencrypted file, and for a protected one whose protection cannot be
        /// reproduced (a PDFium-repaired or rasterized copy): those saves are unprotected and the UI
        /// says so, exactly as before.
        /// </summary>
        public PdfProtection? Protection { get; }
    }

    internal sealed class PdfPageSize
    {
        public PdfPageSize(double widthPoint, double heightPoint)
        {
            WidthPoint = widthPoint;
            HeightPoint = heightPoint;
        }

        public double WidthPoint { get; }
        public double HeightPoint { get; }
    }

    internal sealed class PdfRenderResult
    {
        public PdfRenderResult(BitmapSource? bitmap, int width, int height, int dipWidth, int dipHeight)
        {
            Bitmap = bitmap;
            Width = width;
            Height = height;
            DipWidth = dipWidth;
            DipHeight = dipHeight;
        }

        public BitmapSource? Bitmap { get; }
        public int Width { get; }
        public int Height { get; }
        public int DipWidth { get; }
        public int DipHeight { get; }
    }
}
