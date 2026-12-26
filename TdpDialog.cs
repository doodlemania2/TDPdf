// TdpDialog — the dark-themed replacement for MessageBox used throughout TDPdf.
// Extracted verbatim from MainWindow.xaml.cs; it is a separate top-level type that
// merely shared that file, not part of MainWindow.

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TDPdf
{
    // ============================================================
    // Themed dialog — replaces MessageBox for dark-UI consistency
    // ============================================================
    internal static partial class TdpDialog
    {
        private static SolidColorBrush Brush(string key) => TDPdf.Services.ThemeBrushes.Get(key);

        internal static SolidColorBrush FrozenSolidColorBrush(System.Windows.Media.Color color)
        {
            var brush = new SolidColorBrush(color);
            if (brush.CanFreeze) brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Gives a text box in a code-built window the app's themed Cut / Copy / Paste / Select All
        /// menu in place of WPF's stock one (upstream KillerPDF v1.8.80 did this for Document Info).
        /// </summary>
        /// <remarks>
        /// The ContextMenu / MenuItem / Separator styles are implicit styles in MainWindow.xaml's
        /// resources, not the application's, so a box in any other window — whose resource lookup
        /// never passes through MainWindow — gets the light system menu. The styles are therefore
        /// fetched from the main window and set explicitly; the brushes inside them are
        /// DynamicResources on the app-level theme dictionary, so they follow a theme switch.
        /// No-ops (leaving the stock menu) when no main window is up, e.g. very early or in a crash.
        /// Returns <paramref name="box"/> so a box-building expression can be wrapped in place.
        /// </remarks>
        internal static TextBox UseThemedTextMenu(TextBox box)
        {
            var host = Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
            if (host?.TryFindResource(typeof(ContextMenu)) is not Style menuStyle) return box;
            var itemStyle = host.TryFindResource(typeof(MenuItem)) as Style;
            var separatorStyle = host.TryFindResource(typeof(Separator)) as Style;

            // CommandTarget pins every command to this box, so Cut / Paste grey out by themselves on a
            // read-only box and Cut / Copy with nothing selected — the stock menu's behaviour.
            MenuItem Item(string header, RoutedUICommand command) =>
                new MenuItem { Header = header, Command = command, CommandTarget = box, Style = itemStyle };

            var menu = new ContextMenu { Style = menuStyle };
            menu.Items.Add(Item("Cu_t", ApplicationCommands.Cut));
            menu.Items.Add(Item("_Copy", ApplicationCommands.Copy));
            menu.Items.Add(Item("_Paste", ApplicationCommands.Paste));
            menu.Items.Add(new Separator { Style = separatorStyle });
            menu.Items.Add(Item("Select _All", ApplicationCommands.SelectAll));
            box.ContextMenu = menu;
            return box;
        }

        /// <summary>
        /// The shared TDPdf dialog shell: a borderless, transparent-background window (no OS title
        /// bar) holding a rounded panel with an accent border and a draggable Consolas wordmark
        /// title bar. Returns the window plus the vertical stack each dialog fills with its body.
        /// </summary>
        internal static (Window Window, StackPanel Body) CreateShell(Window? owner, string title)
            => CreateShell(owner, title, DefaultShellWidth);

        /// <summary>
        /// <see cref="CreateShell(Window?, string)"/> at a design width other than the usual 380 DIP
        /// (<paramref name="width"/> at scale 1; the window is that wide times the app size, within
        /// the owner's work area).
        /// </summary>
        internal static (Window Window, StackPanel Body) CreateShell(Window? owner, string title, double width)
        {
            var (win, root, _) = BuildShell(owner, title, width, withClose: false);
            return (win, root);
        }

        /// <summary>
        /// The same shell with a close glyph in the title bar and no taskbar button, for the
        /// Electronic Signature windows (<c>DocumensoUi.CreateShell</c>). <paramref name="width"/> is the
        /// design width at scale 1; the window is that wide times the app size, within the owner's
        /// work area.
        /// </summary>
        internal static (Window Window, StackPanel Body, Button Close) CreateShellWithClose(
            Window? owner, string title, double width)
        {
            var (win, root, close) = BuildShell(owner, title, width, withClose: true);
            return (win, root, close!);
        }

        private const double DefaultShellWidth = 380;

        private static (Window Window, StackPanel Body, Button? Close) BuildShell(
            Window? owner, string title, double designWidth, bool withClose)
        {
            // Dialogs follow the app size (upstream 1.9.2 "DialogScale"). One place: the shell's
            // content gets a LayoutTransform of the current app scale and the window's width is
            // scaled to match, so every prompt built on this shell (password, save-on-close, quit,
            // choice dialogs) scales with no per-dialog code. Clamped to the owner's work area.
            double scale = CurrentScale(owner, Math.Max(WidestShellWidth, designWidth));
            var win = new Window
            {
                Title = title,
                Width = designWidth * scale,
                MaxHeight = WorkAreaCap(owner)?.Height ?? double.PositiveInfinity,
                SizeToContent = SizeToContent.Height,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                WindowStartupLocation = owner != null
                    ? WindowStartupLocation.CenterOwner
                    : WindowStartupLocation.CenterScreen,
                Owner = owner,
                ResizeMode = ResizeMode.NoResize
            };
            if (withClose) win.ShowInTaskbar = false;

            var outerBorder = new Border
            {
                Background      = Brush("BgDark"),
                BorderBrush     = Brush("AccentGreenDim"),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(6)
            };

            var root = new StackPanel();

            var titleBar = new Border
            {
                Background   = Brush("BgPanel"),
                Padding      = withClose ? new Thickness(14, 8, 8, 8) : new Thickness(16, 10, 16, 10),
                CornerRadius = new CornerRadius(5, 5, 0, 0)
            };
            titleBar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) win.DragMove(); };
            var titleText = new TextBlock
            {
                Text       = title,
                Foreground = Brush("AccentGreen"),
                FontWeight = FontWeights.SemiBold,
                FontSize   = 13,
                FontFamily = new System.Windows.Media.FontFamily("Consolas")
            };
            Button? close = null;
            if (!withClose)
            {
                titleBar.Child = titleText;
            }
            else
            {
                titleText.VerticalAlignment = VerticalAlignment.Center;
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(titleText);
                close = new Button
                {
                    Content = "\uE8BB",
                    FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                    FontSize = 10,
                    Width = 28,
                    Height = 28,
                    Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = Brush("TextSecondary"),
                    BorderThickness = new Thickness(0),
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Close",
                };
                AutomationProperties.SetName(close, "Close");
                close.MouseEnter += (_, _) => close.Foreground = Brush("DangerRed");
                close.MouseLeave += (_, _) => close.Foreground = Brush("TextSecondary");
                Grid.SetColumn(close, 1);
                grid.Children.Add(close);
                titleBar.Child = grid;
            }
            root.Children.Add(titleBar);

            outerBorder.Child = root;
            if (Math.Abs(scale - 1.0) > 0.0005)
                outerBorder.LayoutTransform = new ScaleTransform(scale, scale);
            win.Content = outerBorder;
            return (win, root, close);
        }

        // Scale of the main window's chrome, clamped so a shell of the given design width (380 DIP, the
        // 460 DIP wide three-button variant, or a wider Electronic Signature window) still fits the owner's monitor. 1.0 when no main window is up.
        private static double CurrentScale(Window? owner, double widest = WidestShellWidth)
        {
            double scale = (owner as MainWindow ?? Application.Current?.MainWindow as MainWindow)?._appScale ?? 1.0;
            if (!double.IsFinite(scale) || scale <= 0) return 1.0;
            if (WorkAreaCap(owner) is { } cap)
                scale = Math.Min(scale, cap.Width / widest);
            return Math.Max(0.5, scale);
        }

        private const double WidestShellWidth = 460;

        /// <summary>
        /// The tallest a scrolling body can be inside a shell built for <paramref name="owner"/> and
        /// still leave the shell (title bar and border) on screen, in the shell's own layout units.
        /// A dialog whose content can outgrow a small screen puts that content in a ScrollViewer with
        /// this as its MaxHeight.
        /// </summary>
        internal static double ScrollBodyMaxHeight(Window? owner, double designWidth = DefaultShellWidth)
        {
            const double ChromeAllowance = 56;   // title bar plus border, with a little air
            double scale = CurrentScale(owner, Math.Max(WidestShellWidth, designWidth));
            double cap = WorkAreaCap(owner)?.Height ?? SystemParameters.WorkArea.Height * 0.9;
            return Math.Max(200, cap / scale - ChromeAllowance);
        }

        // 90% of the owner's monitor work area, in DIPs.
        private static Size? WorkAreaCap(Window? owner)
        {
            var area = (owner as MainWindow ?? Application.Current?.MainWindow as MainWindow)?.CurrentWorkAreaSizeDip();
            return area is { } a ? new Size(Math.Floor(a.Width * 0.9), Math.Floor(a.Height * 0.9)) : null;
        }

        // Flat, themed button chrome. Replaces the stock WPF template so no default blue Aero
        // hover/focus chrome bleeds through onto a dark dialog.
        private static ControlTemplate MakeBtnTemplate()
        {
            var bf = new FrameworkElementFactory(typeof(Border));
            bf.SetBinding(Border.BackgroundProperty,
                new System.Windows.Data.Binding("Background")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.BorderBrushProperty,
                new System.Windows.Data.Binding("BorderBrush")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.BorderThicknessProperty,
                new System.Windows.Data.Binding("BorderThickness")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.PaddingProperty,
                new System.Windows.Data.Binding("Padding")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bf.AppendChild(cp);
            return new ControlTemplate(typeof(Button)) { VisualTree = bf };
        }

        // Themed PasswordBox chrome: our panel fill and dim border instead of the OS white box
        // with its blue focus ring. PART_ContentHost is the contract name WPF looks for.
        private static ControlTemplate MakePasswordFieldTemplate()
        {
            var bf = new FrameworkElementFactory(typeof(Border));
            bf.SetBinding(Border.BackgroundProperty,
                new System.Windows.Data.Binding("Background")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.BorderBrushProperty,
                new System.Windows.Data.Binding("BorderBrush")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetBinding(Border.BorderThicknessProperty,
                new System.Windows.Data.Binding("BorderThickness")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
            bf.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
            host.SetValue(Control.PaddingProperty, new Thickness(0));
            host.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
            host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
            bf.AppendChild(host);
            return new ControlTemplate(typeof(PasswordBox)) { VisualTree = bf };
        }

        /// <summary>
        /// Themed "Password Required" prompt: the family dialog chrome around a themed PasswordBox.
        /// Returns the entered password, or <c>null</c> if the user cancelled or closed the dialog.
        /// </summary>
        /// <summary>
        /// Asks for a block of free text — one item per line. Null means cancelled.
        /// </summary>
        /// <remarks>
        /// A plain multi-line box rather than an add/remove list editor, deliberately. The thing
        /// being collected is a short list of choices, and typing three lines is faster than three
        /// rounds of "click +, type, click +". Enter inserts a newline, so the accept button is not
        /// IsDefault here — Ctrl+Enter accepts instead, and Esc still cancels.
        /// </remarks>
        public static string? PromptMultiline(Window? owner, string title, string prompt, string initial = "")
            => PromptCore(owner, title, prompt, initial, multiline: true);

        /// <summary>Asks for a single line of text. Null means cancelled.</summary>
        public static string? PromptText(Window? owner, string title, string prompt, string initial = "")
            => PromptCore(owner, title, prompt, initial, multiline: false);

        private static string? PromptCore(Window? owner, string title, string prompt, string initial, bool multiline)
        {
            string? result = null;
            var text  = Brush("TextPrimary");
            var green = Brush("AccentGreen");

            var (win, root) = CreateShell(owner, title);

            root.Children.Add(new Border
            {
                Padding = new Thickness(20, 16, 20, 8),
                Child = new TextBlock
                {
                    Text = prompt,
                    Foreground = text,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                },
            });

            var box = new TextBox
            {
                Text            = initial,
                AcceptsReturn   = multiline,
                MinLines        = multiline ? 4 : 1,
                MaxLines        = multiline ? 12 : 1,
                FontSize        = 12,
                Background      = Brush("BgPanel"),
                Foreground      = text,
                BorderBrush     = Brush("BorderDim"),
                BorderThickness = new Thickness(1),
                Padding         = new Thickness(6, 5, 6, 5),
                CaretBrush      = text,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            UseThemedTextMenu(box);
            AutomationProperties.SetName(box, prompt);
            root.Children.Add(new Border { Padding = new Thickness(20, 0, 20, 4), Child = box });

            if (multiline)
                root.Children.Add(new Border
                {
                    Padding = new Thickness(20, 0, 20, 0),
                    Child = new TextBlock
                    {
                        // Enter has to insert a newline in a multi-line box, so it cannot also be
                        // the accept key — say which one is.
                        Text = "Ctrl+Enter to accept",
                        Foreground = Brush("TextSecondary"),
                        FontSize = 11,
                    },
                });

            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            Button MakeBtn(string label, bool accent)
            {
                var bgNorm = accent ? Brush("AccentGreenDim") : Brush("BgPanel");
                var bgHov  = accent ? Brush("BgPressed") : Brush("BgHover");
                var btn = new Button
                {
                    Content         = label,
                    Padding         = new Thickness(18, 6, 18, 6),
                    Margin          = new Thickness(8, 0, 0, 0),
                    Background      = bgNorm,
                    Foreground      = accent ? green : text,
                    BorderBrush     = accent ? green : Brush("BorderDim"),
                    BorderThickness = new Thickness(1),
                    Cursor          = Cursors.Hand,
                    FontSize        = 12,
                    Template        = MakeBtnTemplate(),
                };
                btn.MouseEnter += (_, _2) => btn.Background = bgHov;
                btn.MouseLeave += (_, _2) => btn.Background = bgNorm;
                return btn;
            }

            var okBtn = MakeBtn("OK", accent: true);
            okBtn.IsDefault = !multiline;
            okBtn.Click += (_, _2) => { result = box.Text; win.Close(); };
            var cancelBtn = MakeBtn("Cancel", accent: false);
            cancelBtn.IsCancel = true;
            cancelBtn.Click += (_, _2) => { result = null; win.Close(); };
            btnPanel.Children.Add(okBtn);
            btnPanel.Children.Add(cancelBtn);
            root.Children.Add(new Border { Padding = new Thickness(16, 12, 16, 16), Child = btnPanel });

            box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                if (multiline && Keyboard.Modifiers != ModifierKeys.Control) return;
                result = box.Text;
                win.Close();
            };

            win.Loaded += (_, _2) => { box.Focus(); box.SelectAll(); };
            win.ShowDialog();
            return result;
        }

        public static string? PromptPassword(Window? owner, string filename)
        {
            string? result = null;
            var text  = Brush("TextPrimary");
            var green = Brush("AccentGreen");

            var (win, root) = CreateShell(owner, "TDPdf");

            var message = new TextBlock
            {
                Foreground   = text,
                FontSize     = 13,
                TextWrapping = TextWrapping.Wrap
            };
            message.Inlines.Add(new System.Windows.Documents.Run(
                $"“{System.IO.Path.GetFileName(filename)}” ") { FontWeight = FontWeights.SemiBold });
            message.Inlines.Add(new System.Windows.Documents.Run("is password protected."));
            root.Children.Add(new Border { Padding = new Thickness(20, 16, 20, 10), Child = message });

            var pwBox = new PasswordBox
            {
                FontSize        = 12,
                Background      = Brush("PanelBackground"),
                Foreground      = text,
                BorderBrush     = Brush("BorderDim"),
                BorderThickness = new Thickness(1),
                Padding         = new Thickness(6, 5, 6, 5),
                CaretBrush      = text,
                Template        = MakePasswordFieldTemplate()
            };
            AutomationProperties.SetName(pwBox, "Password");
            AutomationProperties.SetHelpText(pwBox, "Password for the protected PDF");
            root.Children.Add(new Border { Padding = new Thickness(20, 0, 20, 4), Child = pwBox });

            var btnPanel = new StackPanel
            {
                Orientation         = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            Button MakeBtn(string label, bool accent)
            {
                var bgNorm = accent ? Brush("AccentGreenDim") : Brush("BgPanel");
                var bgHov  = accent ? Brush("BgPressed") : Brush("BgHover");
                var btn = new Button
                {
                    Content         = label,
                    Padding         = new Thickness(18, 6, 18, 6),
                    Margin          = new Thickness(8, 0, 0, 0),
                    Background      = bgNorm,
                    Foreground      = accent ? green : text,
                    BorderBrush     = accent ? green : Brush("BorderDim"),
                    BorderThickness = new Thickness(1),
                    Cursor          = Cursors.Hand,
                    FontSize        = 12,
                    Template        = MakeBtnTemplate()
                };
                btn.MouseEnter += (_, _2) => btn.Background = bgHov;
                btn.MouseLeave += (_, _2) => btn.Background = bgNorm;
                return btn;
            }

            var openBtn = MakeBtn("Open", accent: true);
            openBtn.IsDefault = true;
            openBtn.Click += (_, _2) => { result = pwBox.Password; win.Close(); };
            var cancelBtn = MakeBtn("Cancel", accent: false);
            cancelBtn.IsCancel = true;   // Esc closes the prompt, leaving result null
            cancelBtn.Click += (_, _2) => { result = null; win.Close(); };
            btnPanel.Children.Add(openBtn);
            btnPanel.Children.Add(cancelBtn);
            root.Children.Add(new Border { Padding = new Thickness(16, 12, 16, 16), Child = btnPanel });

            // Enter submits from inside the field as well (IsDefault covers the rest of the dialog).
            pwBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { result = pwBox.Password; win.Close(); } };

            win.Loaded += (_, _2) => pwBox.Focus();
            win.ShowDialog();
            return result;
        }

        // defaultToCancel, on every variant below: Enter, the accent and the starting focus go to the
        // button that changes nothing (Cancel / No). Pass it whenever "yes" deletes, discards, overwrites
        // or gives something away, so a reflex Enter can never do it. Leave it out for harmless
        // questions, where Enter should keep meaning "go on". Esc is always Cancel / No.
        // tests/PdfCore/PromptDefaults.cs scans the callers for prompts that forgot it.
        public static MessageBoxResult Show(
            Window? owner,
            string message,
            string title = "TDPdf",
            MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage image = MessageBoxImage.None,
            bool defaultToCancel = false)
            => ShowCore(owner, message, title, buttons, image, null, null, null, null, defaultToCancel).result;

        public static MessageBoxResult ShowYesNo(
            Window? owner,
            string message,
            string yesLabel,
            string noLabel,
            string title = "TDPdf",
            MessageBoxImage image = MessageBoxImage.None,
            bool defaultToCancel = false)
            => ShowCore(
                owner,
                message,
                title,
                MessageBoxButton.YesNo,
                image,
                null,
                yesLabel,
                noLabel,
                null,
                defaultToCancel).result;

        // Three caller-labelled buttons (e.g. "Upgrade" / "Uninstall" / "Cancel"), mapped to
        // Yes / No / Cancel.
        // The window is widened for these: three free-text labels do not fit the 380px shell.
        public static MessageBoxResult ShowYesNoCancel(
            Window? owner,
            string message,
            string yesLabel,
            string noLabel,
            string cancelLabel = "Cancel",
            string title = "TDPdf",
            MessageBoxImage image = MessageBoxImage.None,
            bool defaultToCancel = false)
            => ShowCore(
                owner,
                message,
                title,
                MessageBoxButton.YesNoCancel,
                image,
                null,
                yesLabel,
                noLabel,
                cancelLabel,
                defaultToCancel).result;

        // Same themed dialog as Show, plus a single opt-out checkbox below the message (e.g. "Don't ask
        // again"). Returns the button result together with whether the checkbox was ticked.
        public static (MessageBoxResult result, bool ticked) ShowWithCheckbox(
            Window? owner,
            string message,
            string checkboxLabel,
            string title = "TDPdf",
            MessageBoxButton buttons = MessageBoxButton.OKCancel,
            MessageBoxImage image = MessageBoxImage.None,
            bool defaultToCancel = false)
            => ShowCore(owner, message, title, buttons, image, checkboxLabel, null, null, null, defaultToCancel);

        private static (MessageBoxResult result, bool ticked) ShowCore(
            Window? owner,
            string message,
            string title,
            MessageBoxButton buttons,
            MessageBoxImage image,
            string? checkboxLabel,
            string? yesLabel,
            string? noLabel,
            string? cancelLabel = null,
            bool defaultToCancel = false)
        {
            // Closing without a button (Alt+F4) means whatever the IsCancel button returns, never OK.
            var result = buttons switch
            {
                MessageBoxButton.OKCancel    => MessageBoxResult.Cancel,
                MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
                MessageBoxButton.YesNo       => MessageBoxResult.No,
                _                            => MessageBoxResult.OK,
            };
            bool ticked = false;
            var green = Brush("AccentGreen");
            var panel = Brush("BgPanel");
            var text = Brush("TextPrimary");
            var border = Brush("BorderDim");
            var greenDim = Brush("AccentGreenDim");
            var greenHov = Brush("BgPressed");
            var hover = Brush("BgHover");
            var danger = Brush("DangerRed");
            var warning = Brush("WarningOrange");

            var (win, root) = CreateShell(owner, title);
            if (cancelLabel != null) win.Width = 460 * CurrentScale(owner);

            // Message body: icon column + wrapped message text.
            var msgGrid = new Grid { Margin = new Thickness(20, 16, 20, 8) };
            msgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            msgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (TryGetMessageBoxGlyph(image, green, warning, danger, out var glyphChar, out var glyphBrush))
            {
                var glyph = new TextBlock
                {
                    Text       = glyphChar,
                    FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                    FontSize   = 28,
                    Foreground = glyphBrush,
                    VerticalAlignment   = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin              = new Thickness(0, 0, 14, 0)
                };
                Grid.SetColumn(glyph, 0);
                msgGrid.Children.Add(glyph);
            }

            var msgText = new TextBlock
            {
                Text         = message,
                Foreground   = text,
                FontSize     = 13,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(msgText, 1);
            msgGrid.Children.Add(msgText);
            root.Children.Add(msgGrid);

            // Optional opt-out checkbox, aligned under the message text (past the icon column).
            if (checkboxLabel != null)
            {
                var check = new CheckBox
                {
                    Content    = checkboxLabel,
                    Foreground = text,
                    FontSize   = 12,
                    Margin     = new Thickness(20, 4, 20, 4)
                };
                check.Checked   += (_, _2) => ticked = true;
                check.Unchecked += (_, _2) => ticked = false;
                root.Children.Add(check);
            }

            var btnPanel = new StackPanel
            {
                Orientation         = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            Button MakeBtn(string label, MessageBoxResult res, bool accent = false, bool isDefault = false, bool isCancel = false)
            {
                var bgNorm = accent ? greenDim : panel;
                var bgHov  = accent ? greenHov : hover;
                var btn = new Button
                {
                    Content         = label,
                    Padding         = new Thickness(18, 6, 18, 6),
                    Margin          = new Thickness(8, 0, 0, 0),
                    Background      = bgNorm,
                    Foreground      = accent ? green : text,
                    BorderBrush     = accent ? green : border,
                    BorderThickness = new Thickness(1),
                    Cursor          = Cursors.Hand,
                    FontSize        = 12,
                    Template        = MakeBtnTemplate(),
                    IsDefault       = isDefault,
                    IsCancel        = isCancel
                };
                btn.Click      += (_, _2) => { result = res; win.Close(); };
                btn.MouseEnter += (_, _2) => btn.Background = bgHov;
                btn.MouseLeave += (_, _2) => btn.Background = bgNorm;
                return btn;
            }

            Button? defaultBtn = null;
            Button MakeAccept(string label, MessageBoxResult res) =>
                MakeBtn(label, res, accent: !defaultToCancel, isDefault: !defaultToCancel);
            Button MakeSafe(string label, MessageBoxResult res) =>
                MakeBtn(label, res, accent: defaultToCancel, isDefault: defaultToCancel, isCancel: true);
            void AddButtons(Button accept, Button safe, Button? between = null)
            {
                // The default button also takes the focus: a focused button answers Enter itself.
                defaultBtn = defaultToCancel ? safe : accept;
                btnPanel.Children.Add(accept);
                if (between != null) btnPanel.Children.Add(between);
                btnPanel.Children.Add(safe);
            }
            switch (buttons)
            {
                case MessageBoxButton.OK:
                    defaultBtn = MakeBtn("OK", MessageBoxResult.OK, accent: true, isDefault: true, isCancel: true);
                    btnPanel.Children.Add(defaultBtn);
                    break;
                case MessageBoxButton.OKCancel:
                    AddButtons(MakeAccept("OK", MessageBoxResult.OK), MakeSafe("Cancel", MessageBoxResult.Cancel));
                    break;
                case MessageBoxButton.YesNo:
                    AddButtons(MakeAccept(yesLabel ?? "Yes", MessageBoxResult.Yes), MakeSafe(noLabel ?? "No", MessageBoxResult.No));
                    break;
                case MessageBoxButton.YesNoCancel:
                    AddButtons(MakeAccept(yesLabel ?? "Yes", MessageBoxResult.Yes),
                            MakeSafe(cancelLabel ?? "Cancel", MessageBoxResult.Cancel),
                            MakeBtn(noLabel ?? "No", MessageBoxResult.No));
                    break;
            }

            root.Children.Add(new Border
            {
                Padding = new Thickness(16, 8, 16, 16),
                Child   = btnPanel
            });

            if (defaultBtn != null)
            {
                var toFocus = defaultBtn;
                win.Loaded += (_, _2) => toFocus.Focus();
            }
            win.ShowDialog();
            return (result, ticked);
        }

        private static bool TryGetMessageBoxGlyph(
            MessageBoxImage image,
            System.Windows.Media.Brush accent,
            System.Windows.Media.Brush warning,
            System.Windows.Media.Brush danger,
            out string glyph,
            out System.Windows.Media.Brush brush)
        {
            switch (image)
            {
                case MessageBoxImage.Information:
                    glyph = "\uE946"; brush = accent; return true;
                case MessageBoxImage.Warning:
                    glyph = "\uE7BA"; brush = warning; return true;
                case MessageBoxImage.Error:
                    glyph = "\uEA39"; brush = danger; return true;
                case MessageBoxImage.Question:
                    glyph = "\uE9CE"; brush = accent; return true;
                default:
                    glyph = string.Empty; brush = accent; return false;
            }
        }
    }
}
