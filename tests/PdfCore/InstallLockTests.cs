using System.ComponentModel;
using TDPdf.Services;

/// <summary>
/// The install lock: two installs of one scope exclude each other, a crash or a finished install frees
/// it, and holding the old public mutex name no longer blocks anything.
/// </summary>
internal static class InstallLockTests
{
    public static void Run(Action<string, bool, string> Check, string tmp)
    {
        Console.WriteLine("\nInstall lock");
        string root = Path.Combine(tmp, "install-lock");
        string programFiles = Path.Combine(root, "pf"), profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(programFiles);
        Directory.CreateDirectory(profile);

        string machine = InstallLock.PathFor(true, programFiles, profile);
        string user = InstallLock.PathFor(false, programFiles, profile);
        Check("the machine-wide lock is in Program Files, outside the TDPdf folder that uninstall removes",
              Path.GetDirectoryName(machine) == programFiles && Path.GetFileName(machine) != "TDPdf", machine);
        Check("the per-user lock is in that user's own profile", user.StartsWith(profile, StringComparison.Ordinal), user);

        foreach (bool machineWide in new[] { true, false })
        {
            string scope = machineWide ? "machine-wide" : "per-user";
            string path = machineWide ? machine : user;
            using (InstallLock.Acquire(path, machineWide, 1))
            {
                int code = CodeOf(() => InstallLock.Acquire(path, machineWide, 1));
                Check($"{scope}: a second install while one runs exits 1618", code == InstallerExitCodes.Busy, code.ToString());
            }
            int after = CodeOf(() => InstallLock.Acquire(path, machineWide, 1));
            Check($"{scope}: the next install gets the lock once the first is done", after == 0, after.ToString());
        }
        Check("the machine-wide lock file is gone after the install", !File.Exists(machine), "");

        using (InstallLock.Acquire(machine, true, 1))
        {
            int other = CodeOf(() => InstallLock.Acquire(user, false, 1));
            Check("a per-user install is not blocked by a machine-wide one", other == 0, other.ToString());
        }

        // The old lock: any account could create this name first and keep it.
        using (var squatted = new Mutex(false, @"Global\TDPdf-Install-Machine"))
        {
            // From another thread, because a mutex lets its own thread in again.
            using var held = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            var holder = new Thread(() => { squatted.WaitOne(); held.Set(); done.Wait(); squatted.ReleaseMutex(); });
            holder.Start();
            held.Wait();
            int code = CodeOf(() => InstallLock.Acquire(machine, true, 1));
            done.Set();
            holder.Join();
            Check("someone holding the old mutex name does not block an install", code == 0, code.ToString());
        }

        // A leftover file (power cut before the delete) is not a held lock.
        File.WriteAllText(machine, "");
        int stale = CodeOf(() => InstallLock.Acquire(machine, true, 1));
        Check("a leftover lock file does not block", stale == 0, stale.ToString());

        // A lock that clears while waiting is taken instead of failing.
        var first = InstallLock.Acquire(user, false, 1);
        var release = Task.Run(async () => { await Task.Delay(60); first.Dispose(); });
        int waited = CodeOf(() => InstallLock.Acquire(user, false, 100));
        release.Wait();
        Check("a hold that ends within half a second is waited out", waited == 0, waited.ToString());

        // The per-user folder belongs to the user, and an uninstall may run elevated: never follow a link.
        if (!OperatingSystem.IsWindows())
        {
            string target = Path.Combine(root, "elsewhere.txt");
            string linked = Path.Combine(root, "p2", "TDPdf");
            Directory.CreateDirectory(linked);
            File.WriteAllText(target, "keep");
            File.CreateSymbolicLink(Path.Combine(linked, "install.lock"), target);
            int code = CodeOf(() => InstallLock.Acquire(Path.Combine(linked, "install.lock"), false, 1));
            Check("a per-user lock that is a link is refused (exit 5) and its target untouched",
                  code == InstallerExitCodes.AccessDenied && File.ReadAllText(target) == "keep", code.ToString());
        }

        // The Windows open runs only there; these are the decisions it makes on what it opened.
        const string folder = @"\\?\C:\Users\ann\AppData\Local\TDPdf";
        Check("the opened lock has to be in the folder that was checked",
              InstallLock.IsDirectlyIn(folder, folder.ToUpperInvariant() + @"\install.lock", "install.lock")
              && !InstallLock.IsDirectlyIn(folder, @"\\?\C:\Windows\install.lock", "install.lock")
              && !InstallLock.IsDirectlyIn(folder, folder + @"\sub\install.lock", "install.lock"), "");
        Check("a refused open keeps its exit code, and a folder in the way is not \"busy\"",
              InstallerExitCodes.FromException(InstallLock.ErrorFor(5, "x")) == InstallerExitCodes.AccessDenied
              && InstallerExitCodes.FromException(InstallLock.ErrorFor(3, "x")) == InstallerExitCodes.Failure, "");
        if (OperatingSystem.IsWindows())
            Check("a lock someone holds is told from other failures", InstallLock.IsHeldByAnother((IOException)InstallLock.ErrorFor(32, "x")), "");

        int missing = CodeOf(() => InstallLock.Acquire(Path.Combine(root, "no", "such", "x.lock"), true, 1));
        Check("a path problem is an ordinary failure, not \"busy\"", missing == InstallerExitCodes.Failure, missing.ToString());
        Check("a full disk is not mistaken for a held lock",
              !InstallLock.IsHeldByAnother(new IOException("full", unchecked((int)0x80070070))), "");
    }

    /// <summary>The exit code an install would end with: 0 when the lock was free (and is released again).</summary>
    private static int CodeOf(Func<IDisposable> acquire)
    {
        try { acquire().Dispose(); return 0; }
        catch (Exception ex) { return InstallerExitCodes.FromException(ex); }
    }
}
