// MainWindow — cross-window tab drag.
// Moved verbatim from MainWindow.xaml.cs.

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TDPdf.Diagnostics;
using TDPdf.Services;

namespace TDPdf
{
    public partial class MainWindow : Window
    {
        // ============================================================
        // Cross-window tab drag (Services/WindowTransfer.cs)
        // ============================================================
        // Each running TDPdf.exe is its own window AND its own process — MainWindow is only ever
        // constructed once per process (see App.xaml.cs). So "move a tab to another window" and
        // "tear a tab off into a new window" both mean handing a FILE PATH to a different OS
        // process, not reparenting a live in-memory document — there is no such thing as a live
        // TextAnnotation object crossing a process boundary. A dirty tab is therefore saved to its
        // real file first (prompting, exactly like closing a dirty tab already does) so the target
        // window opens the same on-disk content the source was showing; what does NOT survive the
        // move is in-progress undo/redo history, which is an acceptable, explicit trade for the
        // alternative of either silently flattening annotations behind the user's back or building
        // a full cross-process document-object serializer.

        private void BeginTabDrag(DocumentContext ctx, Border chip)
        {
            _isDraggingTab = true;
            chip.CaptureMouse();
            string label = string.IsNullOrEmpty(ctx.DisplayName) ? "Untitled.pdf" : ctx.DisplayName;
            _tabDragGhost = new TabDragGhost(label);
            _tabDragGhost.Show();
            Telemetry.TrackEvent("TabDrag.Started");
        }

        private void UpdateTabDrag(Point screenPos)
        {
            _tabDragGhost?.MoveTo(new Point(screenPos.X + 14, screenPos.Y + 18));
        }

        private void EndTabDrag(Point screenPos)
        {
            var ctx = _tabDragCandidate;
            _isDraggingTab = false;
            _tabDragGhost?.Close();
            _tabDragGhost = null;
            Mouse.Capture(null);
            if (ctx is null) return;

            int? pid = WindowHitTest.ProcessIdAtScreenPoint(screenPos);
            if (pid is int ownPid && ownPid == Environment.ProcessId)
            {
                // Dropped back on this same window. No in-strip reordering yet — just leave it.
                Telemetry.TrackEvent("TabDrag.DroppedSameWindow");
                return;
            }
            if (pid is int otherPid && WindowHitTest.IsOtherTdpdfProcess(otherPid))
                _ = TransferTabToWindowAsync(ctx, otherPid);
            else
                _ = TearOffTabToNewWindowAsync(ctx);
        }

        /// <summary>
        /// Resolves a portable, on-disk path for ctx's CURRENT content, saving first if needed.
        /// Returns null — having left ctx untouched and said why via SetStatus/a dialog — when the
        /// move should not proceed: an untitled tab with nowhere to save to, a declined save
        /// prompt, or a save failure.
        /// </summary>
        private async Task<string?> ResolveTransferPathAsync(DocumentContext ctx)
        {
            // Tab-switch chokepoint: settle whatever the CURRENTLY active tab has in flight before
            // touching _ctx, exactly like every other tab-switch path in the app.
            CommitActiveTextBox();
            ResolveShapePolygon(commit: true);
            if (!ReferenceEquals(_ctx, ctx)) ActivateContext(ctx);

            // Every caller lets go of this tab afterwards, and its redaction marks with it.
            bool MarksMayGo() => ctx.RedactionMarkCount == 0
                || TdpDialog.ShowYesNo(this,
                    UnappliedMarks.MovingTab(string.IsNullOrEmpty(ctx.DisplayName) ? "Untitled.pdf" : ctx.DisplayName, ctx.RedactionMarkCount),
                    "Move Without Redacting", "Cancel",
                    "Unapplied Redactions", MessageBoxImage.Warning, defaultToCancel: true) == MessageBoxResult.Yes;

            if (!ctx.IsDirty)
            {
                string? clean = WindowHandover.SourcePath(ctx.OriginalPath, ctx.CurrentFile);
                if (clean is not null && File.Exists(clean))
                {
                    if (!MarksMayGo())
                    {
                        Telemetry.TrackEvent("TabDrag.Blocked", new Dictionary<string, string> { ["Reason"] = "Declined" });
                        return null;
                    }
                    return HandOverPath(ctx, clean);
                }
            }
            if (ctx.OriginalPath is null)
            {
                SetStatus("Save this document (Ctrl+Shift+S) before moving it to another window.");
                Telemetry.TrackEvent("TabDrag.Blocked", new Dictionary<string, string> { ["Reason"] = "Untitled" });
                return null;
            }
            var res = TdpDialog.ShowYesNo(this,
                "This document has unsaved changes. Save it and move it to the other window?",
                "Save && Move", "Cancel",
                "TDPdf", MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                Telemetry.TrackEvent("TabDrag.Blocked", new Dictionary<string, string> { ["Reason"] = "Declined" });
                return null;
            }
            if (!MarksMayGo() || !ConfirmSaveOverDigitalSignature(inPlace: true))
            {
                Telemetry.TrackEvent("TabDrag.Blocked", new Dictionary<string, string> { ["Reason"] = "Declined" });
                return null;
            }
            await SaveInPlaceAsync();
            // SaveInPlaceAsync already reported the failure via its own dialog/status.
            if (ctx.IsDirty)
            {
                Telemetry.TrackEvent("TabDrag.Blocked", new Dictionary<string, string> { ["Reason"] = "SaveFailed" });
                return null;
            }
            return ctx.OriginalPath is { } saved ? HandOverPath(ctx, saved) : null;
        }

