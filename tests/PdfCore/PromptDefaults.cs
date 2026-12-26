using System.Text.RegularExpressions;

/// <summary>
/// Prompts whose "yes" deletes, discards, overwrites or gives something away must not be answered by a
/// reflex Enter, and every dialog must close on Esc.
/// </summary>
/// <remarks>
/// The dialogs are WPF and cannot run here, so these checks read the source: the shared dialog's button
/// wiring, each known prompt by name, and a scan over every call for wording that sounds destructive, so
/// that a prompt added later without the flag fails here.
/// </remarks>
internal static class PromptDefaults
{
    private const string Flag = "defaultToCancel: true";

    /// <summary>File, and text found only inside that prompt's call.</summary>
    private static readonly (string File, string Text)[] SafeByDefault =
    [
        ("MainWindow.Sidebar.cs", "closing.Accept"),
        ("MainWindow.xaml.cs", "closing.Accept"),
        ("MainWindow.TabDrag.cs", "\"Move Without Redacting\""),
        ("MainWindow.xaml.cs", "\"Redact Permanently\", \"Cancel\""),
        ("MainWindow.xaml.cs", "\"Rasterise and Redact\""),
        ("MainWindow.xaml.cs", "\"Unapplied Redactions\""),
        ("MainWindow.Files.cs", "The file on disk carries a digital signature."),
        ("MainWindow.Files.cs", "Saving rewrites the whole file, which leaves"),
        ("MainWindow.Files.cs", "without its password protection?"),
        ("MainWindow.Files.cs", "Do you want to replace it?"),
        ("MainWindow.Files.cs", "Print the last saved version anyway?"),
        ("MainWindow.ExportImages.cs", "\"Replace\", \"Cancel\""),
        ("MainWindow.Bookmarks.cs", "this, msg, \"TDPdf\", MessageBoxButton.YesNo"),
        ("MainWindow.Bookmarks.cs", "Delete all bookmarks in this document?"),
        ("MainWindow.ExportEpub.cs", "Export anyway?"),
        ("MainWindow.Attachments.cs", "\"Save anyway\""),
        ("MainWindow.Attachments.cs", "\"Keep both\""),
        ("MainWindow.RasterizeRegion.cs", "\"Add picture only\""),
        ("MainWindow.PageImages.cs", "\"Cover and redraw\""),
        ("MainWindow.Paragraphs.cs", "The original words stay in the file under the cover."),
        ("MainWindow.ESignature.cs", "\"Disconnect\", \"Cancel\""),
        ("Services/DocumensoConnectWindow.cs", "\"Disconnect\", \"Cancel\""),
        ("Services/DocumensoRequestsWindow.cs", "\"Cancel request\", \"Keep it\""),
        ("Services/DocumensoRequestsWindow.cs", "\"Delete\", \"Keep it\""),
    ];

    private static readonly Regex Destructive = new(
        @"\bdelete\b|\bdiscard|without saving|cannot be undone|cannot put .* back|\banyway\b|permanently|\breplace (it|them)\b|\bstays? in the file\b|\bdisconnect\b|\buninstall ",
        RegexOptions.IgnoreCase);

    /// <summary>Calls that match the wording but are right as they are, with the reason.</summary>
    private static readonly string[] Reviewed =
    [
        "is already installed for your user account",   // defaults to Cancel for a downgrade; upgrade and repair are harmless
    ];

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nPrompts: the safe answer is the default, Esc always cancels");

        string? dialogPath = FindRepoFile("TdpDialog.cs");
        Check("the app sources are found", dialogPath is not null, "");
        if (dialogPath is null) return;
        string root = Path.GetDirectoryName(dialogPath)!;

        string dialog = File.ReadAllText(dialogPath);
        Check("Enter goes to the accept button only when the prompt is not safe-by-default",
              dialog.Contains("MakeBtn(label, res, accent: !defaultToCancel, isDefault: !defaultToCancel)"), "");
        Check("the cancel button takes Enter when it is, and Esc always",
              dialog.Contains("MakeBtn(label, res, accent: defaultToCancel, isDefault: defaultToCancel, isCancel: true)"), "");
        Check("the starting focus follows the default button (a focused button answers Enter itself)",
              dialog.Contains("defaultBtn = defaultToCancel ? safe : accept;") && dialog.Contains("toFocus.Focus()"), "");

