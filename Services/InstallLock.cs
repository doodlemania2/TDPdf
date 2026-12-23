using System.ComponentModel;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace TDPdf.Services
{
    /// <summary>
    /// Keeps two installs or uninstalls of the same scope from running at once: a file held open with
    /// no sharing, in a folder other accounts cannot write.
    /// </summary>
    /// <remarks>
    /// This was a named mutex (<c>Global\TDPdf-Install-Machine</c>). Any signed-in account may create a
    /// name in <c>Global\</c>, so an ordinary user could take it first, hold it, and make every
    /// machine-wide install or update exit 1618 for as long as they liked. Security on the mutex does
    /// not help, because whoever creates the name first also chooses its security.
    ///
    /// A file has no such problem when the folder does the guarding. The machine-wide lock sits in
    /// Program Files, where only administrators and SYSTEM can create anything, and the file itself is
    /// closed to everyone else, so it cannot be opened (and so held) either. The per-user lock sits in
    /// that user's own profile. Windows drops the hold when the process ends, however it ends, so a
    /// crashed install never leaves the scope locked.
    ///
    /// What it does not stop: an administrator or SYSTEM process holding the machine-wide lock, or the
    /// same user (or an administrator) holding a per-user one. Those can already change the install
    /// itself. Versions up to 3.0.1.0 still use the mutex, so one of those and this one do not see each
    /// other.
    /// </remarks>
    internal static class InstallLock
    {
        private const int Attempts = 6;

        /// <summary>
        /// Where the lock for a scope lives. The machine-wide one is beside the TDPdf folder, not in
        /// it, because uninstall removes that folder.
        /// </summary>
        internal static string PathFor(bool machineWide, string programFiles, string localAppData) =>
            machineWide
                ? Path.Combine(programFiles, "TDPdf.install.lock")
                : Path.Combine(localAppData, "TDPdf", "install.lock");

        /// <summary>
        /// Takes the lock, or throws a <see cref="Win32Exception"/> carrying
        /// <see cref="InstallerExitCodes.Busy"/> when another install or uninstall holds it. A folder
        /// this account cannot write, or a full disk, surfaces as itself. Dispose to release.
        /// </summary>
        /// <param name="retryDelayMs">
        /// Wait between attempts. A virus scanner may have the file open for a moment, and a lock file
        /// that is just being deleted answers "access denied" until it is gone.
        /// </param>
        internal static IDisposable Acquire(string path, bool machineWide, int retryDelayMs = 100)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return Open(path, machineWide); }
                catch (IOException ex) when (IsHeldByAnother(ex))
                {
                    if (attempt == Attempts)
                        throw new Win32Exception(InstallerExitCodes.Busy, "Another installation of TDPdf is in progress.");
                }
                catch (UnauthorizedAccessException) when (attempt < Attempts) { }
                Thread.Sleep(retryDelayMs);
            }
        }

        private static FileStream Open(string path, bool machineWide)
        {
            if (!machineWide)
            {
                // An uninstall started from Windows Settings runs elevated but uses the per-user lock,
                // and this folder is the user's to rearrange. So nothing is ever deleted here (the empty
                // file stays) and a link is refused rather than followed.
                string folder = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                if (IsLink(new DirectoryInfo(folder)) || IsLink(new FileInfo(path)))
                    throw new UnauthorizedAccessException($"The install lock {path} is a link.");
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            return OperatingSystem.IsWindows()
                ? new FileInfo(path).Create(FileMode.OpenOrCreate, FileSystemRights.Modify, FileShare.None, 1,
                    FileOptions.DeleteOnClose, AdministratorsOnly())
                : new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }

        /// <summary>
        /// Full control for SYSTEM and administrators, nothing inherited. Program Files lets everyone
        /// read, and an account that can read a file can also hold it open.
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static FileSecurity AdministratorsOnly()
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var account in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(account, null), FileSystemRights.FullControl, AccessControlType.Allow));
            return security;
        }

        private static bool IsLink(FileSystemInfo info) => info.Exists && info.LinkTarget is not null;

        /// <summary>True for the "someone else has it open" errors, as opposed to a full disk or a bad path.</summary>
        internal static bool IsHeldByAnother(IOException error) =>
            (error.HResult & 0xffff) is var code && (OperatingSystem.IsWindows()
                ? code is 32 or 33     // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
                : code is 35 or 11);   // EWOULDBLOCK on macOS and Linux, where only the tests run
    }
}
