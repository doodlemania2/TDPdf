using System.Printing;
using System.Printing.Interop;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;
using Docnet.Core.Readers;

namespace TDPdf.Services
{
    /// <summary>
    /// TDPdf's own print dialog with a working preview. WPF's built-in PrintDialog
    /// reports "This app doesn't support print preview", so we rasterize the pages
    /// ourselves (via Docnet/PDFium), expose printer / orientation / color / two-sided /
    /// scale / position / margins / pages-per-sheet / copies / page-range settings, and
    /// drive the spooler via a non-UI PrintDialog when the user clicks Print.
    ///
    /// The on-screen preview rasterizes at <see cref="RenderDpi"/> (kept light so large
    /// files stay responsive); the spooled output is re-rasterized fresh at
    /// <see cref="PrintDpi"/> (300 DPI) at print time, one SHEET at a time as the XPS writer
    /// pulls pages (see <c>SheetPaginator</c>), so memory stays bounded to a single sheet however
    /// long the document is.
    ///
    /// The caller is expected to hand us a flattened/printable PDF path (annotations
    /// already burned in) plus each page's size in points; we never touch the live
    /// document model.
    /// </summary>
    public sealed class PrintPreviewWindow : Window
    {
        private const double PointPerInch = 72.0;
        private const double DipPerInch   = 96.0;
        private const double RenderDpi    = 200.0;   // on-screen preview resolution
        private const double PrintDpi     = 300.0;   // spooled output resolution (rendered at print time)

        private readonly string _pdfPath;
        private readonly IReadOnlyList<Size> _pageSizes;   // in points
        private readonly int _pageCount;
        private readonly BitmapSource?[] _cache;           // lazily rasterized previews (RenderDpi)

        private readonly List<PrintQueue> _queues = [];
        private PrintQueue? _queue;
        private LocalPrintServer? _server;   // kept alive: queues reference their server
        private bool _landscape;
        private int _previewIndex;           // index of the sheet currently shown in the preview

        // Layout options shared by the preview and the print path (what you see is what prints).
        private bool _grayscale;             // send the job as grayscale/B&W rather than color
        // Held as the full Duplexing value so a short-edge flip survives into the job. The combo has
        // one entry per value: One-sided / Two-sided (long edge) / Two-sided (short edge).
        private Duplexing _duplexMode = Duplexing.OneSided;
        // The printer offers two-sided only as document-scope DocumentDuplex, which the typed
        // Duplexing API cannot see or set. See PrintTicketDuplex.
        private bool _documentDuplex;
        private bool _syncingFromDriver;      // suppresses control handlers while AdoptDriverTicket writes

        // The Color section. _color is what the user chose for the selected printer; _printTransform is the
        // sRGB-to-printer conversion built from it, and stays null on Driver default or when it could not
        // be built. A null transform means the job and the preview are exactly what they were before this
        // section existed.
        private PrintColorSettings _color = PrintColorSettings.Default;
        private IColorTransform? _printTransform;
        private IColorTransform? _previewTransform;
        private volatile IColorTransform? _jobTransform;   // what the print thread renders with, set in DoPrint
        private string? _colorProblem;
        private bool _syncingColor;
        private ComboBox _cmModeCombo = null!;
        private ComboBox _cmProfileCombo = null!;
        private ComboBox _cmIntentCombo = null!;
        private CheckBox _cmBpc = null!;
        private CheckBox _cmSkip = null!;
        private CheckBox _cmProof = null!;
        private StackPanel _cmBody = null!;
        private TextBlock _cmStatus = null!;
        private readonly List<string> _cmProfilePaths = [];   // parallel to the profile combo, before "Browse…"
        private int _scaleMode;              // PrintSheetPlan.Scale*: 0 fit, 1 actual size, 2 shrink oversized, 3 custom
        private double _customPct = 100;     // custom scale % (clamped 25-400)
        private bool _reverse;               // send the sheets last-first (after N-up composition)
        private int _alignH = 1;             // horizontal page position: 0 = left, 1 = center, 2 = right
        private int _alignV = 1;             // vertical page position:   0 = top,  1 = center, 2 = bottom
        private double _marginPx;            // extra inset inside the printable area (DIPs)
        private int _nUp = 1;                // pages per sheet (1, 2, 4, 6, 9)
        private int _subset;                 // page subset: 0 = all, 1 = odd page numbers only, 2 = even only

        // Printable area in DIPs for the currently selected printer + orientation.
        private double _areaW = 816;   // Letter portrait fallback (8.5in * 96)
        private double _areaH = 1056;  // (11in * 96)

        private readonly Grid _previewHost = new();
        private readonly TextBlock _pageLabel = new();
        private ComboBox _printerCombo = null!;
        private ComboBox _duplexCombo  = null!;
        private ComboBox _colorCombo   = null!;
        private ComboBox _nUpCombo     = null!;
        private ComboBox _orientCombo  = null!;
        private Action<int>? _copiesSet;   // writes the copies stepper

        // Manual paper pick (upstream KillerPDF #186). Index 0 is "Match document" — the automatic
        // behavior we've always had, where the driver's own default media decides the sheet and the
        // ticket is left untouched. Anything below it is a size the selected driver reported, and it
        // overrides BOTH the preview sheet (via RefreshArea) and the spooled ticket (via DoPrint).
        // The list belongs to the driver, so it is rebuilt whenever the printer changes.
        private ComboBox _paperCombo = null!;
        private readonly List<PageMediaSize> _paperSizes = [];   // parallel to _paperCombo items 1..n
        private PageMediaSize? _paperOverride;                   // null = match document

        // Paper source / input tray (upstream KillerPDF #186 follow-up). Index 0 is "Printer default"
        // and leaves the ticket alone; the rest are the driver's reported input bins. WPF's InputBin
        // enum is deliberately coarse (AutoSelect / Cassette / Tractor / AutoSheetFeeder / Manual) —
        // reaching an actual named tray ("Tray 3", "Envelope feeder") would mean hand-writing raw
        // PrintTicket PrintCapabilities XML per driver, which is driver roulette for very little gain.
        private ComboBox _sourceCombo = null!;
        private readonly List<InputBin> _sourceBins = [];        // parallel to _sourceCombo items 1..n
        private InputBin? _sourceOverride;                       // null = printer default
        private TextBox _copiesBox = null!;
        private TextBox _scaleBox  = null!;
        private TextBox _pagesBox  = null!;
        private Func<int> _copiesGet = () => 1;   // reads the copies stepper (clamped, min 1)
        private Grid _rootGrid = null!;           // wraps the card content so the print scrim can overlay it
        private Button _printBtn = null!;         // disabled while a print job rasterizes + spools
        // Set while a job is rasterizing and spooling. The print scrim blocks the mouse but takes no
        // keyboard focus, so a keystroke in the Pages box (or an arrow key in a combo) still re-runs
        // UpdatePreview mid-job; without this it would re-enable Print and Enter (IsDefault) would
        // spool a second copy behind the scrim. Only the failure path clears it — success closes.
        private bool _printing;

        // Segoe MDL2 Assets close glyph, matching the main window chrome close button.
        private const string CloseGlyph = "";

        // Segoe MDL2 Assets chevrons for the collapsible settings sections, same pair
        // TransformWindow uses for its section headers (E70D / E76C).
        private const string ChevronDown  = "";
        private const string ChevronRight = "";

        /// <summary>Number of pages sent to the printer (set when the user prints).</summary>
        public int PrintedPageCount { get; private set; }

        public PrintPreviewWindow(Window? owner, string pdfPath, IReadOnlyList<Size> pageSizes)
        {
            _pdfPath    = pdfPath;
            _pageSizes  = pageSizes;
            _pageCount  = pageSizes.Count;
            _cache      = new BitmapSource?[_pageCount];

            Title  = "TDPdf: Print";
            Width  = 940;
            Height = 700;
            MinWidth  = 720;
            MinHeight = 480;
            WindowStyle           = WindowStyle.None;
            AllowsTransparency    = true;
            Background            = Brushes.Transparent;
            ResizeMode            = ResizeMode.CanResize;
            Owner                 = owner;
            WindowStartupLocation = owner != null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen;

            // Borderless windows (WindowStyle.None) have no native resize border, so
            // WindowChrome restores edge resizing without showing the grip handle.
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
            {
                ResizeBorderThickness = new Thickness(8),
                CaptionHeight         = 0,
                GlassFrameThickness   = new Thickness(0),
                CornerRadius          = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });

            // Reuse the main window's themed scrollbar for the settings scroller when present.
            if (owner?.TryFindResource(typeof(System.Windows.Controls.Primitives.ScrollBar)) is Style sbStyle)
                Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = sbStyle;

            BuildUi();
            LoadPrinters();
            UpdateDuplexAvailability();
            RefreshArea();
            UpdatePreview();
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            try { _server?.Dispose(); } catch { /* best effort */ }
        }

        // Resolves a themed brush, falling back to a system brush when the resource is unavailable.
        private static SolidColorBrush R(string key) => ThemeBrushes.Get(key);

        // Pulls a named Style from the owning window so the dialog can reuse the
        // app's themed ComboBox / chrome-close-button styling when present.
        private Style? FindOwnerStyle(string key) => Owner?.TryFindResource(key) as Style;

        private void ApplyComboStyle(ComboBox combo)
        {
            if (FindOwnerStyle("DarkComboBox") is Style s)
            {
                combo.Style = s;
            }
            else
            {
                combo.Foreground  = R("TextPrimary");
                combo.BorderBrush  = R("BorderDim");
                combo.Background   = R("BgPanel");
            }
        }

        // ---- Numeric field + up/down stepper (reusable, used for Copies and Custom scale %) ----

        // Wires a TextBox as a positive-integer field: digits only, clamped to [min,max], steppable with
        // the Up/Down arrow keys and the mouse wheel. Returns get/set so a spinner can drive the same value.
        private static (Func<int> Get, Action<int> Set) NumericField(TextBox box, int min, int max)
        {
            int Get() => int.TryParse(box.Text?.Trim(), out int n) ? Math.Min(Math.Max(n, min), max) : min;
            void Set(int n)
            {
                n = Math.Min(Math.Max(n, min), max);
                box.Text = n.ToString();
                box.CaretIndex = box.Text.Length;
            }
            box.PreviewTextInput += (_, ev) => ev.Handled = !ev.Text.All(char.IsDigit);
            DataObject.AddPastingHandler(box, (_, ev) =>
            {
                if (ev.DataObject.GetData(typeof(string)) is string s && !s.All(char.IsDigit))
                    ev.CancelCommand();
            });
            box.PreviewKeyDown += (_, ev) =>
            {
                if (ev.Key == Key.Up)   { Set(Get() + 1); ev.Handled = true; }
                if (ev.Key == Key.Down) { Set(Get() - 1); ev.Handled = true; }
            };
            box.PreviewMouseWheel += (_, ev) => { Set(Get() + (ev.Delta > 0 ? 1 : -1)); ev.Handled = true; };
            box.LostFocus += (_, _) => Set(Get());
            return (Get, Set);
        }

        // Two stacked up/down stepper buttons (each half the field height) bound to the given get/set,
        // sized to sit flush against the right edge of a field inside a DockPanel row.
        private static Grid BuildStepper(Func<int> get, Action<int> set)
        {
            var g = new Grid { Width = 20, Margin = new Thickness(-1, 0, 0, 0) };
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            System.Windows.Controls.Primitives.RepeatButton Step(string glyph, int delta, int row)
            {
                var b = new System.Windows.Controls.Primitives.RepeatButton
                {
                    Content         = glyph,
                    Padding         = new Thickness(0),
                    FontSize        = 7,
                    Foreground      = R("TextPrimary"),
                    Background      = R("BgPanel"),
                    BorderBrush     = R("BorderDim"),
                    BorderThickness = new Thickness(1),
                    Cursor          = Cursors.Hand,
                    Focusable       = false,
                    Template        = FlatTemplate(typeof(System.Windows.Controls.Primitives.RepeatButton))
                };
                b.Click += (_, _) => set(get() + delta);
                Grid.SetRow(b, row);
                return b;
            }
            g.Children.Add(Step("▲", +1, 0));
            g.Children.Add(Step("▼", -1, 1));
            return g;
        }

        // ---- UI construction -------------------------------------------------

