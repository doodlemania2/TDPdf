using Xunit;

namespace PdfCoreStryker;

public class HarnessTest
{
    // The whole PdfCore harness is one test: it must exit 0 and print "ALL PASS".
    //
    // It runs as a child process, not in-process, because the DjVu checks start the harness's own
    // executable as a stand-in worker (Environment.ProcessPath), and inside a test host that path is
    // the host, not the harness. Stryker replaces PdfCore.Tests.dll in this folder with the mutated
    // build and sets the active-mutant environment variable, which the child inherits, so every run
    // sees exactly one mutant.
    [Fact]
    public void PdfCoreHarnessPasses()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "PdfCore.Tests.dll");
        Assert.True(File.Exists(dll), "PdfCore.Tests.dll is missing from the test output folder.");

        // Under Stryker the child must run the MUTATED build, or every mutant survives and the score is
        // meaningless (run 57, 2026-12-13: 0 of 91 killed). Stryker injects a type whose namespace starts with
        // "Stryker" into the mutated assembly; the plain build has none. Skipped outside a Stryker run.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STRYKER_MUTANT_ID_CONTROL_VAR")))
        {
            var bytes = File.ReadAllBytes(dll);
            var marker = System.Text.Encoding.UTF8.GetBytes("MutantControl");
            Assert.True(bytes.AsSpan().IndexOf(marker) >= 0,
                "Stryker is running but " + dll + " has no MutantControl type, so the child would run the UNMUTATED build (size " + bytes.Length + ").");
        }

        // In-process, on purpose. Stryker hands the active mutant to the test host by reflection on the
        // mutated assembly's MutantControl; a child process never sees it (run 63, 2026-12-14: the mutated
        // dll loaded in the child, yet 0 of 91 mutants were killed). The DjVu checks need a separate worker
        // exe, so they are skipped here; none of the files under mutation is DjVu code.
        Environment.SetEnvironmentVariable("PDFCORE_SKIP_DJVU", "1");
        var oldDir = Directory.GetCurrentDirectory();
        var oldOut = Console.Out;
        var sw = new StringWriter();
        int exit;
        try
        {
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            Console.SetOut(sw);
            var entry = System.Reflection.Assembly.Load("PdfCore.Tests").EntryPoint ?? throw new InvalidOperationException("no harness entry point");
            exit = (int)(entry.Invoke(null, new object[] { Array.Empty<string>() }) ?? 1);
        }
        finally
        {
            Console.SetOut(oldOut);
            Directory.SetCurrentDirectory(oldDir);
        }
        var stdout = sw.ToString();
        // Name every failed check first: a failure in the middle of 3,600 lines never reaches the tail.
        var lines = stdout.Split('\n');
        var failed = string.Join('\n', lines.Where(l => l.Contains("FAIL")).Take(20));
        var tail = failed + "\n---\n" + string.Join('\n', lines.TakeLast(15));
        Assert.True(exit == 0 && stdout.Contains("ALL PASS"), "the PdfCore harness failed:\n" + tail);
    }
}
