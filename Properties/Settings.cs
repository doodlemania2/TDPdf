using System.Configuration;

namespace TDPdf.Properties
{
    internal sealed class Settings : ApplicationSettingsBase
    {
        private static readonly Settings defaultInstance = (Settings)Synchronized(new Settings());

        public static Settings Default => defaultInstance;

        // True in any version's first run (no user.config yet); App.EnsureSettingsHealthy then calls
        // Upgrade() to bring the previous version's settings across and clears it. Without this every
        // update silently reset all preferences, because the settings folder is named for the version.
        [UserScopedSetting]
        [DefaultSettingValue("True")]
        public bool SettingsUpgradeRequired
        {
            get => (bool)this[nameof(SettingsUpgradeRequired)];
            set => this[nameof(SettingsUpgradeRequired)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("System")]
        public string Theme
        {
            get => (string)this[nameof(Theme)];
            set => this[nameof(Theme)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("True")]
        public bool UseNativeWindowFrame
        {
            get => (bool)this[nameof(UseNativeWindowFrame)];
            set => this[nameof(UseNativeWindowFrame)] = value;
        }

        // Last page zoom, as TRUE zoom (1 = the page at natural size, which is the percentage the
        // status bar and the zoom box show). See MainWindow.DisplayZoomFactor for why that is not
        // the same number as the ScaleTransform outside Continuous view.
        [UserScopedSetting]
        [DefaultSettingValue("1")]
        public double LastZoomLevel
        {
            get => (double)this[nameof(LastZoomLevel)];
            set => this[nameof(LastZoomLevel)] = value;
        }

        // Remembered fit preference (upstream v1.7.1). One of the ZoomFitMode enum names:
        // "None" (default), "Width", "Page". Written only when the user explicitly picks Fit Width
        // or Fit Page — the zoom dropdown, or Ctrl+2 / Ctrl+3 — never by a fit the app applies on
        // its own. When set it wins over the per-view-mode open rule in ApplyViewModeOnOpen, so
        // someone on a small screen does not have to choose Fit Page again for every document.
        [UserScopedSetting]
        [DefaultSettingValue("None")]
        public string DefaultFitMode
        {
            get => (string)this[nameof(DefaultFitMode)];
            set => this[nameof(DefaultFitMode)] = value;
        }

        // The manual zoom the user last chose explicitly — the zoom dropdown, Ctrl+0 / Ctrl+1, the
        // zoom buttons, or Ctrl+wheel — as TRUE zoom, or 0 when the last explicit choice was a FIT
        // (see DefaultFitMode, which this is the other half of). Restored on open by
        // ApplyViewModeOnOpen (upstream KillerPDF #201). Only an EXPLICIT manual zoom is ever
        // written here: a zoom the app computed for you (a fit on open, on a view-mode switch, on a
        // window resize) leaves it alone, so a raw number derived from a different window or monitor
        // size can never be replayed. Values are clamped to ZoomViewModel's 5%-400% range on the way
        // back in, so even a hand-edited user.config cannot open a document enormous or microscopic.
        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public double LastManualZoom
        {
            get => (double)this[nameof(LastManualZoom)];
            set => this[nameof(LastManualZoom)] = value;
        }

        // Where the main window was when it last closed (DIPs, the NORMAL bounds even if it closed
        // maximized) and whether it was maximized. WindowPlacementSaved stays False until a first
        // close, so a fresh profile opens centred as before. See MainWindow.Placement.cs.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool WindowPlacementSaved
        {
            get => (bool)this[nameof(WindowPlacementSaved)];
            set => this[nameof(WindowPlacementSaved)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public double WindowLeft
        {
            get => (double)this[nameof(WindowLeft)];
            set => this[nameof(WindowLeft)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public double WindowTop
        {
            get => (double)this[nameof(WindowTop)];
            set => this[nameof(WindowTop)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public double WindowWidth
        {
            get => (double)this[nameof(WindowWidth)];
            set => this[nameof(WindowWidth)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public double WindowHeight
        {
            get => (double)this[nameof(WindowHeight)];
            set => this[nameof(WindowHeight)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool WindowMaximized
        {
            get => (bool)this[nameof(WindowMaximized)];
            set => this[nameof(WindowMaximized)] = value;
        }

        // "Book layout" for Two-Page view (upstream KillerPDF #193). False (default) pairs facing
        // pages (0,1), (2,3)…; True displays the COVER ALONE so the pairs run like a physical book —
        // page 1 on its own, then 2-3, 4-5. Like ViewMode this is an app-wide reading preference
        // rather than per-document, so every tab shows the same pairing.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool TwoPageBookLayout
        {
            get => (bool)this[nameof(TwoPageBookLayout)];
            set => this[nameof(TwoPageBookLayout)] = value;
        }

        // The Pages sidebar shows two thumbnails per row (#246). Off (default) is the single column
        // it has always been. An app-wide reading preference like the view mode; the pairing follows
        // TwoPageBookLayout.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool SidebarTwoColumns
        {
            get => (bool)this[nameof(SidebarTwoColumns)];
            set => this[nameof(SidebarTwoColumns)] = value;
        }

        // When true (default), launching TDPdf while it is already running
        // (e.g. double-clicking another PDF in Explorer) forwards the file to
        // the existing window as a new tab instead of opening a second window.
        [UserScopedSetting]
        [DefaultSettingValue("True")]
        public bool SingleInstanceTabs
        {
            get => (bool)this[nameof(SingleInstanceTabs)];
            set => this[nameof(SingleInstanceTabs)] = value;
        }

        // Text boxes: false (default) means Enter saves the box and Shift+Enter adds a line; true means
        // Enter adds a line and only Ctrl+Enter saves.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool EnterAddsNewLine
        {
            get => (bool)this[nameof(EnterAddsNewLine)];
            set => this[nameof(EnterAddsNewLine)] = value;
        }

        // The page view mode the user chose last. One of the ViewMode enum names:
        // "Single", "Continuous", "TwoPage", "TwoPageContinuous", "Grid". Each tab keeps its own
        // view; this is the one a NEW tab starts in. Defaults to Grid, which is the layout the app
        // opened in before view modes were introduced.
        [UserScopedSetting]
        [DefaultSettingValue("Grid")]
        public string ViewMode
        {
            get => (string)this[nameof(ViewMode)];
            set => this[nameof(ViewMode)] = value;
        }

        // Recent-files list (most-recent first, capped at 10). Full paths joined by '|',
        // which is illegal in Windows paths so it can never collide with a real path.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string RecentFiles
        {
            get => (string)this[nameof(RecentFiles)];
            set => this[nameof(RecentFiles)] = value;
        }

        // Folders recently used in the Open / Save / export dialogs (most-recent first, capped at 8),
        // shown in the dialog's left-hand list. Full paths joined by '|'. Follows the same privacy
        // switch as the recent-files list.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string RecentFolders
        {
            get => (string)this[nameof(RecentFolders)];
            set => this[nameof(RecentFolders)] = value;
        }

        // Privacy switch for the recent-files list (#146, upstream v1.6.5). When true, opening a
        // document no longer records its path, so nothing about the user's documents accumulates on
        // a shared machine. Turning it on in the Settings dialog also empties the stored list.
        // Default False keeps the recent list working for everyone who has not asked for otherwise.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool DontRememberRecentFiles
        {
            get => (bool)this[nameof(DontRememberRecentFiles)];
            set => this[nameof(DontRememberRecentFiles)] = value;
        }

        // Consent for usage and crash reporting (default ON). This is the CONSENT half only —
        // TelemetryConfig supplies the destination, and both are required before anything is sent.
        // Default True is honest rather than aggressive precisely because of that split: a build
        // with no destination configured (which is every build outside the managed deployment,
        // including anything compiled from a public checkout) sends nothing no matter what this
        // says. Turning it off is a per-user opt-out; `TDPdf.exe /clear-telemetry` remains the
        // device-wide one and outranks this.
        [UserScopedSetting]
        [DefaultSettingValue("True")]
        public bool TelemetryEnabled
        {
            get => (bool)this[nameof(TelemetryEnabled)];
            set => this[nameof(TelemetryEnabled)] = value;
        }

        // --- Print dialog: remember the last device-level choices across sessions. ---

        // Full name of the last-used print queue; empty falls back to the OS default printer.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string PrintPrinter
        {
            get => (string)this[nameof(PrintPrinter)];
            set => this[nameof(PrintPrinter)] = value;
        }

        // Last color mode: "Color" or "Grayscale".
        [UserScopedSetting]
        [DefaultSettingValue("Color")]
        public string PrintColor
        {
            get => (string)this[nameof(PrintColor)];
            set => this[nameof(PrintColor)] = value;
        }

        // The print window's Color section, saved per printer (see PrintColorStore). Empty means every
        // printer is on "Driver default", which is today's behaviour.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string PrintColorManagement
        {
            get => (string)this[nameof(PrintColorManagement)];
            set => this[nameof(PrintColorManagement)] = value;
        }

        // Match the monitor's colour profile on screen. Only acts when Windows reports a profile that is
        // not sRGB; on a plain sRGB monitor no pixel is changed whatever this says.
        [UserScopedSetting]
        [DefaultSettingValue("True")]
        public bool MatchMonitorColor
        {
            get => (bool)this[nameof(MatchMonitorColor)];
            set => this[nameof(MatchMonitorColor)] = value;
        }

        // Last two-sided (duplex) choice; only applied when the printer supports it.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool PrintDuplex
        {
            get => (bool)this[nameof(PrintDuplex)];
            set => this[nameof(PrintDuplex)] = value;
        }

        // Last two-sided binding edge: "OneSided", "TwoSidedLongEdge" or "TwoSidedShortEdge". Empty
        // (never saved) falls back to PrintDuplex above, read as long edge, so users keep their choice.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string PrintDuplexEdge
        {
            get => (string)this[nameof(PrintDuplexEdge)];
            set => this[nameof(PrintDuplexEdge)] = value;
        }

        // Last 1-up print scale: 0 fit, 1 actual size, 2 shrink oversized, 3 custom (see PrintSheetPlan).
        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public int PrintScaleMode
        {
            get => (int)this[nameof(PrintScaleMode)];
            set => this[nameof(PrintScaleMode)] = value;
        }

        // Last custom print scale percentage (25-400).
        [UserScopedSetting]
        [DefaultSettingValue("100")]
        public int PrintScalePercent
        {
            get => (int)this[nameof(PrintScalePercent)];
            set => this[nameof(PrintScalePercent)] = value;
        }

        // Recently picked custom annotation colors (most-recent first, capped in code).
        // Comma-separated #RRGGBB hex values; surfaced as the "Recent" row in the color picker.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string CustomColors
        {
            get => (string)this[nameof(CustomColors)];
            set => this[nameof(CustomColors)] = value;
        }

        // When true, clicking a URL link in a PDF opens it in the browser without the
        // safety confirmation prompt. Set when the user ticks "Don't ask again" in that
        // prompt; the scheme allow-list (http/https/mailto only) still applies regardless.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool SkipLinkConfirm
        {
            get => (bool)this[nameof(SkipLinkConfirm)];
            set => this[nameof(SkipLinkConfirm)] = value;
        }

        // When true, a paragraph edit that cannot be written in the document's own font covers the
        // paragraph and draws the new text over it without asking first (#229). Set by the "Don't ask
        // again" box on that question.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool SkipParagraphCoverPrompt
        {
            get => (bool)this[nameof(SkipParagraphCoverPrompt)];
            set => this[nameof(SkipParagraphCoverPrompt)] = value;
        }

        // --- Reopen documents on next launch (session restore) ---

        // Whether to reopen the last session's documents on the next launch. One of:
        // "Ask" (default) remembers the open tabs on exit and offers to restore them in a bar at the
        // next launch; "Yes" restores them silently ("Always restore last session"); "No" never
        // reopens and never persists the file list (privacy).
        [UserScopedSetting]
        [DefaultSettingValue("Ask")]
        public string ReopenSession
        {
            get => (string)this[nameof(ReopenSession)];
            set => this[nameof(ReopenSession)] = value;
        }

        // Full paths of the documents open at last exit, in tab order, joined by '|' (illegal in
        // Windows paths, so it can't collide with a real path). Restored on launch. Untitled /
        // merged / imported / recovered docs (no lasting on-disk home) are excluded.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string SessionFiles
        {
            get => (string)this[nameof(SessionFiles)];
            set => this[nameof(SessionFiles)] = value;
        }

        // Full path of the tab that was active at last exit, so it is re-selected after restore.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string SessionActiveFile
        {
            get => (string)this[nameof(SessionActiveFile)];
            set => this[nameof(SessionActiveFile)] = value;
        }

        // Where each of those documents was (page, zoom or fit, view mode), as a small JSON list
        // written by Services/SessionState. Only paths and view positions: never a password, never
        // document content. Merged across windows the same way SessionFiles is.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string SessionViewStates
        {
            get => (string)this[nameof(SessionViewStates)];
            set => this[nameof(SessionViewStates)] = value;
        }

        // Drives and shares the session's files are on that did not answer at the last launches, with
        // the days that happened on (Services/SessionState.CountMisses). Empty when all of them answered.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string SessionMisses
        {
            get => (string)this[nameof(SessionMisses)];
            set => this[nameof(SessionMisses)] = value;
        }

        // Which face of the keyboard-shortcuts overlay to show: "list" (the static two-column
        // reference, default) or "keyboard" (the rendered visual keyboard). Remembered across
        // sessions so the overlay reopens in the view the user last chose.
        [UserScopedSetting]
        [DefaultSettingValue("list")]
        public string ShortcutView
        {
            get => (string)this[nameof(ShortcutView)];
            set => this[nameof(ShortcutView)] = value;
        }

        // Display-only "night mode" for the document itself (#135): when true the rendered page
        // pixels are shown with inverted colors in the main viewer. Never touches the file — save,
        // flatten, print, image export, OCR and the sidebar thumbnails all stay true-color. Like
        // ViewMode this is an app-wide reading preference, so it applies to every tab. Default False
        // means a reset user.config (App.EnsureSettingsHealthy) simply comes back true-color.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool InvertDocumentColors
        {
            get => (bool)this[nameof(InvertDocumentColors)];
            set => this[nameof(InvertDocumentColors)] = value;
        }

        // Whether the night mode above inverts PICTURES along with the rest of the page (#135
        // follow-up). Default False, so photos and charts keep their real colors — a negative of a
        // photograph is worse than useless. True restores the whole-page inversion, which is what a
        // SCANNED document needs: there the entire page is one image, so the carve-out would make
        // night mode do nothing. Companion to InvertDocumentColors and equally display-only.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool DocInvertImages
        {
            get => (bool)this[nameof(DocInvertImages)];
            set => this[nameof(DocInvertImages)] = value;
        }

        // App-wide UI scale (upstream v1.6.5): the LayoutTransform factor applied to the chrome —
        // menu, toolbar, tab strip, and sidebar. Never touches the document pane, so app size and
        // page zoom stay two separate controls (LastZoomLevel above is the page one). Clamped to
        // 0.7–2.5 by ApplyAppScale on read as well as on write, so a hand-edited or partially
        // written user.config can't leave the chrome unusable. Like ViewMode / InvertDocumentColors
        // this is an app-wide preference; the default of 1 means a reset user.config
        // (App.EnsureSettingsHealthy) simply comes back at 100%.
        [UserScopedSetting]
        [DefaultSettingValue("1")]
        public double AppScale
        {
            get => (double)this[nameof(AppScale)];
            set => this[nameof(AppScale)] = value;
        }

        // Save Flattened resolution (#234): 0 = Automatic (each page's own choice), otherwise
        // one of FlattenResolution.FixedChoices. Anything else reads back as Automatic.
        [UserScopedSetting]
        [DefaultSettingValue("0")]
        public double FlattenDpi
        {
            get => (double)this[nameof(FlattenDpi)];
            set => this[nameof(FlattenDpi)] = value;
        }

        // Units for the footer's page-size readout (upstream v1.8.5). One of the
        // MainWindow.PageSizeUnit enum names: "Pixels" (default), "Inches", "Millimetres",
        // "Points". App-wide like the other view preferences — the unit someone reads paper in
        // does not change per document. An unrecognised value falls back to Pixels, so a reset or
        // hand-edited user.config simply comes back at the default.
        [UserScopedSetting]
        [DefaultSettingValue("Pixels")]
        public string PageSizeUnit
        {
            get => (string)this[nameof(PageSizeUnit)];
            set => this[nameof(PageSizeUnit)] = value;
        }

        // --- OCR (Tesseract) ---

        // Chosen OCR languages as a '+'-joined list of Tesseract codes (e.g. "eng" or "eng+spa").
        // English is the floor; language data is downloaded on demand into the tessdata folder.
        [UserScopedSetting]
        [DefaultSettingValue("eng")]
        public string OcrLanguages
        {
            get => (string)this[nameof(OcrLanguages)];
            set => this[nameof(OcrLanguages)] = value;
        }

        // When true, OCR downloads pull the larger, more accurate tessdata_best models instead of the
        // smaller tessdata_fast ones.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool OcrHighQuality
        {
            get => (bool)this[nameof(OcrHighQuality)];
            set => this[nameof(OcrHighQuality)] = value;
        }

        // Tracks which installed languages currently hold the high-quality (best) model, as a '+'-joined
        // list of codes, so toggling HQ off then on doesn't re-download ones that are already HQ.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string OcrHqLanguages
        {
            get => (string)this[nameof(OcrHqLanguages)];
            set => this[nameof(OcrHqLanguages)] = value;
        }

        // --- Electronic Signature (Documenso) ---
        //
        // None of these is a secret: the API token lives in DPAPI (Services/DocumensoCredentialStore),
        // never here. All three must survive App.EnsureSettingsHealthy resetting user.config without
        // warning, which their defaults do — a reset only forgets a typed URL and two preferences.

        // The instance URL the user typed in Settings. "" means "not set here": Services/DocumensoConfig
        // then falls back to the policy URL or the built-in default. Honoured only when no policy URL
        // is pushed or the policy allows overriding it.
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string DocumensoBaseUrl
        {
            get => (string)this[nameof(DocumensoBaseUrl)];
            set => this[nameof(DocumensoBaseUrl)] = value;
        }

        // Send for Signature: whether "Sign in order" starts ticked (sequential rather than parallel).
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool DocumensoDefaultSigningOrder
        {
            get => (bool)this[nameof(DocumensoDefaultSigningOrder)];
            set => this[nameof(DocumensoDefaultSigningOrder)] = value;
        }

        // --- Books (EPUB layout, #235) ---

        // False until the person has chosen a page size once; the first EPUB asks.
        [UserScopedSetting]
        [DefaultSettingValue("False")]
        public bool BookLayoutChosen
        {
            get => (bool)this[nameof(BookLayoutChosen)];
            set => this[nameof(BookLayoutChosen)] = value;
        }

        // A BookLayoutOptions.Papers name; empty means the region's default (Letter, or A4 where metric).
        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string BookPaper
        {
            get => (string)this[nameof(BookPaper)];
            set => this[nameof(BookPaper)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("20")]
        public double BookMarginMm
        {
            get => (double)this[nameof(BookMarginMm)];
            set => this[nameof(BookMarginMm)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("11")]
        public double BookFontSizePt
        {
            get => (double)this[nameof(BookFontSizePt)];
            set => this[nameof(BookFontSizePt)] = value;
        }

        // Right-click menus (#237): whether rows show their shortcut keys, and the user's own order and
        // hidden items per menu kind, as one JSON string (see Services/MenuLayouts). Empty means every
        // menu is in its default arrangement.
        [UserScopedSetting]
        [DefaultSettingValue("True")]
        public bool ShowMenuShortcuts
        {
            get => (bool)this[nameof(ShowMenuShortcuts)];
            set => this[nameof(ShowMenuShortcuts)] = value;
        }

        [UserScopedSetting]
        [DefaultSettingValue("")]
        public string MenuLayouts
        {
            get => (string)this[nameof(MenuLayouts)];
            set => this[nameof(MenuLayouts)] = value;
        }

        // There is deliberately no "don't ask again" for the warning before a save strips a digital
        // signature (MainWindow.ConfirmSaveOverDigitalSignature). Design §5.5 sketched one
        // (DocumensoWarnOnSignedSave); it was removed unread in 2.0.0 because ticking it would bring
        // back exactly the silent, irreversible loss commit 76aa9a1a fixed, and the warning only
        // ever fires on a file that really is signed, so it cannot become noise.
    }
}