        foreach (var (file, text) in SafeByDefault)
        {
            var hits = PromptCalls(File.ReadAllText(Path.Combine(root, file))).Where(c => c.Contains(text)).ToList();
            Check($"{file}: {text.Trim('"')} defaults to the safe answer",
                  hits.Count == 1 && hits[0].Contains(Flag), $"{hits.Count} call(s)");
        }

        var sources = Directory.GetFiles(root, "*.cs")
            .Concat(Directory.GetFiles(Path.Combine(root, "Services"), "*.cs"))
            .Concat(Directory.GetFiles(Path.Combine(root, "Diagnostics"), "*.cs"))
            .ToList();
        int asked = 0;
        var forgot = new List<string>();
        foreach (string path in sources)
            foreach (string call in PromptCalls(File.ReadAllText(path)))
            {
                asked++;
                if (Destructive.IsMatch(call) && !call.Contains(Flag) && !Reviewed.Any(call.Contains))
                    forgot.Add(Path.GetFileName(path) + ": " + call[..Math.Min(90, call.Length)].ReplaceLineEndings(" "));
            }
        Check("the scan sees the app's questions", asked >= 30, $"{asked} found");
        Check("no prompt with destructive wording is confirmed by Enter", forgot.Count == 0, string.Join(" | ", forgot));

        // Ordinary questions keep Enter = go on.
        string tabDrag = PromptCalls(File.ReadAllText(Path.Combine(root, "MainWindow.TabDrag.cs"))).Single(c => c.Contains("Save && Move"));
        Check("a harmless question still accepts Enter", !tabDrag.Contains("defaultToCancel"), "");

        // Uninstall asks through a local helper: the themed dialog in the app, the stock box from /uninstall.
        string app = File.ReadAllText(Path.Combine(root, "App.xaml.cs"));
        Check("Uninstall defaults to No in the themed dialog",
              app.Contains("defaultToCancel: buttons == MessageBoxButton.YesNo"), "");
        Check("Uninstall defaults to No in the stock box",
              app.Contains("buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.None"), "");

        // Every window built on the shared shell has an Esc route before it is shown.
        int shells = 0;
        var noEsc = new List<string>();
        foreach (string path in sources)
        {
            string text = File.ReadAllText(path);
            foreach (Match m in Regex.Matches(text, @"=\s*(TdpDialog\.|DocumensoUi\.)?CreateShell(WithClose)?\("))
            {
                shells++;
                var shown = new Regex(@"\.Show(Dialog)?\(\)").Match(text, m.Index);
                string body = text[m.Index..(shown.Success ? shown.Index : text.Length)];
                // Insert Blank Page gets its Cancel button from a helper, checked below.
                if (!Regex.IsMatch(body, @"[iI]sCancel( =|:) true|Key\.Escape|= BuildInsertButtons\("))
                {
                    int line = text[..m.Index].Count(c => c == '\n') + 1;
                    noEsc.Add($"{Path.GetFileName(path)}:{line}");
                }
            }
        }
        Check("the scan sees the app's dialogs", shells >= 25, $"{shells} found");
        Check("every dialog closes on Esc", noEsc.Count == 0, string.Join(" ", noEsc));

        Check("Insert Blank Page's button helper makes Cancel the Esc button",
              Regex.IsMatch(File.ReadAllText(Path.Combine(root, "MainWindow.Files.cs")), @"\) BuildInsertButtons\([\s\S]{0,2500}?IsCancel = true"), "");

        string crash = File.ReadAllText(Path.Combine(root, "Diagnostics", "CrashDialog.cs"));
        Check("the crash window's Enter and Esc continue when the app can go on",
              crash.Contains("var safe = _report.Recoverable ? goOn : quit;")
              && crash.Contains("safe.IsDefault = true;") && crash.Contains("safe.IsCancel = true;"), "");
    }

    /// <summary>The text of each themed-dialog call that asks something (an OK-only message is not a question).</summary>
    private static IEnumerable<string> PromptCalls(string source)
    {
        foreach (Match m in Regex.Matches(source, @"TdpDialog\.Show(YesNo|YesNoCancel|WithCheckbox)?\("))
        {
            int depth = 0, i = m.Index + m.Length - 1;
            for (; i < source.Length; i++)
            {
                if (source[i] == '(') depth++;
                else if (source[i] == ')' && --depth == 0) break;
            }
            string call = source[m.Index..Math.Min(i + 1, source.Length)];
            bool asks = m.Groups[1].Success || call.Contains("MessageBoxButton.YesNo") || call.Contains("MessageBoxButton.OKCancel");
            if (asks) yield return call;
        }
    }

    internal static string? FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
