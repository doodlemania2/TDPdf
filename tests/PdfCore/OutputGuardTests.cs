using System.Diagnostics;
using System.Runtime.InteropServices;
using TDPdf.Services;

/// <summary>
/// The command line never writes over a file it reads (Services/OutputGuard.cs). The links are real; the
/// file number behind a hard link is read with stat off Windows, where the app's own lookup does not exist.
/// </summary>
internal static class OutputGuardTests
{
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int UnixLink(string existing, string created);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsLink(string created, string existing, IntPtr security);

    private static bool HardLink(string existing, string created) =>
        OperatingSystem.IsWindows() ? WindowsLink(created, existing, IntPtr.Zero) : UnixLink(existing, created) == 0;

    private static OutputGuard.FileIdentity Identify(string path)
    {
        if (OperatingSystem.IsWindows()) return OutputGuard.Identify(path);
        var psi = new ProcessStartInfo("stat") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-L", OperatingSystem.IsMacOS() ? "-f" : "-c", "%d:%i", path }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string id = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return new OutputGuard.FileIdentity(id.Length > 0 ? id : null, null);
    }

    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine();
        Console.WriteLine("── command line: outputs and inputs ──");
        string dir = Path.Combine(tmp, "outputguard");
        string real = Path.Combine(dir, "real");
        Directory.CreateDirectory(real);
        string input = Path.Combine(real, "in.pdf"), second = Path.Combine(real, "second.pdf"), other = Path.Combine(real, "other.pdf");
        File.WriteAllText(input, "in"); File.WriteAllText(second, "second"); File.WriteAllText(other, "other");

        string? Hit(string output, params string[] inputs) => OutputGuard.FindOverwrittenInput(inputs, new[] { output }, Identify);

        Check("output guard: a new file is fine", Hit(Path.Combine(real, "new.pdf"), input, second) is null, "");
        Check("output guard: an unrelated existing file is fine", Hit(other, input, second) is null, "");
        Check("output guard: the same path is refused", Hit(input, input) == input, "");
        Check("output guard: the second input counts too", Hit(second, input, second) == second, "");
        string upper = Path.Combine(real, "IN.PDF");
        Check("output guard: a different case is the same path", Hit(upper, input) == upper, "");
        string dotted = Path.Combine(real, "..", "real", "in.pdf");
        Check("output guard: a path with .. is the same path", Hit(dotted, input) == dotted, "");

        string hard = Path.Combine(dir, "hard.pdf");
        Check("output guard: hard link made", HardLink(input, hard), "");
        Check("output guard: a hard link to the input is refused", Hit(hard, input) == hard, "");

        bool links = true;
        string soft = Path.Combine(dir, "soft.pdf"), folder = Path.Combine(dir, "folder");
        try { File.CreateSymbolicLink(soft, input); Directory.CreateSymbolicLink(folder, real); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException) { links = false; }
        if (links)
        {
            string through = Path.Combine(folder, "in.pdf");
            // With no file number at all, so the resolved path has to do it.
            string? ByPath(string output, string source) => OutputGuard.FindOverwrittenInput(new[] { source }, new[] { output });
            Check("output guard: a symbolic link to the input is refused", ByPath(soft, input) == soft, "");
            Check("output guard: the input reached through a linked folder is refused", ByPath(through, input) == through, "");
            Check("output guard: an input given through a link is recognised", ByPath(input, soft) == input && ByPath(input, through) == input, "");
            Check("output guard: another file in a linked folder is fine", ByPath(Path.Combine(folder, "other.pdf"), input) is null, "");
        }

        // What the commands print, and that nothing they check is touched.
        var con = new StringWriter();
        bool refused = OutputGuard.Refuse(con, new[] { input, second }, new[] { Path.Combine(real, "new.pdf"), hard }, Identify);
        Check("output guard: the refusal names the file and says nothing was written",
              refused && con.ToString().Contains(hard) && con.ToString().Contains("Nothing was written") && File.ReadAllText(input) == "in", con.ToString());
        con = new StringWriter();
        Check("output guard: a clean run prints nothing", !OutputGuard.Refuse(con, new[] { input }, new[] { other }, Identify) && con.ToString() == "", "");

        // --batch-resave: a second run into a folder inside the input folder would read its own output.
        string nested = Path.Combine(real, "out");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "in.pdf"), "old output");
        var sources = Directory.GetFiles(real, "*.pdf", SearchOption.AllDirectories);
        var targets = sources.Select(s => Path.Combine(nested, Path.GetRelativePath(real, s)));
        Check("output guard: a batch that would overwrite one of its own inputs is refused",
              OutputGuard.FindOverwrittenInput(sources, targets, Identify) == Path.Combine(nested, "in.pdf"), "");

        // --split without --overwrite.
        con = new StringWriter();
        string fresh = Path.Combine(dir, "p-page-001.pdf");
        Check("split: new names go ahead", !OutputGuard.RefuseExisting(con, new[] { fresh }) && con.ToString() == "", "");
        Check("split: one existing file stops the run", OutputGuard.RefuseExisting(con, new[] { fresh, other })
              && con.ToString().Contains(other) && con.ToString().Contains("--overwrite"), con.ToString());
        con = new StringWriter();
        Check("split: several existing files are counted", OutputGuard.RefuseExisting(con, new[] { fresh, other, second })
              && con.ToString().Contains("2 of the 3"), con.ToString());
    }
}
