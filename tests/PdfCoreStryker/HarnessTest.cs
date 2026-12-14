using System.Diagnostics;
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

        var psi = new ProcessStartInfo(Environment.ProcessPath ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        psi.ArgumentList.Add(dll);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start the harness");
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(TimeSpan.FromMinutes(10)))
        {
            p.Kill(entireProcessTree: true);
            Assert.Fail("the PdfCore harness did not finish in 10 minutes");
        }
        // Name every failed check first: a failure in the middle of 3,600 lines never reaches the tail.
        var lines = stdout.Split('\n');
        var failed = string.Join('\n', lines.Where(l => l.Contains("FAIL")).Take(20));
        var tail = failed + "\n---\n" + string.Join('\n', lines.TakeLast(15)) + "\n" + stderr.Result;
        Assert.True(p.ExitCode == 0 && stdout.Contains("ALL PASS"), "the PdfCore harness failed:\n" + tail);
    }
}