        /// <summary>
        /// The path to give another window for <paramref name="path"/>. The user's own file is given as it
        /// is. A working file (a converted book, a new document, one taken out of a .zip) is copied under a name that is not tied
        /// to this process, because the other window goes on using it after this one has closed. This tab
        /// owns the copy until it is removed with <c>keepFile</c>, so a failed move leaves nothing behind.
        /// </summary>
        private string? HandOverPath(DocumentContext ctx, string path)
        {
            if (!WindowHandover.IsWorkingPath(path)) return path;
            try
            {
                string copy = TempFilePolicy.CopyForAnotherWindow(path);
                ctx.TempFiles.Track(copy);
                return copy;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SetStatus($"Could not move \"{ctx.DisplayName}\" to another window: {ex.Message}");
                return null;
            }
        }

        private async Task TransferTabToWindowAsync(DocumentContext ctx, int destPid)
        {
            // A read-only view may be dragged out only as another read-only window (TearOffTabToNewWindowAsync):
            // handing the file to an editing window would put two editors on it.
            if (ReadOnlyGate.ProcessIsReadOnly) { SetStatus("A read-only view cannot move its document into another window."); return; }
            using var op = Telemetry.StartOperation("TabDrag.TransferToWindow");
            string? path = await ResolveTransferPathAsync(ctx);
            if (path is null) { op.Fail(); return; }   // ResolveTransferPathAsync already tracked why
            string displayName = ctx.DisplayName;
            var (ok, err) = await Task.Run(() =>
            {
                bool success = WindowTransferServer.TryImport(destPid, path!, displayName, out string? error);
                return (success, error);
            });
            if (ok)
            {
                SetStatus($"Moved \"{displayName}\" to another window.");
                RemoveTabSilently(ctx, keepFile: path);
            }
            else
            {
                // err is a pipe/IO failure string (timeout, broken pipe, "no response") — never a
                // path or document name — and TrackOperation's properties are scrubbed regardless.
                op.With("PipeError", err ?? "no response").Fail();
                SetStatus($"Could not move \"{displayName}\" to that window ({err ?? "no response"}).");
            }
        }

        private async Task TearOffTabToNewWindowAsync(DocumentContext ctx)
        {
            using var op = Telemetry.StartOperation("TabDrag.TearOff");
            string? path = await ResolveTransferPathAsync(ctx);
            if (path is null) { op.Fail(); return; }   // ResolveTransferPathAsync already tracked why
            string displayName = ctx.DisplayName;
            try
            {
                // Assembly.Location always reads empty for a single-file-published exe (IL3000),
                // so this has to be ProcessPath, not a Location fallback — and it needs no fallback
                // of its own since ProcessPath is reliably set for the process that is running us.
                string exePath = Environment.ProcessPath!;
                var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
                // Opens beside this window, not on top of it and not maximized. A read-only view
                // stays read-only when its tab is torn off.
                WindowPlacementMath.Box? tearOffBounds = TearOffBoundsArg() is { } boundsArg && WindowPlacementMath.TryParseBoundsArg(new[] { boundsArg }, out var parsed) ? parsed : null;
                foreach (var a in WindowLaunch.BuildArgs(path!, ReadOnlyGate.ProcessIsReadOnly, tearOffBounds)) psi.ArgumentList.Add(a);
                if (WindowHandover.NameArgument(path!, displayName) is { } nameArg) psi.ArgumentList.Add(nameArg);
                Process.Start(psi);
                SetStatus($"Opened \"{displayName}\" in a new window.");
                RemoveTabSilently(ctx, keepFile: path);
            }
            catch (Exception ex)
            {
                // Spawning our own already-installed exe should never fail — if it does, that is
                // worth a real crash record (sanitized), not just a status line nobody sees again.
                Telemetry.TrackCrash(ex, "TabDrag.TearOff", recoverable: true);
                op.Fail(ex);
                SetStatus($"Could not open a new window: {ex.Message}");
            }
        }

