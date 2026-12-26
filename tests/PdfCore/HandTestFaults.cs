using System.Text.RegularExpressions;
using TDPdf.Services;

/// <summary>
/// Faults a hand test on Windows found in the window code: a search message that was wiped as it was written,
/// a page number that skipped the page on screen, and redaction marks dropped without a word.
/// </summary>
/// <remarks>The window is WPF and cannot run here, so its wiring is read from the source; the wording is run.</remarks>
internal static class HandTestFaults
{
    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nHand-test faults: search message, page number, marks that were never applied");

        var none = new Dictionary<int, SearchGap>();
        var gap = new Dictionary<int, SearchGap> { [0] = SearchGap.Unlocatable };
        void Status(int hits, int pages, Dictionary<int, SearchGap> gaps, string want) =>
            Check($"search line: {want}", SearchCoverage.Status(hits, pages, gaps) == want, SearchCoverage.Status(hits, pages, gaps));
        Status(1, 1, gap, "1 match (1 page). Could not fully search page 1");
        Status(3, 2, none, "3 matches (2 pages)");
        Status(0, 0, gap, "No matches. Could not fully search page 1");
        Status(0, 0, none, "No matches");

        string search = Source("MainWindow.Search.cs");
        foreach (string method in new[] { "ClearSearchHighlights", "HighlightSearchResultsOnCurrentPage", "AddSearchHighlight" })
        {
            string body = Body(search, method);
            Check($"{method} leaves the search message alone", body.Length > 0 && !body.Contains("_searchStatus"), body.Length == 0 ? "not found" : "");
        }
        string run = Body(search, "RunSearch");
        Check("a finished search writes its message before it draws highlights",
              run.IndexOf("ShowSearchStatus();", StringComparison.Ordinal) is > 0 and var said
              && said < run.IndexOf("HighlightSearchResultsOnCurrentPage();", StringComparison.Ordinal), "");
        Check("the message is worked out from the search, gaps included",
              Body(search, "ShowSearchStatus").Contains("SearchCoverage.Status(_ctx.SearchHits, _searchResultPages.Count, _ctx.SearchGaps.Pages)"), "");
        Check("highlights and message are for the document as it is now",
              Body(search, "HighlightSearchResultsOnCurrentPage").Contains("!SearchIsCurrent")
              && Body(search, "SearchNextResult").Contains("SearchAgainIfChanged()")
              && Body(search, "SearchPrevResult").Contains("SearchAgainIfChanged()"), "");

        string main = Source("MainWindow.xaml.cs"), files = Source("MainWindow.Files.cs");
        Check("the message follows the document wherever its working file is swapped",
              Body(main, "AdoptWorkingFile").Contains("ShowSearchStatus();")
              && Body(files, "RestoreDocumentAsync").Contains("ShowSearchStatus();")
              && Body(files, "FinishOpenFileAsync").Contains("ShowSearchStatus();"), "");
        Check("closing the search bar stops the search", Body(search, "CloseSearchBar").Contains("CancelSearch(_ctx);"), "");
        Check("a click on the page takes the caret out of the search box",
              Regex.IsMatch(Body(Source("MainWindow.Canvas.cs"), "Canvas_MouseLeftButtonDown"),
                  @"\n {12}else if \(Keyboard\.FocusedElement is TextBox box && \(box == _searchBox[^{]*\{[^}]*ReleaseFormFocus\(\);"), "");
        Check("every redraw of a page puts its search highlights back, with marks on the page or without",
              Regex.Matches(Body(main, "RenderAllAnnotations"), @"RestoreSearchHighlights\(pageIndex\);").Count == 2, "");

        Check("grid view counts the page on the main tile too",
              Body(Source("MainWindow.ContinuousView.cs"), "UpdateGridCurrentPageCounter").Contains("PageImage.Tag"), "");

        string keys = Body(Source("MainWindow.Keyboard.cs"), "TryClipboardKeys");
        Check("Ctrl+A in a text field is the field's own",
              Regex.IsMatch(keys, @"Key\.A && Keyboard\.Modifiers == ModifierKeys\.Control && !IsTypingTarget\(\)"), "");

        Check("closing a saved tab without marks asks nothing", UnappliedMarks.ClosingTab("a.pdf", false, 0) is null, "");
        Check("closing the window with nothing to lose asks nothing", UnappliedMarks.ClosingWindow(0, 0, 0) is null, "");
        Check("unsaved changes alone ask as before",
              UnappliedMarks.ClosingTab("a.pdf", true, 0) is ("\"a.pdf\" has unsaved changes.", "Close Without Saving")
              && UnappliedMarks.ClosingWindow(2, 0, 0)?.Text == "You have unsaved changes in 2 open files. Close TDPdf without saving?", "");
        foreach (var (what, text, want) in new[]
        {
            ("tab, one mark", UnappliedMarks.ClosingTab("a.pdf", false, 1)?.Text, "\"a.pdf\" has 1 redaction mark that was not applied."),
            ("tab, unsaved too", UnappliedMarks.ClosingTab("a.pdf", true, 2)?.Text, "\"a.pdf\" has unsaved changes and 2 redaction marks that were not applied."),
            ("window", UnappliedMarks.ClosingWindow(0, 1, 2)?.Text, "You have 2 redaction marks that were not applied."),
            ("window, several files", UnappliedMarks.ClosingWindow(1, 2, 3)?.Text, "You have unsaved changes and 3 redaction marks that were not applied in 2 open files."),
            ("moving a tab", UnappliedMarks.MovingTab("a.pdf", 1), "\"a.pdf\" has 1 redaction mark that was not applied."),
        })
            Check($"marks not applied, {what}: says so, and that nothing was removed",
                  text is not null && text.StartsWith(want, StringComparison.Ordinal) && text.Contains("still in the file"), text ?? "no question");
        Check("closing with marks only does not talk about saving",
              UnappliedMarks.ClosingTab("a.pdf", false, 1)?.Accept == "Close Without Redacting"
              && UnappliedMarks.ClosingWindow(0, 1, 1)?.Accept == "Close Without Redacting", "");

        Check("closing a tab, closing the window and moving a tab, saved or not, all ask about marks",
              Body(Source("MainWindow.Sidebar.cs"), "CloseTab").Contains("UnappliedMarks.ClosingTab(")
              && Body(main, "OnClosing").Contains("UnappliedMarks.ClosingWindow(")
              && Body(Source("MainWindow.TabDrag.cs"), "ResolveTransferPathAsync").Contains("if (!MarksMayGo() || !"), "");
    }

    /// <summary>The text of the method called <paramref name="name"/>, from its brace to the matching one; empty when it is not there.</summary>
    internal static string Body(string source, string name)
    {
        var at = Regex.Match(source, @"^ {8}(private|protected|internal)[^\n;=]*\b" + name + @"\([^;{]*\{", RegexOptions.Multiline);
        if (!at.Success) return "";
        int depth = 1, i = at.Index + at.Length;
        for (; i < source.Length && depth > 0; i++) depth += source[i] == '{' ? 1 : source[i] == '}' ? -1 : 0;
        return source[at.Index..i];
    }

    internal static string Source(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return File.ReadAllText(candidate).Replace("\r\n", "\n");
        }
        return "";
    }
}