        private void BuildUi()
        {
            var outer = new Border
            {
                Background      = R("BgDark"),
                BorderBrush     = R("AccentGreenDim"),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(6),
                Margin          = new Thickness(14),   // room for the drop shadow
                Effect          = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color       = Colors.Black,
                    BlurRadius  = 14,
                    ShadowDepth = 2,
                    Direction   = 270,
                    Opacity     = 0.5
                }
            };
            var root = new DockPanel();
            // Host the card content in a single-cell Grid so the print progress scrim can be layered on
            // top of everything (a DockPanel can't overlap its children).
            _rootGrid = new Grid();
            _rootGrid.Children.Add(root);
            outer.Child = _rootGrid;
            Content = outer;

            // Title bar
            var titleBar = new Border
            {
                Background   = R("BgPanel"),
                Padding      = new Thickness(0),
                CornerRadius = new CornerRadius(5, 5, 0, 0)
            };
            DockPanel.SetDock(titleBar, Dock.Top);
            titleBar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };

            var titleGrid = new Grid();
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var titleText = new TextBlock
            {
                Text       = "TDPdf: Print",
                Foreground = R("AccentGreen"),
                FontWeight = FontWeights.SemiBold,
                FontSize   = 13,
                FontFamily = new FontFamily("Consolas"),
                Margin     = new Thickness(16, 10, 0, 10),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleText, 0);

            var closeBtn = new Button { Content = CloseGlyph };
            if (FindOwnerStyle("ChromeCloseButton") is Style chromeClose)
            {
                closeBtn.Style = chromeClose;
            }
            else
            {
                closeBtn.FontFamily      = new FontFamily("Segoe MDL2 Assets");
                closeBtn.FontSize        = 10;
                closeBtn.Width           = 40;
                closeBtn.Foreground      = R("DangerRed");
                closeBtn.Background       = Brushes.Transparent;
                closeBtn.BorderThickness  = new Thickness(0);
                closeBtn.Cursor          = Cursors.Hand;
            }
            closeBtn.Click += (_, _) => { DialogResult = false; Close(); };
            System.Windows.Automation.AutomationProperties.SetName(closeBtn, "Close");
            Grid.SetColumn(closeBtn, 1);

            titleGrid.Children.Add(titleText);
            titleGrid.Children.Add(closeBtn);
            titleBar.Child = titleGrid;
            root.Children.Add(titleBar);

            // Body: settings | preview
            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(268) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(body);

            body.Children.Add(BuildSettingsColumn());
            body.Children.Add(BuildPreviewColumn());
        }

        private UIElement BuildSettingsColumn()
        {
            // Options live in a scroller (buttons are pinned below), so the growing list of
            // controls never pushes Print/Cancel off the bottom on a short window.
            var panel = new StackPanel { Margin = new Thickness(16, 12, 12, 6) };

            // The controls below are added flat and then retro-wrapped into four collapsible
            // sections by WrapSection (the TransformWindow pattern), so each section's body still
            // reads top-to-bottom in source order. PRINTER, PAGES TO PRINT and OUTPUT open; LAYOUT starts folded
            // because its geometry options are set-and-forget for most jobs, and folding it keeps
            // the 268px column short enough that Copies/Pages are visible without scrolling.

            AddPrinterSection(panel);
            AddPagesSection(panel);
            AddLayoutSection(panel);
            AddOutputSection(panel);
            AddColorSection(panel);

            // Buttons pinned below the scroller so they stay visible on a short window.
            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = MakeButton("Cancel", false);
            cancel.Click += (_, _) =>
            {
                if (_printing) return;
                DialogResult = false;
                Close();
            };
            cancel.IsCancel = true;
            _printBtn = MakeButton("Print", true);
            _printBtn.Margin = new Thickness(8, 0, 0, 0);
            _printBtn.Click += (_, _) => DoPrint();
            _printBtn.IsDefault = true;
            btnRow.Children.Add(cancel);
            btnRow.Children.Add(_printBtn);

            var optionsScroller = new ScrollViewer
            {
                Content                       = panel,
                VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(optionsScroller, 0);

            var btnHost = new Border { Child = btnRow, Padding = new Thickness(16, 8, 12, 12) };
            Grid.SetRow(btnHost, 1);

            var column = new Grid();
            column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            column.Children.Add(optionsScroller);
            column.Children.Add(btnHost);
            Grid.SetColumn(column, 0);
            return column;
        }

        /// <summary>The PRINTER section: which device, what paper, which tray.</summary>
        private void AddPrinterSection(StackPanel panel)
        {
            // --- PRINTER: which device, what paper, which tray ------------------
            int secPrinter = panel.Children.Count;

            panel.Children.Add(Label("Printer"));
            var printerCombo = new ComboBox { Margin = new Thickness(0, 4, 0, 0), Height = 26 };
            ApplyComboStyle(printerCombo);
            printerCombo.SelectionChanged += (s, _) =>
            {
                int i = ((ComboBox)s).SelectedIndex;
                if (i >= 0 && i < _queues.Count)
                {
                    _queue = _queues[i];
                    // A DEVMODE belongs to the driver that produced it — carrying one across to another
                    // printer is at best meaningless and at worst a ticket the new driver misreads. The
                    // Properties dialog has to be reopened for the new device.
                    _driverTicket = null;
                    // A different driver reports a different paper list and different input bins, so
                    // both combos are rebuilt (and reset to their automatic entry) before the preview
                    // recomputes. Both fields are assigned a few lines below, and the first selection
                    // change can only happen later, from LoadPrinters().
                    PopulatePaperSizes();
                    PopulatePaperSources();
                    RefreshArea();
                    UpdateDuplexAvailability();
                    LoadColorForQueue();
                    UpdatePreview();
                }
            };
            _printerCombo = printerCombo;

            // Opens the selected printer's own driver UI (paper/quality/color/tray settings) —
            // the same "Properties"/"Preferences" dialog every native Windows print dialog exposes.
            // We don't model that UI ourselves; it's entirely the driver's, reached via DocumentProperties.
            var printerPropsBtn = MakeButton("Properties…", false);
            printerPropsBtn.Padding = new Thickness(8, 4, 8, 4);
            printerPropsBtn.FontSize = 11;
            printerPropsBtn.Margin = new Thickness(6, 0, 0, 0);
            printerPropsBtn.Click += (_, _) => ShowPrinterProperties();

            var printerRow = new DockPanel { Margin = new Thickness(0, 4, 0, 12), LastChildFill = true };
            DockPanel.SetDock(printerPropsBtn, Dock.Right);
            printerRow.Children.Add(printerPropsBtn);
            printerRow.Children.Add(printerCombo);
            panel.Children.Add(printerRow);

            // Paper size. "Match document" keeps today's automatic behavior (driver default media);
            // any other choice drives both the preview sheet and the spooled ticket.
            panel.Children.Add(Label("Paper size"));
            var paper = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(paper);
            _paperCombo = paper;
            PopulatePaperSizes();
            paper.SelectionChanged += (s, _) =>
            {
                int i = ((ComboBox)s).SelectedIndex;
                _paperOverride = i > 0 && i - 1 < _paperSizes.Count ? _paperSizes[i - 1] : null;
                // Same path a printer change takes, so the preview sheet always shows the paper the
                // job will actually land on.
                RefreshArea();
                UpdatePreview();
            };
            panel.Children.Add(paper);

            // Paper source / input tray. Nothing here affects the preview — the sheet is the same
            // size whichever bin it is pulled from — so this only rides along on the print ticket.
            panel.Children.Add(Label("Paper source"));
            var source = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(source);
            _sourceCombo = source;
            PopulatePaperSources();
            source.SelectionChanged += (s, _) =>
            {
                int i = ((ComboBox)s).SelectedIndex;
                _sourceOverride = i > 0 && i - 1 < _sourceBins.Count ? _sourceBins[i - 1] : null;
            };
            panel.Children.Add(source);

            WrapSection(panel, secPrinter, "PRINTER", expanded: true);
        }

        /// <summary>The PAGES TO PRINT section: which pages, how many copies, in what order.</summary>
        private void AddPagesSection(StackPanel panel)
        {
            // --- PAGES TO PRINT: which pages, how many copies, in what order ----
            int secPages = panel.Children.Count;

            panel.Children.Add(Label("Copies"));
            _copiesBox = MakeTextBox("1");
            _copiesBox.Margin = new Thickness(0);
            _copiesBox.VerticalContentAlignment = VerticalAlignment.Center;
            var (getCopies, setCopies) = NumericField(_copiesBox, 1, 9999);
            _copiesGet = getCopies;
            _copiesSet = setCopies;
            var copiesSpin = BuildStepper(getCopies, setCopies);
            var copiesRow  = new DockPanel { Margin = new Thickness(0, 4, 0, 12), LastChildFill = true };
            DockPanel.SetDock(copiesSpin, Dock.Right);
            copiesRow.Children.Add(copiesSpin);   // docked right, full field height
            copiesRow.Children.Add(_copiesBox);   // fills the rest of the column width
            panel.Children.Add(copiesRow);

            panel.Children.Add(Label("Pages"));
            _pagesBox = MakeTextBox("");
            _pagesBox.Margin = new Thickness(0, 4, 0, 2);
            // Typing a range re-filters the preview to just those pages (jump back to the first one), so the
            // preview always shows exactly what the Print button will send (type "6" → preview shows page 6).
            _pagesBox.TextChanged += (_, _) => { _previewIndex = 0; UpdatePreview(); };
            panel.Children.Add(_pagesBox);
            panel.Children.Add(new TextBlock
            {
                Text         = "e.g. 1-3,5  (blank = all)",
                Foreground   = R("TextSecondary"),
                FontSize     = 11,
                Margin       = new Thickness(0, 0, 0, 6),
                TextWrapping = TextWrapping.Wrap
            });

            // Odd/even subset: manual duplex for printers without a duplexer - print the odd pages,
            // flip the stack, print the even pages. Applies on top of the Pages range above, and the
            // preview follows because everything reads SelectedIndices().
            var subset = new ComboBox { Margin = new Thickness(0, 0, 0, 12), Height = 26 };
            ApplyComboStyle(subset);
            subset.Items.Add("All pages");
            subset.Items.Add("Odd pages only");
            subset.Items.Add("Even pages only");
            subset.SelectedIndex = 0;
            subset.SelectionChanged += (s, _) =>
            {
                _subset = Math.Max(0, ((ComboBox)s).SelectedIndex);
                _previewIndex = 0;
                UpdatePreview();
            };
            panel.Children.Add(subset);

            // Reverse order: reverses whole SHEETS after N-up composition (not page indices), so the
            // tiles on a sheet keep their reading order. It applies after the range and odd/even filters,
            // and the preview walks the same list, so sheet 1 really is the last one.
            var reverse = new CheckBox
            {
                Content    = "Reverse order",
                Foreground = R("TextPrimary"),
                Margin     = new Thickness(0, 0, 0, 12)
            };
            reverse.Checked   += (_, _) => { _reverse = true;  _previewIndex = 0; UpdatePreview(); };
            reverse.Unchecked += (_, _) => { _reverse = false; _previewIndex = 0; UpdatePreview(); };
            panel.Children.Add(reverse);

            WrapSection(panel, secPages, "PAGES TO PRINT", expanded: true);
        }

        /// <summary>The LAYOUT section: how the pages sit on the sheet.</summary>
        private void AddLayoutSection(StackPanel panel)
        {
            // --- LAYOUT: how the pages sit on the sheet -------------------------
            int secLayout = panel.Children.Count;

            panel.Children.Add(Label("Orientation"));
            var orient = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(orient);
            orient.Items.Add("Portrait");
            orient.Items.Add("Landscape");
            // Default the orientation from the document itself, not from whatever the last print
            // job used (upstream KillerPDF #432): printing a landscape PDF after a portrait one
            // otherwise came out shrunk onto a portrait sheet unless the user noticed and flipped
            // it. The first page with a real size decides; the combo still overrides per job.
            _landscape = DocumentIsLandscape(_pageSizes);
            orient.SelectedIndex = _landscape ? 1 : 0;
            orient.SelectionChanged += (s, _) =>
            {
                if (_syncingFromDriver) return;
                _landscape = ((ComboBox)s).SelectedIndex == 1;
                RefreshArea();
                UpdatePreview();
            };
            _orientCombo = orient;
            panel.Children.Add(orient);

            panel.Children.Add(Label("Scale"));
            var scale = new ComboBox { Margin = new Thickness(0, 4, 0, 6), Height = 26 };
            ApplyComboStyle(scale);
            scale.Items.Add("Fit to page");
            scale.Items.Add("Actual size");
            scale.Items.Add("Shrink oversized pages");
            scale.Items.Add("Custom %");
            panel.Children.Add(scale);

            // Custom percentage: a compact box with a "%" suffix and a stepper, revealed only when
            // "Custom" is chosen so it doesn't take space in the default (fit) layout.
            int savedPct = Math.Clamp(TDPdf.Properties.Settings.Default.PrintScalePercent, 25, 400);
            _customPct = savedPct;
            _scaleBox = MakeTextBox(savedPct.ToString());
            _scaleBox.Margin = new Thickness(0);
            _scaleBox.VerticalContentAlignment = VerticalAlignment.Center;
            var (getScale, setScale) = NumericField(_scaleBox, 25, 400);   // same numeric treatment as Copies
            _scaleBox.TextChanged += (s, _) =>
            {
                if (int.TryParse(((TextBox)s).Text?.Trim(), out int p) && p > 0)
                {
                    _customPct = p;
                    if (_scaleMode == PrintSheetPlan.ScaleCustom) UpdatePreview();
                }
            };
            var scaleSpin = BuildStepper(getScale, setScale);
            var scalePct  = new TextBlock
            {
                Text = "%", Foreground = R("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
            };
            var scaleRow = new DockPanel
            {
                Margin        = new Thickness(0, 0, 0, 12),
                LastChildFill = true,
                Visibility    = Visibility.Collapsed
            };
            DockPanel.SetDock(scalePct, Dock.Right);
            DockPanel.SetDock(scaleSpin, Dock.Right);
            scaleRow.Children.Add(scalePct);    // rightmost
            scaleRow.Children.Add(scaleSpin);   // left of %
            scaleRow.Children.Add(_scaleBox);   // fills the rest of the column width
            // Restore the last scale BEFORE the handler is attached: the handler runs UpdatePreview, which
            // needs controls that are built further down. The custom row follows the restored mode.
            _scaleMode = Math.Clamp(TDPdf.Properties.Settings.Default.PrintScaleMode, 0, PrintSheetPlan.ScaleCustom);
            scale.SelectedIndex = _scaleMode;
            scaleRow.Visibility = _scaleMode == PrintSheetPlan.ScaleCustom ? Visibility.Visible : Visibility.Collapsed;
            scale.SelectionChanged += (s, _) =>
            {
                _scaleMode = Math.Max(0, ((ComboBox)s).SelectedIndex);
                scaleRow.Visibility = _scaleMode == PrintSheetPlan.ScaleCustom ? Visibility.Visible : Visibility.Collapsed;
                UpdatePreview();
            };
            panel.Children.Add(scaleRow);

            // Position of the page within the printable area (1-up only).
            panel.Children.Add(Label("Position"));
            var position = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(position);
            var positions = new (string name, int h, int v)[]
            {
                ("Center", 1, 1), ("Top", 1, 0), ("Bottom", 1, 2),
                ("Left", 0, 1), ("Right", 2, 1),
                ("Top-left", 0, 0), ("Top-right", 2, 0),
                ("Bottom-left", 0, 2), ("Bottom-right", 2, 2)
            };
            foreach (var (name, _, _) in positions) position.Items.Add(name);
            position.SelectedIndex = 0;
            position.SelectionChanged += (s, _) =>
            {
                int i = ((ComboBox)s).SelectedIndex;
                if (i >= 0 && i < positions.Length)
                {
                    _alignH = positions[i].h;
                    _alignV = positions[i].v;
                    UpdatePreview();
                }
            };
            panel.Children.Add(position);

            // Margins: an extra inset applied inside the printable area.
            panel.Children.Add(Label("Margins"));
            var margins = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(margins);
            var marginOpts = new (string name, double inches)[]
            {
                ("None", 0),
                ("Narrow (0.25\")", 0.25),
                ("Normal (0.5\")", 0.5),
                ("Wide (1\")", 1.0)
            };
            foreach (var (name, _) in marginOpts) margins.Items.Add(name);
            margins.SelectedIndex = 0;
            margins.SelectionChanged += (s, _) =>
            {
                int i = ((ComboBox)s).SelectedIndex;
                if (i >= 0 && i < marginOpts.Length) { _marginPx = marginOpts[i].inches * DipPerInch; UpdatePreview(); }
            };
            panel.Children.Add(margins);

            // Pages per sheet (N-up): we compose the tiled sheet ourselves.
            panel.Children.Add(Label("Pages per sheet"));
            var nup = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(nup);
            foreach (var n in new[] { "1", "2", "4", "6", "9" }) nup.Items.Add(n);
            nup.SelectedIndex = 0;
            nup.SelectionChanged += (s, _) =>
            {
                if (_syncingFromDriver) return;
                _nUp = int.TryParse((string)((ComboBox)s).SelectedItem, out int n) && n > 0 ? n : 1;
                _previewIndex = 0;
                UpdatePreview();
            };
            _nUpCombo = nup;
            panel.Children.Add(nup);

            WrapSection(panel, secLayout, "LAYOUT", expanded: false);
        }

        /// <summary>The OUTPUT section.</summary>
        private void AddOutputSection(StackPanel panel)
        {
            // --- OUTPUT: what comes out of the machine, and how much of it ------
            int secOutput = panel.Children.Count;

            // Color vs black & white. Sent on the print ticket so color-restricted print policies
            // see the job correctly instead of treating a B&W job as color.
            panel.Children.Add(Label("Color"));
            var colorMode = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(colorMode);
            colorMode.Items.Add("Color");
            colorMode.Items.Add("Black and white");
            _grayscale = TDPdf.Properties.Settings.Default.PrintColor == "Grayscale";
            colorMode.SelectedIndex = _grayscale ? 1 : 0;
            colorMode.SelectionChanged += (s, _) =>
            {
                if (_syncingFromDriver) return;
                _grayscale = ((ComboBox)s).SelectedIndex == 1;
            };
            _colorCombo = colorMode;
            panel.Children.Add(colorMode);

            // Two-sided: the printer does the flipping; we just set the ticket when it's supported.
            panel.Children.Add(Label("Two-sided"));
            var duplex = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(duplex);
            duplex.Items.Add("One-sided");
            duplex.Items.Add("Two-sided (long edge)");
            duplex.Items.Add("Two-sided (short edge)");
            // The saved edge wins; a user whose settings predate it has only the old on/off bool, which
            // reads as long edge (what that bool always produced).
            var savedSettings = TDPdf.Properties.Settings.Default;
            _duplexMode = Enum.TryParse(PrintSheetPlan.ResolveDuplex(savedSettings.PrintDuplexEdge, savedSettings.PrintDuplex),
                                        out Duplexing savedDuplex) ? savedDuplex : Duplexing.OneSided;
            duplex.SelectedIndex = PrintSheetPlan.DuplexComboIndex(_duplexMode.ToString());
            duplex.SelectionChanged += (s, _) =>
            {
                if (_syncingFromDriver) return;
                _duplexMode = Enum.TryParse(PrintSheetPlan.DuplexNameFromComboIndex(((ComboBox)s).SelectedIndex),
                                            out Duplexing picked) ? picked : Duplexing.OneSided;
            };
            _duplexCombo = duplex;
            panel.Children.Add(duplex);

            // Folding, hole punch, output bin, secure print, toner save: real finishing features that the
            // Windows print schema has no portable name for, so they exist only in each driver's own
            // dialog. TDPdf cannot offer them as controls without guessing per-driver keywords, but it
            // now carries whatever that dialog sets straight through to the job — so point at it rather
            // than leaving people to assume the feature is missing.
            panel.Children.Add(new TextBlock
            {
                Text = "Folding, hole punch and output bin live in Properties… above, and now carry through to the job.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
                Foreground = R("TextSecondary"),
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 11
            });

            WrapSection(panel, secOutput, "OUTPUT", expanded: true);
        }

        /// <summary>
        /// The COLOR section: who manages colour. "Driver default" is today's behaviour and changes
        /// nothing. "Let TDPdf manage colors" converts each page to a printer profile as it renders.
        /// </summary>
        private void AddColorSection(StackPanel panel)
        {
            int sec = panel.Children.Count;

            panel.Children.Add(Label("Color management"));
            var mode = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(mode);
            mode.Items.Add("Driver default");
            mode.Items.Add("Let TDPdf manage colors");
            mode.SelectedIndex = 0;
            _cmModeCombo = mode;
            panel.Children.Add(mode);

            _cmBody = new StackPanel { Visibility = Visibility.Collapsed };

            _cmBody.Children.Add(Label("Printer profile"));
            var profile = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(profile);
            _cmProfileCombo = profile;
            _cmBody.Children.Add(profile);

            _cmBody.Children.Add(Label("Rendering intent"));
            var intent = new ComboBox { Margin = new Thickness(0, 4, 0, 12), Height = 26 };
            ApplyComboStyle(intent);
            intent.Items.Add("Perceptual");
            intent.Items.Add("Relative colorimetric");
            intent.Items.Add("Saturation");
            intent.Items.Add("Absolute colorimetric");
            intent.SelectedIndex = (int)ColorIntent.RelativeColorimetric;
            _cmIntentCombo = intent;
            _cmBody.Children.Add(intent);

            CheckBox Box(string text, string tip, bool on)
            {
                var c = new CheckBox
                {
                    Content = text, IsChecked = on, ToolTip = tip,
                    Foreground = R("TextPrimary"), Margin = new Thickness(0, 0, 0, 8)
                };
                _cmBody.Children.Add(c);
                return c;
            }
            _cmBpc = Box("Black point compensation",
                "Maps the page's black to the printer's darkest black, so shadows keep their detail.", true);
            _cmSkip = Box("Ask the driver to skip its own color management",
                "Sends a request with the job so the driver does not adjust colors we already converted. The window says whether the driver confirmed it.", false);
            _cmProof = Box("Preview how it will print",
                "Shows the preview as the page will look on this printer's profile.", false);

            _cmStatus = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                Foreground = R("TextSecondary"), FontFamily = new FontFamily("Segoe UI"), FontSize = 11
            };
            _cmBody.Children.Add(_cmStatus);
            panel.Children.Add(_cmBody);

            mode.SelectionChanged += (_, _) => ColorControlsChanged();
            profile.SelectionChanged += (_, _) => ColorProfilePicked();
            intent.SelectionChanged += (_, _) => ColorControlsChanged();
            foreach (var c in new[] { _cmBpc, _cmSkip, _cmProof })
            {
                c.Checked += (_, _) => ColorControlsChanged();
                c.Unchecked += (_, _) => ColorControlsChanged();
            }

            WrapSection(panel, sec, "COLOR", expanded: false);
        }

        private const string BrowseProfileItem = "Browse…";
        private const string NoProfileItem = "Choose a profile";

        /// <summary>Loads the saved Color choice for the selected printer and its associated profiles into the controls.</summary>
        private void LoadColorForQueue()
        {
            if (_cmModeCombo is null) return;
            string printer = _queue?.FullName ?? "";
            string stored = "";
            try { stored = TDPdf.Properties.Settings.Default.PrintColorManagement ?? ""; } catch { }
            _color = PrintColorStore.Get(stored, printer);

            _syncingColor = true;
            try
            {
                _cmProfilePaths.Clear();
                foreach (string p in ColorPlatform.PrinterProfiles(printer)) _cmProfilePaths.Add(p);
                if (!string.IsNullOrWhiteSpace(_color.ProfilePath)
                    && !_cmProfilePaths.Contains(_color.ProfilePath, StringComparer.OrdinalIgnoreCase))
                    _cmProfilePaths.Add(_color.ProfilePath);
                RebuildProfileCombo(_color.ProfilePath);

                _cmModeCombo.SelectedIndex = _color.Mode == PrintColorMode.TdpManaged ? 1 : 0;
                _cmIntentCombo.SelectedIndex = (int)_color.Intent;
                _cmBpc.IsChecked = _color.BlackPointCompensation;
                _cmSkip.IsChecked = _color.SkipDriver;
                _cmProof.IsChecked = _color.PreviewProof;
            }
            finally { _syncingColor = false; }
            ApplyColorState();
        }

        private void RebuildProfileCombo(string selectedPath)
        {
            _cmProfileCombo.Items.Clear();
            _cmProfileCombo.Items.Add(NoProfileItem);
            foreach (string p in _cmProfilePaths) _cmProfileCombo.Items.Add(System.IO.Path.GetFileName(p));
            _cmProfileCombo.Items.Add(BrowseProfileItem);
            int at = _cmProfilePaths.FindIndex(p => string.Equals(p, selectedPath, StringComparison.OrdinalIgnoreCase));
            _cmProfileCombo.SelectedIndex = at >= 0 ? at + 1 : 0;
        }

        private void ColorProfilePicked()
        {
            if (_syncingColor) return;
            int i = _cmProfileCombo.SelectedIndex;
            if (i == _cmProfileCombo.Items.Count - 1)
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Choose a printer color profile",
                    Filter = "Color profiles (*.icc;*.icm)|*.icc;*.icm|All files (*.*)|*.*",
                    CheckFileExists = true,
                };
                string? chosen = dlg.ShowDialog(this) == true ? dlg.FileName : null;
                _syncingColor = true;
                try
                {
                    if (chosen is not null && !_cmProfilePaths.Contains(chosen, StringComparer.OrdinalIgnoreCase))
                        _cmProfilePaths.Add(chosen);
                    RebuildProfileCombo(chosen ?? _color.ProfilePath);
                }
                finally { _syncingColor = false; }
            }
            ColorControlsChanged();
        }

        /// <summary>Reads the controls into <see cref="_color"/> and applies it.</summary>
        private void ColorControlsChanged()
        {
            if (_syncingColor) return;
            int p = _cmProfileCombo.SelectedIndex;
            _color = new PrintColorSettings
            {
                Mode = _cmModeCombo.SelectedIndex == 1 ? PrintColorMode.TdpManaged : PrintColorMode.DriverDefault,
                ProfilePath = p >= 1 && p - 1 < _cmProfilePaths.Count ? _cmProfilePaths[p - 1] : "",
                Intent = _cmIntentCombo.SelectedIndex is >= 0 and <= 3 ? (ColorIntent)_cmIntentCombo.SelectedIndex : ColorIntent.RelativeColorimetric,
                BlackPointCompensation = _cmBpc.IsChecked == true,
                SkipDriver = _cmSkip.IsChecked == true,
                PreviewProof = _cmProof.IsChecked == true,
            };
            ApplyColorState();
        }

        /// <summary>Builds the transforms for <see cref="_color"/>, refreshes the status line and the preview.</summary>
        private void ApplyColorState()
        {
            var previousPreview = _previewTransform;
            _printTransform = null;
            _previewTransform = null;
            _colorProblem = null;
            _cmBody.Visibility = _color.Mode == PrintColorMode.TdpManaged ? Visibility.Visible : Visibility.Collapsed;

            IccProfile? profile = null;
            if (_color.IsManaged)
            {
                profile = ColorPlatform.LoadProfile(_color.ProfilePath);
                if (profile is null) _colorProblem = "The profile could not be read.";
                else
                {
                    var engine = ColorEngines.Current;
                    // Pages go to the driver as RGB. An RGB printer profile converts straight to the device
                    // values. A CMYK or gray profile cannot be written into an RGB bitmap, so the page is
                    // mapped into what that printer can reproduce and sent back as sRGB (a proof round trip).
                    _printTransform = profile.IsRgb
                        ? ColorTransformCache.Get(engine, IccProfile.Srgb, profile, _color.Intent,
                                                  _color.BlackPointCompensation, out _colorProblem)
                        : ColorTransformCache.GetProofing(engine, IccProfile.Srgb, profile, IccProfile.Srgb,
                                                          _color.Intent, _color.BlackPointCompensation,
                                                          gamutWarning: false, out _colorProblem);
                    if (_printTransform is not null && _color.PreviewProof)
                    {
                        var display = ColorPlatform.LoadProfile(ColorPlatform.ReadMonitor(new WindowInteropHelper(this).Handle).ProfilePath)
                                      ?? IccProfile.Srgb;
                        _previewTransform = ColorTransformCache.GetProofing(engine, IccProfile.Srgb, profile, display,
                                                                            _color.Intent, _color.BlackPointCompensation,
                                                                            gamutWarning: false, out _);
                    }
                }
            }

            _cmStatus.Text = ColorStatusText(profile);
            // Previews rendered under the old choice are stale. On Driver default the preview transform
            // is null before and after, so nothing is cleared and nothing is redrawn.
            if (!ReferenceEquals(previousPreview, _previewTransform))
            {
                Array.Clear(_cache);
                UpdatePreview();
            }
        }

        private string ColorStatusText(IccProfile? profile)
        {
            if (_color.Mode != PrintColorMode.TdpManaged) return "";
            if (!_color.IsManaged) return "Choose a printer profile. Until then pages print as plain sRGB.";
            if (_printTransform is null)
                return $"Not color-managed: {_colorProblem ?? "the conversion could not be built"} Pages print as plain sRGB, and the driver is not asked to skip its own color management.";

            string name = string.IsNullOrWhiteSpace(profile?.Description) ? System.IO.Path.GetFileName(_color.ProfilePath) : profile!.Description;
            string text = profile is { IsRgb: false }
                ? $"Pages are mapped to what {name} can print, and sent as sRGB ({ColorEngines.Current.Name})."
                : $"Pages are converted to {name} with {ColorEngines.Current.Name}.";
            if (!_color.SkipDriver)
                return text + " The driver's own color management is left on: turn it off in Properties… so colors are not adjusted twice.";
            return text + (DriverConfirmsNoColorManagement()
                ? " Driver confirmed it will not color-manage the pages."
                : " Not confirmed: the driver did not accept the request, so turn off its color management in Properties….");
        }

        /// <summary>
        /// The driver counts as confirmed when its capabilities offer None for PageColorManagement and
        /// the ticket it validates (from a copy of ours) still selects it.
        /// </summary>
        private bool DriverConfirmsNoColorManagement()
        {
            try
            {
                if (_queue is null) return false;
                var pd = new PrintDialog { PrintQueue = _queue };
                var copy = WithColorManagement(BaseTicket(pd));
                using var caps = _queue.GetPrintCapabilitiesAsXml();
                var validated = _queue.MergeAndValidatePrintTicket(_queue.UserPrintTicket, copy).ValidatedPrintTicket;
                using var validatedXml = validated.GetXmlStream();
                return PrintTicketColor.DriverConfirmed(caps, validatedXml);
            }
            catch { return false; }
        }

        private TextBox MakeTextBox(string text) => TdpDialog.UseThemedTextMenu(new()
        {
            Text        = text,
            Margin      = new Thickness(0, 4, 0, 12),
            Background  = R("BgPanel"),
            Foreground  = R("TextPrimary"),
            BorderBrush = R("BorderDim"),
            CaretBrush  = R("TextPrimary"),
            Padding     = new Thickness(6, 4, 6, 4)
        });

        private UIElement BuildPreviewColumn()
        {
            var wrap = new Border
            {
                Background   = R("BgDark"),
                Margin       = new Thickness(0, 4, 8, 12),
                CornerRadius = new CornerRadius(4)
            };
            Grid.SetColumn(wrap, 1);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Grid.SetRow(_previewHost, 0);
            grid.Children.Add(_previewHost);

            var nav = new StackPanel
            {
                Orientation         = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin              = new Thickness(0, 6, 0, 8)
            };
            var prev = MakeButton("◀", false);   // left triangle
            prev.Click += (_, _) => { if (_previewIndex > 0) { _previewIndex--; UpdatePreview(); } };
            var next = MakeButton("▶", false);   // right triangle
            next.Click += (_, _) => { if (_previewIndex < SheetCount() - 1) { _previewIndex++; UpdatePreview(); } };
            _pageLabel.Foreground = R("TextPrimary");
            _pageLabel.VerticalAlignment = VerticalAlignment.Center;
            _pageLabel.Margin = new Thickness(12, 0, 12, 0);
            _pageLabel.FontSize = 12;
            nav.Children.Add(prev);
            nav.Children.Add(_pageLabel);
            nav.Children.Add(next);
            Grid.SetRow(nav, 1);
            grid.Children.Add(nav);

            wrap.Child = grid;
            return wrap;
        }

        private static TextBlock Label(string text) => new()
        {
            Text       = text,
            Foreground = R("TextPrimary"),
            FontSize   = 12,
            FontWeight = FontWeights.SemiBold
        };

        // Small dimmed all-caps heading for a collapsible section, matching TransformWindow's.
        private static TextBlock SectionHeader(string text) => new()
        {
            Text       = text,
            Foreground = R("TextSecondary"),
            FontSize   = 10,
            FontWeight = FontWeights.SemiBold,
            Margin     = new Thickness(0, 6, 0, 4)
        };

        /// <summary>
        /// Retro-wraps the children already appended to <paramref name="host"/> from index
        /// <paramref name="start"/> onward into a collapsible body under a clickable chevron header.
        /// Building each section flat and wrapping afterwards keeps the section bodies readable in
        /// source order instead of nesting every control inside a panel declaration. Mirrors
        /// <c>TransformWindow.WrapSection</c> so the two dialogs collapse identically.
        /// </summary>
        private static void WrapSection(StackPanel host, int start, string title, bool expanded)
        {
            var children = host.Children.Cast<UIElement>().Skip(start).ToList();
            while (host.Children.Count > start) host.Children.RemoveAt(start);

            var body = new StackPanel { Visibility = expanded ? Visibility.Visible : Visibility.Collapsed };
            foreach (var child in children) body.Children.Add(child);

            var chevron = new TextBlock
            {
                Text       = expanded ? ChevronDown : ChevronRight,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize   = 9,
                Width      = 16,
                Foreground = R("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var label = SectionHeader(title);
            label.Margin = new Thickness(0);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(chevron);
            row.Children.Add(label);

            var header = new Border
            {
                Background = Brushes.Transparent,   // hit-testable across the whole row
                Cursor     = Cursors.Hand,
                Padding    = new Thickness(0, 5, 0, 5),
                Child      = row
            };
            header.MouseLeftButtonUp += (_, _2) =>
            {
                bool open = body.Visibility != Visibility.Visible;
                body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                chevron.Text = open ? ChevronDown : ChevronRight;
            };

            host.Children.Add(header);
            host.Children.Add(body);
        }

        // ---- Behavior --------------------------------------------------------

        private void LoadPrinters()
        {
            try
            {
                _server = new LocalPrintServer();
                var found = _server.GetPrintQueues(
                [
                    EnumeratedPrintQueueTypes.Local,
                    EnumeratedPrintQueueTypes.Connections
                ]);
                foreach (var q in found) _queues.Add(q);
            }
            catch { /* spooler unavailable; fall back to default below */ }

            PrintQueue? def = null;
            try { def = LocalPrintServer.GetDefaultPrintQueue(); } catch { /* no default */ }
            if (def != null && !_queues.Any(q => q.FullName == def.FullName))
                _queues.Insert(0, def);

            foreach (var q in _queues) _printerCombo.Items.Add(q.FullName);

            // Restore the last-used printer; fall back to the OS default if it's gone.
            string savedPrinter = TDPdf.Properties.Settings.Default.PrintPrinter;
            int sel = !string.IsNullOrEmpty(savedPrinter) ? _queues.FindIndex(q => q.FullName == savedPrinter) : -1;
            if (sel < 0) sel = def != null ? _queues.FindIndex(q => q.FullName == def.FullName) : 0;
            if (_queues.Count > 0)
            {
                _printerCombo.SelectedIndex = sel >= 0 ? sel : 0;
                _queue = _queues[_printerCombo.SelectedIndex];
            }
        }

        /// <summary>
        /// True when the first page with a positive size is wider than it is tall. The sizes are
        /// as DISPLAYED (CropBox, after /Rotate — see Print_Click), so a portrait MediaBox turned
        /// a quarter turn correctly reads as landscape. No usable page means portrait.
        /// </summary>
        private static bool DocumentIsLandscape(IReadOnlyList<Size> pageSizes)
        {
            foreach (var size in pageSizes)
                if (size.Width > 0 && size.Height > 0)
                    return size.Width > size.Height;
            return false;
        }

        private static int NUpIndex(int n) => n switch { 2 => 1, 4 => 2, 6 => 3, 9 => 4, _ => 0 };

        /// <summary>Sets the orientation, keeping the combo, the printable area and the preview in step.</summary>
        private void SetLandscape(bool landscape)
        {
            if (_landscape == landscape) return;
            _landscape = landscape;
            if (_orientCombo != null) _orientCombo.SelectedIndex = landscape ? 1 : 0;
        }

        // Enables the two-sided dropdown only when the selected printer reports duplex support, and
        // fills the staple dropdown from what the printer says it can actually do.
        private void UpdateDuplexAvailability()
        {
            if (_duplexCombo is null) return;
            PrintCapabilities? caps = null;
            try { caps = _queue?.GetPrintCapabilities(); }
            catch { /* capability query not supported: everything below falls back to disabled */ }

            bool ok = caps?.DuplexingCapability?.Contains(Duplexing.TwoSidedLongEdge) == true
                   || caps?.DuplexingCapability?.Contains(Duplexing.TwoSidedShortEdge) == true;
            _documentDuplex = false;
            if (!ok && _queue != null)
            {
                // DuplexingCapability reads only the job-scope feature.
                try
                {
                    using var xml = _queue.GetPrintCapabilitiesAsXml();
                    _documentDuplex = PrintTicketDuplex.SupportsDocumentDuplex(xml);
                }
                catch { /* capability XML unavailable: stays disabled, as before */ }
                ok = _documentDuplex;
            }

            _duplexCombo.IsEnabled = ok;
            _duplexCombo.Opacity   = ok ? 1.0 : 0.5;
            _duplexCombo.ToolTip   = ok ? null : "The selected printer doesn't report two-sided support.";
            if (!ok) { _duplexCombo.SelectedIndex = 0; _duplexMode = Duplexing.OneSided; }
        }

        // ---- Printer driver "Properties" dialog -------------------------------
        // The driver-specific preferences dialog (paper/quality/color/tray, an "Advanced..."
        // button inside it) — not the shell's multi-tab "Printer Properties" from Devices &
        // Printers. This is what every native print dialog's own "Properties"/"Preferences"
        // button opens, via the classic winspool DocumentProperties round-trip: query the
        // devmode buffer size, allocate it, then prompt with DM_IN_PROMPT | DM_OUT_BUFFER.

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("winspool.drv", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("winspool.drv", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")]
        private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [DllImport("winspool.drv", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern int DocumentProperties(
            IntPtr hwnd, IntPtr hPrinter, string pDeviceName,
            IntPtr pDevModeOutput, IntPtr pDevModeInput, int fMode);

        private const int DM_IN_BUFFER  = 8;
        private const int DM_IN_PROMPT  = 4;
        private const int DM_OUT_BUFFER = 2;
        private const int IDOK          = 1;

        /// <summary>
        /// The ticket the driver's own Properties dialog last returned, or null if it has not been
        /// opened for the current printer.
        /// </summary>
        /// <remarks>
        /// This is the whole point of the Properties button and it used to be thrown away. The dialog
        /// writes the user's choices into a DEVMODE, and everything the driver can do that the Print
        /// Schema does not name — folding, booklet finishing on a driver that owns it, punch, output
        /// bin, secure-print PINs, the vendor's own quality panels — lives ONLY in that structure.
        /// Freeing it meant every one of those settings was collected and discarded, which is why the
        /// dialog appeared to work and nothing it changed ever printed.
        /// </remarks>
        private PrintTicket? _driverTicket;

        /// <summary>
        /// The ticket a job starts from: the driver's, when the user has been into Properties, and
        /// otherwise the queue's own default. TDPdf's explicit UI choices are layered on top of
        /// whichever it is, so a control the user can see always wins over the same setting made in
        /// the driver dialog earlier.
        /// </summary>
        private PrintTicket BaseTicket(PrintDialog pd)
            => _driverTicket is { } t ? t.Clone() : pd.PrintTicket;

        /// <summary>The document-scope duplex a ticket selects, which <c>PrintTicket.Duplexing</c> does not read.</summary>
        private static Duplexing? DocumentDuplexOf(PrintTicket t)
        {
            try
            {
                using var xml = t.GetXmlStream();
                return PrintTicketDuplex.Read(xml) is { } k && Enum.TryParse(k, out Duplexing d) ? d : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Sets duplex on <paramref name="t"/> at job scope and at document scope, so it holds on a
        /// driver that only knows one of them. Returns the ticket to use, which may be a new one.
        /// </summary>
        private PrintTicket WithDuplex(PrintTicket t, Duplexing mode)
        {
            t.Duplexing = mode;
            if (mode is not (Duplexing.OneSided or Duplexing.TwoSidedLongEdge or Duplexing.TwoSidedShortEdge))
                return t;
            try
            {
                using var xml = t.GetXmlStream();
                using var rewritten = PrintTicketDuplex.Write(xml, mode.ToString(), addIfMissing: _documentDuplex);
                return rewritten is null ? t : new PrintTicket(rewritten);
            }
            catch { return t; /* the job-scope setting above still stands */ }
        }

        /// <summary>
        /// A COPY of the ticket asking the driver to leave colour alone, edited as XML the way two-sided
        /// printing is. Everything the driver's Properties dialog set (stapling, punch, output bin,
        /// secure-print PIN, vendor features) passes through; nothing is converted through a DEVMODE here.
        /// </summary>
        private PrintTicket WithColorManagement(PrintTicket t)
        {
            try
            {
                using var xml = t.GetXmlStream();
                using var rewritten = PrintTicketColor.ForJob(xml, _color, conversionWorks: true);
                return rewritten is null ? t : new PrintTicket(rewritten);
            }
            catch { return t; /* the job still prints, just without the request */ }
        }

        private const int WS_POPUP          = unchecked((int)0x80000000);
        private const int WS_VISIBLE        = 0x10000000;
        private const int WS_EX_TOOLWINDOW  = 0x00000080;

        /// <summary>
        /// A plain, non-layered, zero-size window used as the owner for the driver's Properties dialog.
        /// </summary>
        /// <remarks>
        /// This window exists for one reason: <b>TDPdf's own windows are layered</b>. Custom chrome means
        /// <c>AllowsTransparency = true</c>, which is WS_EX_LAYERED, and the print window needs it for its
        /// rounded corners and drop shadow.
        ///
        /// The driver's top-level property sheet copes with a layered owner. The <i>secondary</i> dialogs
        /// it opens from its own buttons — Toshiba's Dual Print panel, and the equivalent on most vendor
        /// drivers — do not: they are created but never become visible, so pressing the button looks like
        /// nothing happened. It is the same family as WPF's airspace limitation, and it is why the dialog
        /// works in every other application and not in this one.
        ///
        /// So the driver is handed an owner that is an ordinary window. It is owned by the print window in
        /// turn, which keeps the z-order right — an owned window always sits above its owner, so the chain
        /// is dialog above helper above print window. It is zero-sized and a tool window, so it paints
        /// nothing and never appears in the taskbar or Alt-Tab, and it is positioned at the centre of the
        /// print window so drivers that centre on their owner still land in the right place.
        ///
        /// Modality is restored by hand: the driver disables the window it was given, which is now the
        /// helper rather than ours, so the print window is disabled here for the duration and re-enabled
        /// and re-focused afterwards.
        /// </remarks>
        private sealed class DialogOwner : IDisposable
        {
            private readonly HwndSource _source;
            private readonly IntPtr _disabled;

            public IntPtr Handle => _source.Handle;

            public DialogOwner(Window window, IntPtr windowHandle)
            {
                // Centre of the print window in DEVICE pixels — PointToScreen already accounts for the
                // display's scaling, which a Left/Top read would not.
                var centre = window.PointToScreen(
                    new Point(window.ActualWidth / 2, window.ActualHeight / 2));

                _source = new HwndSource(new HwndSourceParameters("TDPdf printer properties")
                {
                    ParentWindow        = windowHandle,   // owner, not parent: WS_POPUP makes it ownership
                    WindowStyle         = WS_POPUP | WS_VISIBLE,
                    // Tool window only. WS_EX_NOACTIVATE would stop the helper stealing focus, but
                    // foreground activation can travel the owner chain and a driver that relies on that
                    // would end up with an invisible dialog — the exact bug being fixed. A momentary
                    // activation of a zero-size window costs nothing; the risk is not worth taking.
                    ExtendedWindowStyle = WS_EX_TOOLWINDOW,
                    PositionX           = (int)centre.X,
                    PositionY           = (int)centre.Y,
                    Width               = 0,
                    Height              = 0,
                    UsesPerPixelOpacity = false           // the whole point: NOT layered
                });

                _disabled = windowHandle;
                EnableWindow(_disabled, false);
            }

            public void Dispose()
            {
                // Re-enable before the helper dies, or the activation lands on another application.
                EnableWindow(_disabled, true);
                SetForegroundWindow(_disabled);
                _source.Dispose();
            }
        }

        private void ShowPrinterProperties()
        {
            if (_queue == null) return;
            string printerName = _queue.FullName;

            if (!OpenPrinter(printerName, out IntPtr hPrinter, IntPtr.Zero)) return;
            DialogOwner? ownerWindow = null;
            try
            {
                IntPtr windowHandle = new WindowInteropHelper(this).Handle;
                // Fall back to owning the dialog directly off the print window if the helper cannot be
                // created: a property sheet whose sub-dialogs misbehave still beats no property sheet.
                try { ownerWindow = new DialogOwner(this, windowHandle); }
                catch (Exception ex)
                {
                    TDPdf.Diagnostics.Telemetry.TrackCrash(ex, "PrintPropertiesOwner", recoverable: true);
                }
                IntPtr owner = ownerWindow?.Handle ?? windowHandle;
                int size = DocumentProperties(owner, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
                if (size <= 0) return;

                IntPtr devMode = Marshal.AllocHGlobal(size);
                try
                {
                    // Zero first: the seed below may be shorter than the driver's full DEVMODE (the
                    // dmDriverExtra tail varies), and leaving the remainder as whatever was on the heap
                    // is undefined input to a driver dialog.
                    for (int i = 0; i < size; i++) Marshal.WriteByte(devMode, i, 0);

                    // Seed the dialog with what TDPdf is currently set to, so it opens showing this
                    // job's paper, orientation and two-sided choice rather than the printer's stored
                    // defaults. Without this the buffer handed to DM_IN_PROMPT is uninitialised heap,
                    // which is undefined input the driver is entitled to render as anything at all.
                    int mode = DM_IN_PROMPT | DM_OUT_BUFFER;
                    if (SeedDevMode(printerName, devMode, size)) mode |= DM_IN_BUFFER;
                    else DocumentProperties(owner, hPrinter, printerName, devMode, IntPtr.Zero, DM_OUT_BUFFER);

                    if (DocumentProperties(owner, hPrinter, printerName, devMode, devMode, mode) != IDOK)
                        return;   // Cancel: leave the previous ticket, and the UI, untouched.

                    // Back out of DEVMODE and into the ticket the spooler actually reads.
                    var bytes = new byte[size];
                    Marshal.Copy(devMode, bytes, 0, size);
                    using var conv = new PrintTicketConverter(printerName, PrintTicketConverter.MaxPrintSchemaVersion);
                    // JobScope, the widest scope: a job-level ticket carries Job-, Document- and
                    // Page-prefixed features, so DocumentDuplex is in it too. DocumentScope is the
                    // narrower one and drops every Job* feature — stapling, hole punch, output bin,
                    // collation, secure-print PIN, most vendor finishing — which is how 2.1.0.0 lost them.
                    _driverTicket = conv.ConvertDevModeToPrintTicket(bytes, PrintTicketScope.JobScope);

                    AdoptDriverTicket(_driverTicket);
                }
                catch (Exception ex)
                {
                    // A driver that cannot round-trip its own DEVMODE is not a reason to lose the job:
                    // drop back to the plain ticket rather than leaving a half-applied one in place.
                    _driverTicket = null;
                    TDPdf.Diagnostics.Telemetry.TrackCrash(ex, "PrintProperties", recoverable: true);
                }
                finally { Marshal.FreeHGlobal(devMode); }
            }
            finally
            {
                ownerWindow?.Dispose();
                ClosePrinter(hPrinter);
            }
        }

        /// <summary>Writes the current effective ticket into <paramref name="devMode"/>.</summary>
        /// <returns>false when the conversion is unavailable, so the caller falls back to driver defaults.</returns>
        private bool SeedDevMode(string printerName, IntPtr devMode, int size)
        {
            try
            {
                var pd = new PrintDialog { PrintQueue = _queue };
                var seed = BaseTicket(pd);
                seed.PageOrientation = _landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
                seed.OutputColor     = _grayscale ? OutputColor.Grayscale : OutputColor.Color;
                if (_paperOverride != null) seed.PageMediaSize = _paperOverride;
                seed = WithDuplex(seed, _duplexMode);

                using var conv = new PrintTicketConverter(printerName, PrintTicketConverter.MaxPrintSchemaVersion);
                // JobScope for the same reason as the conversion back: DocumentScope would strip the
                // job-level choices from the seed, so the dialog reopened at the printer's defaults.
                byte[] dm = conv.ConvertPrintTicketToDevMode(seed, BaseDevModeType.UserDefault, PrintTicketScope.JobScope);
                if (dm.Length == 0 || dm.Length > size) return false;
                Marshal.Copy(dm, 0, devMode, dm.Length);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Pulls the settings the driver dialog changed back into TDPdf's own controls.
        /// </summary>
        /// <remarks>
        /// Without this the two disagree silently: the driver is set to landscape, the sidebar still
        /// says portrait, and the preview draws a sheet the job will not print on. Anything the ticket
        /// leaves unset is left alone rather than being reset to a default the user never chose.
        /// </remarks>
        private void AdoptDriverTicket(PrintTicket t)
        {
            _syncingFromDriver = true;
            try
            {
                if (t.PageOrientation is { } o)
                    SetLandscape(o == PageOrientation.Landscape || o == PageOrientation.ReverseLandscape);

                if (t.OutputColor is { } c)
                {
                    _grayscale = c is OutputColor.Grayscale or OutputColor.Monochrome;
                    if (_colorCombo != null) _colorCombo.SelectedIndex = _grayscale ? 1 : 0;
                }

                // The document-scope setting first: on a driver that keeps duplex there, the typed
                // (job-scope) property reads back as nothing or as a stale default.
                if ((DocumentDuplexOf(t) ?? t.Duplexing) is { } d && d != Duplexing.Unknown)
                {
                    _duplexMode = d;
                    if (_duplexCombo != null)
                        _duplexCombo.SelectedIndex = PrintSheetPlan.DuplexComboIndex(d.ToString());
                }

                if (t.CopyCount is { } cc && cc >= 1) _copiesSet?.Invoke(cc);

                if (t.PageMediaSize is { } ms && ms.PageMediaSizeName != null)
                {
                    int pi = _paperSizes.FindIndex(p => p.PageMediaSizeName == ms.PageMediaSizeName);
                    if (pi >= 0)
                    {
                        _paperOverride = _paperSizes[pi];
                        if (_paperCombo != null) _paperCombo.SelectedIndex = pi + 1;   // 0 = "Match document"
                    }
                }

                if (t.InputBin is { } bin)
                {
                    int bi = _sourceBins.IndexOf(bin);
                    if (bi >= 0)
                    {
                        _sourceOverride = bin;
                        if (_sourceCombo != null) _sourceCombo.SelectedIndex = bi + 1;   // 0 = "Printer default"
                    }
                }

                // Pages per sheet is the one setting that must move OUT of the ticket rather than just
                // into the UI. TDPdf composes the tiled sheet itself, so a ticket that also says "2 up"
                // would tile the already-tiled sheet and print four. Adopting it into our own N-up combo
                // honours what the user asked for, shows it in the preview — which a driver-side N-up
                // never can — and the ticket is then pinned to 1 at print time so it happens once.
                if (t.PagesPerSheet is { } pps && pps >= 1)
                {
                    int idx = NUpIndex((int)pps);
                    _nUp = (int)pps switch { 2 => 2, 4 => 4, 6 => 6, 9 => 9, _ => 1 };
                    if (_nUpCombo != null) _nUpCombo.SelectedIndex = idx;
                    _previewIndex = 0;
                }
            }
            finally { _syncingFromDriver = false; }

            RefreshArea();
            UpdatePreview();
        }

        // Fills the paper combo from the current queue's capabilities. Index 0 is always the
        // automatic "Match document" entry; a driver that reports nothing usable leaves only that.
        // Called once while the combo is built and again on every printer change, so the selection
        // resets to automatic rather than pointing at a size the new driver may not stock.
        private void PopulatePaperSizes()
        {
            _paperSizes.Clear();
            _paperCombo.Items.Clear();
            _paperCombo.Items.Add("Match document");
            try
            {
                // Same defensive shape as UpdateDuplexAvailability: the capability query throws on
                // some drivers, and a size with no reported dimensions can't drive a preview sheet.
                if (_queue?.GetPrintCapabilities().PageMediaSizeCapability is { } sizes)
                {
                    foreach (var ms in sizes)
                    {
                        if (ms is null || !ms.Width.HasValue || !ms.Height.HasValue) continue;
                        _paperSizes.Add(ms);
                        _paperCombo.Items.Add(PaperDisplayName(ms));
                    }
                }
            }
            catch { /* driver quirk - automatic entry only */ }
            _paperCombo.SelectedIndex = 0;
            _paperOverride = null;
        }

        // Fills the paper-source combo from the driver's reported input bins. "Unknown" bins are
        // noise (they can't be requested meaningfully) and are dropped.
        private void PopulatePaperSources()
        {
            _sourceBins.Clear();
            _sourceCombo.Items.Clear();
            _sourceCombo.Items.Add("Printer default");
            try
            {
                if (_queue?.GetPrintCapabilities().InputBinCapability is { } bins)
                {
                    foreach (var bin in bins)
                    {
                        if (bin == InputBin.Unknown) continue;
                        _sourceBins.Add(bin);
                        // "AutoSheetFeeder" -> "Auto Sheet Feeder".
                        _sourceCombo.Items.Add(Regex.Replace(bin.ToString(), "(?<=[a-z])(?=[A-Z])", " "));
                    }
                }
            }
            catch { /* driver quirk - default entry only */ }
            _sourceCombo.SelectedIndex = 0;
            _sourceOverride = null;
        }

        // Turns a PageMediaSizeName into something readable: "NorthAmericaLetter" becomes
        // "North America Letter (8.5 x 11 in)" and "ISOA4" becomes "ISO A4 (210 x 297 mm)".
        // North American stocks are shown in inches, everything else in millimeters. Custom sizes
        // report no name at all, so those fall back to the dimensions alone.
        private static string PaperDisplayName(PageMediaSize ms)
        {
            string raw  = ms.PageMediaSizeName?.ToString() ?? "";
            string name = raw;
            if (name.StartsWith("ISO", StringComparison.Ordinal))      name = "ISO " + name[3..];
            else if (name.StartsWith("JIS", StringComparison.Ordinal)) name = "JIS " + name[3..];
            // Split camel case, and also before a capital that follows a digit ("A4Rotated").
            name = Regex.Replace(name, @"(?<=[a-z])(?=[A-Z])|(?<=\d)(?=[A-Z])", " ");

            // PageMediaSize dimensions are in DIPs (1/96 inch), same unit as the printable area.
            double wDip = ms.Width ?? 0, hDip = ms.Height ?? 0;
            string dims = raw.StartsWith("NorthAmerica", StringComparison.Ordinal)
                ? $"{wDip / DipPerInch:0.##} x {hDip / DipPerInch:0.##} in"
                : $"{wDip / DipPerInch * 25.4:0} x {hDip / DipPerInch * 25.4:0} mm";
            return name.Length > 0 ? $"{name} ({dims})" : dims;
        }

        private void RefreshArea()
        {
            double w = 816, h = 1056;   // Letter portrait fallback
            try
            {
                if (_queue != null)
                {
                    var pd = new PrintDialog { PrintQueue = _queue };
                    // A manual paper pick has to reach the preview too, not just the spooled job:
                    // pushing it onto the ticket makes PrintableAreaWidth/Height report that stock's
                    // imageable area, which is what the preview sheet is sized from below. The base is
                    // the driver's ticket when Properties has been used, so a paper size chosen in that
                    // dialog sizes the preview as well — previously the preview kept showing the old
                    // stock while the job printed on the new one.
                    var t = BaseTicket(pd);
                    if (_paperOverride != null) t.PageMediaSize = _paperOverride;
                    pd.PrintTicket = t;
                    if (pd.PrintableAreaWidth > 0 && pd.PrintableAreaHeight > 0)
                    {
                        w = pd.PrintableAreaWidth;
                        h = pd.PrintableAreaHeight;
                    }
                }
            }
            catch { /* keep fallback */ }

            // Normalize to the requested orientation.
            if (_landscape) { if (w < h) (w, h) = (h, w); }
            else            { if (w > h) (w, h) = (h, w); }

            _areaW = w;
            _areaH = h;
        }

        // Rasterizes (and caches) a single page at preview resolution via PDFium.
        private BitmapSource? GetPageBitmap(int idx)
        {
            if (idx < 0 || idx >= _pageCount) return null;
            if (_cache[idx] is BitmapSource cached) return cached;

            try
            {
                // The whole page at the preview density, lowered only when a poster-size page would
                // exceed what PDFium and WPF can hold (see PrintRasterBox).
                var (pageWd, pageHd) = PageDips(idx);
                var box = PrintRasterBox.For(pageWd, pageHd, RenderDpi);
                // #141: with the annotations the file carries — what the preview shows has to match
                // what the spooled sheet prints. White background matches the white sheet. Rendered
                // as for print, so annotation Print flags decide what shows here too.
                // _previewTransform is null unless "Preview how it will print" is on, so by default this
                // is the render it has always been.
                var bmp = PageRaster.RenderBoxBitmap(_pdfPath, idx, box, forPrint: true, _previewTransform);
                if (bmp is null) return null;
                _cache[idx] = bmp;
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        // The page's own size in DIPs (its size in points at 96 per inch), floored at 1 so a page with a
        // missing size can never produce a zero-pixel box.
        private (double W, double H) PageDips(int idx)
        {
            var sz = idx >= 0 && idx < _pageSizes.Count ? _pageSizes[idx] : new Size(612, 792);
            return (Math.Max(1, sz.Width / PointPerInch * DipPerInch), Math.Max(1, sz.Height / PointPerInch * DipPerInch));
        }

        // ---- Sheet composition (shared by the preview and the print path) ----

        private readonly record struct PrintLayout(
            int NUp,
            bool Landscape,
            double MarginPx,
            int ScaleMode,
            double CustomPercent,
            int AlignH,
            int AlignV,
            bool Reverse);

        private PrintLayout CapturePrintLayout() =>
            new(_nUp, _landscape, _marginPx, _scaleMode, _customPct, _alignH, _alignV, _reverse);

        // The page indices the preview walks AND the Print button sends — whatever range is typed in the
        // Pages box (blank = every page; a range that matches no page = empty, which the preview and the
        // print guard both surface), narrowed by the odd/even selector. Driving the preview, the sheet
        // count and the spool path off this one list is what keeps the printed output from ever drifting
        // from what the preview showed.
        //
        // The subset filters on the 1-based page NUMBER the user sees, so 0-based index 0 is page 1 = odd.
        // An empty result is meaningful (a typo in the Pages box, or a 1-page document with "Even pages
        // only") and is NOT widened back to every page — callers treat it as "nothing to print".
        // The text is read by PageRangeSpec.ParseLenient, the app's one lenient page-range syntax,
        // which Export Pages as Images shares (hint text included).
        private List<int> SelectedIndices()
        {
            var list = PageRangeSpec.ParseLenient(_pagesBox.Text, _pageCount);
            if (_subset == 0) return list;

            bool wantOdd = _subset == 1;
            var filtered = new List<int>(list.Count);
            foreach (int i in list)
                if ((i % 2 == 0) == wantOdd) filtered.Add(i);   // 0-based even index == odd page number
            return filtered;
        }

        private int SheetCount()
        {
            int sel = SelectedIndices().Count;
            return sel == 0 ? 0 : (sel + _nUp - 1) / _nUp;   // reversal changes order, not count
        }

        // Builds one sheet (aw x ah DIPs, white) holding the given source pages. 1-up honours the
        // scale mode + position + margin; N-up fits each page into its grid cell. Returns null when
        // none of the requested pages could be fetched. Shared by the preview and the print path so
        // what you see is what prints. The `fetch` delegate supplies the page bitmap and is told the size
        // (DIPs) the page will have on the sheet: the preview cache ignores it; print renders 300 DPI of it.
        private Grid? ComposeSheet(
            List<int> idxs,
            double aw,
            double ah,
            Func<int, double, double, BitmapSource?> fetch,
            PrintLayout? frozenLayout = null)
        {
            PrintLayout layout = frozenLayout ?? CapturePrintLayout();
            var sheet = new Grid
            {
                Width = aw, Height = ah, Background = Brushes.White, ClipToBounds = true,
                UseLayoutRounding = true, SnapsToDevicePixels = true
            };
            var canvas = new Canvas();
            double m = layout.MarginPx;
            bool any = false;

            if (layout.NUp <= 1)
            {
                if (idxs.Count > 0)
                {
                    int idx = idxs[0];
                    double availW = aw - 2 * m, availH = ah - 2 * m;
                    // Scale factors are DIPs on the sheet per DIP of the page, so the size the page will be
                    // printed at is known before the page is rasterized.
                    var (pageWd, pageHd) = PageDips(idx);
                    // Fit to page turns a page a quarter turn when page and sheet are oriented differently
                    // (PrintSheetPlan.TurnToFit). The footprint on the sheet is then the page's height by width.
                    bool turn = PrintSheetPlan.TurnToFit(layout.ScaleMode, pageWd, pageHd, aw, ah);
                    double footW = turn ? pageHd : pageWd, footH = turn ? pageWd : pageHd;
                    double fitS    = Math.Min(availW / footW, availH / footH);
                    double s = PrintSheetPlan.Factor(layout.ScaleMode, fitS, 1.0, layout.CustomPercent);
                    double iw = footW * s, ih = footH * s;   // footprint on the sheet
                    // The page itself is rendered upright at its printed size, whichever way it is turned.
                    if (fetch(idx, turn ? ih : iw, turn ? iw : ih) is BitmapSource bmp)
                    {
                        // Snap each axis to the printable area when within 1.5 px of filling it, in every scale
                        // mode, so the white sheet doesn't peek through as a hairline at the page edge.
                        // (N-up cells below always fit; the Scale combo is a 1-up setting, like Position.)
                        iw = PrintSheetPlan.SnapToArea(iw, availW);
                        ih = PrintSheetPlan.SnapToArea(ih, availH);
                        double imgW = turn ? ih : iw, imgH = turn ? iw : ih;
                        var img = new Image { Source = bmp, Width = imgW, Height = imgH };
                        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                        double offsetH = layout.AlignH == 0 ? 0 : layout.AlignH == 2 ? availW - iw : (availW - iw) / 2;
                        double offsetV = layout.AlignV == 0 ? 0 : layout.AlignV == 2 ? availH - ih : (availH - ih) / 2;
                        // The turn is a transform on the Image built here, on the thread that composes the sheet;
                        // the bitmap stays the frozen one, so nothing crosses threads. It turns about the
                        // centre of the footprint, so the box is placed by that centre.
                        if (turn)
                            img.RenderTransform = new RotateTransform(90, imgW / 2, imgH / 2);
                        Canvas.SetLeft(img, m + offsetH + (iw - imgW) / 2);
                        Canvas.SetTop(img, m + offsetV + (ih - imgH) / 2);
                        canvas.Children.Add(img);
                        any = true;
                    }
                }
            }
            else
            {
                var (cols, rows) = layout.NUp switch
                {
                    2 => layout.Landscape ? (2, 1) : (1, 2),
                    4 => (2, 2),
                    6 => layout.Landscape ? (3, 2) : (2, 3),
                    9 => (3, 3),
                    _ => (1, 1)
                };
                const double gap = 6;
                double cellW = (aw - 2 * m) / cols, cellH = (ah - 2 * m) / rows;
                for (int i = 0; i < idxs.Count && i < cols * rows; i++)
                {
                    int idx = idxs[i];
                    int row = i / cols, col = i % cols;
                    double availW = Math.Max(1, cellW - gap), availH = Math.Max(1, cellH - gap);
                    var (pageWd, pageHd) = PageDips(idx);
                    double s  = Math.Min(availW / pageWd, availH / pageHd);
                    double iw = pageWd * s, ih = pageHd * s;
                    if (fetch(idx, iw, ih) is not BitmapSource bmp) continue;
                    var img = new Image { Source = bmp, Width = iw, Height = ih };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    Canvas.SetLeft(img, m + col * cellW + (cellW - iw) / 2);
                    Canvas.SetTop(img, m + row * cellH + (cellH - ih) / 2);
                    canvas.Children.Add(img);
                    any = true;
                }
            }

            if (!any) return null;
            sheet.Children.Add(canvas);
            return sheet;
        }

        private void UpdatePreview()
        {
            _previewHost.Children.Clear();
            if (_pageCount == 0) { _pageLabel.Text = "No pages"; UpdatePrintEnabled(false); return; }

            var selected = SelectedIndices();
            if (selected.Count == 0)
            {
                // The typed range and the odd/even selector can intersect to nothing (a one-page document
                // with "Even pages only", say). Show an empty preview that says so rather than a stale
                // sheet, and disable Print so we never spool a blank job.
                _previewIndex   = 0;
                _pageLabel.Text = "No pages selected";
                UpdatePrintEnabled(false);
                return;
            }
            UpdatePrintEnabled(true);

            // The same sheet plan the print path uses, so a reversed job previews in the order it prints.
            var plan   = PrintSheetPlan.Sheets(selected, _nUp, _reverse);
            int sheets = Math.Max(1, plan.Count);
            int sheet  = Math.Max(0, Math.Min(_previewIndex, sheets - 1));
            _previewIndex = sheet;

            // Source pages on this sheet (one for 1-up, up to _nUp for N-up).
            var idxs = plan[sheet];

            var paper = ComposeSheet(idxs, _areaW, _areaH, (i, _, _) => GetPageBitmap(i));
            if (paper != null)
            {
                var vb = new Viewbox { Child = paper, Stretch = Stretch.Uniform, Margin = new Thickness(20) };
                _previewHost.Children.Add(vb);
            }

            // 1-up shows the real page number (so a filtered preview reads "Page 6 of 108"); N-up shows the
            // sheet position within the selected set.
            _pageLabel.Text = _nUp > 1
                ? $"Sheet {sheet + 1} of {sheets}"
                : $"Page {(idxs.Count > 0 ? idxs[0] + 1 : 1)} of {_pageCount}";
        }

        // Greys out Print when the page range + odd/even selector leave nothing to send, and holds it
        // down while a job is in flight so a keystroke behind the scrim can't revive it. The flat button
        // template has no disabled visual of its own, so opacity carries the state.
        private void UpdatePrintEnabled(bool anySelected)
        {
            bool enable = anySelected && !_printing;
            _printBtn.IsEnabled = enable;
            _printBtn.Opacity   = enable ? 1.0 : 0.5;
            _printBtn.ToolTip   = anySelected
                ? null
                : "No pages match the current page range and odd/even selection.";
        }

        // Persists the device-level print choices so the dialog reopens with the user's last setup.
        // Orientation is deliberately NOT among them: it is a property of the document being
        // printed (see DocumentIsLandscape), not of the printer.
        private void SavePrintPrefs()
        {
            try
            {
                var s = TDPdf.Properties.Settings.Default;
                if (_queue != null) s.PrintPrinter = _queue.FullName;
                s.PrintColor       = _grayscale ? "Grayscale" : "Color";
                s.PrintDuplex      = _duplexMode != Duplexing.OneSided;   // kept for older builds / downgrade
                s.PrintDuplexEdge  = _duplexMode is Duplexing.TwoSidedLongEdge or Duplexing.TwoSidedShortEdge
                                     ? _duplexMode.ToString() : "OneSided";
                if (_queue != null)
                    s.PrintColorManagement = PrintColorStore.Set(s.PrintColorManagement, _queue.FullName, _color);
                s.PrintScaleMode    = _scaleMode;
                s.PrintScalePercent = (int)Math.Clamp(_customPct, 25, 400);
                s.Save();
            }
            catch { /* settings are best-effort */ }
        }

        private async void DoPrint()
        {
            if (_queue == null)
            {
                TdpDialog.Show(this, "No printer is available.", "TDPdf",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Exactly the list the preview walks (typed range narrowed by the odd/even selector) — going
            // through the same choke point is what guarantees the spooled job matches what was shown.
            var indices = SelectedIndices();
            if (indices.Count == 0)
            {
                TdpDialog.Show(this, "No pages match the current page range and odd/even selection.", "TDPdf",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int copies = _copiesGet();
            if (copies < 1) copies = 1;
            PrintLayout printLayout = CapturePrintLayout();
            PrintQueue selectedQueue = _queue;
            string queueName = selectedQueue.FullName;
            SavePrintPrefs();

            // The 300 DPI re-rasterize below runs long enough on real documents that the window used to
            // freeze with no feedback - it read as a crash ("click Print and nothing happens"). Cover the
            // card with a progress scrim, push the heavy rasterization onto a background thread, and only
            // return to the PDF once the job is handed to the spooler. The Print button is disabled and the
            // scrim swallows clicks so the job can't be double-triggered mid-print.
            var overlay = ShowPrintOverlay(out TextBlock statusText);
            _printing = true;
            _printBtn.IsEnabled = false;

            try
            {
                // Give the dispatcher one pass to actually paint the scrim BEFORE the work below. Building
                // the PrintDialog and reading PrintableAreaWidth queries the printer driver and can stall
                // for a beat; resuming at Background priority guarantees the scrim's render pass ran first.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);

                var pd = new PrintDialog { PrintQueue = selectedQueue };
                // Start from whatever the driver's own Properties dialog last returned, so everything it
                // can do that the Print Schema cannot name — folding, punch, output bin, the vendor's own
                // finishing panels — survives into the job. TDPdf's visible controls are then layered on
                // top, because a setting the user can see must beat the same one made in a dialog they
                // opened earlier.
                var ticket = BaseTicket(pd);
                // Copies are handled at the driver level via the single ticket count (no manual copy
                // loop, which double-printed on some drivers); color and duplex ride the ticket too.
                ticket.CopyCount       = copies;
                ticket.PageOrientation = _landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
                ticket.OutputColor     = _grayscale ? OutputColor.Grayscale : OutputColor.Color;
                // We hand the spooler finished sheets, so the driver must not tile them again. The
                // user's N-up choice — whether made in our combo or read back out of the driver dialog
                // by AdoptDriverTicket — is already baked into the FixedDocument by ComposeSheet.
                ticket.PagesPerSheet = 1;
                // Paper size and input tray, when the user picked something other than the automatic
                // entry. Both are left off the ticket otherwise so the driver's own defaults stand.
                // The paper size must go on before PrintableArea* is read below, so the sheet we
                // compose matches the stock the job prints on — the same coupling RefreshArea relies
                // on for the preview. (upstream KillerPDF #186)
                if (_paperOverride != null) ticket.PageMediaSize = _paperOverride;
                if (_sourceOverride is { } bin) ticket.InputBin  = bin;
                // Duplex rides the ticket at both scopes. _duplexMode already holds what the driver
                // dialog chose (short edge included, see AdoptDriverTicket), so this does not undo it.
                ticket = WithDuplex(ticket, _duplexMode);
                // The Color section. On Driver default (_printTransform is null) neither line below does
                // anything: the ticket is the one built above and the pixels are untouched. Otherwise the
                // pages are converted as they render, and, only when asked and only because they ARE
                // converted, the driver is asked to skip its own colour management on a copy of the ticket.
                _jobTransform = _printTransform;
                if (_printTransform is not null && _color.SkipDriver) ticket = WithColorManagement(ticket);
                pd.PrintTicket = ticket;

                double aw = pd.PrintableAreaWidth, ah = pd.PrintableAreaHeight;
                if (_landscape) { if (aw < ah) (aw, ah) = (ah, aw); }
                else            { if (aw > ah) (aw, ah) = (ah, aw); }
                if (aw <= 0 || ah <= 0) { aw = _areaW; ah = _areaH; }

                // The sheets, in the order they go out (reversed whole sheets when "Reverse order" is on;
                // the same plan the preview walks). Nothing is rasterized here: each sheet's pages are
                // rendered fresh at a true 300 DPI only when the XPS writer asks for that sheet, then
                // dropped, so peak memory is one sheet rather than every selected page at once (the old
                // pre-render held ~33 MB per Letter page, ~3.3 GB for 100 pages). The render runs on the
                // print thread below, so the UI thread stays free to paint the scrim.
                var sheets = PrintSheetPlan.Sheets(indices, printLayout.NUp, printLayout.Reverse);
                // Two-sided copies each start on a fresh sheet of paper. The blank back this may add is
                // not a sheet the user asked for, so neither the preview nor the count below shows it.
                var plan = PrintSheetPlan.ForJob(sheets, copies,
                    _duplexMode is Duplexing.TwoSidedLongEdge or Duplexing.TwoSidedShortEdge);
                void Progress(int n, int total)
                {
                    try
                    {
                        statusText.Dispatcher.BeginInvoke(
                            () => statusText.Text = $"Printing sheet {Math.Min(n, sheets.Count)} of {sheets.Count}\u2026");
                    }
                    catch { /* window closing */ }
                }

                // Compose and spool from a dedicated STA print thread - see SpoolOnPrintThreadAsync for why
                // this cannot stay on the UI thread. The single ticket still carries copies/color/duplex
                // and orientation (copies stay driver-level via ticket.CopyCount).
                bool? ok = await SpoolOnPrintThreadAsync(plan, aw, ah, ticket, queueName, printLayout, Progress);

                if (ok == null)
                {
                    // No sheet composed — every selected page failed to render.
                    RemoveOverlay(overlay);
                    _printing = false;
                    UpdatePreview();
                    TdpDialog.Show(this, "No pages could be rendered for printing.", "TDPdf",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                PrintedPageCount = ok.Value ? indices.Count : 0;
                _printing = false;
                DialogResult = ok.Value;
                Close();
            }
            catch (Exception ex)
            {
                RemoveOverlay(overlay);   // drop the scrim so the error dialog isn't stuck behind it
                _printing = false;
                // Re-derive Print rather than switching it straight back on: the Pages box could have
                // been retyped behind the scrim, and a range that now matches nothing must stay disabled.
                UpdatePreview();
                TdpDialog.Show(this, $"Print failed:\n{ex.GetType().Name}: {ex.Message}",
                    "TDPdf", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Spools the sheet sequence from a dedicated STA thread that owns its own Dispatcher. Returns
        /// true once the job reaches the spooler, false if it was cancelled, and null when no sheet could
        /// be composed (every selected page failed to render).
        /// </summary>
        /// <remarks>
        /// XpsDocumentWriter.WriteAsync is asynchronous only in that it returns straight away: the
        /// serialization itself runs as dispatcher work items on the CALLING thread, and every sheet
        /// has to be encoded into the XPS package there. Driven from the UI thread that starved
        /// input - the scrim included, since the scrim needs that same thread to paint - for the whole
        /// spool, long enough for Windows to mark the window Not Responding on a big job.
        ///
        /// The sheets are now built on this thread too, on demand, by <see cref="SheetPaginator"/>:
        /// PDFium renders a sheet's pages, ComposeSheet lays them out, the writer serializes the sheet,
        /// and the bitmaps are garbage before the next sheet starts. WPF visuals are created on, and
        /// stay on, this thread.
        /// </remarks>
        private Task<bool?> SpoolOnPrintThreadAsync(
            List<List<int>> plan, double aw, double ah,
            PrintTicket ticket, string queueName, PrintLayout layout, Action<int, int> progress)
        {
            var done = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new System.Threading.Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                // WriteAsync completes back on this dispatcher, so it has to be pumping before the work
                // starts - queue the job, then run the loop.
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        done.TrySetResult(await ComposeAndSpool(
                            plan, aw, ah, ticket, queueName, layout, progress));
                    }
                    catch (Exception ex) { done.TrySetException(ex); }
                    finally { dispatcher.InvokeShutdown(); }
                }));
                System.Windows.Threading.Dispatcher.Run();
            });
            // STA: both the XPS serializer and the spooler reach apartment-bound COM underneath.
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.IsBackground = true;
            thread.Name = "TDPdf print spool";
            thread.Start();
            return done.Task;
        }

        /// <summary>
        /// Hands the sheet sequence to the spooler. Runs entirely on the print thread. Returns null when
        /// no sheet could be composed.
        /// </summary>
        private async Task<bool?> ComposeAndSpool(
            List<List<int>> plan, double aw, double ah,
            PrintTicket ticket, string queueName, PrintLayout layout, Action<int, int> progress)
        {
            using var paginator = new SheetPaginator(this, plan, new Size(aw, ah), layout, progress);

            // Render forward to the first sheet that comes out, so a job where nothing renders is
            // refused before it reaches the spooler (the old pre-render did the same by returning null).
            // That sheet is kept and handed back when the writer asks for it; sheets before it, which
            // failed, print blank so the stack still lines up.
            if (!paginator.Prime()) return null;

            // A PrintQueue holds a spooler handle opened by whichever thread created it, so this thread
            // opens its own by name rather than borrowing the one the dialog is holding.
            using var server = new LocalPrintServer();
            using var queue  = ResolveQueue(server, queueName);

            var writer  = PrintQueue.CreateXpsDocumentWriter(queue);
            var spooled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            writer.WritingCompleted += (_, ev) =>
            {
                if (ev.Error is not null)  spooled.TrySetException(ev.Error);
                else if (ev.Cancelled)     spooled.TrySetResult(false);
                else                       spooled.TrySetResult(true);
            };
            // The paginator's pages are the sheet Grids themselves (NOT FixedPages, which the serializer
            // would refuse to nest: "FixedPage cannot contain another FixedPage"), so the serializer
            // wraps each one in its own FixedPage. The ticket is the same job ticket as before.
            writer.WriteAsync(paginator, ticket);
            return await spooled.Task;
        }

        /// <summary>
        /// A DocumentPaginator whose pages are print sheets, built when the XPS writer asks for them.
        /// </summary>
        /// <remarks>
        /// Replaces the FixedDocument that held every composed sheet (and so every 300 DPI bitmap) until
        /// the whole job was serialized. Here <see cref="GetPage"/> renders the sheet's source pages,
        /// composes the sheet, and returns it; nothing is retained afterwards. Sheets that fail to render
        /// come back blank rather than being skipped, which keeps duplex pairs aligned.
        /// Used only on the print thread.
        /// </remarks>
        private sealed class SheetPaginator : DocumentPaginator, IDisposable
        {
            private readonly PrintPreviewWindow _owner;
            private readonly List<List<int>> _sheets;
            private readonly PrintLayout _layout;
            private readonly Action<int, int> _progress;
            private Size _pageSize;
            private int _primedIndex = -1;
            private Grid? _primedSheet;

            public SheetPaginator(PrintPreviewWindow owner, List<List<int>> sheets, Size pageSize,
                                  PrintLayout layout, Action<int, int> progress)
            {
                _owner = owner; _sheets = sheets; _pageSize = pageSize; _layout = layout; _progress = progress;
            }

            public override bool IsPageCountValid => true;
            public override int PageCount => _sheets.Count;
            public override Size PageSize { get => _pageSize; set => _pageSize = value; }
            public override IDocumentPaginatorSource? Source => null;

            /// <summary>Renders sheets from the front until one comes out; false when none does.</summary>
            public bool Prime()
            {
                for (int i = 0; i < _sheets.Count; i++)
                {
                    var sheet = Compose(i);
                    if (sheet == null) continue;
                    _primedIndex = i;
                    _primedSheet = sheet;
                    return true;
                }
                return false;
            }

            public override DocumentPage GetPage(int pageNumber)
            {
                Grid? sheet = null;
                if (pageNumber == _primedIndex && _primedSheet != null)
                {
                    sheet = _primedSheet;
                    _primedSheet = null;
                }
                else if (pageNumber > _primedIndex)
                {
                    sheet = Compose(pageNumber);
                }
                // else: a sheet before the first good one (already tried and failed in Prime), or one that
                // failed now - blank, so the page count and the duplex pairing stay as planned.

                sheet ??= new Grid { Width = _pageSize.Width, Height = _pageSize.Height, Background = Brushes.White };
                _progress(pageNumber + 1, _sheets.Count);
                var size = new Size(_pageSize.Width, _pageSize.Height);
                sheet.Measure(size);
                sheet.Arrange(new Rect(new Point(), size));
                var box = new Rect(new Point(), size);
                return new DocumentPage(sheet, size, box, box);
            }

            private Grid? Compose(int sheetNumber)
            {
                if (sheetNumber < 0 || sheetNumber >= _sheets.Count) return null;
                try
                {
                    return _owner.ComposeSheet(_sheets[sheetNumber], _pageSize.Width, _pageSize.Height,
                                               (i, wd, hd) => RenderPrintPage(i, wd, hd), _layout);
                }
                catch { return null; /* an unrenderable sheet is skipped, not fatal to the job */ }
            }

            // Rasterizes one page fresh at 300 DPI of the size it will have on the sheet (never the lighter
            // preview cache), lowering the density only when that box would exceed the render limits. A
            // poster page at a fixed 300 DPI of its full size overflowed the buffer and printed blank.
            // Returns a frozen bitmap; ComposeSheet's Image holds it only until the sheet is serialized.
            private BitmapSource? RenderPrintPage(int idx, double printedWDip, double printedHDip)
            {
                if (idx < 0 || idx >= _owner._pageCount) return null;
                try
                {
                    var box = PrintRasterBox.For(printedWDip, printedHDip, PrintDpi);
                    // #141: with the annotations the file carries - printing used to omit them.
                    // forPrint: each annotation's Print flag decides whether it is on paper.
                    // _jobTransform is null on Driver default (and whenever the page conversion could not
                    // be built), which is the render and the pixels the job has always had.
                    return PageRaster.RenderBoxBitmap(_owner._pdfPath, idx, box, forPrint: true, _owner._jobTransform);
                }
                catch { return null; /* skip an unrenderable page rather than fail the whole job */ }
            }

            public void Dispose()
            {
                // Nothing is held between pages any more; kept so the paginator stays disposable.
            }
        }

        /// <summary>
        /// Reopens a print queue by name on the calling thread. LoadPrinters enumerates local queues and
        /// connections off the local server, so its FullName resolves here too; fall back to matching
        /// that same enumeration for the names the spooler will not take directly.
        /// </summary>
        private static PrintQueue ResolveQueue(LocalPrintServer server, string fullName)
        {
            try { return server.GetPrintQueue(fullName); }
            catch
            {
                var match = server
                    .GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections])
                    .FirstOrDefault(q => q.FullName == fullName);
                if (match != null) return match;
                throw;
            }
        }

        // Full-card scrim with a spinner + live status line, shown while a print job rasterizes and spools
        // so the window shows progress instead of freezing silently. Added over _rootGrid and painted last,
        // so it sits on top and its Background swallows clicks - the buttons underneath can't be re-triggered
        // mid-print. Returns the scrim; `status` is its message line, updated as the job progresses.
        private Border ShowPrintOverlay(out TextBlock status)
        {
            var ring = new System.Windows.Shapes.Ellipse
            {
                Width = 40, Height = 40, StrokeThickness = 3,
                Stroke = R("TextSecondary"),
                StrokeDashArray = [24, 200],
                StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var rot = new RotateTransform();
            ring.RenderTransform = rot;
            rot.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.9)))
                { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });

            status = new TextBlock
            {
                Text                = "Preparing to print…",
                Foreground          = R("TextPrimary"),
                FontSize            = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin              = new Thickness(0, 14, 0, 0)
            };

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(ring);
            stack.Children.Add(status);

            // Veil in the card's own panel colour at high opacity, so the scrim reads on either theme.
            var veil = R("BgPanel").Color;
            var overlay = new Border
            {
                Background   = new SolidColorBrush(Color.FromArgb(232, veil.R, veil.G, veil.B)),
                CornerRadius = new CornerRadius(6),
                Child        = stack
            };
            Panel.SetZIndex(overlay, 99);
            _rootGrid.Children.Add(overlay);
            return overlay;
        }

        private void RemoveOverlay(Border overlay) => _rootGrid.Children.Remove(overlay);

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_printing)
            {
                e.Cancel = true;
                return;
            }
            base.OnClosing(e);
        }

        // ---- Button / control factory (matches our themed dialog buttons, no blue hover chrome) ----

        // Flat border-only template usable for Button and RepeatButton, so the OS default gradient
        // chrome (which ignores Background) doesn't show over our dark theme.
        private static ControlTemplate FlatTemplate(Type targetType)
        {
            var bf = new FrameworkElementFactory(typeof(Border));
            bf.SetBinding(Border.BackgroundProperty,
                new Binding("Background") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.BorderBrushProperty,
                new Binding("BorderBrush") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.BorderThicknessProperty,
                new Binding("BorderThickness") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.PaddingProperty,
                new Binding("Padding") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            bf.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bf.AppendChild(cp);
            return new ControlTemplate(targetType) { VisualTree = bf };
        }

        private static Button MakeButton(string label, bool accent)
        {
            var bgNorm = accent ? R("AccentGreenDim") : R("BgPanel");
            var bgHov  = accent ? R("BgPressed") : R("BgHover");
            var btn = new Button
            {
                Content         = label,
                Padding         = new Thickness(18, 6, 18, 6),
                Background      = bgNorm,
                Foreground      = accent ? R("AccentGreen") : R("TextPrimary"),
                BorderBrush     = accent ? R("AccentGreen") : R("BorderDim"),
                BorderThickness = new Thickness(1),
                FontSize        = 12,
                Cursor          = Cursors.Hand,
                Template        = FlatTemplate(typeof(Button))
            };
            btn.MouseEnter += (_, _) => btn.Background = bgHov;
            btn.MouseLeave += (_, _) => btn.Background = bgNorm;
            return btn;
        }
    }
}
