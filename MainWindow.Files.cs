// MainWindow — file operations and the file toolbar.
// Open / save / save-as / save-flattened / merge / split and the toolbar buttons that
// drive them. Both regions extracted verbatim from MainWindow.xaml.cs, in source order.

using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;
using TDPdf.Diagnostics;
using TDPdf.Services;
using Microsoft.Win32;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace TDPdf
{
    public partial class MainWindow : Window
    {
        // ============================================================
        // File operations
        // ============================================================

        // While a multi-file open is running, a file that will not open is recorded here instead of
        // getting a dialog of its own, so the whole batch is reported once at the end (Open_Click).
        private List<(string Name, string Reason)>? _openFailureSink;

        private bool TryRecordOpenFailure(string path, Exception ex)
        {
            if (_openFailureSink is null) return false;
            _openFailureSink.Add((System.IO.Path.GetFileName(path), ex.Message));
            return true;
        }

        private async Task OpenFileAsync(string path)
        {
            _openCancellationTokenSource?.Cancel();
            _renderCancellationTokenSource?.Cancel();
            _openCancellationTokenSource?.Dispose();
            _openCancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _openCancellationTokenSource.Token;

            SetFileOperationBusy(true, $"Opening {System.IO.Path.GetFileName(path)}...");
            var openOp = Telemetry.StartOperation("OpenFile");
            try
            {
                var result = await OpenFileCoreAsync(path, null, cancellationToken);
                await FinishOpenFileAsync(result, cancellationToken);
                openOp.With("Recovered", result.RecoveredFromRaster ? "true" : "false");
                openOp.With("Repaired", result.RepairedByPdfium ? "true" : "false");
            }
            catch (OperationCanceledException)
            {
                openOp.With("Canceled", "true");
                SetStatus("Open canceled");
            }
            catch (Exception ex) when (IsPasswordException(ex))
            {
                SetFileOperationBusy(false);
                string? pw = PromptForPassword(path);
                if (pw is null)
                {
                    openOp.With("Canceled", "true");
                    SetStatus("Open canceled");
                    return;
                }
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        SetStatus("Open canceled");
                        return;
                    }
                    SetFileOperationBusy(true, $"Opening {System.IO.Path.GetFileName(path)}...");
                    _openCancellationTokenSource?.Dispose();
                    _openCancellationTokenSource = new CancellationTokenSource();
                    var retryCancellationToken = _openCancellationTokenSource.Token;
                    var result = await OpenFileCoreAsync(path, pw, retryCancellationToken);
                    await FinishOpenFileAsync(result, retryCancellationToken);
                    openOp.With("Encrypted", "true");
                }
                catch (OperationCanceledException)
                {
                    SetStatus("Open canceled");
                }
                catch (Exception ex2)
                {
                    openOp.Fail(ex2);
                    Telemetry.TrackEvent("File.OpenFailed", new Dictionary<string, string>
                    {
                        ["ExceptionType"] = ex2.GetType().FullName ?? "Unknown",
                        ["Stage"]         = "AfterPassword",
                    });
                    SetFileOperationBusy(false);
                    if (!TryRecordOpenFailure(path, ex2))
                        TdpDialog.Show(this, $"Failed to open PDF:\n{ex2.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                openOp.Fail(ex);
                Telemetry.TrackEvent("File.OpenFailed", new Dictionary<string, string>
                {
                    ["ExceptionType"] = ex.GetType().FullName ?? "Unknown",
                    ["Stage"]         = "Initial",
                });
                SetFileOperationBusy(false);
                if (!TryRecordOpenFailure(path, ex))
                    TdpDialog.Show(this, $"Failed to open PDF:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                openOp.Dispose();
                SetFileOperationBusy(false);
            }
        }

        private async Task<PdfOpenResult> OpenFileCoreAsync(string path, string? password, CancellationToken cancellationToken)
        {
            var result = await _pdfDocumentService.OpenAsync(path, password, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        /// <summary>
        /// Installs an opened <see cref="PdfOpenResult"/> into the active tab.
        /// </summary>
        /// <param name="internalReload">
        /// True when this is TDPdf re-loading the SAME document from a working file it just wrote
        /// (the crop pipeline, and its failure-restore), rather than the user opening a file. Such a
        /// reload must not touch the tab's identity — OriginalPath, IsUntitled, WasProtected and the
        /// recent list — because DisplayPath is then a temp path: claiming it as the document would
        /// re-introduce the "Ctrl+S writes into %TEMP%" bug this whole change exists to fix.
        /// </param>
        private async Task FinishOpenFileAsync(PdfOpenResult result, CancellationToken cancellationToken,
            bool internalReload = false)
        {
            bool assignedDocument = false;
            try
            {
                // No thumbnails are rendered here: the sidebar renders the ones on screen on demand
                // (RefreshPageList), so the document is up as soon as it is open however long it is.
                cancellationToken.ThrowIfCancellationRequested();

                if (_doc is not null) { _doc.Close(); _doc = null; }
                _doc = result.Document;
                assignedDocument = true;
                _currentFile = result.WorkingPath;
                // Same reason as the identity block below: a crop reload's DisplayPath is the
                // "tdpdf_crop_<digits>.pdf" working file, which must not become the tab's name.
                // A copy handed over by another window shows the name the document had there.
                bool handed = !internalReload && (WindowHandover.IsHandedCopy(result.DisplayPath) || _handedNames.ContainsKey(result.DisplayPath));
                if (!internalReload) _ctx.OpenedFrom = result.DisplayPath;
                if (!internalReload) SetDisplayName(handed ? HandedName(result.DisplayPath) : System.IO.Path.GetFileName(result.DisplayPath));
                // A genuinely different document in this tab starts from the depth default again — the
                // sticky OUTLINES expansion belongs to the file that was open, not to the tab. An
                // internal reload (crop's "tdpdf_crop_<digits>.pdf") is the SAME document, so it keeps
                // its state, as do SaveTempAndReload and the reopen-after-save, which never come here.
                if (!internalReload) { _ctx.OutlineExpanded.Clear(); _ctx.OutlineExpandSeen = false; }
                // Electronic Signature: a different document drops the whole send (its recipients were
                // chosen for the other file); an internal reload (crop) keeps them but not the fields.
                ESignDropFieldsForLayoutChange(_ctx);
                if (!internalReload) _ctx.ESignSession = null;
                // A different document's file is what is on disk now; a crop reload is still this one.
                if (!internalReload) _ctx.SignatureStrippedSinceSave = false;
                _annotations.Clear();
                ClearFormState();
                ClearMeasurement();   // a reading about the document that just went away
                _undoStack.Clear();
                _redoStack.Clear();
                _renderDims.Clear();
                InvalidateRenderCache();
                _contentEditor.ClearCache();
                // A search, finished or running, describes the document that just went away. The empty name
                // matches no file, so an open search bar says to search again.
                if (_ctx.SearchCts is not null || _ctx.SearchGaps.File is not null)
                    _ctx.SearchGaps = ("", new Dictionary<int, TDPdf.Services.SearchGap>());
                _ctx.SearchHits = 0;
                ShowSearchStatus();
                CancelSearch(_ctx);
                _ctx.SearchIndex = null;
                _allSearchRects.Clear();
                _searchResultPages.Clear();
                _searchPageCursor = -1;
                ClearSecondaryPages();
                ClearSelection();
                RefreshPageList(ThumbRefresh.Reset);
                LoadOutlines();
                // #399: a different document in this tab — or the same one reloaded at a new
                // geometry, as the crop path does — has no resume point. ApplyViewModeOnOpen
                // below places it from the app-global standing preference, exactly as always.
                _ctx.ViewCaptured = false;
                DropZone.Visibility = Visibility.Collapsed;
                PagePreviewPanel.Visibility = Visibility.Visible;
                if (_closeFileBtnRef != null) _closeFileBtnRef.IsEnabled = true;
                _gridViewToggle.IsEnabled = true;
                _pageJumpBox.IsEnabled = true;
                _pageTotalLabel.Text = $"/ {_doc.PageCount}";
                ESignRefreshSignedState();   // before the sync below, which redraws the footer from it
                SyncSidebarToDocState(hasDoc: true, startup: false);   // a document is up: open the rail
                MarkDirty(false);
                if (!internalReload)
                {
                    _ctx.IsUntitled = WindowHandover.IsWorkingPath(result.DisplayPath);   // no home: Save asks where
                    _ctx.WasProtected = result.WasProtected;
                    _ctx.Protection = result.Protection;
                }
                if (_doc.PageCount > 0)
                {
                    PageList.SelectedIndex = 0;
                    // Apply the persisted view mode's layout + open-fit rule once the first page
                    // has rendered and layout has settled. DispatcherPriority.Background fires after
                    // all pending RenderPage / RefreshPageView callbacks have completed.
                    _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                        (Action)ApplyViewModeOnOpen);
                }
                var readOnlySuffix = result.OpenedReadOnly ? " (read-only: owner restrictions)" : string.Empty;
                // An owner-restricted file PdfSharpCore could not parse comes back as a PDFium-repaired,
                // decrypted copy: editable, so it must NOT claim read-only, but say the restriction went.
                if (result.RestrictionsRemoved)
                    readOnlySuffix = " (owner restrictions removed)";
                // A merely malformed file PdfSharpCore refused is reopened the same way (#406). That is
                // lossless, so it says "repaired" — never the rasterized notice below.
                else if (result.RepairedByPdfium)
                    readOnlySuffix = " (repaired: the file's structure was damaged)";
                if (result.RecoveredFromRaster)
                    readOnlySuffix = " (recovered: pages rasterized, text not selectable)";
                SetStatus($"Opened {(handed ? _ctx.DisplayName : System.IO.Path.GetFileName(result.DisplayPath))}{readOnlySuffix}, {_doc.PageCount} page(s)");
                UpdateTabChrome();

                // OriginalPath is the user's document: the in-place save target and the session
                // entry. A document has one unless WE rebuilt it (raster recovery writes a lossy
                // reconstruction into %TEMP%), the path simply is not on disk, or the file is one TDPdf
                // itself put in %TEMP% (New, merge-on-drop, books, zip extraction, or any of these
                // handed over by another window).
                //
                // Living under %TEMP% is otherwise NOT disqualifying: a PDF opened from an email
                // attachment extracts to a temp folder and is still a real document the user expects
                // Ctrl+S to update.
                //
                // Assigned unconditionally so reopening into a context that already held a document
                // can never leave the previous file's path behind. Skipped entirely for an internal
                // reload, which keeps the tab pointed at the document the user actually opened.
                if (!internalReload)
                {
                    bool hasRealHome = WindowHandover.HasRealHome(result.RecoveredFromRaster,
                        System.IO.File.Exists(result.DisplayPath), result.DisplayPath);
                    _ctx.OriginalPath = hasRealHome ? result.DisplayPath : null;
                    // For a password-protected file this is the encrypted original, not the
                    // decrypted working copy: the original is what a save in place overwrites.
                    RecordOriginalFingerprint(_ctx, hasRealHome ? result.DisplayPath : null);
                    // The recent list keeps its own stricter gate — temp paths are correctly excluded
                    // from it even when they are a perfectly good save target.
                    if (hasRealHome && IsRecentEligiblePath(result.DisplayPath)) AddRecentFile(result.DisplayPath);
                }
                if (handed)
                {
                    // This tab now owns the copy (also when a repaired one is what is open), and it is the
                    // only place the document exists, so closing it asks first.
                    _ctx.TempFiles.Track(result.DisplayPath);
                    MarkDirty(true);
                }
            }
            catch
            {
                if (!assignedDocument) result.Document.Close();
                throw;
            }
        }

        private static bool IsPasswordException(Exception ex) =>
            ex.Message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("protected", StringComparison.OrdinalIgnoreCase) >= 0 ||
            ex.Message.IndexOf("encrypted", StringComparison.OrdinalIgnoreCase) >= 0;

        // Themed "Password Required" prompt. The old inline dialog kept the native OS title bar and
        // used stock PasswordBox/Button chrome, which rendered as light Aero controls on a dark
        // panel; TdpDialog gives it the same borderless wordmark chrome as every other TDPdf dialog.
        // Enter/Esc and the Open/Cancel semantics (null == cancelled) are unchanged.
        private string? PromptForPassword(string filename) => TdpDialog.PromptPassword(this, filename);

        private void UpdateCurrentDpiScale()
        {
            _currentDpiScale = GetCurrentDpiScaleFromVisual();
        }

        private double GetCurrentDpiScaleFromVisual()
        {
            var source = PresentationSource.FromVisual(this);
            var transform = source?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            return transform.M11 > 0 ? transform.M11 : 1.0;
        }

        private int GetCurrentDpiX()
        {
            // LayoutZoomScale, not the true zoom: this sizes the RASTER, which has to match the
            // tile's on-screen pixels 1:1. (Rendering at the true zoom would over-sample by the
            // display factor and, at 400%, allocate a needlessly larger bitmap.)
            return Math.Max(1, (int)Math.Round(_currentDpiScale * LayoutZoomScale * 96.0));
        }

        // #189 (upstream KillerPDF PR #194): the one device scale every RASTER budget is measured
        // against. It has to be _currentDpiScale and not VisualTreeHelper.GetDpi(this): both
        // GetDpi and CompositionTarget.TransformToDevice read WPF's HwndTarget.CurrentDpiScale,
        // which is only refreshed when WPF's own internal hook processes WM_DPICHANGED — and our
        // WndProc claims that message (handled = true) so it can apply Windows' suggested rect
        // against the custom chrome. Public HwndSource hooks run BEFORE the internal HwndTarget
        // hook, so handling it there ends the chain and WPF's DPI state never moves. _currentDpiScale
        // is seeded from the visual at SourceInitialized and then taken straight from the message's
        // own wParam in WmDpiChanged, so it is the one value that is right after a monitor move.
        // GetCurrentDpiX (the primary tile) already reads it; the continuous re-sharpen budget and
        // the Grid / Two-Page tile budget go through here so all three rasterize at one density.
        // Windows per-monitor DPI is isotropic, so collapsing X/Y to a single scalar loses nothing.
        private double CurrentRenderDpiScale() => _currentDpiScale > 0 ? _currentDpiScale : 1.0;

        private void InvalidateRenderCache()
        {
            _renderCache.Clear();
            _renderDims.Clear();
            // #135 follow-up: the night-mode image boxes are measured from the document, so they go
            // stale with it (a page rotated, cropped, transformed, or the file re-saved to a fresh
            // temp copy). They are keyed by file path as well, so this is belt and braces.
            _pageImageRects.Clear();
        }

        // #122 (upstream v1.6.3): the per-tab rendered-page cache used to grow without bound — a page
        // was added on every visit and never evicted, so paging through a long document pinned a
        // bitmap per page. Cap it and, when over, drop the entries whose page is FARTHEST from the one
        // just rendered: renders cluster around the viewport, so the farthest are least likely next.
        private const int RenderCachePageCap = 48;

        // #189 (upstream KillerPDF v1.7.2): the count cap alone was not enough. An entry's size
        // scales with the page and the render budget, so 48 cached Letter pages can hold ~630 MB in
        // ONE tab — and every open tab keeps its own cache. Budget the cache in BYTES as well, with
        // a floor of nearby pages so the moving window around the viewport still serves instantly.
        private const long RenderCacheByteBudget = 160L << 20;   // ~160 MB per tab
        private const int RenderCacheMinPages = 6;

        // Bytes held by this tab's cached page bitmaps.
        //
        // Upstream needs a parallel size dictionary written on the producing thread, because ITS
        // cache is a ConcurrentDictionary filled from background render threads and reading
        // bmp.PixelWidth during eviction was a cross-thread touch on the BitmapSource. We do NOT
        // have that problem: _renderCache is a plain Dictionary written only from RenderPage, whose
        // awaits resume on the UI thread, and our RenderedPage record already carries PixelWidth /
        // PixelHeight as plain ints captured at render time. So measure straight off the record and
        // never touch the BitmapSource — do not "restore" upstream's parallel dictionary here.
        private long RenderCacheBytes()
        {
            long total = 0;
            foreach (var entry in _renderCache.Values)
                total += 4L * entry.PixelWidth * entry.PixelHeight;   // Bgra32
            return total;
        }

        private bool OverRenderCacheBudget()
        {
            int count = _renderCache.Count;
            if (count > RenderCachePageCap) return true;
            return count > RenderCacheMinPages && RenderCacheBytes() > RenderCacheByteBudget;
        }

        private void CapRenderCache(int aroundPage)
        {
            if (!OverRenderCacheBudget()) return;
            var keys = _renderCache.Keys.ToList();
            // Farthest page first.
            keys.Sort((a, b) => Math.Abs(b.pageIndex - aroundPage).CompareTo(Math.Abs(a.pageIndex - aroundPage)));
            foreach (var k in keys)
            {
                if (!OverRenderCacheBudget()) break;
                // Distance 0: this is the page we just rendered (the cache is keyed by DPI bucket
                // too, so it can hold more than one entry for it) and, because the sort put the
                // farthest first, so is every key after it. Nothing sane left to evict. Upstream
                // guards its rescanning eviction loop the same way with `if (bestDist <= 0) break`;
                // ours walks a fixed sorted list, so it terminates whatever the budgets say — this
                // only stops it throwing away the page on screen to chase a budget it cannot meet.
                if (k.pageIndex == aroundPage) break;
                _renderCache.Remove(k);
            }
        }

        private void RerenderCurrentPage()
        {
            int pageIndex = PageList.SelectedIndex;
            if (pageIndex < 0 || _doc is null) return;

            RenderPage(pageIndex);
            ApplyZoom();
        }

        private async void RenderPage(int pageIndex)
        {
            if (_currentFile is null || _doc is null) return;
            DocumentContext renderContext = _ctx;
            var currentFile = _currentFile;
            _renderCancellationTokenSource?.Cancel();
            _renderCancellationTokenSource?.Dispose();
            _renderCancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _renderCancellationTokenSource.Token;
            try
            {
                int dpiX = GetCurrentDpiX();
                SetBusy(true, $"Rendering page {pageIndex + 1}...");
                if (!_renderCache.TryGetValue((pageIndex, dpiX), out var renderedPage))
                {
                    var result = await _pdfDocumentService.RenderPageAsync(currentFile, pageIndex, dpiX, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (result.Bitmap is null || result.Width <= 0 || result.Height <= 0)
                    {
                        _primaryPageBitmap = null;
                        PageImage.Source = null;
                        SetStatus($"Page {pageIndex + 1} could not be rendered");
                        return;
                    }

                    renderedPage = new RenderedPage(result.Bitmap, result.DipWidth, result.DipHeight, result.Width, result.Height);
                    _renderCache[(pageIndex, dpiX)] = renderedPage;
                    CapRenderCache(pageIndex);
                }

                if (_doc is null) return;

                // #135 follow-up: this page's image boxes, so night mode can carve the pictures back
                // out of the inversion. Off the UI thread on the first inverted render of the page
                // (one PdfPig open, disposed there); a no-op afterwards and whenever night mode or
                // the carve-out is off, so it costs the common path nothing.
                var keepRects = await ImageRectsForAsync(currentFile, pageIndex, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (_doc is null) return;

                // Highlights are multiplied into the page image (MainWindow.HighlightComposite.cs), from
                // the true-colour raster and before the display-only invert. Built here, ahead of every
                // write below, so the page identity, the cached bitmap and the image all change together.
                var (highlighted, highlightSig) = await HighlightedPageAsync(
                    pageIndex, renderedPage.Bitmap, renderedPage.DisplayWidth, renderedPage.DisplayHeight, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (_doc is null) return;

                _renderDims[pageIndex] = ((int)Math.Round(renderedPage.DisplayWidth), (int)Math.Round(renderedPage.DisplayHeight));
                PageImage.Tag = pageIndex;   // page identity for Grid scroll tracking (nearest-tile counter)
                // #135: DisplayBitmap returns the cached bitmap untouched unless the display-only
                // invert is on, in which case it returns a separate inverted copy. _renderCache (and
                // _primaryPageBitmap, which the image-edit tool bakes into the saved PDF) keep the
                // document's true colors.
                _primaryPageBitmap = renderedPage.Bitmap;
                ShowPrimaryBitmap(pageIndex, renderedPage.Bitmap, highlighted, highlightSig, keepRects);
                PageImage.Width = renderedPage.DisplayWidth;
                PageImage.Height = renderedPage.DisplayHeight;
                _annotationCanvas.Width = renderedPage.DisplayWidth;
                _annotationCanvas.Height = renderedPage.DisplayHeight;
                _textEditorCanvas.Width = renderedPage.DisplayWidth;
                _textEditorCanvas.Height = renderedPage.DisplayHeight;
                // #197: the cursor-trailing page tooltip added by #151 is gone — the viewport-corner
                // badge announces the page instead, in one fixed place, for every view mode.
                ShowPageBadge(pageIndex);
                // The display factor is per page, so a document of mixed page sizes has to
                // re-derive the transform when the primary tile changes, at the same true zoom.
                SyncLayoutZoom();
                ClearSelection();
                ClearSecondaryPages();
                RenderAllAnnotations(pageIndex);
                SetStatus($"Page {pageIndex + 1} of {_doc.PageCount}, {Zoom.DisplayText}");
                // Defer additional pages until layout has settled so ActualWidth is valid.
                // RenderPageLinks runs AFTER RenderAdditionalPages so ClearSecondaryPages
                // inside RenderAdditionalPages doesn't wipe the overlays we just added.
                // #115: Background, NOT Loaded. All three of these mutate AnnotationCanvas.Children,
                // and Loaded outranks Render, so the continuation can be dispatched while the layout
                // pass it is meant to follow is still in flight — which is what was tearing the
                // canvas out from under Canvas.MeasureOverride. Background runs strictly after
                // layout completes, which is all "settled" ever meant here.
                // #220: the overlay canvas is DisplayWidth x DisplayHeight DIPs (set just above, and the
                // same as _renderDims), so links and form fields are laid out in those units. The
                // bitmap's PIXEL size differs whenever the render DPI is not 96, which made every
                // form overlay about 14% too large at the default fit-width zoom.
                int linkBitmapW = (int)Math.Round(renderedPage.DisplayWidth);
                int linkBitmapH = (int)Math.Round(renderedPage.DisplayHeight);
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    if (cancellationToken.IsCancellationRequested
                        || !ReferenceEquals(_ctx, renderContext)
                        || !string.Equals(_currentFile, currentFile, StringComparison.Ordinal))
                    {
                        return;
                    }
                    RenderAdditionalPages(pageIndex);
                    RenderPageLinks(pageIndex, linkBitmapW, linkBitmapH);
                    RenderFormFields(pageIndex, linkBitmapW, linkBitmapH);
                    // The scroll that came with a page change was counted while the old page was still up.
                    if (_viewMode == ViewMode.Grid) UpdateGridCurrentPageCounter();
                    // #399: the page bitmap is on screen and the panel is sized, which is the
                    // earliest moment the ScrollViewer's extent is real — so this is where a
                    // re-activated tab's own zoom and scroll offsets are put back.
                    ApplyPendingViewResume();
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _primaryPageBitmap = null;
                PageImage.Source = null;
                SetStatus($"Render error: {ex.Message}");
            }
            finally
            {
                SetBusy(false);
            }
        }

        /// <summary>
        /// Clears all dynamically-added secondary page borders from the panel,
        /// leaving only the first child (the primary page border).
        /// </summary>
        private void ClearSecondaryPages()
        {
            if (_pageContentPanel is null) return;
            while (_pageContentPanel.Children.Count > 1)
            {
                int last = _pageContentPanel.Children.Count - 1;
                // Null Image.Source before remove so the WriteableBitmap (often several MB on
                // HiDPI) can be collected promptly instead of lingering until WPF’s next GC.
                if (_pageContentPanel.Children[last] is Border border && border.Child is Grid grid)
                {
                    foreach (var child in grid.Children)
                    {
                        if (child is Image img) img.Source = null;
                    }
                }
                _pageContentPanel.Children.RemoveAt(last);
            }
            // NOTE: do NOT reset _pageContentPanel.Width here.  Width is managed exclusively
            // by RenderAdditionalPages (which runs only via Dispatcher) so that no synchronous
            // call to ClearSecondaryPages triggers an intermediate layout pass that would cause
            // the primary page to flash centered and then jerk back to left-aligned.
            // Clear any link overlays from the annotation canvas.
            foreach (var lo in _linkOverlays)
                _annotationCanvas.Children.Remove(lo);
            _linkOverlays.Clear();
        }

        /// <summary>
        /// Keeps the primary page tile's margin in step with the pairing (#193). Every mode but a
        /// book layout's lone cover keeps the XAML default 0,0,12,12: the right 12px is the spread
        /// gutter between the two pages of a Two-Page spread (and the column gutter in Grid), and
        /// the bottom 12px is the row gutter. The cover has nothing to its right, so the gutter
        /// would make it hang left of an empty half.
        /// </summary>
        private void SyncPrimaryTileMargin(bool bookCover)
        {
            if (_pageContentPanel.Children.Count > 0 && _pageContentPanel.Children[0] is Border primaryBorder)
                primaryBorder.Margin = bookCover ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 12, 12);
        }

        /// <summary>
        /// Renders all remaining pages as a grid that wraps based on available viewport width.
        /// The WrapPanel's Width is set to viewport/zoom so WPF handles row-breaking automatically.
        /// Each secondary page is click-to-navigate; annotation tools only work on the primary page.
        /// </summary>
        private async void RenderAdditionalPages(int primaryPageIdx)
        {
            if (_currentFile is null || _doc is null) return;

            // Cancel any in-flight secondary render so stale pages from the previous run
            // don’t land on the panel after the user has navigated or re-zoomed.
            _secondaryRenderCts?.Cancel();
            _secondaryRenderCts = new CancellationTokenSource();
            var ct = _secondaryRenderCts.Token;

            ClearSecondaryPages();

            // Only Grid and Two-Page render secondary tiles into the wrap panel. Single and
            // Continuous never do (Continuous uses its own ContinuousPanel).
            bool twoPage = _viewMode == ViewMode.TwoPage;
            // #193 pairing site 1 of 4: the primary tile's own margin. Book layout's cover has no
            // facing page, so it drops the 12px spread gap and centres like a single page instead
            // of hanging left of an empty slot. Set before the early return below so leaving the
            // cover (or leaving Two-Page altogether) always puts the gap back.
            bool bookCover = IsBookCoverRow(primaryPageIdx);
            SyncPrimaryTileMargin(bookCover);
            if (!_gridViewEnabled && !twoPage)
            {
                _pageContentPanel.Width = double.NaN;
                return;
            }

            double viewportW = PagePreviewPanel.ActualWidth;
            if (viewportW <= 0 || _doc.PageCount <= 1)
            {
                // Single-page document or viewport not yet measured: free the explicit width
                // so the WrapPanel sizes to content and the page stays centred.
                _pageContentPanel.Width = double.NaN;
                return;
            }

            // Snap the WrapPanel width to a whole number of page-width slots.
            // This guarantees panelW * zoomLevel + 24 <= viewportW, so the surrounding
            // Border always has room to be centered by HorizontalAlignment="Center".
            // (Using viewportW / zoom - pad fills the viewport exactly and leaves no room.)
            double primaryPageW = _annotationCanvas.Width > 0 ? _annotationCanvas.Width : 595;
            // #193 pairing site 2 of 4: the slot width. A book cover is a ONE-page row, and its
            // tile carries no right margin (SyncPrimaryTileMargin above), so its slot is the bare
            // page — otherwise the 12px gutter is counted into a one-slot panel and the cover sits
            // 6px left of centre.
            double pageSlotW = primaryPageW + (bookCover ? 0 : 12); // page width + right-gutter margin
            // Cap how many secondary pages we render at once. Long documents otherwise
            // allocate a (potentially multi-MB) bitmap per page on first grid display.
            // Two-Page renders just the single page to the right of the primary — except a book
            // layout's cover (#193 pairing site 3 of 4), which has no partner at all.
            int maxSecondaryPages = twoPage ? (bookCover ? 0 : 1) : 25;

            // Inner space in pre-zoom (tile-layout) coords, so it is the LAYOUT scale that divides
            // out here, not the true zoom — primaryPageW above is a tile width.
            double availablePreZoom = (viewportW - 24) / Math.Max(0.0001, LayoutZoomScale);
            // Two-Page always shows exactly two columns; Grid wraps to fit the viewport, but never
            // claims more columns than there are tiles to put in them. Without that ceiling a very
            // small page (whose tile is many times its natural size, so its layout scale at the
            // 5% floor is tiny) would ask the WrapPanel for a width of hundreds of thousands of
            // DIPs to hold at most 26 pages.
            // #193 pairing site 4 of 4: sizing the panel for TWO slots parks a lone book cover in
            // the left half of a centred two-slot panel, which reads as left-aligned. One page in
            // the row means one slot.
            int pagesPerRow = twoPage
                ? (bookCover ? 1 : 2)
                : Math.Clamp((int)(availablePreZoom / pageSlotW), 1, maxSecondaryPages + 1);
            double panelW = pagesPerRow * pageSlotW;
            if (panelW > 0) _pageContentPanel.Width = panelW;

            // #189: one authoritative device scale (see CurrentRenderDpiScale) rather than
            // VisualTreeHelper.GetDpi, which does not survive a monitor move here. Both the box
            // below and the bitmap DPI further down have to use the SAME number — scaledMax scales
            // the pixel width up by it and the bitmap DPI divides it back out, so a mismatch would
            // resize the tiles rather than just re-sharpen them. This is density-only: the tile's
            // DIP width works out to RenderBoxDip either way, matching the primary tile, which
            // already sizes its raster off _currentDpiScale via GetCurrentDpiX.
            double dpiScaleX = CurrentRenderDpiScale();
            double dpiScaleY = dpiScaleX;
            // Same square box as the primary tile (PdfDocumentService.RenderBoxDip), in device
            // pixels, so grid tiles land on the same DIP size as the primary and the display
            // factor is one number for the whole wrap panel.
            int scaledMax = (int)(TDPdf.Services.PdfDocumentService.RenderBoxDip * Math.Max(dpiScaleX, dpiScaleY));
            int lastPage = Math.Min(_doc.PageCount - 1, primaryPageIdx + maxSecondaryPages);
            string currentFile = _currentFile;

            List<(int pi, int w, int h, byte[] rawBytes, FracRect[] keep)> pages;
            try
            {
                pages = await Task.Run(() =>
                {
                    var result = new List<(int pi, int w, int h, byte[] rawBytes, FracRect[] keep)>();
                    using var docReader = DocLib.Instance.GetDocReader(currentFile, new PageDimensions(scaledMax, scaledMax));
                    // #135 follow-up: one PdfPig open serves every uncached page in this loop and is
                    // released with the loop (see PigScope).
                    using var pig = new PigScope();
                    for (int i = primaryPageIdx + 1; i <= lastPage; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var pageReader = docReader.GetPageReader(i);
                        int w = pageReader.GetPageWidth();
                        int h = pageReader.GetPageHeight();
                        // #141: with the annotations the file carries (see PdfiumInterop).
                        // Form fields stay BAKED here, unlike the primary tile: TDPdf's live
                        // form overlays (RenderFormFields) exist only on _annotationCanvas, so
                        // this surface has nothing to draw the values with. Hiding the widgets
                        // would blank every filled field instead of un-ghosting it.
                        var rawBytes = PageRaster.RenderBgra(pageReader, currentFile, i, w, h);
                        if (w <= 0 || h <= 0 || rawBytes is null) continue;
                        DisplayColor.Apply(rawBytes, w, h);   // monitor profile; nothing on an sRGB monitor
                        // Measured here rather than on the UI thread below, so the parse never
                        // stalls the tile pass.
                        result.Add((i, w, h, rawBytes, _docInvert ? ImageRectsFor(currentFile, i, pig) : []));
                    }
                    return result;
                }, ct);
            }
            catch (OperationCanceledException) { return; }
            catch { return; /* non-critical; primary page already visible */ }

            if (ct.IsCancellationRequested) return;

            foreach (var (pi, w, h, rawBytes, keep) in pages)
            {
                if (ct.IsCancellationRequested) return;

                // _renderDims is the ANNOTATION frame — DIPs, the units the primary tile records and
                // every overlay coordinate is stored in — but w/h here are DEVICE pixels (the box
                // above is RenderBoxDip scaled up by the monitor's DPI). Writing them raw put a
                // 1.5x-too-large frame on every tile page on a 150% display, and anything that later
                // read it — the save-time bake, text selection, OCR placement — scaled that page's
                // annotations down by the same factor. Divide the density back out, rounding the way
                // PdfDocumentService.RenderPageAsync does for the primary tile.
                _renderDims[pi] = (Math.Max(1, (int)Math.Round(w / dpiScaleX)),
                                   Math.Max(1, (int)Math.Round(h / dpiScaleY)));
                // #135: display-only invert, with the page's pictures carved back out (empty keep =
                // the plain full-page flip). The buffer is ours and is about to become a throwaway
                // display bitmap, so flip it in place — nothing else ever sees these bytes.
                if (_docInvert) InvertBgraInPlaceExcept(rawBytes, w, h, keep);
                var bitmap = PageRaster.ToFrozenBitmap(rawBytes, w, h, 96.0 * dpiScaleX, 96.0 * dpiScaleY);
                if (bitmap is null) continue;

                var img = new Image { Source = bitmap, Stretch = Stretch.None };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

                // #197: no per-tile page tooltip anymore — it trailed the cursor across the tiles
                // and read as noise; the corner badge is the page indicator now. The name stays as
                // an AutomationProperties value so a screen reader can still identify the tile,
                // which is all the tooltip ever contributed to the accessibility tree.
                var overlay = new Canvas
                {
                    Width = w, Height = h,
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand
                };
                AutomationProperties.SetName(overlay, $"Page {pi + 1}");
                AutomationProperties.SetHelpText(overlay, "Click to make this the current page.");
                overlay.PreviewMouseLeftButtonDown += (_, _) => PageList.SelectedIndex = pi;

                var pageGrid = new Grid();
                pageGrid.Children.Add(img);
                pageGrid.Children.Add(overlay);
                // Add link overlays on top of the full-page nav overlay so PDF links
                // in secondary pages are clickable and navigate to their targets directly.
                AddSecondaryPageLinks(pi, pageGrid, w, h);

                // Uniform right+bottom margin gives consistent gutters in both dimensions.
                _pageContentPanel.Children.Add(new Border
                {
                    Background = Brushes.White,
                    Margin = new Thickness(0, 0, 12, 12),
                    Child = pageGrid,
                    Tag = pi   // page identity for Grid scroll tracking (nearest-tile counter)
                });
            }
        }

        // A "held" status briefly outranks routine ones. Scrolling the wheel over the logo to
        // resize the app has to show "App size N%", but the chrome resize immediately re-runs the
        // fit pipeline, whose "Page x of y - 100%" would stomp the readout on the very next
        // layout pass. While a hold is live, plain SetStatus calls are dropped; the hold refreshes
        // on every wheel notch and expires on its own, after which normal statuses flow again.
        // The hold is short and covers only that stomp — the readout's own five-second lifetime is
        // ShowScaleReadout's job (MainWindow.AppScale.cs). Put here rather than at the ~200 SetStatus callers
        // because SetBusy / SetFileOperationBusy / SetWorkerStatus all funnel through this line.
        private DateTime _statusHoldUntil = DateTime.MinValue;

        private void SetStatus(string text)
        {
            if (DateTime.UtcNow < _statusHoldUntil) return;   // a held message is showing
            StatusText.Text = text;
        }

        /// <summary>
        /// Writes a status that plain <see cref="SetStatus"/> calls cannot overwrite for
        /// <paramref name="holdMs"/> milliseconds.
        /// </summary>
        private void SetStatusHeld(string text, int holdMs = 1200)
        {
            _statusHoldUntil = DateTime.UtcNow.AddMilliseconds(holdMs);
            StatusText.Text = text;
        }

        // ---- Transient status readouts -------------------------------------------------------
        // One snapshot / hold / restore for every "flash something on the status line, then put back
        // what was there" caller: the app-scale readout (MainWindow.AppScale.cs) and the #status-line file size
        // below. Whatever was showing before the FIRST flash of a burst is snapshotted and put back,
        // but only if the readout is still the text on screen — so a real status written after the
        // hold lapsed is never replaced by a stale one. The restore assigns StatusText directly
        // rather than going through SetStatus: this is putting a line back, not reporting something
        // new. Normal priority rather than DispatcherTimer's default Background, so a busy render
        // cannot leave the readout parked on the footer.
        private System.Windows.Threading.DispatcherTimer? _statusFlashTimer;
        private string _statusFlashWas  = string.Empty;
        private string _statusFlashText = string.Empty;

        /// <param name="holdMs">How long plain <see cref="SetStatus"/> calls are suppressed.</param>
        /// <param name="life">How long the readout stays on screen before the old line comes back.</param>
        private void FlashStatus(string text, int holdMs, TimeSpan life)
        {
            if (_statusFlashTimer is null)
            {
                _statusFlashTimer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Normal);
                _statusFlashTimer.Tick += (_, _) =>
                {
                    _statusFlashTimer!.Stop();
                    if (StatusText.Text == _statusFlashText) StatusText.Text = _statusFlashWas;
                };
            }

            // Only the first flash of a burst snapshots; the rest would capture our own readout.
            if (!_statusFlashTimer.IsEnabled) _statusFlashWas = StatusText.Text;
            _statusFlashTimer.Stop();
            _statusFlashTimer.Interval = life;
            _statusFlashText = text;
            SetStatusHeld(text, holdMs);
            _statusFlashTimer.Start();
        }

        // Clicking the status line (or Shift+F4) flashes the open document's file size for a beat and
        // then puts back whatever was showing — upstream KillerPDF v1.7.2. Held so page-change chatter
        // cannot overwrite it mid-read.
        private void StatusText_Click(object sender, MouseButtonEventArgs e) => ShowCurrentFileSize();

        private void ShowCurrentFileSize()
        {
            // The user's real document, not the %TEMP% working copy a structural edit repoints us at;
            // falls back to the working path for a never-saved (New / merged-on-drop) document.
            string? path = _ctx.OriginalPath ?? _currentFile;
            if (_doc is null || string.IsNullOrEmpty(path)) return;
            long bytes;
            try
            {
                if (!File.Exists(path)) return;
                bytes = new FileInfo(path).Length;
            }
            catch { return; }   // a vanished / unreadable file is not worth a dialog
            FlashStatus($"{System.IO.Path.GetFileName(path)} ({FormatFileSize(bytes)})",
                        holdMs: 2500, life: TimeSpan.FromMilliseconds(2600));
        }

        /// <summary>Human-readable file size. Shared by the Document Info summary and the status-line
        /// flash so the two never disagree about how big a document is.</summary>
        private static string FormatFileSize(long bytes)
            => bytes >= 1L << 20 ? $"{bytes / (double)(1 << 20):N1} MB"
             : bytes >= 1L << 10 ? $"{bytes / (double)(1 << 10):N0} KB"
             : $"{bytes} bytes";

        // ---- Footer page-size chip (upstream v1.8.5) ----------------------------------------
        // The current page's dimensions, parked next to the zoom and app-size chips and cycling
        // units on each click. Deliberately its own control rather than more work for the status
        // line: the file-size flash above answers a question you ask once and then want gone, this
        // is a number you want sitting in the corner of your eye while you lay a page out. The
        // click gesture on StatusText is untouched.
        //
        // Like everything else down there it lives in the UNSCALED footer — MainWindow.AppScale.cs leaves the
        // title bar and status bar alone on purpose, so the chip holds still under the cursor while
        // it is being clicked through the units — and it never touches the document, so no dirty
        // flag is involved.
        private enum PageSizeUnit { Pixels, Inches, Millimetres, Points }

        private PageSizeUnit _pageSizeUnit;

        /// <summary>Restores the persisted unit. Called from the constructor, beside InitAppScale.</summary>
        private void InitPageSizeReadout()
        {
            try
            {
                // An unrecognised or missing value simply leaves the field at its default (Pixels).
                if (Enum.TryParse(TDPdf.Properties.Settings.Default.PageSizeUnit, out PageSizeUnit saved))
                    _pageSizeUnit = saved;
            }
            catch { /* non-critical user preference */ }
            UpdatePageSizeReadout();
        }

        private void PageSizeReadout_Click(object sender, RoutedEventArgs e)
        {
            _pageSizeUnit = _pageSizeUnit switch
            {
                PageSizeUnit.Pixels      => PageSizeUnit.Inches,
                PageSizeUnit.Inches      => PageSizeUnit.Millimetres,
                PageSizeUnit.Millimetres => PageSizeUnit.Points,
                _                        => PageSizeUnit.Pixels
            };
            try
            {
                TDPdf.Properties.Settings.Default.PageSizeUnit = _pageSizeUnit.ToString();
                TDPdf.Properties.Settings.Default.Save();
            }
            catch { /* persistence is best-effort */ }
            UpdatePageSizeReadout();
        }

        /// <summary>
        /// Repaints the chip from whatever page is current, and hides it outright when no document
        /// is open — an empty workspace has no page to have a size, and a stale "8.5 × 11 in" left
        /// over the start screen would be worse than nothing. Cheap and idempotent, so every
        /// page-change path can simply call it.
        /// </summary>
        private void UpdatePageSizeReadout()
        {
            if (_pageSizeButton is null) return;   // a page change before the constructor's FindName pass
            int idx = CurrentReadoutPage();
            if (_doc is null || idx < 0 || idx >= _doc.PageCount)
            {
                _pageSizeButton.Content = string.Empty;
                _pageSizeButton.Visibility = Visibility.Collapsed;
                return;
            }

            // VisiblePageSize, never PdfPage.Width/Height: it resolves CropBox over MediaBox, walks
            // the page tree for an inherited box, and applies /Rotate exactly once. A cropped or a
            // rotated page therefore reports what the viewer is actually showing.
            var (wPt, hPt) = VisiblePageSize(_doc.Pages[idx]);
            _pageSizeButton.Content = FormatPageSize(wPt, hPt, _pageSizeUnit);
            _pageSizeButton.Visibility = Visibility.Visible;
        }

        // The page the footer is talking about. The page-jump box is the one number every view mode
        // keeps current — Grid tracks the nearest tile into it and deliberately does NOT move
        // PageList.SelectedIndex (a selection change there scroll-jumps and re-renders) — so it is
        // read first, with the sidebar selection as the fallback before it has been filled in.
        private int CurrentReadoutPage()
            => int.TryParse(_pageJumpBox.Text, out int oneBased) ? oneBased - 1 : PageList.SelectedIndex;

        /// <summary>The page's size in the chosen unit, as it reads on the footer chip.</summary>
        /// <remarks>
        /// "Pixels" needs a resolution before it means anything, and the honest one here is 96 DPI:
        /// the page at TRUE 100% zoom (1 pt = 1/72 in, 1 px = 1/96 in), which is exactly what the
        /// zoom chip sitting beside it means by 100%. Deliberately NOT the size of the bitmap
        /// currently on screen — that moves with the zoom, the monitor's DPI scaling and
        /// PdfDocumentService.RenderBoxDip, so one unchanged page would flicker between three
        /// numbers and every one of them would describe this machine rather than the document.
        /// </remarks>
        private static string FormatPageSize(double wPt, double hPt, PageSizeUnit unit)
        {
            string size = unit switch
            {
                PageSizeUnit.Pixels      => $"{wPt * 96.0 / 72.0:0} × {hPt * 96.0 / 72.0:0} px",
                PageSizeUnit.Inches      => $"{wPt / 72.0:0.##} × {hPt / 72.0:0.##} in",
                PageSizeUnit.Millimetres => $"{wPt / 72.0 * 25.4:0} × {hPt / 72.0 * 25.4:0} mm",
                _                        => $"{wPt:0} × {hPt:0} pt"
            };
            // A standard paper size is named after the numbers, in whichever unit is showing.
            return TDPdf.Services.PaperSizeNames.Name(wPt, hPt) is { } paper ? $"{size} ({paper})" : size;
        }

        private void SetBusy(bool isBusy, string? status = null)
        {
            _busyDepth = isBusy ? _busyDepth + 1 : Math.Max(0, _busyDepth - 1);
            Mouse.OverrideCursor = _busyDepth > 0 ? Cursors.Wait : null;
            if (!string.IsNullOrEmpty(status)) SetStatus(status);
        }

        private void SetFileOperationBusy(bool isBusy, string? status = null)
        {
            if (_isFileOperationBusy == isBusy)
            {
                if (!string.IsNullOrEmpty(status)) SetStatus(status);
                return;
            }

            _isFileOperationBusy = isBusy;
            if (isBusy) _busyFocus.Begin(Keyboard.FocusedElement);
            IsEnabled = !isBusy;
            SetBusy(isBusy, status);
            if (!isBusy
                && _busyFocus.End(Keyboard.FocusedElement, IsActive, this, CanTakeFocusBack) is { } target)
                Keyboard.Focus(target);
        }

        // The one place that disables the window, so also the one place that gives the keyboard back.
        private readonly BusyFocus<IInputElement> _busyFocus = new();

        private bool CanTakeFocusBack(IInputElement element) =>
            element is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } ui && GetWindow(ui) == this;


        // ============================================================
        // File toolbar handlers
        // ============================================================

        private void New_Click(object sender, RoutedEventArgs e)
        {
            if (ReadOnlyGate.ProcessIsReadOnly) { SetStatus(ReadOnlyGate.RefusedStatus); return; }
            Telemetry.TrackEvent("File.New");
            _ = NewDocumentAsync();
        }

        private void NewDocument() => _ = NewDocumentAsync();

        private async Task NewDocumentAsync()
        {
            // Opens in a new tab — no need to discard the current document.
            string? tempPath = null;
            try
            {
                var newDoc = new PdfDocument();
                newDoc.AddPage(); // one blank A4 page

                // Untracked here: the new tab owns it (see the TempFiles.Track on tab creation).
                tempPath = TDPdf.Services.TempFilePolicy.NewPath("new");
                newDoc.Save(tempPath);
                newDoc.Close();

                await OpenInTabAsync(tempPath);
                // The working file is a blank PDF TDPdf just wrote to %TEMP%, not a document with a
                // home: Ctrl+S must route to Save As instead of updating a temp copy that is deleted
                // on exit. Not marked dirty — a fresh blank page holds no unsaved work.
                FinalizeUnsavedTab(tempPath, "Untitled.pdf", "New blank document", markDirty: false);
            }
            catch (Exception ex)
            {
                TdpDialog.Show(this, $"Could not create new document:\n{ex.Message}",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void Open_Click(object sender, RoutedEventArgs e)
        {
            Telemetry.TrackEvent("File.Open");
            var pick = FileDialogs.PickDocuments(this, FileDialogPurpose.Open, "Open PDF",
                FileDialogFilters.OpenDocuments, multiselect: true, offerNewWindow: true);
            if (pick is not { } chosen) return;

            if (chosen.NewWindow) { OpenFilesInNewWindows(chosen.Files); return; }
            await OpenManyAsync(chosen.Files);
        }

        /// <summary>
        /// The "Open in a new window" box in the Open dialog: each file gets its own TDPdf window,
        /// the same way a torn-off tab does.
        /// </summary>
        private void OpenFilesInNewWindows(IEnumerable<string> files)
        {
            foreach (var file in files)
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                    psi.ArgumentList.Add("--new-window");
                    psi.ArgumentList.Add(file);
                    System.Diagnostics.Process.Start(psi);
                }
                catch (Exception ex)
                {
                    Telemetry.TrackCrash(ex, "File.OpenNewWindow", recoverable: true);
                    SetStatus($"Could not open a new window: {ex.Message}");
                    return;
                }
            }
        }

        /// <summary>
        /// Opens every chosen file as a tab, in the order given, so the last one ends up active.
        /// A file that will not open never stops the ones after it: failures are collected and
        /// reported together in one message at the end, not one dialog per file. (A password
        /// prompt is still shown per protected file, since it needs an answer.)
        /// </summary>
        private async Task OpenManyAsync(IReadOnlyList<string> files)
        {
            // OpenInTabAsync's OWN bookkeeping around OpenFileAsync — EnsureActiveTabRegistered /
            // ActivateContext / RebuildTabStrip — has no try/catch of its own, so an exception from
            // any of those for file N used to silently abort the whole batch.
            var failures = new List<(string Name, string Reason)>();
            _openFailureSink = failures;
            int opened = 0;
            try
            {
                foreach (var file in files)
                {
                    int before = failures.Count;
                    try
                    {
                        await OpenInTabAsync(file);
                        bool ok = failures.Count == before && _ctx.Doc is not null
                                  && (TDPdf.Services.FilePathPolicy.SamePath(_ctx.OriginalPath, file)
                                      || TDPdf.Services.FilePathPolicy.SamePath(_ctx.OpenedFrom, file) || IsBookPath(file));
                        if (ok) opened++;
                    }
                    catch (Exception ex)
                    {
                        failures.Add((System.IO.Path.GetFileName(file), ex.Message));
                        Telemetry.TrackCrash(ex, "Open.MultiSelect", recoverable: true);
                    }
                }
            }
            finally { _openFailureSink = null; }

            string? report = TDPdf.Services.OpenBatchReport.Summarize(files.Count, failures);
            if (report is null) return;
            SetStatus(files.Count == 1
                ? "That file could not be opened."
                : $"Opened {opened} of {files.Count} selected file(s); {failures.Count} failed.");
            TdpDialog.Show(this, report, "TDPdf", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void Merge_Click(object sender, RoutedEventArgs e)
        {
            Telemetry.TrackEvent("File.Merge");
            if (_doc is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            var mergePick = FileDialogs.PickDocuments(this, FileDialogPurpose.Merge, "Select PDF to merge",
                FileDialogFilters.Pdf, multiselect: true, offerNewWindow: false);
            if (mergePick is not { } mergeChosen) return;
            string[] mergeFiles = mergeChosen.Files;
            // RunPageOperation commits the active text box and rolls back a partial merge.
            RunPageOperation("Merge", () =>
            {
                var doc = _doc!;
                _mergeFormRenames = 0;
                _mergeRepairs = 0;
                foreach (var file in mergeFiles)
                {
                    try { AppendPdfFileToDoc(doc, file, repair: true); }
                    catch (PdfContentLostException ex)
                    {
                        throw new InvalidOperationException($"{System.IO.Path.GetFileName(file)}: {ex.Message}", ex);
                    }
                }
                // Merge only ever APPENDS, so every existing page keeps its number and its geometry:
                // the unsaved annotations are still exactly right and need no remapping. The default
                // clear used to throw them all away for pages the merge never touched.
                SaveTempAndReload(keepAnnotations: true);
                SetStatus($"Merged {mergeFiles.Length} file(s), {_doc?.PageCount} total pages"
                    + (_mergeFormRenames > 0 ? $"; {_mergeFormRenames} form field name(s) already in use were renamed" : "")
                    + (_mergeRepairs > 0 ? $"; {_mergeRepairs} damaged file(s) were read from a repaired copy" : ""));
            });
        }

        /// <summary>Form fields the merge in progress renamed because their name was already taken.</summary>
        private int _mergeFormRenames;

        /// <summary>Damaged files the merge in progress read from a repaired copy.</summary>
        private int _mergeRepairs;

        /// <summary>
        /// Appends every page of <paramref name="file"/> to <paramref name="doc"/>, carrying its form
        /// fields and named-destination links across. Shared by File ▸ Merge and the #172 Pages-sidebar file drop, so
        /// there is exactly one PDF-append path and both get the link rewriting. With
        /// <paramref name="repair"/> a damaged source is read from a repaired copy, as opening it would;
        /// the sidebar drop leaves it off because it asks first. Throws on an unreadable /
        /// encrypted source; callers decide whether that aborts the batch or just skips the file.
        /// </summary>
        private void AppendPdfFileToDoc(PdfDocument doc, string file, bool repair = false)
        {
            var added = PdfPageAssembly.AppendFile(doc, file, repair ? () => NewTempPath("fixed") : null);
            _mergeFormRenames += added.FieldsRenamed;
            if (added.Repaired) _mergeRepairs++;
        }

        private async void Split_Click(object sender, RoutedEventArgs e)
        {
            Telemetry.TrackEvent("File.Split");
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            var currentFile = _currentFile;
            int pageCount = _doc.PageCount;

            // The picked thumbnails pre-fill the page list, which can be edited or typed from scratch.
            var picked = new List<int>();
            foreach (var item in PageList.SelectedItems) picked.Add(PageList.Items.IndexOf(item));
            string? sourcePath = _ctx.OriginalPath;
            string startFolder = !string.IsNullOrEmpty(sourcePath) && System.IO.Directory.Exists(System.IO.Path.GetDirectoryName(sourcePath))
                ? System.IO.Path.GetDirectoryName(sourcePath)!
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            var choice = TdpDialog.ShowExtractPages(this, pageCount,
                TDPdf.Services.PageRangeSpec.Describe(picked.Where(i => i >= 0).ToList()), startFolder);
            if (choice is null) return;

            string baseName = !string.IsNullOrEmpty(sourcePath)
                ? System.IO.Path.GetFileNameWithoutExtension(sourcePath)
                : System.IO.Path.GetFileNameWithoutExtension(_ctx.DisplayName);
            var plan = TDPdf.Services.PageRangeSpec.Plan(choice.Pages, choice.Mode, choice.EveryN, baseName);
            var paths = plan.Select(p => System.IO.Path.Combine(choice.Folder, p.FileName)).ToList();

            // Nothing is written until every name is known to be free. A file the user already has is
            // never replaced, and never half-replaced by a run that would have stopped on it.
            var taken = TDPdf.Services.PageRangeSpec.Taken(paths, System.IO.File.Exists).Select(System.IO.Path.GetFileName).ToList();
            if (taken.Count > 0)
            {
                string shown = string.Join("\n", taken.Take(8)) + (taken.Count > 8 ? $"\n...and {taken.Count - 8} more" : "");
                TdpDialog.Show(this,
                    $"{(taken.Count == 1 ? "This file already exists" : "These files already exist")} in the folder:\n\n{shown}\n\nNothing was written. Choose another folder, or move or rename {(taken.Count == 1 ? "it" : "them")}.",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var written = new List<string>();
            try
            {
                CommitActiveTextBox();
                bool finished = await TdpDialog.RunCancellable(this, "Extracting pages", (progress, ct) =>
                {
                    // Pages come from the working file on disk. Every page-structure edit goes through
                    // SaveTempAndReload, which repoints _currentFile at the result, so the page numbers
                    // always match it.
                    using var importDoc = PdfReader.Open(currentFile, PdfDocumentOpenMode.Import);
                    for (int i = 0; i < plan.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        progress.Report(plan.Count == 1
                            ? $"Writing {plan[i].FileName}"
                            : $"Writing part {i + 1} of {plan.Count}");
                        using var part = PdfPageAssembly.Extract(importDoc, plan[i].Pages);
                        // Atomic, like every other save: a failure part-way must not leave a torn file.
                        TDPdf.Services.AtomicFileWriter.Write(part.Save, paths[i], ct);
                        written.Add(paths[i]);
                    }
                    return Task.CompletedTask;
                });
                if (!finished)
                {
                    RemoveWritten(written);
                    SetStatus(written.Count == 0 ? "Extract cancelled"
                        : "Extract cancelled. The files already written were removed");
                    return;
                }
                SetStatus(plan.Count == 1
                    ? $"Extracted {choice.Pages.Count} page(s) to {plan[0].FileName}"
                    : $"Extracted {choice.Pages.Count} page(s) into {plan.Count} files in {choice.Folder}");
            }
            catch (Exception ex)
            {
                RemoveWritten(written);   // a failed run leaves the folder as it found it
                TdpDialog.Show(this, $"Extract failed:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Deletes the files an extraction wrote before it was cancelled or failed.</summary>
        private static void RemoveWritten(List<string> files)
        {
            foreach (var f in files)
            {
                try { System.IO.File.Delete(f); }
                catch { /* a file we cannot remove is left for the user; the rest still go */ }
            }
            files.Clear();
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (_doc is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            var doc = _doc;
            // The picked thumbnails pre-fill the page list; it can be edited or typed from scratch.
            // The dialog's button states what it will do ("Delete 3 pages") and refuses a list that
            // would remove every page, so there is no second Yes/No question afterwards.
            var picked = new List<int>();
            foreach (var item in PageList.SelectedItems) picked.Add(PageList.Items.IndexOf(item));
            var indices = TdpDialog.ShowDeletePages(this, doc.PageCount,
                TDPdf.Services.PageRangeSpec.Describe(picked.Where(i => i >= 0).ToList()));
            if (indices is null || indices.Count == 0 || indices.Count >= doc.PageCount) return;
            RunPageOperation("Delete", () =>
            {
                doc = _doc!;
                // Upstream KillerPDF #429, and ours was worse: the reload's default clear discarded
                // EVERY unsaved annotation in the document, including those on pages before the
                // deleted range that the delete does not even renumber. Deleting changes page numbers
                // but no page's geometry, so the survivors' annotations are still valid where they
                // are drawn — drop the deleted pages' own, renumber the rest, and keep them. The map
                // is taken against the page count BEFORE the delete and applied only once the pages
                // are actually gone, so the annotations always describe the page list _doc holds.
                var map = TDPdf.Services.PageIndexRemap.ForDelete(doc.PageCount, indices);
                foreach (var idx in indices.OrderByDescending(i => i))
                    doc.Pages.RemoveAt(idx);
                TDPdf.Services.PdfPageLabels.ApplyMap(doc, map);
                ApplyPageIndexMap(map);
                // Land on the page that followed the deleted block, or the new last page when the
                // block ran to the end (upstream a6035013), not back on page 1.
                SaveTempAndReload(keepAnnotations: true, selectIndex: indices.Min());
                SetStatus($"Deleted {indices.Count} page(s), {_doc?.PageCount} remaining");
            });
        }

        private void InsertBlankPage_Click(object sender, RoutedEventArgs e)
        {
            if (_doc is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            var doc = _doc;
            int insertAfter = PageList.SelectedIndex >= 0 ? PageList.SelectedIndex : doc.PageCount - 1;

            double currentW = insertAfter >= 0 && insertAfter < doc.PageCount
                ? doc.Pages[insertAfter].Width.Point
                : 612;
            double currentH = insertAfter >= 0 && insertAfter < doc.PageCount
                ? doc.Pages[insertAfter].Height.Point
                : 792;

            var picked = ShowInsertPageDialog(currentW, currentH);
            if (picked is null) return;
            var (wPt, hPt) = picked.Value;

            RunPageOperation("Insert", () =>
            {
                doc = _doc!;
                var map = TDPdf.Services.PageIndexRemap.ForInsert(doc.PageCount, insertAfter + 1, 1);
                var blank = new PdfPage { Width = XUnit.FromPoint(wPt), Height = XUnit.FromPoint(hPt) };
                doc.Pages.Insert(insertAfter + 1, blank);
                // Inserting renumbers the pages after the insertion point but does not change the
                // geometry of any of them, so the annotations on those pages are still valid where
                // they are drawn — they just belong to a page one further along. Renumber them and
                // keep them, rather than taking the default clear and losing unsaved work to a page
                // added somewhere else in the document entirely.
                TDPdf.Services.PdfPageLabels.ApplyMap(doc, map);
                ApplyPageIndexMap(map);
                SaveTempAndReload(keepAnnotations: true);
                PageList.SelectedIndex = insertAfter + 1;
                SetStatus($"Inserted blank page at position {insertAfter + 2}");
            });
        }

        // The limits and units of the Insert Blank Page custom size. The floor and ceiling are the
        // format's, not ours: PDF 32000-1 puts a hard 14400 pt (200 in) limit on a page side, and a
        // page thinner than a few points is a file no viewer will draw anything on.
        private const double InsertPageMinSidePt = 3.0;
        private const double InsertPageMaxSidePt = 14400.0;

        // (display name, points per unit, format for the seeded value)
        private static readonly (string Name, double PtPer, string Fmt)[] InsertPageUnits =
        {
            ("inches",      72.0,        "0.##"),
            ("millimetres", 72.0 / 25.4, "0.#"),
            ("points",      1.0,         "0.#")
        };

        private (double WidthPt, double HeightPt)? ShowInsertPageDialog(double currentWPt, double currentHPt)
        {
            // (Display name, width pt, height pt). Sizes are in PostScript points (72/in). The presets
            // are the standard sizes PaperSizeNames recognises, so the list and the page-size names the
            // rest of the app shows can never drift apart.
            var sizes = new List<(string Name, double W, double H)>
            {
                ($"Same as current page ({currentWPt:0}×{currentHPt:0} pt)", currentWPt, currentHPt),
            };
            foreach (var (name, shortPt, longPt) in TDPdf.Services.PaperSizeNames.Table)
                sizes.Add((TDPdf.Services.PaperSizeNames.Label(name, shortPt, longPt), shortPt, longPt));

            var bgPanel  = (SolidColorBrush)FindResource("BgPanel");
            var borderDim = (SolidColorBrush)FindResource("BorderDim");
            var textPrimary = (SolidColorBrush)FindResource("TextPrimary");
            var textSecondary = (SolidColorBrush)FindResource("TextSecondary");
            var accent = (SolidColorBrush)FindResource("AccentGreen");
            var danger = (SolidColorBrush)FindResource("DangerRed");

            // The shared dialog shell, so this follows the app size and stays on screen. Its body is
            // the stack below; the window-level font and foreground are inherited by the content.
            var (win, shellBody) = TdpDialog.CreateShell(this, "Insert Blank Page");
            win.ShowInTaskbar = false;
            win.Foreground = textPrimary;
            win.FontFamily = new FontFamily("Segoe UI");
            win.FontSize = 12;

            var root = new StackPanel { Margin = new Thickness(16) };

            var (sizeBox, customIndex) = BuildSizePicker(sizes, textSecondary, root);

            var (customPanel, widthBox, heightBox, unitBox, customNote) = BuildCustomSizePanel(currentWPt, currentHPt, textPrimary, textSecondary, bgPanel, borderDim, accent, root);

            var (rbPortrait, rbLandscape) = BuildOrientationPicker(currentWPt, currentHPt, textPrimary, textSecondary, root);

            var (cancelBtn, okBtn) = BuildInsertButtons(textPrimary, bgPanel, borderDim, accent, root);

            shellBody.Children.Add(root);

            // ---- Custom-size validation and state ----
            // Reads both boxes in the selected unit. Rejects anything that is not a number, plus
            // zero / negative / absurd sizes, and names the first problem it finds.
            bool TryReadCustom(out double wPt, out double hPt, out string problem)
            {
                double ptPer = InsertPageUnits[Math.Max(0, unitBox.SelectedIndex)].PtPer;
                wPt = hPt = 0;
                if (!double.TryParse(widthBox.Text.Trim(), out double w) ||
                    !double.TryParse(heightBox.Text.Trim(), out double h))
                {
                    problem = "Enter a number for both the width and the height.";
                    return false;
                }
                wPt = w * ptPer;
                hPt = h * ptPer;
                if (double.IsNaN(wPt) || double.IsNaN(hPt) || double.IsInfinity(wPt) || double.IsInfinity(hPt))
                {
                    problem = "Those dimensions are not a usable page size.";
                    return false;
                }
                if (wPt < InsertPageMinSidePt || hPt < InsertPageMinSidePt)
                {
                    problem = $"Too small. Each side must be at least {InsertPageMinSidePt / ptPer:0.###} {InsertPageUnits[Math.Max(0, unitBox.SelectedIndex)].Name}.";
                    return false;
                }
                if (wPt > InsertPageMaxSidePt || hPt > InsertPageMaxSidePt)
                {
                    problem = $"Too large. A PDF page cannot exceed {InsertPageMaxSidePt / ptPer:0.##} {InsertPageUnits[Math.Max(0, unitBox.SelectedIndex)].Name} (14400 pt) on a side.";
                    return false;
                }
                problem = string.Empty;
                return true;
            }

            void ValidateCustom()
            {
                if (sizeBox.SelectedIndex != customIndex) return;
                bool valid = TryReadCustom(out double wPt, out double hPt, out string problem);
                customNote.Text = valid ? $"= {wPt:0.#} × {hPt:0.#} pt" : problem;
                customNote.Foreground = valid ? textSecondary : danger;
                okBtn.IsEnabled = valid;
            }

            void SyncCustomState()
            {
                bool custom = sizeBox.SelectedIndex == customIndex;
                customPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
                // Portrait/Landscape is disabled for a custom size, deliberately. The two boxes
                // already say which way round the page is; swapping the numbers someone just typed
                // in — and having the dialog decide 5 × 7 really meant 7 × 5 — reads as the entry
                // being ignored. The radios come back the moment a preset is selected again.
                rbPortrait.IsEnabled = !custom;
                rbLandscape.IsEnabled = !custom;
                if (custom) ValidateCustom(); else okBtn.IsEnabled = true;
            }

            // Re-expresses whatever is in the boxes when the unit changes, so picking "millimetres"
            // after typing 8.5 x 11 inches gives 215.9 x 279.4 rather than a 8.5 mm page. Unparsable
            // text is left exactly as typed for the user to fix.
            int lastUnit = unitBox.SelectedIndex;
            unitBox.SelectionChanged += (_, _) =>
            {
                int now = Math.Max(0, unitBox.SelectedIndex);
                double from = InsertPageUnits[Math.Max(0, lastUnit)].PtPer;
                double to = InsertPageUnits[now].PtPer;
                if (double.TryParse(widthBox.Text.Trim(), out double w))
                    widthBox.Text = (w * from / to).ToString(InsertPageUnits[now].Fmt);
                if (double.TryParse(heightBox.Text.Trim(), out double h))
                    heightBox.Text = (h * from / to).ToString(InsertPageUnits[now].Fmt);
                lastUnit = now;
                ValidateCustom();
            };

            // Seed the boxes from the page being inserted after, in the starting unit, so Custom
            // opens on something real to edit rather than two empty boxes.
            widthBox.Text = (currentWPt / InsertPageUnits[0].PtPer).ToString(InsertPageUnits[0].Fmt);
            heightBox.Text = (currentHPt / InsertPageUnits[0].PtPer).ToString(InsertPageUnits[0].Fmt);
            widthBox.TextChanged += (_, _) => ValidateCustom();
            heightBox.TextChanged += (_, _) => ValidateCustom();
            sizeBox.SelectionChanged += (_, _) => SyncCustomState();
            SyncCustomState();

            bool ok = false;
            okBtn.Click += (_, _) => { ok = true; win.DialogResult = true; };
            cancelBtn.Click += (_, _) => { ok = false; win.DialogResult = false; };

            win.ShowDialog();
            if (!ok) return null;

            if (sizeBox.SelectedIndex == customIndex)
            {
                // Insert is disabled while the boxes are invalid, so this cannot fail from the UI;
                // the guard stays so a later change to the enable rule fails closed rather than
                // inserting a zero-size page. The orientation radios are disabled here (see
                // SyncCustomState), so the typed numbers are used exactly as entered.
                if (!TryReadCustom(out double customW, out double customH, out _)) return null;
                return (customW, customH);
            }

            var selected = sizes[sizeBox.SelectedIndex];
            double presetW = selected.W;
            double presetH = selected.H;
            if (rbLandscape.IsChecked == true && presetH > presetW) (presetW, presetH) = (presetH, presetW);
            if (rbPortrait.IsChecked == true && presetW > presetH) (presetW, presetH) = (presetH, presetW);
            return (presetW, presetH);
        }

        /// <summary>The Page size label and the preset list, with Custom… as the last entry.</summary>
        private (ComboBox SizeBox, int CustomIndex) BuildSizePicker(List<(string Name, double W, double H)> sizes, SolidColorBrush textSecondary, StackPanel root)
        {
            root.Children.Add(new TextBlock
            {
                Text = "Page size",
                Foreground = textSecondary,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            });

            var sizeBox = new ComboBox
            {
                Style = (Style)FindResource("DarkComboBox"),
                Height = 28
            };
            foreach (var s in sizes) sizeBox.Items.Add(s.Name);
            // "Custom…" sits one past the end of the presets, so its combo index IS sizes.Length —
            // every custom-only branch below tests that rather than a magic number.
            int customIndex = sizes.Count;
            sizeBox.Items.Add("Custom…");
            sizeBox.SelectedIndex = 0;
            root.Children.Add(sizeBox);

            return (sizeBox, customIndex);
        }

        /// <summary>The custom size entry (width, height, unit and a note), shown only while Custom… is selected.</summary>
        private (StackPanel CustomPanel, TextBox WidthBox, TextBox HeightBox, ComboBox UnitBox, TextBlock CustomNote) BuildCustomSizePanel(double currentWPt, double currentHPt, SolidColorBrush textPrimary, SolidColorBrush textSecondary, SolidColorBrush bgPanel, SolidColorBrush borderDim, SolidColorBrush accent, StackPanel root)
        {
            // ---- Custom size (revealed only while "Custom…" is the selection) ----
            // Points are the PDF's own unit, but nobody buys paper in points, so the entry is a
            // width/height pair plus a unit picker and the conversion to points happens on the way
            // out. The floor and ceiling are the format's, not ours: PDF 32000-1 puts a hard 14400
            // pt (200 in) limit on a page side, and a page thinner than a few points is a file no
            // viewer will draw anything on.

            TextBox NumBox() => new()
            {
                Width = 74,
                Height = 28,
                Foreground = textPrimary,
                Background = bgPanel,
                BorderBrush = borderDim,
                BorderThickness = new Thickness(1),
                CaretBrush = accent,
                Padding = new Thickness(6, 4, 6, 4),
                VerticalContentAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right
            };

            var customPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            var customRow = new StackPanel { Orientation = Orientation.Horizontal };
            var widthBox = NumBox();
            var heightBox = NumBox();
            var unitBox = new ComboBox
            {
                Style = (Style)FindResource("DarkComboBox"),
                Height = 28,
                Width = 120,
                Margin = new Thickness(8, 0, 0, 0)
            };
            foreach (var u in InsertPageUnits) unitBox.Items.Add(u.Name);
            unitBox.SelectedIndex = 0;

            customRow.Children.Add(widthBox);
            customRow.Children.Add(new TextBlock
            {
                Text = "×",
                Foreground = textSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0)
            });
            customRow.Children.Add(heightBox);
            customRow.Children.Add(unitBox);
            customPanel.Children.Add(customRow);

            // Doubles as the inline validation message (DangerRed) and, once the numbers are good,
            // the point equivalent — so the user can see what the PDF is actually going to get.
            // Deliberately not a second dialog: a modal on top of a modal to say "that is not a
            // number" is the kind of thing this app's dialogs exist to avoid.
            var customNote = new TextBlock
            {
                Foreground = textSecondary,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            customPanel.Children.Add(customNote);
            root.Children.Add(customPanel);

            return (customPanel, widthBox, heightBox, unitBox, customNote);
        }

        /// <summary>The Portrait / Landscape choice.</summary>
        private (RadioButton RbPortrait, RadioButton RbLandscape) BuildOrientationPicker(double currentWPt, double currentHPt, SolidColorBrush textPrimary, SolidColorBrush textSecondary, StackPanel root)
        {
            root.Children.Add(new TextBlock
            {
                Text = "Orientation",
                Foreground = textSecondary,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 14, 0, 6)
            });

            var orient = TDPdf.Controls.RadioGroupKeyboard.Apply(new StackPanel { Orientation = Orientation.Horizontal });
            var rbPortrait = new RadioButton
            {
                Content = "Portrait", IsChecked = currentWPt <= currentHPt,
                Foreground = textPrimary, Margin = new Thickness(0, 0, 16, 0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            var rbLandscape = new RadioButton
            {
                Content = "Landscape", IsChecked = currentWPt > currentHPt,
                Foreground = textPrimary,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            orient.Children.Add(rbPortrait);
            orient.Children.Add(rbLandscape);
            root.Children.Add(orient);

            return (rbPortrait, rbLandscape);
        }

        /// <summary>The Cancel and Insert buttons.</summary>
        private (Button CancelBtn, Button OkBtn) BuildInsertButtons(SolidColorBrush textPrimary, SolidColorBrush bgPanel, SolidColorBrush borderDim, SolidColorBrush accent, StackPanel root)
        {
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0)
            };
            var cancelBtn = new Button
            {
                Content = "Cancel",
                Width = 96, Height = 30,
                Margin = new Thickness(0, 0, 8, 0),
                Background = bgPanel,
                Foreground = textPrimary,
                BorderBrush = borderDim,
                Cursor = Cursors.Hand,
                IsCancel = true
            };
            var okBtn = new Button
            {
                Content = "Insert",
                Width = 96, Height = 30,
                Background = accent,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                BorderBrush = accent,
                Cursor = Cursors.Hand,
                IsDefault = true
            };
            buttons.Children.Add(cancelBtn);
            buttons.Children.Add(okBtn);
            root.Children.Add(buttons);

            return (cancelBtn, okBtn);
        }


        private void DocumentInfo_Click(object sender, RoutedEventArgs e) => ShowDocumentInfoDialog();

        // F12 / File ▸ Document Info… — view and edit the PDF's Document Information dictionary
        // (Title, Author, Subject, Keywords, Creator) plus a read-only structure summary. Edits are
        // applied to the live PdfSharpCore _doc.Info and the document is marked dirty, so they are
        // written by the normal save pipeline (doc.Save) the next time the user saves.
        private void ShowDocumentInfoDialog()
        {
            var doc = _doc;
            if (doc is null) { TdpDialog.Show(this, "Open a PDF first."); return; }

            var bgPanel       = BrushResource("BgPanel");
            var borderDim     = BrushResource("BorderDim");
            var textPrimary   = BrushResource("TextPrimary");
            var textSecondary = BrushResource("TextSecondary");
            var accent        = BrushResource("AccentGreen");

            // The shared dialog shell, so this follows the app size and stays on screen. Its body is
            // the stack below; the window-level font and foreground are inherited by the content.
            var (win, shellBody) = TdpDialog.CreateShell(this, "Document Info", 460);
            win.ShowInTaskbar = false;
            win.Foreground = textPrimary;
            win.FontFamily = new FontFamily("Segoe UI");
            win.FontSize = 12;

            var root = new StackPanel { Margin = new Thickness(16) };

            // Editable metadata field. Every value is a single-line metadata string (Enter is not a
            // newline), but it wraps and grows up to a cap, then scrolls — so long titles / keyword
            // lists aren't cramped. `tall` gives the keyword field more room.
            TextBox AddField(string label, string? value, bool tall = false)
            {
                root.Children.Add(new TextBlock
                {
                    Text = label,
                    Foreground = textSecondary,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 4)
                });
                var box = new TextBox
                {
                    Text = value ?? "",
                    Foreground = textPrimary,
                    Background = bgPanel,
                    BorderBrush = borderDim,
                    BorderThickness = new Thickness(1),
                    CaretBrush = accent,
                    Padding = new Thickness(6, 4, 6, 4),
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = false,
                    VerticalContentAlignment = VerticalAlignment.Top,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    MaxHeight = tall ? 110 : 72,
                    Margin = new Thickness(0, 0, 0, 12)
                };
                // This is its own Window, out of reach of MainWindow's implicit menu styles.
                TdpDialog.UseThemedTextMenu(box);
                root.Children.Add(box);
                return box;
            }

            // Read through InfoString: PdfSharpCore throws on any /Info entry that is not a string
            // (a "/Title null" or a number is common enough in the wild), which used to take the
            // whole dialog down. The shown values are kept so Save only writes a field the user
            // actually changed — otherwise a non-string entry, shown here as blank, would be
            // silently replaced with an empty string just for opening and saving the dialog.
            string title    = InfoString(() => doc.Info.Title);
            string author   = InfoString(() => doc.Info.Author);
            string subject  = InfoString(() => doc.Info.Subject);
            string keywords = InfoString(() => doc.Info.Keywords);
            string creator  = InfoString(() => doc.Info.Creator);
            var titleBox    = AddField("Title",    title);
            var authorBox   = AddField("Author",   author);
            var subjectBox  = AddField("Subject",  subject);
            var keywordsBox = AddField("Keywords", keywords, tall: true);
            var creatorBox  = AddField("Creator",  creator);

            root.Children.Add(new TextBlock
            {
                Text = BuildDocumentInfoSummary(doc, _currentFile),
                Foreground = textSecondary,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });

            // Design Phase 5: what the document's digital signatures state — observed, never "valid".
            // Built for any signed PDF, whether or not Electronic Signature is configured.
            try { if (ESignBuildDocumentInfoSignatures(doc, win) is { } signatures) root.Children.Add(signatures); }
            catch { /* the dialog's job is the metadata; a signature oddity must not take it down */ }

            // #243: the accessibility check is a window of its own; it opens once this dialog has closed.
            bool openAccessibility = false;
            var accessLink = new TextBlock
            {
                Text = "Check accessibility…",
                Foreground = accent,
                TextDecorations = TextDecorations.Underline,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 8, 0, 0)
            };
            accessLink.MouseLeftButtonUp += (_, _) => { openAccessibility = true; win.DialogResult = false; };
            root.Children.Add(accessLink);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0)
            };
            var cancelBtn = new Button
            {
                Content = "Cancel",
                Width = 96, Height = 30,
                Margin = new Thickness(0, 0, 8, 0),
                Background = bgPanel,
                Foreground = textPrimary,
                BorderBrush = borderDim,
                Cursor = Cursors.Hand,
                IsCancel = true
            };
            var saveBtn = new Button
            {
                Content = "Save",
                Width = 96, Height = 30,
                Background = accent,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                BorderBrush = accent,
                Cursor = Cursors.Hand,
                IsDefault = true
            };
            buttons.Children.Add(cancelBtn);
            buttons.Children.Add(saveBtn);
            root.Children.Add(buttons);

            shellBody.Children.Add(root);

            cancelBtn.Click += (_, _) => { win.DialogResult = false; };
            saveBtn.Click += (_, _) =>
            {
                // The setters replace the entry outright (PdfDictionary's indexer), so writing over
                // a key that held null or a number is safe; they are skipped only when unchanged.
                if (titleBox.Text    != title)    doc.Info.Title    = titleBox.Text;
                if (authorBox.Text   != author)   doc.Info.Author   = authorBox.Text;
                if (subjectBox.Text  != subject)  doc.Info.Subject  = subjectBox.Text;
                if (keywordsBox.Text != keywords) doc.Info.Keywords = keywordsBox.Text;
                if (creatorBox.Text  != creator)  doc.Info.Creator  = creatorBox.Text;
                MarkDirty(true);
                win.DialogResult = true;
            };

            win.Loaded += (_, _) => titleBox.Focus();
            win.ShowDialog();
            if (openAccessibility) ShowAccessibilityPanel();
        }

        /// <summary>
        /// One /Info string for display, or "" when the entry is absent or is not a string at all.
        /// PdfSharpCore's GetString throws InvalidCastException for a null, number, array or
        /// dictionary value, and a metadata oddity is no reason to fail the dialog showing it.
        /// </summary>
        private static string InfoString(Func<string?> read)
        {
            try { return read() ?? ""; }
            catch (InvalidCastException) { return ""; }
        }

        // Read-only structure summary for the Document Info dialog: Producer (may throw — guarded),
        // page count, PDF version, creation date (if present — guarded), and file size in KB.
        private static string BuildDocumentInfoSummary(PdfDocument doc, string? filePath)
        {
            var parts = new List<string>();
            string producer = InfoString(() => doc.Info.Producer);
            if (producer.Length > 0) parts.Add($"Producer: {producer}");
            parts.Add($"{doc.PageCount} pages");
            parts.Add($"PDF {doc.Version / 10}.{doc.Version % 10}");
            try { var d = doc.Info.CreationDate; if (d != default) parts.Add($"created {d:yyyy-MM-dd HH:mm}"); } catch { }
            try { if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath)) parts.Add(FormatFileSize(new FileInfo(filePath).Length)); } catch { }
            // Design §5.5: the same walk the save warning and the scrub use. Present, not valid —
            // TDPdf does not check signatures.
            int signed = TDPdf.Services.PdfSignatureScan.SignedFields(doc).Count;
            if (signed > 0)
                parts.Add($"Digitally signed: {signed} signature{(signed == 1 ? "" : "s")} (not checked by TDPdf; saving in TDPdf removes {(signed == 1 ? "it" : "them")})");
            return string.Join("\n", parts);
        }

        private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelectedPages(-1);

        private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelectedPages(+1);

        /// <summary>
        /// Moves the selected pages one place up (<paramref name="direction"/> -1) or down (+1),
        /// through the same block-move path the thumbnail drag uses.
        /// </summary>
        /// <remarks>
        /// #135: a contiguous run travels as a block, so the menu rows agree with the drag rather
        /// than being a second, one-page-only way to reorder. A NON-contiguous selection keeps the
        /// old single-page behaviour on purpose: gathering pages 2, 5 and 9 into a run is a real
        /// reorder and a reasonable thing to ask for by dragging to a visible insertion line, but it
        /// is not what a menu row reading "Move Page Up" promises, and it would be unrecoverable in
        /// one step.
        /// </remarks>
        private void MoveSelectedPages(int direction)
        {
            if (_doc is null) return;
            int[] from = SelectedPageIndices();
            if (from.Length == 0) return;
            if (from[^1] - from[0] != from.Length - 1)
            {
                if (PageList.SelectedIndex < 0) return;
                from = new[] { PageList.SelectedIndex };
            }

            // The drop gap is counted in the list as it stands, block included — so moving up one
            // place is the gap ABOVE the page before the block (from[0] - 1), and moving down one is
            // the gap BELOW the page after it (from[^1] + 2), which is one further than it looks.
            // PageBlockMove.Compute then subtracts the block itself back out. Out-of-range gaps are
            // exactly the cases with nowhere left to go, and Compute reports them as no-ops.
            int gap = direction < 0 ? from[0] - 1 : from[^1] + 2;
            if (gap < 0 || gap > _doc.PageCount) return;
            MovePageBlock(TDPdf.Services.PageBlockMove.Compute(_doc.PageCount, from, gap));
        }

        private async void SaveInPlace_Click(object sender, RoutedEventArgs e)
        {
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            // New / merged-on-drop / imported-image / raster-recovered docs have no real on-disk home
            // (their working file is a temp copy), so an in-place save would silently write to
            // %TEMP%. Route them to Save As. OriginalPath — not _currentFile — is the destination.
            if (_ctx.IsUntitled || string.IsNullOrEmpty(_ctx.OriginalPath)) { SaveAs_Click(sender, e); return; }
            if (!ConfirmSaveWithPendingRedactions()) return;
            if (!ConfirmSaveOverDigitalSignature(inPlace: true)) return;
            await SaveInPlaceAsync();
        }

        /// <summary>
        /// <see cref="PdfSaveNormalizer.Normalize"/> on the LIVE document, for the tools that hand it to
        /// an external pass (Redact, in-place text edit). The normalization strips any digital
        /// signature, so record that the file on disk still has one for the save warning.
        /// </summary>
        private void NormalizeLiveDocumentForTool()
        {
            if (_doc is null) return;
            if (TDPdf.Services.PdfSignatureScan.SignedFields(_doc).Count > 0
                || TDPdf.Services.PdfSignatureScan.HasUsageRights(_doc))
                _ctx.SignatureStrippedSinceSave = true;
            PdfSaveNormalizer.Normalize(_doc);
        }

        /// <summary>
        /// Gate every save on the digital signature it is about to destroy.
        /// </summary>
        /// <remarks>
        /// A TDPdf save rewrites the entire file, so any signature in it no longer covers the bytes
        /// it was made over. <see cref="PdfSaveNormalizer.ScrubDeadSignatures"/> removes it rather than writing one
        /// that fails validation, which is the right call — a broken signature reads as tampering,
        /// where an unsigned document merely reads as unsigned.
        ///
        /// The defect this fixes is not the removal, it is the silence. Opening a signed PDF and
        /// pressing Ctrl+S destroyed the signature with nothing on screen to say so, and the file
        /// on disk was already overwritten by the time anyone could notice. Returns false to
        /// abandon the save, in the shape of <see cref="ConfirmSaveWithPendingRedactions"/>.
        /// </remarks>
        /// <param name="inPlace">
        /// True when the save writes back over this tab's own file. Only then does a signature that a
        /// tool already removed from the live document (<see cref="DocumentContext.SignatureStrippedSinceSave"/>)
        /// still count: it is on disk, and this save is the one that overwrites it. Save As writes a
        /// new file and leaves the signed original alone.
        /// </param>
        private bool ConfirmSaveOverDigitalSignature(bool inPlace = false)
        {
            if (_doc is null) return true;
            int signed = TDPdf.Services.PdfSignatureScan.SignedFields(_doc).Count;
            bool rights = TDPdf.Services.PdfSignatureScan.HasUsageRights(_doc);
            if (signed == 0 && !rights)
            {
                if (!inPlace || !_ctx.SignatureStrippedSinceSave) return true;
                // Upstream 1.8.90 asks from the file on disk; this is the same question for the one
                // case where the live document no longer knows the answer.
                return TdpDialog.ShowYesNo(this,
                    "The file on disk carries a digital signature.\n\n" +
                    "An earlier Redact or text edit has already removed it from the open document, " +
                    "and saving over the file removes it there too.\n\n" +
                    "The original file on disk is unchanged until you continue. To keep the signed " +
                    "original, cancel and use Save As instead.",
                    "Save anyway", "Cancel",
                    "Saving Removes the Signature", MessageBoxImage.Warning, defaultToCancel: true) == MessageBoxResult.Yes;
            }

            string what = signed > 0
                ? $"This PDF carries {signed} digital signature{(signed == 1 ? "" : "s")}"
                : "This PDF carries usage rights";
            if (signed > 0 && rights) what += " and usage rights";

            var answer = TdpDialog.ShowYesNo(this,
                $"{what}.\n\n" +
                "Saving rewrites the whole file, which leaves any signature covering bytes that no " +
                "longer exist. TDPdf removes it rather than writing one that fails to validate, because a " +
                "broken signature looks like the document was tampered with, while an unsigned one only " +
                "looks unsigned.\n\n" +
                "The original file on disk is unchanged until you continue. To keep the signature, " +
                "cancel and work on a copy instead.",
                "Save anyway", "Cancel",
                "Saving Removes the Signature", MessageBoxImage.Warning, defaultToCancel: true);
            return answer == MessageBoxResult.Yes;
        }

        // ScrubSigFieldValues used to live here. It is gone rather than left unused: it was the
        // second copy of the /Kids walk, and PdfSignatureScan.SignedFields — which both the scrub
        // and the warning now share — is the first. Keeping a dead duplicate is how the two drift
        // back apart the next time someone edits "the" walker and picks the wrong one.

        /// <summary>
        /// Hashes <paramref name="path"/> off the UI thread as the baseline for
        /// <see cref="ConfirmSaveOverOutsideChangesAsync"/>; null forgets the baseline.
        /// </summary>
        private static void RecordOriginalFingerprint(DocumentContext ctx, string? path)
        {
            ctx.OriginalFingerprint = string.IsNullOrEmpty(path)
                ? null
                : (path, Task.Run(() => FileFingerprint.TryCapture(path)));
        }

        /// <summary>
        /// Before a save in place: if another program changed or removed the file since TDPdf
        /// opened or last saved it, ask before overwriting. Returns true to go ahead. "Save As"
        /// starts Save As and returns false.
        /// </summary>
        private async Task<bool> ConfirmSaveOverOutsideChangesAsync(string targetFile)
        {
            if (_ctx.OriginalFingerprint is not { } recorded
                || !FilePathPolicy.SamePath(recorded.Path, targetFile))
                return true;   // no baseline for this path (e.g. a working copy with no home)
            FileFingerprint? baseline;
            try { baseline = await recorded.Fingerprint; }
            catch { return true; }
            var state = await Task.Run(() => FileFingerprint.Compare(baseline, targetFile));
            string name = System.IO.Path.GetFileName(targetFile);
            switch (state)
            {
                case FileChangeState.Changed:
                {
                    var answer = TdpDialog.ShowYesNoCancel(this,
                        $"{name} was changed by another program since you opened it.\n\n" +
                        "Overwrite it anyway? The other program's changes would be lost.",
                        "Overwrite", "Save As...", "Cancel",
                        "File Changed on Disk", MessageBoxImage.Warning, defaultToCancel: true);
                    if (answer == MessageBoxResult.Yes) return true;
                    if (answer == MessageBoxResult.No) await SaveAsCore(removingPassword: false);
                    return false;
                }
                case FileChangeState.Missing:
                {
                    var answer = TdpDialog.ShowYesNo(this,
                        $"{name} is no longer where it was opened from. It may have been moved, renamed or deleted.\n\n" +
                        "Save the document somewhere else?",
                        "Save As...", "Cancel",
                        "File Not Found", MessageBoxImage.Warning);
                    if (answer == MessageBoxResult.Yes) await SaveAsCore(removingPassword: false);
                    return false;
                }
                default:
                    return true;
            }
        }

        /// <summary>
        /// Before a save in place that would remove or weaken the file's password protection (an
        /// AES-256 file opened with its owner password is written back with no password; one opened
        /// with the user password becomes 128-bit RC4; a 40-bit RC4 file stays 40-bit): say exactly what will happen and let the
        /// user save anyway, save elsewhere, or cancel. Asked once per document session. Returns
        /// true to go ahead. "Save As" starts Save As and returns false.
        /// </summary>
        private bool ConfirmProtectionChange(string targetFile)
        {
            var impact = ProtectedSave.Assess(_ctx.WasProtected, _ctx.Protection);
            if (impact == ProtectedSave.Impact.None || _ctx.ProtectionChangeAccepted) return true;

            var answer = TdpDialog.ShowYesNoCancel(this,
                ProtectedSave.ImpactMessage(impact, System.IO.Path.GetFileName(targetFile), _ctx.Protection),
                "Save Anyway", "Save As...", "Cancel",
                impact switch
                {
                    ProtectedSave.Impact.Removed => "Password Protection Will Be Removed",
                    ProtectedSave.Impact.Weak40Bit => "Weak Encryption Stays Weak",
                    _ => "Encryption Will Be Weakened",
                },
                MessageBoxImage.Warning, defaultToCancel: true);
            if (answer == MessageBoxResult.Yes)
            {
                _ctx.ProtectionChangeAccepted = true;
                return true;
            }
            if (answer == MessageBoxResult.No) SaveAs_Click(this, new RoutedEventArgs());
            return false;
        }

        /// <summary>
        /// Saves the active document back over the file the user opened. <paramref name="removingPassword"/>
        /// only changes the wording of the success status: the write itself IS the password removal,
        /// because the working document is already decrypted and PdfSharpCore never re-encrypts.
        /// </summary>
        private async Task SaveInPlaceAsync(bool removingPassword = false)
        {
            if (ReadOnlyGate.ProcessIsReadOnly) { SetStatus(ReadOnlyGate.RefusedStatus); return; }   // never writes the file
            using var op = Telemetry.StartOperation("SaveInPlace");
            if (_doc is null || _currentFile is null) return;
            CommitActiveTextBox();
            // Capture the destination once. This is the user's real document (OriginalPath), NOT the
            // working path: _currentFile points into %TEMP% after a decrypt-on-open, after any
            // structural edit (SaveTempAndReload) and after a #106 repair, and saving there would
            // update a temp file that is then deleted. Callers with no on-disk home route to Save As
            // before getting here; the fallback keeps this method total.
            string targetFile = _ctx.OriginalPath ?? _currentFile;
            if (!await ConfirmSaveOverOutsideChangesAsync(targetFile)) return;
            if (!removingPassword && !ConfirmProtectionChange(targetFile)) return;
            string status = "";

            // The unit of work retried by RunSaveWithRecoveryAsync. Reads _doc fresh each call so a
            // repair (which swaps _doc for a rebuilt copy) is picked up, and re-bakes annotations from
            // _annotations every time, so a retried save keeps all of the user's edits.
            async Task DoSaveAsync()
            {
                var doc = _doc!;
                PdfSaveNormalizer.Normalize(doc);   // strip dangling /Outlines, zero-size /CropBox, dead signatures
                bool hasAnnotations = _annotations.Values.Any(list => list.Count > 0) || HasPendingFormValues;

                // The user's own file keeps its password unless they asked to remove it (ProtectedSave).
                // The temp snapshots stay plain: TDPdf reopens them without a password.
                var saveToTarget = ProtectedSave.For(doc, removingPassword ? null : _ctx.Protection);

                if (hasAnnotations)
                {
                    var tempClean = NewTempPath("clean");
                    await _pdfDocumentService.SaveAsync(() => doc.Save(tempClean), CancellationToken.None);
                    DrawAnnotationsOnDocument();
                    ExceptionDispatchInfo? saveError = null;
                    try
                    {
                        await _pdfDocumentService.SaveAtomicAsync(saveToTarget, targetFile, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        saveError = ExceptionDispatchInfo.Capture(ex);
                    }

                    doc = await RestoreDocumentAsync(doc, tempClean, CancellationToken.None);
                    saveError?.Throw();
                    status = $"Saved {System.IO.Path.GetFileName(targetFile)}";
                }
                else
                {
                    await _pdfDocumentService.SaveAtomicAsync(saveToTarget, targetFile, CancellationToken.None);
                    status = $"Saved {System.IO.Path.GetFileName(targetFile)}";
                }
            }

            try
            {
                SetFileOperationBusy(true, "Saving...");
                await RunSaveWithRecoveryAsync(DoSaveAsync);
                MarkDirty(false);
                RecordOriginalFingerprint(_ctx, targetFile);   // our own write is the new baseline
                _ctx.SignatureStrippedSinceSave = false;   // the file on disk is now unsigned as well
                if (_ctx.WasProtected)
                {
                    if (!removingPassword && _ctx.Protection is { } kept)
                    {
                        // The save re-applied the source's password and permissions (ProtectedSave),
                        // so the file is still protected and so is this tab.
                        status += ProtectedSave.KeptNote(kept);
                    }
                    else
                    {
                        // #149: the file on disk no longer carries its password — either the user
                        // asked (Remove Password), or this document's protection could not be
                        // reproduced (a PDFium-repaired or rasterized copy). Say so rather than
                        // dropping it silently, and clear the flags: from here on this tab's file
                        // is unprotected.
                        _ctx.WasProtected = false;
                        _ctx.Protection = null;
                        status = removingPassword
                            ? $"Password protection removed from {System.IO.Path.GetFileName(targetFile)}"
                            : status + " (password protection removed)";
                    }
                }
                SetStatus(status);
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                Telemetry.TrackEvent("File.SaveFailed", new Dictionary<string, string>
                {
                    ["Operation"]     = "SaveInPlace",
                    ["ExceptionType"] = ex.GetType().FullName ?? "Unknown",
                });
                SetFileOperationBusy(false);
                TdpDialog.Show(this, $"Save failed:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetFileOperationBusy(false);
                ESignRefreshSignedState();   // the save stripped any signature from the live document
            }
        }

        // #149 (upstream KillerPDF v1.6.6): saves the open document back over the user's file with
        // its password protection dropped. There is nothing to strip at save time — the working
        // document has been decrypted since it was opened — so this is an in-place save that simply
        // does NOT re-apply the protection ordinary saves now keep (ProtectedSave); what the
        // command adds is the explicit, named way to ask for that (and the confirmation, because it
        // rewrites the user's file irreversibly). Routed through SaveInPlaceAsync so it gets the
        // same PdfSaveNormalizer.Normalize scrubs and #106 repair retry as every other save.
        private async void RemovePassword_Click(object sender, RoutedEventArgs e)
        {
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            if (!_ctx.WasProtected)
            {
                TdpDialog.Show(this, "This document is not password protected.",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            // No on-disk home to write back over (merged / imported / raster-recovered): the user
            // has to say where the unprotected copy goes.
            if (_ctx.IsUntitled || string.IsNullOrEmpty(_ctx.OriginalPath)) { await SaveAsCore(removingPassword: true); return; }

            var res = TdpDialog.Show(this,
                $"Save \"{System.IO.Path.GetFileName(_ctx.OriginalPath)}\" without its password protection?\n\n" +
                "The file is rewritten in place and anyone will be able to open it. TDPdf cannot put the password back.",
                "Remove Password", MessageBoxButton.OKCancel, MessageBoxImage.Warning, defaultToCancel: true);
            if (res != MessageBoxResult.OK) return;

            await SaveInPlaceAsync(removingPassword: true);
        }

        // Remove Password stays visible for discoverability but is only actionable when the ACTIVE
        // document actually came from a protected file. Recomputed every time the menu opens: the
        // flag is per tab and is cleared by the save that drops the protection.
        private void FileMenu_SubmenuOpened(object sender, RoutedEventArgs e)
        {
            _removePasswordMenuItem.IsEnabled = _doc is not null && _ctx.WasProtected;
            _reopenClosedTabMenuItem.IsEnabled = _closedTabs.Count > 0;
            UpdateESignatureMenu();   // MainWindow.ESignature.cs
        }

        /// <summary>
        /// Shows a Save dialog for a PDF and makes sure the chosen name ends in <c>.pdf</c>.
        /// </summary>
        /// <remarks>
        /// Upstream #450. The Windows dialog adds the filter's extension only to a name that has
        /// none, so "report.v2" or "scan.jpg" saved a PDF under that name — a file nothing would
        /// open as a PDF, and the dotted name is a common one. The extension is appended rather
        /// than substituted, so "report.v2" becomes "report.v2.pdf". The dialog's own overwrite
        /// prompt was for the name as typed, so when the corrected name exists the question is
        /// asked again here, and "No" goes back to the dialog.
        /// </remarks>
        private bool ShowPdfSaveDialog(SaveFileDialog dlg, FileDialogPurpose purpose = FileDialogPurpose.SaveAs, Window? owner = null)
        {
            owner ??= this;
            while (true)
            {
                if (!FileDialogs.ShowSave(dlg, purpose, owner)) return false;
                string name = dlg.FileName;
                if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return true;
                string corrected = name + ".pdf";
                dlg.FileName = corrected;
                if (!File.Exists(corrected)) return true;
                if (TdpDialog.Show(owner,
                        $"{System.IO.Path.GetFileName(corrected)} already exists.\nDo you want to replace it?",
                        "TDPdf", MessageBoxButton.YesNo, MessageBoxImage.Warning, defaultToCancel: true) == MessageBoxResult.Yes)
                    return true;
            }
        }

        private async void SaveAs_Click(object sender, RoutedEventArgs e) => await SaveAsCore(removingPassword: false);

        // removingPassword: File > Remove Password on a tab with no file of its own to overwrite
        // asks for a copy WITHOUT the password; an ordinary Save As keeps it.
        private async Task SaveAsCore(bool removingPassword)
        {
            if (ReadOnlyGate.ProcessIsReadOnly) { SetStatus(ReadOnlyGate.RefusedStatus); return; }
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            if (!ConfirmSaveWithPendingRedactions()) return;
            if (!ConfirmSaveOverDigitalSignature()) return;
            CommitActiveTextBox();
            var dlg = new SaveFileDialog { Filter = "PDF files|*.pdf", Title = "Save PDF as" };
            // #112: seed the dialog with the document's display name so Save As pre-fills the real
            // filename (not the tdpdf_temp_… working path). Guard every path call: for a merged/
            // imported doc the seed can be null/empty, and Path.GetFileName/GetFileNameWithoutExtension
            // throw on some runtimes — a crash before the dialog opens. A bad seed just opens defaults.
            try
            {
                string? seed = _ctx.DisplayName;
                if (string.IsNullOrWhiteSpace(seed)) seed = _currentFile;
                if (!string.IsNullOrWhiteSpace(seed))
                    dlg.FileName = System.IO.Path.GetFileName(seed);
            }
            catch { /* malformed seed path — just open the dialog with its defaults */ }
            if (!ShowPdfSaveDialog(dlg, FileDialogPurpose.SaveAs)) return;
            using var op = Telemetry.StartOperation("SaveAs");
            string targetFile = dlg.FileName;
            string status = "";

            // Retryable unit of work (see RunSaveWithRecoveryAsync / #106): reads _doc fresh and
            // re-bakes annotations each call so a repaired retry keeps every edit.
            async Task DoSaveAsync()
            {
                var doc = _doc!;
                PdfSaveNormalizer.Normalize(doc);   // strip dangling /Outlines, zero-size /CropBox, dead signatures
                bool hasAnnotations = _annotations.Values.Any(list => list.Count > 0) || HasPendingFormValues;

                // The user's own file keeps its password unless they asked to remove it (ProtectedSave).
                // The temp snapshots stay plain: TDPdf reopens them without a password.
                var saveToTarget = ProtectedSave.For(doc, removingPassword ? null : _ctx.Protection);

                if (hasAnnotations)
                {
                    var tempClean = NewTempPath("clean");
                    await _pdfDocumentService.SaveAsync(() => doc.Save(tempClean), CancellationToken.None);
                    DrawAnnotationsOnDocument();
                    ExceptionDispatchInfo? saveError = null;
                    try
                    {
                        await _pdfDocumentService.SaveAtomicAsync(saveToTarget, targetFile, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        saveError = ExceptionDispatchInfo.Capture(ex);
                    }

                    doc = await RestoreDocumentAsync(doc, tempClean, CancellationToken.None);
                    saveError?.Throw();
                    status = $"Saved with annotations to {System.IO.Path.GetFileName(targetFile)}";
                }
                else
                {
                    await _pdfDocumentService.SaveAtomicAsync(saveToTarget, targetFile, CancellationToken.None);
                    status = $"Saved to {System.IO.Path.GetFileName(targetFile)}";
                }
            }

            try
            {
                SetFileOperationBusy(true, "Saving...");
                await RunSaveWithRecoveryAsync(DoSaveAsync);
                MarkDirty(false);

                // The copy the user just chose is this tab's document from here on: point the tab
                // name and OriginalPath (the in-place save target, the session entry and the recent
                // list) at it, so a following Ctrl+S updates THAT file rather than the one
                // originally opened. The WORKING path (_currentFile) is deliberately left alone:
                // with pending annotations the saved file already has them baked in while
                // _annotations still holds them, so re-rendering from it would draw them twice.
                // OriginalPath is retargeted unconditionally — unlike an OPEN from %TEMP% (an
                // attachment or working artifact with no lasting home), a Save As INTO it is a
                // destination the user explicitly picked, and Ctrl+S must never silently fall back
                // to writing the file they saved away from. Recents keeps its own eligibility gate.
                _ctx.IsUntitled   = false;
                _ctx.OriginalPath = targetFile;
                RecordOriginalFingerprint(_ctx, targetFile);
                _ctx.SignatureStrippedSinceSave = false;   // this tab's file is now the unsigned copy
                SetDisplayName(System.IO.Path.GetFileName(targetFile));
                if (IsRecentEligiblePath(targetFile)) AddRecentFile(targetFile);
                if (_ctx.WasProtected)
                {
                    if (!removingPassword && _ctx.Protection is { } kept)
                    {
                        // The copy was written with the source's password and permissions.
                        status += ProtectedSave.KeptNote(kept);
                    }
                    else
                    {
                        // #149: the saved copy carries no password (asked for, or unreproducible).
                        _ctx.WasProtected = false;
                        _ctx.Protection = null;
                        status += " (password protection removed)";
                    }
                }
                SetStatus(status);
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                Telemetry.TrackEvent("File.SaveFailed", new Dictionary<string, string>
                {
                    ["Operation"]     = "SaveAs",
                    ["ExceptionType"] = ex.GetType().FullName ?? "Unknown",
                });
                SetFileOperationBusy(false);
                TdpDialog.Show(this, $"Save failed:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetFileOperationBusy(false);
                ESignRefreshSignedState();   // the save stripped any signature from the live document
            }
        }

        private async void SaveFlattened_Click(object sender, RoutedEventArgs e)
        {
            if (ReadOnlyGate.ProcessIsReadOnly) { SetStatus(ReadOnlyGate.RefusedStatus); return; }
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            // Flatten is not redaction, and is the easiest of the three saves to mistake for it.
            // It rasterises the page, so the marked words stop being selectable text — but they are
            // still there, in full, as pixels. Ask before writing a file the user has every reason
            // to believe is safe.
            if (!ConfirmSaveWithPendingRedactions()) return;
            if (!ConfirmSaveOverDigitalSignature()) return;
            CommitActiveTextBox();
            // #234: resolution first. Cancelling here ends the command before any file is touched.
            var optionSizes = GetPageSizes(_doc);
            double autoFirst = 150, autoLargest = 150;
            if (optionSizes.Count > 0)
            {
                var asTuples = optionSizes.Select(p => (p.WidthPoint, p.HeightPoint)).ToList();
                int largestIdx = Math.Max(0, FlattenResolution.LargestPage(asTuples));
                string readPath = _currentFile;
                try
                {
                    var auto = await Task.Run(() => FlattenResolution.ReadPageDpis(readPath, asTuples, 0, new HashSet<int> { 0, largestIdx }));
                    autoFirst = auto[0]; autoLargest = auto[largestIdx];
                }
                catch { /* the readout falls back to the 150 default */ }
            }
            if (_doc is null || _currentFile is null) return;   // closed while the readout was computed
            if (ShowFlattenOptionsDialog(optionSizes, autoFirst, autoLargest) is not { } flattenChoice) return;
            var dlg = new SaveFileDialog { Filter = "PDF files|*.pdf", Title = "Save Flattened PDF" };
            if (!ShowPdfSaveDialog(dlg, FileDialogPurpose.SaveFlattened)) return;
            using var op = Telemetry.StartOperation("SaveFlattened");
            var ct = BeginCancellableOp("Flattening page 1...  (Esc to cancel)");
            string targetFile = dlg.FileName;

            // Retryable unit of work (see RunSaveWithRecoveryAsync / #106): the fragile part is the
            // PdfSharpCore doc.Save that produces the flatten source; the raster flatten itself runs
            // through Docnet. Reads _doc fresh and re-bakes annotations each call.
            async Task DoSaveAsync()
            {
                var doc = _doc!;
                // Flatten writes a NEW file and leaves this tab's document where it was, but
                // PdfSaveNormalizer.Normalize works on the live document: it strips any digital
                // signature from it. Without the snapshot, the tab was left holding a signature-less
                // copy of a still-signed original, not dirty, with the "Digitally signed" indicator
                // cleared — so the next Ctrl+S silently overwrote the signed file, and the
                // save-over-signature warning could not fire because nothing looked signed any more.
                // Snapshot first, restore in the finally (a retry from RunSaveWithRecoveryAsync must
                // never start from an already-stripped document).
                var tempPristine = NewTempPath("pristine");
                await _pdfDocumentService.SaveAsync(() => doc.Save(tempPristine), CancellationToken.None);
                string? sourcePath = null;
                try
                {
                    PdfSaveNormalizer.Normalize(doc);   // strip dangling /Outlines, zero-size /CropBox, dead signatures
                    var pageSizes = GetPageSizes(doc);
                    bool hasAnnotations = _annotations.Values.Any(list => list.Count > 0) || HasPendingFormValues;
                    if (hasAnnotations)
                    {
                        var tempClean = NewTempPath("clean");
                        var tempBurned = sourcePath = NewTempPath("burned");
                        await _pdfDocumentService.SaveAsync(() => doc.Save(tempClean), CancellationToken.None);
                        DrawAnnotationsOnDocument();
                        ExceptionDispatchInfo? saveError = null;
                        try
                        {
                            await _pdfDocumentService.SaveAsync(() => doc.Save(tempBurned), CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            saveError = ExceptionDispatchInfo.Capture(ex);
                        }

                        doc = await RestoreDocumentAsync(doc, tempClean, CancellationToken.None);
                        saveError?.Throw();
                    }
                    else
                    {
                        var temp = sourcePath = NewTempPath("src");
                        await _pdfDocumentService.SaveAsync(() => doc.Save(temp), CancellationToken.None);
                    }

                    await _pdfDocumentService.SaveFlattenedAsync(sourcePath, targetFile, pageSizes, ct,
                        (page, total) => SetWorkerStatus($"Flattening page {page} of {total}...  (Esc to cancel)"), flattenChoice);
                }
                finally
                {
                    DropTempCopy(sourcePath);
                    await RestoreDocumentAsync(_doc!, tempPristine, CancellationToken.None);
                }
            }

            try
            {
                await RunSaveWithRecoveryAsync(DoSaveAsync);
                MarkDirty(false);
                // #149: a flatten always writes a brand-new rasterized document, so the export is
                // unprotected even when the source was. Say so — but do NOT clear WasProtected:
                // this wrote to a file the user picked, and THIS tab's own document is untouched.
                var flattenNote = _ctx.WasProtected ? " (password protection removed)" : string.Empty;
                SetStatus($"Flattened PDF saved to {System.IO.Path.GetFileName(targetFile)}{flattenNote}");
            }
            catch (OperationCanceledException)
            {
                // The destination is only touched by WriteAtomic's final move, which the token
                // guards, so a cancel leaves any existing file exactly as it was.
                SetStatus("Save Flattened canceled");
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                Telemetry.TrackEvent("File.SaveFailed", new Dictionary<string, string>
                {
                    ["Operation"]     = "SaveFlattened",
                    ["ExceptionType"] = ex.GetType().FullName ?? "Unknown",
                });
                EndCancellableOp();
                TdpDialog.Show(this, $"Flatten failed:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                EndCancellableOp();
                ESignRefreshSignedState();   // restored from the pre-flatten snapshot: a signed tab stays signed
            }
        }

        // Export tabular text from every page to a single CSV (which Excel opens
        // directly). Read-only: it never mutates the document, so the dirty flag is
        // untouched. Table detection is heuristic — see TableExtractor.
        private async void ExportTablesCsv_Click(object sender, RoutedEventArgs e)
        {
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            CommitActiveTextBox();

            var baseName = System.IO.Path.GetFileNameWithoutExtension(_ctx.DisplayName);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "tables";
            var dlg = new SaveFileDialog
            {
                Filter = "CSV (Comma delimited)|*.csv",
                Title = "Export Tables to CSV",
                FileName = baseName + ".csv"
            };
            if (!FileDialogs.ShowSave(dlg, FileDialogPurpose.ExportTables, this)) return;

            using var op = Telemetry.StartOperation("ExportTablesCsv");
            SetFileOperationBusy(true, "Exporting tables...");
            try
            {
                string sourcePath = _currentFile;
                var (csv, pages) = await Task.Run(() => TableExtractor.ExtractAllPagesCsv(sourcePath));
                if (pages == 0)
                {
                    SetFileOperationBusy(false);
                    TdpDialog.Show(this, "No extractable text was found to export.\n\nScanned/image-only PDFs have no selectable text to pull into a table.",
                        "TDPdf", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // UTF-8 with BOM so Excel renders accented characters correctly.
                await Task.Run(() => File.WriteAllText(dlg.FileName, csv, new System.Text.UTF8Encoding(true)));
                SetStatus($"Exported {pages} page(s) of tables to {System.IO.Path.GetFileName(dlg.FileName)}");
            }
            catch (Exception ex)
            {
                op.Fail(ex);
                Telemetry.TrackEvent("File.ExportFailed", new Dictionary<string, string>
                {
                    ["Operation"]     = "ExportTablesCsv",
                    ["ExceptionType"] = ex.GetType().FullName ?? "Unknown",
                });
                SetFileOperationBusy(false);
                TdpDialog.Show(this, $"Export failed:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetFileOperationBusy(false);
            }
        }

        private async Task<PdfDocument> RestoreDocumentAsync(PdfDocument currentDoc, string cleanPath, CancellationToken cancellationToken)
        {
            var restoredDoc = await _pdfDocumentService.OpenPdfSharpAsync(cleanPath, PdfDocumentOpenMode.Modify, cancellationToken);
            string? superseded = _currentFile;
            currentDoc.Close();
            _doc = restoredDoc;
            _currentFile = cleanPath;
            ShowSearchStatus();
            // Every save with marks or typed form values comes through here, so without this each one left
            // the copy before it in %TEMP% until the tab closed, with text that was redacted since.
            RetireWorkingCopy(superseded);
            // Pages of the continuous strip that were being drawn from the old copy are drawn from this one.
            if (IsContinuousFamily) MaintainContinuousWindow();
            return restoredDoc;
        }

        /// <summary>Deletes a one-off copy this tab made for a save or an export, once it has been read.</summary>
        private void DropTempCopy(string? path)
        {
            if (!string.Equals(path, _currentFile, StringComparison.OrdinalIgnoreCase)) _ctx.TempFiles.Retire(path);
        }

        // #106: Runs a save operation and, if it fails with a recoverable PdfSharpCore parse/serialize
        // error ("Cannot retrieve stream length.", "File streams are not yet implemented", a broken
        // xref, ...), repairs the current document through PDFium and retries the save exactly once.
        // The caller's saveAction re-bakes the in-memory annotations/edits every time it runs (via
        // DrawAnnotationsOnDocument, which reads _annotations — never cleared here), so the retried
        // file preserves all of the user's work. If the repair fails or the retry throws, the (final)
        // exception propagates to the caller's themed "Save failed" handler. Recovery is fully guarded
        // and can never itself crash the save.
        private async Task RunSaveWithRecoveryAsync(Func<Task> saveAction)
        {
            try
            {
                await saveAction();
            }
            catch (Exception ex) when (TDPdf.Services.PdfDocumentService.IsXRefException(ex))
            {
                Telemetry.TrackEvent("File.SaveRecoveryAttempt");
                if (!await TryRepairCurrentDocumentForSaveAsync()) throw;   // PDFium couldn't help — surface original
                await saveAction();                                        // retry once against the repaired source
            }
        }

        // #106: Rebuilds the current document through PDFium (which emits clean stream/xref structures)
        // and reopens it in place so a failed save can be retried against a repaired source. Reuses the
        // shared PdfiumInterop.TryPdfiumRepair helper (no second repair implementation). Fully guarded: returns false
        // — never throws — when repair is not possible, leaving the original failure to surface.
        private async Task<bool> TryRepairCurrentDocumentForSaveAsync()
        {
            var current = _currentFile;
            if (_doc is null || string.IsNullOrEmpty(current)) return false;
            try
            {
                var fixedPath = NewTempPath("fixed");
                bool ok = await System.Threading.Tasks.Task.Run(
                    () => TDPdf.Services.PdfiumInterop.TryPdfiumRepair(current!, fixedPath));
                if (!ok) { DropTempCopy(fixedPath); return false; }
                var repaired = await _pdfDocumentService.OpenPdfSharpAsync(
                    fixedPath, PdfDocumentOpenMode.Modify, CancellationToken.None);
                _doc?.Close();
                _doc = repaired;
                _currentFile = fixedPath;
                RetireWorkingCopy(current);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Per-page sizes for the flatten pass, in points, as the page is DISPLAYED.
        /// </summary>
        /// <remarks>
        /// These sizes become the page boxes of the rebuilt document, so they have to agree with
        /// what PDFium rasterised — and PDFium rasterises the CropBox, rotated. PdfPage.Width/Height
        /// agree on neither: they are MediaBox-derived, and their landscape swap reads /Rotate from
        /// the page's own dictionary, so a quarter turn INHERITED from a /Pages node reads as
        /// portrait. Either mismatch stretches a landscape raster onto a portrait page. Going
        /// through PdfPageGeometry.DisplaySize — the single home for this mapping, and the one the
        /// render, link, form-field and redaction paths already share — fixes both at once.
        /// </remarks>
        private static IReadOnlyList<PdfPageSize> GetPageSizes(PdfDocument doc)
        {
            var pageSizes = new List<PdfPageSize>(doc.PageCount);
            for (int i = 0; i < doc.PageCount; i++)
            {
                var (w, h) = PdfPageGeometry.DisplaySize(doc.Pages[i]);
                pageSizes.Add(new PdfPageSize(w, h));
            }
            return pageSizes;
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            Telemetry.TrackEvent("File.Print");
            if (_doc is null || _currentFile is null) { TdpDialog.Show(this, "Open a PDF first."); return; }
            CommitActiveTextBox();

            // Burn any pending annotations into a temp printable copy, preview/print from
            // that, then reload the clean document afterward so the on-screen editing
            // state is preserved.
            string? restorePath = null;
            string? printablePath = null;
            try
            {
                // As DISPLAYED — CropBox, rotated — for the same reason GetPageSizes above uses
                // DisplaySize: the preview rasterises through PDFium, which renders exactly that.
                // PdfPage.Width/Height are MediaBox-derived and miss an inherited /Rotate, which
                // made a rotated page read as portrait for the default orientation, and made
                // "Actual size" scale a cropped page by its uncropped MediaBox width.
                var pageSizes = new List<Size>(_doc.PageCount);
                for (int i = 0; i < _doc.PageCount; i++)
                {
                    var (w, h) = PdfPageGeometry.DisplaySize(_doc.Pages[i]);
                    pageSizes.Add(new Size(w, h));
                }

                // Form values typed since the last save count too, as they do for every other output
                // path: without them a filled-in form printed its old values (upstream 1.8.81).
                bool hasAnnotations = _annotations.Values.Any(list => list.Count > 0) || HasPendingFormValues;

                if (hasAnnotations)
                {
                    string cleanPath = NewTempPath("clean");
                    _doc.Save(cleanPath);
                    restorePath = cleanPath;

                    DrawAnnotationsOnDocument();
                    printablePath = NewTempPath("print");
                    _doc.Save(printablePath);
                }
                else
                {
                    // No annotations: save a throwaway printable copy so the preview
                    // window never reads the live file out from under us.
                    string tempPrint = NewTempPath("print");
                    try { _doc.Save(tempPrint); printablePath = tempPrint; }
                    catch
                    {
                        // Falling back to the saved file is only faithful when nothing has changed since
                        // it was saved. With unsaved edits (rotated, deleted or reordered pages) the
                        // printout would silently be the OLD document, so say so and let the user decide.
                        if (_isDirty && TdpDialog.Show(this,
                                "TDPdf couldn't make a print copy of the open document, so this would print " +
                                "the last saved version. Unsaved changes (such as rotated, deleted or " +
                                "reordered pages) will not be in the printout.\n\nPrint the last saved version anyway?",
                                "TDPdf", MessageBoxButton.YesNo, MessageBoxImage.Warning, defaultToCancel: true) != MessageBoxResult.Yes)
                        {
                            SetStatus("Print canceled");
                            return;
                        }
                        printablePath = _currentFile;
                    }
                }

                var preview = new TDPdf.Services.PrintPreviewWindow(this, printablePath, pageSizes);
                bool? printed = preview.ShowDialog();
                SetStatus(printed == true ? $"Sent {preview.PrintedPageCount} page(s) to printer" : "Print canceled");
            }
            catch (Exception ex)
            {
                Telemetry.TrackEvent("File.PrintFailed", new Dictionary<string, string>
                {
                    ["ExceptionType"] = ex.GetType().FullName ?? "Unknown",
                });
                TdpDialog.Show(this, $"Print failed:\n{ex.Message}", "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (restorePath is not null)
                    ReloadPrintedDocument(restorePath);

                // Clean up the temp printable copy (the clean/reload copy is now the
                // live document, so never delete that one).
                if (printablePath is not null && printablePath != _currentFile && printablePath != restorePath)
                    try { File.Delete(printablePath); } catch { /* best effort */ }
            }
        }

        private void ReloadPrintedDocument(string path)
        {
            var previous = _doc;
            PdfDocument? reopened = null;
            string reopenedPath = path;
            try
            {
                reopened = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
            }
            catch (Exception ex) when (TDPdf.Services.PdfDocumentService.IsOwnerPasswordException(ex))
            {
                // Same trap as PdfDocumentService.OpenCore: PdfSharpCore's ReadOnly parser walks into
                // a broken hint table on a malformed linearized file and throws an array-index error.
                // The throw happens INSIDE this catch clause, so nothing on this try could catch it —
                // and this method runs from Print_Click's finally block, where an escaping exception
                // replaces whatever was already in flight. Contain it, then try a PDFium-repaired copy.
                try
                {
                    reopened = PdfReader.Open(path, PdfDocumentOpenMode.ReadOnly);
                }
                catch
                {
                    var fixedPath = NewTempPath("fixed");
                    try
                    {
                        if (TDPdf.Services.PdfiumInterop.TryPdfiumRepair(path, fixedPath))
                        {
                            reopened = PdfReader.Open(fixedPath, PdfDocumentOpenMode.Modify);
                            reopenedPath = fixedPath;
                        }
                    }
                    catch { reopened = null; }
                }
            }

            if (reopened is null)
            {
                // Nothing could reopen the pre-print copy. Keep the live document (which now has the
                // annotations burned in) rather than throwing out of Print_Click's finally block.
                SetStatus("Printed, but the pre-print copy could not be reloaded. Use Save As to keep your work.");
                return;
            }

            // Retires the pre-print working copy too, which used to stay in %TEMP% until the tab closed.
            AdoptWorkingFile(reopenedPath, reopened);
            if (reopenedPath != path) DropTempCopy(path);   // PDFium had to repair it, and the repaired copy is in use
        }

        // ============================================================
        // Drag/drop: folders, .zip archives, images, and multi-file drops
        // ============================================================
        // Entry point for any file/folder/archive drop. Expands dropped folders (recursively)
        // and .zip archives, then opens the collected PDFs/images — asking merge-vs-separate
        // when there is more than one.

        private static readonly string[] DropImageExt = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff" };
        private static bool IsPdfPath(string p)      => p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        private static bool IsImagePath(string p)    => DropImageExt.Any(ext => p.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        private static bool IsOpenablePath(string p) => IsPdfPath(p) || IsImagePath(p);

        private async Task OnPathsDropped(string[] paths)
        {
            var found    = new List<string>();
            var books    = new List<string>();   // EPUB and DjVu: converted and opened one per tab, never merged
            var tempDirs = new List<string>();   // extracted-zip temp dirs we may need to clean up
            bool expanded = false;               // a folder or archive was expanded
            try
            {
                foreach (var p in paths)
                {
                    if (Directory.Exists(p)) { expanded = true; CollectOpenable(p, found); }
                    else if (p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        string? zipRefusal = ZipLimits.Refusal(p);
                        if (zipRefusal != null)
                        {
                            TdpDialog.Show(this, $"\"{System.IO.Path.GetFileName(p)}\" was not opened because {zipRefusal}.",
                                "TDPdf", MessageBoxButton.OK, MessageBoxImage.Warning);
                            continue;
                        }
                        var dir = ExtractZipToTemp(p);
                        if (dir != null) { expanded = true; tempDirs.Add(dir); CollectOpenable(dir, found); }
                    }
                    else if (IsBookPath(p)) books.Add(p);
                    else if (IsOpenablePath(p)) found.Add(p);
                }
            }
            catch (Exception ex)
            {
                CleanupDirs(tempDirs);
                TdpDialog.Show(this, $"Could not read the dropped items:\n{ex.Message}",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            foreach (var book in books) await OpenInTabAsync(book);
            if (found.Count == 0 && books.Count > 0) { CleanupDirs(tempDirs); return; }

            if (found.Count == 0)
            {
                CleanupDirs(tempDirs);
                SetStatus("Nothing to open. Drop PDFs, images, folders, or .zip archives");
                return;
            }

            // Guard against a folder/archive holding a huge number of files: opening or merging them
            // all could exhaust memory. Cap to a sane maximum, opening only the first N (name-sorted).
            const int MaxDropFiles = 50;
            if (found.Count > MaxDropFiles)
            {
                int total = found.Count;
                var proceed = TdpDialog.Show(this,
                    $"The drop contains {total} openable files. Open only the first {MaxDropFiles} (sorted by name)?",
                    "TDPdf", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (proceed != MessageBoxResult.OK) { CleanupDirs(tempDirs); SetStatus("Drop cancelled"); return; }
                found.Sort(StringComparer.OrdinalIgnoreCase);
                found = found.GetRange(0, MaxDropFiles);
                SetStatus($"Opening the first {MaxDropFiles} of {total} dropped files");
            }

            // A single dropped file (no folder/zip expansion) opens directly, preserving today's
            // single-PDF-drop behavior.
            if (!expanded && found.Count == 1) { await OpenDroppedAsync(found[0]); return; }

            var choice = TdpDialog.Show(this,
                $"Open {found.Count} items?\n\nYes = merge them into one PDF\nNo = open each in its own tab",
                "TDPdf", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (choice == MessageBoxResult.Yes)
                await OpenMergedAsync(found, tempDirs);       // async: builds on a background thread, then owns temp cleanup
            else if (choice == MessageBoxResult.No)
                await OpenSeparatelyAsync(found, tempDirs);   // keep temp for the session; opened docs may reference extracted files
            else
                CleanupDirs(tempDirs);                        // cancelled
        }

        /// <summary>
        /// Opens a file handed to us from outside the window: the command line, an Explorer "Open with",
        /// or a second launch forwarded over the single-instance pipe. A PDF opens as it always has; a
        /// picture (jpg, png, bmp, gif, tif) goes through the same images-to-PDF import as a drop, into a
        /// new unsaved tab. With a <paramref name="page"/> the document then shows that page, and one that
        /// is already open here is shown in its tab instead of being opened a second time.
        /// </summary>
        private async Task OpenRequestedPathAsync(string path, int? page = null)
        {
            if (page is int wanted && await FindOpenTabAsync(path) is { } open)
            {
                ShowTabAtPage(open, wanted);
                return;
            }
            var before = _ctx.Doc;
            if (IsImagePath(path))
                await OpenImagesAsImportedTabAsync(new[] { path }, System.IO.Path.GetFileName(path));
            else
                await OpenInTabAsync(path);
            // A failed or cancelled open leaves the tab that was there, which must not move.
            if (page is not int number || _ctx.Doc is null || ReferenceEquals(_ctx.Doc, before)) return;
            var opened = _ctx;
            // After the open's own view setup, as in ApplyTabViewStateAsync.
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            if (ReferenceEquals(_ctx, opened)) ShowTabAtPage(opened, number);
        }

        /// <summary>
        /// The tab that has <paramref name="path"/> open, or null when there is none or another program has
        /// rewritten the file since: a new page number belongs to the new file, which then opens in its own tab.
        /// </summary>
        private async Task<DocumentContext?> FindOpenTabAsync(string path)
        {
            if (_isFileOperationBusy) return null;
            var tab = _tabs.FirstOrDefault(t => t.Doc is not null && FilePathPolicy.SamePath(t.OriginalPath, path));
            if (tab is null) return null;
            if (tab.OriginalFingerprint is { } recorded && FilePathPolicy.SamePath(recorded.Path, path))
            {
                var baseline = await recorded.Fingerprint;
                if (await Task.Run(() => FileFingerprint.Compare(baseline, path)) == FileChangeState.Changed) return null;
            }
            return !_isFileOperationBusy && _tabs.Contains(tab) && tab.Doc is not null ? tab : null;
        }

        /// <summary>Brings a tab to the front on the given page (from 1).</summary>
        private void ShowTabAtPage(DocumentContext tab, int page)
        {
            if (tab.Doc is null) return;
            int count = tab.Doc.PageCount;
            var (index, beyond) = OpenRequest.PageIndex(page, count);
            if (!ReferenceEquals(_ctx, tab))
            {
                // Activated on the wanted page, without the scroll position it was left at.
                tab.SelectedPageIndex = index;
                ActivateContext(tab);
                _resumeScroll = null;
                RebuildTabStrip();
            }
            else if (index != PageList.SelectedIndex)
            {
                RecordNavJump();
                PageList.SelectedIndex = index;
            }
            if (beyond) SetStatus($"There is no page {page}: this document has {count} page{(count == 1 ? "" : "s")}");
        }

        private async Task OpenDroppedAsync(string path)
        {
            if (IsPdfPath(path)) await OpenInTabAsync(path);
            else await OpenImagesAsImportedTabAsync(new[] { path }, System.IO.Path.GetFileName(path));
        }

        private async Task OpenSeparatelyAsync(List<string> found, List<string> tempDirs)
        {
            // Same reasoning as Open_Click: OpenInTabAsync's own bookkeeping has no try/catch of its
            // own, so one bad item in the drop used to be able to abort every item after it with no
            // indication why fewer tabs than expected showed up.
            int failed = 0;
            foreach (var f in found)
            {
                try
                {
                    if (IsPdfPath(f))
                    {
                        await OpenInTabAsync(f);
                        // A PDF that came out of a dropped .zip lives in an extraction folder TDPdf made
                        // under %TEMP% and that the OS eventually clears — a working file, not the user's
                        // document, so it must never be an in-place save target. Dropping OriginalPath
                        // routes Ctrl+S to Save As. Files dropped directly keep their real path and save
                        // normally, including the ones a user genuinely keeps under %TEMP%.
                        if (IsUnderAnyDirectory(f, tempDirs) && _doc is not null &&
                            string.Equals(_currentFile, f, StringComparison.OrdinalIgnoreCase))
                        {
                            _ctx.OriginalPath = null;
                            _ctx.TempFiles.Track(f);   // deleted when this tab closes; the startup sweep takes the rest
                        }
                    }
                    else await OpenImagesAsImportedTabAsync(new[] { f }, System.IO.Path.GetFileName(f));
                }
                catch (Exception ex)
                {
                    failed++;
                    Telemetry.TrackCrash(ex, "Open.DroppedSeparately", recoverable: true);
                }
            }
            SetStatus(failed == 0
                ? $"Opened {found.Count} item(s) in separate tabs"
                : $"Opened {found.Count - failed} of {found.Count} item(s) in separate tabs; {failed} failed");
            // Extracted-zip temp dirs are intentionally NOT deleted here: an imported-image tab keeps
            // no handle, but a PDF opened directly from an extracted folder is read lazily, so the
            // extracted files must survive for the session. Each PDF is owned by its tab and deleted
            // when the tab closes; the folders themselves go in the startup sweep
            // (TempFilePolicy.SweepZipDirectories).
        }

        // Builds ONE combined PDF from the dropped files on a background thread, then opens it as an
        // unsaved tab (Save routes to Save As). Owns cleanup of the extracted-zip temp dirs.
        private async Task OpenMergedAsync(List<string> found, List<string> tempDirs)
        {
            SetStatus($"Merging {found.Count} dropped items…");
            string? tempPath;
            var report = new CombineReport();
            try
            {
                // Build off the UI thread so the window stays responsive while it works.
                tempPath = await Task.Run(() => BuildCombinedPdf(found, report));
            }
            catch (Exception ex)
            {
                CleanupDirs(tempDirs);
                TdpDialog.Show(this, $"Could not merge the dropped files:\n{ex.Message}",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (tempPath is null)
            {
                CleanupDirs(tempDirs);
                SetStatus("Nothing could be read from the dropped files");
                if (report.Text() is { } nothing)
                    TdpDialog.Show(this, nothing, "TDPdf", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            await OpenInTabAsync(tempPath);
            FinalizeUnsavedTab(tempPath, "Combined.pdf", $"Merged {found.Count - report.Skipped} item(s) into one PDF");
            CleanupDirs(tempDirs);
            if (report.Text() is { } told)
                TdpDialog.Show(this, told, "TDPdf", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Opens the given image(s) as a single unsaved imported-PDF tab (same UNSAVED flow as New:
        // dirty orange Save icon, Save routes to Save As, Close warns).
        private async Task OpenImagesAsImportedTabAsync(string[] images, string displayName)
        {
            string tempPath;
            try { tempPath = BuildPdfFromImages(images); }
            catch (Exception ex)
            {
                TdpDialog.Show(this, $"Could not import the image(s):\n{ex.Message}",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            await OpenInTabAsync(tempPath);
            FinalizeUnsavedTab(tempPath, displayName, $"Imported {images.Length} image(s)");
        }

        // After OpenInTabAsync has loaded a working file TDPdf itself created, mark the active tab as
        // having no on-disk home. Guarded so a failed/reverted open (which returns to the previous
        // tab) is left untouched. <paramref name="markDirty"/> is false for a blank New document:
        // it has nothing unsaved in it yet, so closing it must not prompt.
        private void FinalizeUnsavedTab(string tempPath, string displayName, string status, bool markDirty = true)
        {
            if (_doc is null || !string.Equals(_currentFile, tempPath, StringComparison.OrdinalIgnoreCase))
                return;   // open failed and reverted to a different tab — don't clobber it
            SetDisplayName(displayName);
            _ctx.IsUntitled = true;     // no real on-disk home yet → Ctrl+S routes to Save As
            _ctx.OriginalPath = null;   // the working file is a TDPdf-created temp, never a save target
            if (markDirty) MarkDirty(true);
            SetStatus(status);
            RebuildTabStrip();
        }

        // Recursively gathers the PDFs and images under a folder, in a stable name order.
        private static void CollectOpenable(string dir, List<string> found)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
            catch { return; }
            foreach (var f in files.Where(IsOpenablePath).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                found.Add(f);
        }

        // True when path sits inside any of dirs. Compares full paths with a trailing separator so a
        // sibling folder whose name merely starts with the same text cannot match.
        private static bool IsUnderAnyDirectory(string path, List<string> dirs)
        {
            try
            {
                string full = System.IO.Path.GetFullPath(path);
                foreach (var d in dirs)
                {
                    if (string.IsNullOrWhiteSpace(d)) continue;
                    string dir = System.IO.Path.GetFullPath(d);
                    if (!dir.EndsWith(System.IO.Path.DirectorySeparatorChar))
                        dir += System.IO.Path.DirectorySeparatorChar;
                    if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { /* malformed path — treat as not extracted */ }
            return false;
        }

        private static string? ExtractZipToTemp(string zipPath)
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tdpdf-zip-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Directory.CreateDirectory(dir);
                ZipLimits.ExtractToDirectory(zipPath, dir);
                return dir;
            }
            catch { try { Directory.Delete(dir, true); } catch { } return null; }
        }

        private static void CleanupDirs(List<string> dirs)
        {
            foreach (var d in dirs) { try { Directory.Delete(d, true); } catch { } }
        }

        // Builds one PDF from a mix of PDFs (pages imported in order) and images (one page each).
        // Unreadable / encrypted entries are skipped rather than aborting the whole merge, and named in
        // skipped so the caller can say so. Returns a temp PDF path, or null if nothing could be read.
        private static string? BuildCombinedPdf(List<string> files, CombineReport report)
        {
            using var outPdf = new PdfDocument();
            foreach (var f in files)
            {
                if (IsPdfPath(f))
                {
                    try
                    {
                        if (PdfPageAssembly.AppendFile(outPdf, f, () => TDPdf.Services.TempFilePolicy.NewPath("fixed")).Repaired) report.Repaired(f);
                    }
                    catch (Exception ex) { report.Skip(f, ex); }
                }
                else
                {
                    int first = outPdf.PageCount;
                    try { AddImagePagesFromFile(outPdf, f); } catch (Exception ex) { report.Skip(f, ex); }
                    PdfPageLabels.Append(outPdf, first, null);
                }
            }

            if (outPdf.PageCount == 0) return null;
            string outPath = TDPdf.Services.TempFilePolicy.NewPath("combined");
            outPdf.Save(outPath);
            return outPath;
        }

        // Builds a PDF where each page is exactly one source image (multi-frame TIFF/GIF expand to one
        // page per frame). Page size matches the image's physical size at its own DPI (96 if none).
        private static string BuildPdfFromImages(string[] imagePaths)
        {
            using var pdf = new PdfDocument();
            foreach (var path in imagePaths) AddImagePagesFromFile(pdf, path);
            if (pdf.PageCount == 0) throw new InvalidOperationException("No images could be read.");
            string outPath = TDPdf.Services.TempFilePolicy.NewPath("imported");
            pdf.Save(outPath);
            return outPath;
        }

        // Appends one page per image frame. Page size matches the image's physical size at its own DPI.
        private static void AddImagePagesFromFile(PdfDocument pdf, string path)
        {
            using var img = System.Drawing.Image.FromFile(path);
            var dim = new System.Drawing.Imaging.FrameDimension(img.FrameDimensionsList[0]);
            int frameCount = Math.Max(1, img.GetFrameCount(dim));

            // #366: a source that is ALREADY a JPEG goes into the PDF byte for byte. The loop below
            // redraws every frame into a 32bpp bitmap and re-encodes it as PNG, which PdfSharpCore
            // then stores as 24-bit RGB FlateDecode — so importing a 400 KB phone photo produced a
            // 12 MB page, and the picture in the file was no longer the picture the user chose.
            //
            // Note that handing the JPEG bytes to XImage would NOT have fixed it: PdfSharpCore's
            // image source decodes the stream and saves it again at quality 75. Only writing the
            // XObject directly (PdfPageImageEncoder) leaves the original bytes alone.
            //
            // Single-frame only — a multi-frame TIFF/GIF is one page per frame and cannot be one
            // pass-through image — and only for the JPEG variants /DCTDecode actually covers; the
            // sniff refuses anything else, which falls through to the lossless path unchanged.
            if (frameCount == 1
                && PdfPageImageEncoder.TryReadPassThroughJpeg(path) is { } jpeg
                && jpeg.PixelWidth == img.Width && jpeg.PixelHeight == img.Height)
            {
                double jpegDpiX = img.HorizontalResolution > 0 ? img.HorizontalResolution : 96.0;
                double jpegDpiY = img.VerticalResolution   > 0 ? img.VerticalResolution   : 96.0;
                var jpegPage = pdf.AddPage();
                jpegPage.Width  = img.Width  * 72.0 / jpegDpiX;
                jpegPage.Height = img.Height * 72.0 / jpegDpiY;
                PdfPageImageEncoder.PaintFullPage(
                    pdf, jpegPage, jpeg, jpegPage.Width.Point, jpegPage.Height.Point);
                return;
            }

            for (int f = 0; f < frameCount; f++)
            {
                img.SelectActiveFrame(dim, f);

                int wpx = img.Width, hpx = img.Height;
                double dpiX = img.HorizontalResolution > 0 ? img.HorizontalResolution : 96.0;
                double dpiY = img.VerticalResolution   > 0 ? img.VerticalResolution   : 96.0;
                double wPt = wpx * 72.0 / dpiX;
                double hPt = hpx * 72.0 / dpiY;

                // Copy the active frame to a fresh 32bpp bitmap, then encode PNG (XImage reads that).
                byte[] png;
                using (var frame = new System.Drawing.Bitmap(wpx, hpx,
                           System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = System.Drawing.Graphics.FromImage(frame))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, wpx, hpx);
                    }
                    using var ms = new MemoryStream();
                    frame.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    png = ms.ToArray();
                }

                var page = pdf.AddPage();
                page.Width  = wPt;   // XUnit implicitly treats a double as points
                page.Height = hPt;

                using var gfx  = XGraphics.FromPdfPage(page);
                using var xImg = XImage.FromStream(() => new MemoryStream(png));
                gfx.DrawImage(xImg, 0, 0, wPt, hPt);
            }
        }

        // ============================================================
        // Recent files (MRU) — most-recent first, capped at 10
        // ============================================================
        private const int RecentFilesMax = 10;

        // A path is eligible for the recent list only if it is a genuine, existing on-disk file that
        // does NOT live under the temp directory — that is where New / merged-on-drop / imported-image
        // working copies live, and those have no lasting saved location worth remembering.
        private static bool IsRecentEligiblePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                if (!System.IO.File.Exists(path)) return false;
                string full = System.IO.Path.GetFullPath(path);
                string temp = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
                return !full.StartsWith(temp, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // Reads the stored list, dropping any entry that no longer exists on disk. Entries are
        // normalised to full paths and de-duplicated case-insensitively: older builds stored paths
        // as given (forward slashes, relative segments), so one file could be listed twice.
        private static List<string> GetRecentFiles()
        {
            var list = new List<string>();
            var raw = TDPdf.Properties.Settings.Default.RecentFiles;
            if (string.IsNullOrEmpty(raw)) return list;
            foreach (var p in TDPdf.Services.FilePathPolicy.NormalizeDistinct(raw.Split('|')))
            {
                try { if (System.IO.File.Exists(p)) list.Add(p); } catch { }
            }
            return list;
        }

        private void AddRecentFile(string path)
        {
            // #146: the privacy toggle stops the list growing at the single write path. Reads are
            // left alone deliberately — turning the toggle on empties the store, so there is
            // nothing left to read, and turning it back off starts an empty list rather than
            // resurrecting the old one.
            if (TDPdf.Properties.Settings.Default.DontRememberRecentFiles) return;
            if (string.IsNullOrWhiteSpace(path)) return;
            string normalized;
            try { normalized = System.IO.Path.GetFullPath(path); } catch { normalized = path; }

            var list = GetRecentFiles();
            list.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, normalized);
            while (list.Count > RecentFilesMax) list.RemoveAt(list.Count - 1);

            TDPdf.Properties.Settings.Default.RecentFiles = string.Join("|", list);   // '|' is illegal in Windows paths
            TDPdf.Properties.Settings.Default.Save();
            RefreshRecentFilesUi();
        }

        /// <summary>Forgets the recent files and the folders they and other picked files were in.</summary>
        private void ClearRecentFiles()
        {
            TDPdf.Properties.Settings.Default.RecentFiles = "";
            TDPdf.Properties.Settings.Default.RecentFolders = "";   // offered in every open and save dialog
            TDPdf.Properties.Settings.Default.Save();
            RefreshRecentFilesUi();
        }

        private void ClearRecent_Click(object sender, RoutedEventArgs e) => ClearRecentFiles();

        // Rebuilds the start-screen recent-files list (hidden when there are none).
        private void RefreshRecentFilesUi()
        {
            _recentFilesList.Children.Clear();
            var recents = GetRecentFiles();
            if (recents.Count == 0) { _recentFilesBox.Visibility = Visibility.Collapsed; return; }
            _recentFilesBox.Visibility = Visibility.Visible;
            foreach (var path in recents)
                _recentFilesList.Children.Add(MakeRecentRow(path));
        }

        // A single clickable recent-files row: PDF glyph + filename (primary) + dimmed full path.
        private Button MakeRecentRow(string path)
        {
            string fileName = System.IO.Path.GetFileName(path);

            var glyph = new TextBlock
            {
                Text       = "\uE8A5",   // Segoe MDL2 "Document"
                FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                FontSize   = 18,
                Foreground = BrushResource("AccentGreen"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin     = new Thickness(0, 0, 10, 0)
            };

            var nameText = new TextBlock
            {
                Text         = fileName,
                FontFamily   = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize     = 13,
                Foreground   = BrushResource("TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var pathText = new TextBlock
            {
                Text         = path,
                FontFamily   = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize     = 11,
                Foreground   = BrushResource("TextSecondary"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textCol.Children.Add(nameText);
            textCol.Children.Add(pathText);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(glyph, 0);
            Grid.SetColumn(textCol, 1);
            grid.Children.Add(glyph);
            grid.Children.Add(textCol);

            var normal = (System.Windows.Media.Brush)System.Windows.Media.Brushes.Transparent;
            var hover  = BrushResource("BgHover");
            var btn = new Button
            {
                Content                    = grid,
                Background                 = normal,
                BorderThickness            = new Thickness(0),
                Padding                    = new Thickness(8, 6, 8, 6),
                Cursor                     = Cursors.Hand,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Template                   = MakeRecentRowTemplate(),
                ToolTip                    = path
            };
            AutomationProperties.SetName(btn, "Open " + fileName);
            btn.MouseEnter += (_, _2) => btn.Background = hover;
            btn.MouseLeave += (_, _2) => btn.Background = normal;
            btn.Click      += async (_, _2) => await OpenRecentAsync(path);
            return btn;
        }

        // Minimal chrome-free button template (Border + ContentPresenter) so the row shows only our
        // hover background — mirrors the pattern used by TdpDialog's buttons.
        private static ControlTemplate MakeRecentRowTemplate()
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetBinding(Border.BackgroundProperty,
                new System.Windows.Data.Binding("Background")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            border.SetBinding(Border.PaddingProperty,
                new System.Windows.Data.Binding("Padding")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(cp);
            return new ControlTemplate(typeof(Button)) { VisualTree = border };
        }

        private async Task OpenRecentAsync(string path)
        {
            if (System.IO.File.Exists(path)) { await OpenInTabAsync(path); return; }
            TdpDialog.Show(this, $"That file is no longer available:\n{path}",
                "TDPdf", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshRecentFilesUi();   // drop the now-missing entry
        }

        // Recent-files dropdown on the Open toolbar button (right-click).
        private void OpenBtn_RightButtonUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var menu = new ContextMenu();
            var recents = GetRecentFiles();
            if (recents.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = "No recent files", IsEnabled = false });
            }
            else
            {
                foreach (var p in recents)
                {
                    string path = p;   // capture
                    var item = MakeMenuItem(System.IO.Path.GetFileName(path), async (_, _2) => await OpenRecentAsync(path),
                                            null, null, "\uE8A5", literalHeader: true);
                    item.ToolTip = path;
                    menu.Items.Add(item);
                }
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeMenuItem("Clear List", (_, _2) => ClearRecentFiles(), null, null, "\uE74D"));
            }
            menu.PlacementTarget = (UIElement)sender;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

    }
}