        /// <summary>Handles an IMPORT request arriving on this window's WindowTransferServer pipe —
        /// i.e. another TDPdf window's drag landed on us. Runs on the UI thread (dispatched there by
        /// the server); the pipe thread blocks on the returned Task so it only replies OK once the
        /// tab genuinely exists here.</summary>
        private async Task<bool> ImportTabFromAnotherWindowAsync(string path, string? name)
        {
            using var op = Telemetry.StartOperation("TabDrag.Import");
            if (ReadOnlyGate.ProcessIsReadOnly)
            {
                // The sender keeps its tab: this window never takes a document it could not save.
                op.With("Reason", "ReadOnlyWindow").Fail();
                return false;
            }
            if (!_uiReady || !File.Exists(path))
            {
                op.With("Reason", !_uiReady ? "NotReady" : "PathMissing").Fail();
                return false;
            }
            try
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                var before = _tabs.Select(t => t.Doc).OfType<object>().ToHashSet();
                // A TDPdf up to 3.0.1.0 hands over its working file itself, with no name.
                if (WindowHandover.IsWorkingPath(path)) _handedNames[path] = name ?? "Untitled.pdf";
                await OpenInTabAsync(path);
                bool ok = WindowHandover.OpenedNewDocument(before, _tabs.Select(t => ((object?)t.Doc, t.OpenedFrom)), path);
                if (!ok) op.Fail();
                return ok;
            }
            catch (Exception ex)
            {
                Telemetry.TrackCrash(ex, "TabDrag.Import", recoverable: true);
                op.Fail(ex);
                return false;
            }
            finally { _handedNames.Remove(path); }
        }

        /// <summary>Names sent with documents being imported right now, by path.</summary>
        private readonly Dictionary<string, string> _handedNames = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The name to show for a file another window handed over, by the pipe or on this process's command
        /// line. "Untitled.pdf" when it came without one (an older TDPdf).
        /// </summary>
        private string HandedName(string path) =>
            _handedNames.TryGetValue(path, out var name)
                ? name
                : WindowHandover.NameFromArgs(Environment.GetCommandLineArgs(), path) ?? "Untitled.pdf";

        private void CancelDocumentWork(bool cancelWindowOperation)
        {
            _openCancellationTokenSource?.Cancel();
            _renderCancellationTokenSource?.Cancel();
            _secondaryRenderCts?.Cancel();
            _continuousRenderCts?.Cancel();
            _continuousSharpenCts?.Cancel();
            _continuousWindowCts?.Cancel();
            _continuousSharpenTimer?.Stop();
            if (cancelWindowOperation)
                _cancellableOpCts?.Cancel();
        }

        private void ClearContinuousRenderState()
        {
            _continuousSharpenTimer?.Stop();
            _continuousSharpPages.Clear();
            _continuousBaseBitmaps.Clear();
            _continuousSharpW = 0;
            _continuousTops.Clear();

            foreach (var slot in _continuousSlots)
            {
                if (slot is { Child: Image image })
                    image.Source = null;
            }
            _continuousSlots.Clear();
            _continuousPanel.Children.Clear();
        }

        private bool _releasedDocumentCollectionPending;

