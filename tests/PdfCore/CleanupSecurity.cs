using TDPdf.Diagnostics;
using TDPdf.Services;

/// <summary>
/// Pins the 2.2.1.0 cleanup items that are plain logic: temp working-file naming, tracking and
/// sweeping, the Sanitizer's UNC rule, the privileged-path guard's pure checks, and the
/// protected-save impact assessment.
/// </summary>
internal static class CleanupSecurity
{
    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine();
        Console.WriteLine("── temp files, privileged paths, sanitizer, protected-save impact ──");

        // ── naming ─────────────────────────────────────────────────────────────────────────
        string dir = Path.Combine(tmp, "tempfiles");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);

        string named = TempFilePolicy.NewPath("clean", dir);
        Check("NewPath is tdpdf_<tag>_<guid>.pdf in the folder asked for",
              TempFilePolicy.IsOurs(named, dir) && Path.GetFileName(named).StartsWith("tdpdf_clean_"), named);
        Check("a tag with odd characters is made safe",
              TempFilePolicy.IsOurs(TempFilePolicy.NewPath("Edit Src!", dir), dir), "");
        Check("a user's own file is never ours",
              !TempFilePolicy.IsOurs(Path.Combine(dir, "report.pdf"), dir)
              && !TempFilePolicy.IsOurs(Path.Combine(dir, "tdpdf_report.pdf"), dir), "");
        Check("a matching name in another folder is not ours",
              !TempFilePolicy.IsOurs(named, Path.Combine(dir, "elsewhere")), "");
        Check("null and empty are not ours", !TempFilePolicy.IsOurs(null) && !TempFilePolicy.IsOurs(""), "");

        // ── sweep policy ───────────────────────────────────────────────────────────────────
        var now = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        string Legacy(string tag) => Path.Combine(dir, $"tdpdf_{tag}_{Guid.NewGuid():N}.pdf");   // what versions up to 3.0.1.0 wrote
        string leftover = Path.GetFileName(Legacy("clean"));
        Check("alone: a 2 h old leftover is swept",
              TempFilePolicy.ShouldSweep(leftover, now.AddHours(-2), now, otherInstanceRunning: false), "");
        Check("alone: a fresh file is kept",
              !TempFilePolicy.ShouldSweep(leftover, now.AddMinutes(-5), now, otherInstanceRunning: false), "");
        Check("another TDPdf running: a 3 day old file is kept (it may be open there)",
              !TempFilePolicy.ShouldSweep(leftover, now.AddDays(-3), now, otherInstanceRunning: true), "");
        Check("another TDPdf running: a 9 day old file is swept",
              TempFilePolicy.ShouldSweep(leftover, now.AddDays(-9), now, otherInstanceRunning: true), "");
        Check("a non-TDPdf name is never swept",
              !TempFilePolicy.ShouldSweep("notes.pdf", now.AddYears(-1), now, otherInstanceRunning: false), "");

        // ── sweep on disk ──────────────────────────────────────────────────────────────────
        string old1 = Legacy("dec");
        string old2 = Legacy("temp");
        string fresh = Legacy("undo");
        string user = Path.Combine(dir, "mine.pdf");
        string locked = Legacy("repair");
        foreach (var f in new[] { old1, old2, fresh, user, locked }) File.WriteAllText(f, "x");
        foreach (var f in new[] { old1, old2, user, locked }) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-2));
        int removed = TempFilePolicy.Sweep(dir, DateTime.UtcNow, otherInstanceRunning: false, isLocked: p => p == locked);
        Check("sweep removes the stale unlocked working files",
              removed == 2 && !File.Exists(old1) && !File.Exists(old2), $"removed {removed}");
        Check("sweep keeps a fresh file, a user's file, and a file another process holds",
              File.Exists(fresh) && File.Exists(user) && File.Exists(locked), "");
        Check("sweep of a missing folder does not throw",
              TempFilePolicy.Sweep(Path.Combine(dir, "nope"), DateTime.UtcNow, false) == 0, "");

        OwnedNames(Check, Path.Combine(tmp, "tempowner"));

        // ── zip extraction folders ─────────────────────────────────────────────────────────
        DateTime t0 = DateTime.UtcNow;
        Check("zip folder names: only the ones TDPdf makes",
              TempFilePolicy.IsZipDirectoryName("tdpdf-zip-0123abcd") && !TempFilePolicy.IsZipDirectoryName("tdpdf-zip-xyz") &&
              !TempFilePolicy.IsZipDirectoryName("tdpdf-zip-0123abcd2") && !TempFilePolicy.IsZipDirectoryName("my-tdpdf-zip-0123abcd"), "");
        Check("zip folder age rule matches the working files (1 hour alone, 7 days with another TDPdf)",
              TempFilePolicy.ShouldSweepDirectory("tdpdf-zip-0123abcd", t0.AddHours(-2), t0, false) &&
              !TempFilePolicy.ShouldSweepDirectory("tdpdf-zip-0123abcd", t0.AddMinutes(-5), t0, false) &&
              !TempFilePolicy.ShouldSweepDirectory("tdpdf-zip-0123abcd", t0.AddDays(-3), t0, true) &&
              !TempFilePolicy.ShouldSweepDirectory("Documents", t0.AddYears(-1), t0, false), "");
        string zStale = Path.Combine(dir, "tdpdf-zip-aaaaaaaa"), zBusy = Path.Combine(dir, "tdpdf-zip-bbbbbbbb"), zOther = Path.Combine(dir, "photos");
        foreach (var d in new[] { zStale, zBusy, zOther }) Directory.CreateDirectory(Path.Combine(d, "sub"));
        string zFile = Path.Combine(zStale, "sub", "a.pdf"), zBusyFile = Path.Combine(zBusy, "sub", "b.pdf");
        File.WriteAllText(zFile, "x"); File.WriteAllText(zBusyFile, "x"); File.WriteAllText(Path.Combine(zOther, "sub", "c.pdf"), "x");
        int zr = TempFilePolicy.SweepZipDirectories(dir, DateTime.UtcNow.AddDays(2), false, p => p == zBusyFile);
        Check("zip sweep removes a stale extraction folder with its contents",
              zr == 1 && !Directory.Exists(zStale), $"removed {zr}");
        Check("zip sweep keeps a folder with a file in use, and any folder not named tdpdf-zip-*",
              Directory.Exists(zBusy) && Directory.Exists(zOther), "");
        Check("zip sweep keeps a fresh folder",
              TempFilePolicy.SweepZipDirectories(dir, DateTime.UtcNow, false, _ => false) == 0 && Directory.Exists(zBusy), "");
        Check("zip sweep of a missing folder does not throw",
              TempFilePolicy.SweepZipDirectories(Path.Combine(dir, "nope"), DateTime.UtcNow, false) == 0, "");

        // A real lock (FileShare.None) is detected.
        using (var held = new FileStream(fresh, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check("IsLocked sees a file held open exclusively", TempFilePolicy.IsLocked(fresh), "");
        Check("IsLocked is false once released", !TempFilePolicy.IsLocked(fresh), "");

        // ── per-tab set ────────────────────────────────────────────────────────────────────
        string a = TempFilePolicy.NewPath("temp", dir), b = TempFilePolicy.NewPath("undo", dir), c = TempFilePolicy.NewPath("clean", dir);
        foreach (var f in new[] { a, b, c }) File.WriteAllText(f, "x");
        var set = new TempFileSet();
        set.Track(a); set.Track(b); set.Track(c); set.Track(null); set.Track("");
        Check("the set owns what it was given", set.Count == 3 && set.Contains(a), "");
        set.Release(c);
        int gone = set.DeleteAll(keep: b);
        Check("DeleteAll removes owned files but not the one handed to another window or a released one",
              gone == 1 && !File.Exists(a) && File.Exists(b) && File.Exists(c) && set.Count == 0, $"gone {gone}");
        Check("TryDelete is the single deleter: absent file is false, present file true",
              !TempFilePolicy.TryDelete(a) && TempFilePolicy.TryDelete(b) && !File.Exists(b), "");

        // ── Sanitizer UNC ──────────────────────────────────────────────────────────────────
        string unc = Sanitizer.Scrub(@"Could not open \\srv\Legal Docs\Smith divorce.pdf");
        Check("a UNC path with spaces is redacted whole",
              !unc.Contains("Smith") && !unc.Contains("divorce") && !unc.Contains("Docs") && unc.Contains("[path redacted]"), unc);
        string quoted = Sanitizer.Scrub("path \"\\\\srv\\Legal Docs\\Smith.pdf\" failed");
        Check("a quoted UNC path stops at the closing quote",
              !quoted.Contains("Smith") && quoted.Contains("failed"), quoted);
        string drive = Sanitizer.Scrub(@"C:\Users\Bob\My Docs\a.pdf");
        Check("a drive path with spaces is still redacted", !drive.Contains("Bob") && !drive.Contains("a.pdf"), drive);

        // ── privileged-path guard (pure parts) ─────────────────────────────────────────────
        Check("SYSTEM and Administrators own a trusted file",
              PrivilegedPathGuard.IsTrustedOwnerSid("S-1-5-18") && PrivilegedPathGuard.IsTrustedOwnerSid("S-1-5-32-544"), "");
        Check("an ordinary user SID, Users, Everyone and null do not",
              !PrivilegedPathGuard.IsTrustedOwnerSid("S-1-5-21-1-2-3-1001")
              && !PrivilegedPathGuard.IsTrustedOwnerSid("S-1-5-32-545")
              && !PrivilegedPathGuard.IsTrustedOwnerSid("S-1-1-0")
              && !PrivilegedPathGuard.IsTrustedOwnerSid(null), "");
        Check("a reparse point is recognised",
              PrivilegedPathGuard.IsReparsePoint(FileAttributes.Directory | FileAttributes.ReparsePoint)
              && !PrivilegedPathGuard.IsReparsePoint(FileAttributes.Directory), "");

        // ── protected-save impact ──────────────────────────────────────────────────────────
        var I = ProtectedSave.Impact.None;
        Check("an unprotected file is never a problem",
              ProtectedSave.Assess(false, false, false) == I && ProtectedSave.Assess(false, true, true) == I, "");
        Check("a protected file whose protection can't be reproduced is flagged as removed",
              ProtectedSave.Assess(true, false, false) == ProtectedSave.Impact.Removed
              && ProtectedSave.Assess(true, false, true) == ProtectedSave.Impact.Removed, "");
        Check("an AES file that can be re-keyed is flagged as downgraded",
              ProtectedSave.Assess(true, true, true) == ProtectedSave.Impact.Downgraded, "");
        Check("an RC4 file written back as RC4 is silent", ProtectedSave.Assess(true, true, false) == I, "");
        Check("a 40-bit RC4 file written back as 40-bit is flagged, 128-bit stays silent",
              ProtectedSave.Assess(true, true, false, weak40Bit: true) == ProtectedSave.Impact.Weak40Bit
              && ProtectedSave.Assess(true, true, false, weak40Bit: false) == I
              && ProtectedSave.Assess(true, false, false, weak40Bit: true) == ProtectedSave.Impact.Removed
              && ProtectedSave.Assess(false, true, false, weak40Bit: true) == I, "");
        string weakMsg = ProtectedSave.ImpactMessage(ProtectedSave.Impact.Weak40Bit, "a.pdf", null);
        Check("the 40-bit warning names the file, the weakness and the way out",
              weakMsg.Contains("a.pdf") && weakMsg.Contains("40-bit") && weakMsg.Contains("Remove Password"), weakMsg);
        Check("the dialog text names the file and what will be written",
              ProtectedSave.ImpactMessage(ProtectedSave.Impact.Removed, "a.pdf", null).Contains("NO password")
              && ProtectedSave.ImpactMessage(ProtectedSave.Impact.Downgraded, "a.pdf", null).Contains("RC4")
              && ProtectedSave.ImpactMessage(ProtectedSave.Impact.Downgraded, "a.pdf", null).Contains("a.pdf"), "");

        try { Directory.Delete(dir, true); } catch { }
    }

    /// <summary>Working copies whose name says which process wrote them, and copies replaced while in use.</summary>
    private static void OwnedNames(Action<string, bool, string> Check, string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var now = DateTime.UtcNow;

        // A process that has really ended, and this one.
        int endedPid; uint endedAt;
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true, UseShellExecute = false })!)
        {
            endedPid = p.Id;
            endedAt = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        string Named(string tag, string id) => Path.Combine(dir, $"tdpdf_{tag}_{id}.pdf");
        string mine = TempFilePolicy.NewPath("dec", dir);
        string crashed = Named("dec", TempFileOwner.Format(endedPid, endedAt));
        string reused = Named("dec", TempFileOwner.Format(Environment.ProcessId, 1_000_000_000));   // this id, but another start time
        string foreign = Path.GetFileName(mine);
        foreign = Path.Combine(dir, foreign[..18] + (foreign[18] == '0' ? '1' : '0') + foreign[19..]);   // one digit of the computer changed

        Check("temp owner: a new copy names this process, in a form older versions also recognise",
              TempFileOwner.Parse(Path.GetFileName(mine)[10..42]) is { } o && o.ProcessId == Environment.ProcessId
              && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(mine), @"^tdpdf_[a-z][a-z_]*_[0-9a-f]{32}\.pdf$"), mine);
        Check("temp owner: two copies never share a name", TempFilePolicy.NewPath("dec", dir) != mine, "");
        bool guidsAreUnknown = true;
        for (int i = 0; i < 2000; i++) guidsAreUnknown &= TempFileOwner.Parse(Guid.NewGuid().ToString("N")) is null;
        Check("temp owner: an ordinary GUID is never read as a process", guidsAreUnknown, "");
        Check("temp owner: a copy made on another computer names nobody here",
              TempFileOwner.StateOf(Path.GetFileName(foreign)[10..42]) == TempOwnerState.Unknown, foreign);

        foreach (var f in new[] { mine, crashed, reused, foreign }) File.WriteAllText(f, "x");
        File.SetLastWriteTimeUtc(mine, now.AddDays(-30));   // open for a month in a running window
        int removed = TempFilePolicy.Sweep(dir, now, otherInstanceRunning: true);
        Check("sweep: a crashed TDPdf's copy goes at once, even with another TDPdf running", !File.Exists(crashed), $"removed {removed}");
        Check("sweep: a later process with the same id does not protect it", !File.Exists(reused), "");
        Check("sweep: a running TDPdf's copy stays however old it is", File.Exists(mine), "");
        string oldCrop = Path.Combine(dir, $"tdpdf_dec_{Guid.NewGuid():N}.crop-{Guid.NewGuid():N}.pdf");   // what a crop left up to 3.0.1.0
        File.WriteAllText(oldCrop, "x"); File.SetLastWriteTimeUtc(oldCrop, now.AddDays(-8));
        TempFilePolicy.Sweep(dir, now, otherInstanceRunning: true);
        Check("sweep: a crop's leftover from an older version is collected", !File.Exists(oldCrop), "");
        Check("sweep: a fresh copy of unknown origin stays", File.Exists(foreign) && removed == 2, $"removed {removed}");

        // Handed to another window: this process may be long gone while that window has it open.
        string handed = TempFilePolicy.CopyForAnotherWindow(mine, dir);
        Check("hand-over: the copy has the content, names no process and counts as new",
              File.ReadAllText(handed) == "x" && TempFilePolicy.IsOurs(handed, dir)
              && TempFileOwner.StateOf(Path.GetFileName(handed)[13..45]) == TempOwnerState.Unknown
              && !TempFilePolicy.ShouldSweep(Path.GetFileName(handed), File.GetLastWriteTimeUtc(handed), now, otherInstanceRunning: false), handed);

        // Superseded copies: gone at once, or with the next one when a render still had it open.
        var set = new TempFileSet();
        string first = TempFilePolicy.NewPath("clean", dir), second = TempFilePolicy.NewPath("clean", dir), notOwned = Path.Combine(dir, "mine.pdf");
        foreach (var f in new[] { first, second, notOwned }) File.WriteAllText(f, "x");
        set.Track(first); set.Track(second);
        set.Retire(first);
        Check("retire: the replaced copy is deleted and no longer owned", !File.Exists(first) && !set.Contains(first) && File.Exists(second), "");
        set.Retire(notOwned);
        Check("retire: a file the tab does not own is never deleted", File.Exists(notOwned), "");

        string busy = TempFilePolicy.NewPath("clean", dir), next = TempFilePolicy.NewPath("clean", dir);
        foreach (var f in new[] { busy, next }) { File.WriteAllText(f, "x"); set.Track(f); }
        set.Retire(busy, _ => false);   // still open somewhere
        Check("retire: a copy that cannot be deleted yet stays owned", set.Contains(busy) && File.Exists(busy), "");
        set.Retire(next);
        Check("retire: the next one takes the earlier one with it, and leaves the copy in use alone",
              !File.Exists(busy) && !set.Contains(busy) && !File.Exists(next) && File.Exists(second) && set.Contains(second), "");
    }
}
