using TDPdf.Services;

/// <summary>
/// Moving a tab to another window: a document with no permanent home (a converted book, a new document, a
/// recovered or extracted file) must arrive as one, or Ctrl+S there saves into a temporary file that is
/// deleted when the tab closes.
/// </summary>
internal static class WindowHandoverTests
{
    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nA document handed to another window keeps having no home");
        string temp = Path.Combine(tmp, "handover-temp");
        Directory.CreateDirectory(temp);
        string working = TempFilePolicy.NewPath("book", temp);
        File.WriteAllText(working, "book");
        string handed = TempFilePolicy.CopyForAnotherWindow(working, temp);
        string zipDir = Path.Combine(temp, "tdpdf-zip-0a1b2c3d", "inner");
        Directory.CreateDirectory(zipDir);
        string extracted = Path.Combine(zipDir, "report.pdf");
        File.WriteAllText(extracted, "zip");
        string attachment = Path.Combine(temp, "attachment.pdf");
        File.WriteAllText(attachment, "mail");
        string mine = Path.Combine(tmp, "mine.pdf");
        File.WriteAllText(mine, "user");

        bool Home(string p, bool recovered = false) => WindowHandover.HasRealHome(recovered, File.Exists(p), p, temp);

        Check("the user's own file is its own home", Home(mine), "");
        Check("so is a mail attachment opened from the temp folder", Home(attachment), "");
        Check("a handed-over copy has no home", !Home(handed), handed);
        Check("nor has any working file of TDPdf's", !Home(working), working);
        Check("nor a file extracted from a dropped zip", !Home(extracted), extracted);
        Check("nor a recovered or a missing file", !Home(mine, recovered: true) && !Home(Path.Combine(tmp, "gone.pdf")), "");
        Check("only a copy made for this hand-over counts as handed",
            WindowHandover.IsHandedCopy(handed, temp) && !WindowHandover.IsHandedCopy(working, temp)
            && !WindowHandover.IsHandedCopy(extracted, temp) && !WindowHandover.IsHandedCopy(mine, temp)
            && !WindowHandover.IsHandedCopy(null, temp) && !WindowHandover.IsHandedCopy("", temp), "");
        Check("nothing that is not a path is a working file",
            !WindowHandover.IsWorkingPath(null, temp) && !WindowHandover.IsWorkingPath("\0", temp) && !WindowHandover.IsWorkingPath(temp, temp), "");

        // What crosses the pipe.
        Check("the user's file is sent in the old form, which every TDPdf reads",
            WindowHandover.ImportRequest(mine, "mine.pdf", temp) == "IMPORT|" + mine, "");
        string request = WindowHandover.ImportRequest(handed, "Novel.pdf", temp);
        Check("a homeless document is sent in a form an older window refuses, so the sender keeps its tab",
            !request.StartsWith("IMPORT|", StringComparison.Ordinal), request);
        Check("and arrives with its name", WindowHandover.TryParseImport(request, out var path, out var name)
            && path == handed && name == "Novel.pdf", request);
        Check("an older window's message is read, without a name", WindowHandover.TryParseImport("IMPORT|" + handed, out path, out name)
            && path == handed && name is null, "");
        Check("a name that is not there is null", WindowHandover.TryParseImport("IMPORTWC||" + handed, out _, out name) && name is null, "");
        foreach (var bad in new[]
        {
            null, "", "IMPORT", "IMPORT|", "IMPORT|relative.pdf", "IMPORTWC|a.pdf", "IMPORTWC|a.pdf|", "CLOSEVIEW|", "OPEN|" + mine,
            "IMPORT|" + mine + "\u0001", "IMPORT|" + mine + new string('a', 40_000),
        })
            Check($"refused: {(bad is null ? "nothing" : bad.Length > 40 ? bad[..40] : bad)}", !WindowHandover.TryParseImport(bad, out _, out _), "");

        // Names come from another process.
        Check("a name keeps only its file part", WindowHandover.SafeName(@"C:\x\..\Report") == "Report.pdf"
            && WindowHandover.SafeName("../../Report.PDF") == "Report.PDF", WindowHandover.SafeName("../../Report.PDF") ?? "null");
        Check("control and direction characters are dropped", WindowHandover.SafeName("a\u202eb\r\nc|<>.pdf") == "abc.pdf",
            WindowHandover.SafeName("a\u202eb\r\nc|<>.pdf") ?? "null");
        Check("a very long name is cut", WindowHandover.SafeName(new string('n', 5000)) is { Length: <= 154 } cut && cut.EndsWith(".pdf"), "");
        Check("nothing left is no name", WindowHandover.SafeName("  ..  ") is null && WindowHandover.SafeName(null) is null
            && WindowHandover.SafeName("dir/") is null, "");

        // The new-window command line.
        string? argument = WindowHandover.NameArgument(handed, "Novel.pdf", temp);
        Check("a new window is told the name of a homeless document", argument == "--handover-name=Novel.pdf", argument ?? "null");
        Check("and nothing about the user's own file", WindowHandover.NameArgument(mine, "mine.pdf", temp) is null
            && WindowHandover.NameArgument(handed, " ", temp) is null, "");
        var args = WindowLaunch.BuildArgs(handed, false, null);
        args.Add(argument ?? "");
        Check("the launch still reads the path", WindowLaunch.Parse(args).Path == handed, "");
        Check("the new window reads the name for that path only",
            WindowHandover.NameFromArgs(args, handed) == "Novel.pdf" && WindowHandover.NameFromArgs(args, mine) is null
            && WindowHandover.NameFromArgs([handed], handed) is null, "");

        // Whether the receiving window really took the document.
        object first = new(), second = new();
        Check("a new document means it arrived", WindowHandover.OpenedNewDocument([first], [(first, mine), (second, handed)], handed), "");
        Check("the tab that was already there does not (failed open, cancelled password)",
            !WindowHandover.OpenedNewDocument([first], [(first, handed)], handed) && !WindowHandover.OpenedNewDocument([], [(null, handed)], handed), "");
        Check("another file that opened meanwhile is not taken for it",
            !WindowHandover.OpenedNewDocument([first], [(first, null), (second, mine)], handed), "");

        // A protected file is open from a decrypted copy, but what is handed over is the file itself.
        string decrypted = TempFilePolicy.NewPath("dec", temp);
        File.WriteAllText(decrypted, "plain");
        Check("the user's own file is handed over, never its decrypted copy",
            WindowHandover.SourcePath(mine, decrypted) == mine && WindowHandover.SourcePath(null, decrypted) == decrypted, "");
    }
}