        private void QueueReleasedDocumentCollection()
        {
            if (_releasedDocumentCollectionPending) return;
            _releasedDocumentCollectionPending = true;
            _ = Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                () =>
                {
                    _releasedDocumentCollectionPending = false;
                    GC.Collect(
                        GC.MaxGeneration,
                        GCCollectionMode.Optimized,
                        blocking: false,
                        compacting: false);
                });
        }

        /// <summary>
        /// Ctrl+Shift+W / tab right-click: closes every tab except <paramref name="keep"/>.
        /// Deliberately routed through <see cref="CloseTab"/> one tab at a time rather than
        /// shortcutting the teardown, so each unsaved document still gets the same prompt — and a
        /// "No" leaves that one tab open instead of aborting the whole sweep. CloseTab prompts about
        /// an inactive tab without activating it, so the kept tab stays on screen throughout.
        /// </summary>
        private void CloseOtherTabs(DocumentContext keep)
        {
            EnsureActiveTabRegistered();
            if (!_tabs.Contains(keep)) return;

            var others = _tabs.Where(t => !ReferenceEquals(t, keep)).ToList();
            if (others.Count == 0) return;

            // Invoked from an inactive tab's menu, the kept tab comes forward first, so that
            // closing the active one below never flashes a neighbour on screen in between. The
            // active tab is on its way out, so an unfinished polygon on it is dropped exactly as
            // CloseTab would drop it, rather than committed by the switch.
            if (!ReferenceEquals(_ctx, keep))
            {
                ResolveShapePolygon(commit: false);
                ActivateContext(keep);
            }

            foreach (var other in others)
            {
                CloseTab(other);
                if (!_tabs.Contains(keep)) return;   // defensive: the kept tab went away somehow
            }

            if (!ReferenceEquals(_ctx, keep)) ActivateContext(keep);
            RebuildTabStrip();

            int closed = others.Count - _tabs.Count + 1;
            SetStatus(closed <= 0
                ? "No other tabs were closed"
                : closed == 1 ? "Closed 1 other tab" : $"Closed {closed} other tabs");
        }

        /// <summary>Sets the active document's display name (tab header + title bar).</summary>
        private void SetDisplayName(string name)
        {
            _ctx.DisplayName = name;
            FileNameLabel.Text = name;
            UpdateTabChrome();
        }

        /// <summary>
        /// Called when a second process forwarded a file to this (primary) window
        /// via the single-instance pipe. Brings the window forward and opens the
        /// file in a new tab.
        /// </summary>
        /// <summary>
        /// Forwarded paths waiting their turn. Opening several files from Explorer forwards one path
        /// per file, often while the first is still loading, and starting an open cancels the one in
        /// progress, so they go one at a time and only after the startup file has finished.
        /// </summary>
        private ForwardedOpenQueue Forwarded => _forwarded ??= new ForwardedOpenQueue(OpenForwardedPathAsync);
        private ForwardedOpenQueue? _forwarded;

        public void OpenPathFromAnotherInstance(string? path, int? page = null)
        {
            // Upstream v1.7.4 (#202): the second launch forwards off the named-pipe thread and
            // marshals here, but WPF sets Application.Current.MainWindow from the Window
            // constructor — so this can run while ours is still executing, against fields the
            // manual-element-refs block has not assigned yet. Hold the path and let Loaded replay
            // it rather than dereferencing null and losing the file the user double-clicked.
            if (!_uiReady)
            {
                Forwarded.Add(path, page);
                return;
            }

            if (ReadOnlyGate.ProcessIsReadOnly)
            {
                // A read-only view is never where a document someone just double-clicked should land.
                // Give it its own editable window instead.
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) StartSeparateWindow(path, readOnly: false, bounds: null, page);
                return;
            }
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
            if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
            {
                Forwarded.Add(path, page);
            }
        }

        /// <summary>
        /// Opens a path another instance forwarded. The call is fire-and-forget, so a failure would
        /// otherwise vanish with the discarded task and the user's double-click would do nothing
        /// with no word why; it is caught, recorded and shown instead.
        /// </summary>
        private async Task OpenForwardedPathAsync(string? path, int? page)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return;
            try
            {
                await OpenRequestedPathAsync(path, page);
            }
            catch (Exception ex)
            {
                Telemetry.TrackCrash(ex, "Open.Forwarded", recoverable: true);
                TdpDialog.Show(this,
                    $"TDPdf could not open \"{System.IO.Path.GetFileName(path)}\":\n{ex.Message}",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Replays whatever arrived during startup. A no-op in the normal case.</summary>
        private void FlushPendingExternalOpen()
        {
            if (Forwarded.Count > 0)
            {
                if (ReadOnlyGate.ProcessIsReadOnly)
                    foreach (var (path, page) in Forwarded.TakeAll()) OpenPathFromAnotherInstance(path, page);
                else
                    OpenPathFromAnotherInstance(null);   // brings the window forward
            }
            Forwarded.Start();
        }
    }
}
