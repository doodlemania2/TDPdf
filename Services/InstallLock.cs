using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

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
                // Checking first and opening afterwards would leave a moment to swap a link in, so on
                // Windows the link itself is opened and what was opened is checked.
                string folder = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                if (OperatingSystem.IsWindows()) return OpenWithoutFollowing(folder, path);
                if (IsLink(new DirectoryInfo(folder)) || IsLink(new FileInfo(path)))
                    throw Refused(path);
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

        private static UnauthorizedAccessException Refused(string path) => new($"The install lock {path} is a link.");

        /// <summary>
        /// Opens the per-user lock with no sharing, never through a link at the file or its folder. The
        /// folder is held open first, so that it cannot be renamed or replaced while the file is opened in
        /// it. Both handles are checked after opening, and the file has to have ended up in that folder.
        /// </summary>
        private static FileStream OpenWithoutFollowing(string folder, string path)
        {
            // Listing access, because sharing is only enforced against a handle that reads or writes.
            // Not sharing "delete" is what keeps the folder in place.
            using var held = OpenHandle(folder, FileListDirectory | FileReadAttributes, ShareRead | ShareWrite, OpenExisting,
                BackupSemantics | OpenReparsePoint);
            if (IsReparsePoint(held)) throw Refused(folder);

            var file = OpenHandle(path, GenericRead | GenericWrite, 0, OpenAlways, OpenReparsePoint);
            try
            {
                if (IsReparsePoint(file) || !IsDirectlyIn(FinalPath(held), FinalPath(file), Path.GetFileName(path)))
                    throw Refused(path);
                return new FileStream(file, FileAccess.ReadWrite, 1);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        /// <summary>Whether <paramref name="file"/> is <paramref name="name"/> in <paramref name="folder"/>, both as Windows names the opened files.</summary>
        internal static bool IsDirectlyIn(string folder, string file, string name) =>
            string.Equals(folder.TrimEnd('\\') + "\\" + name, file, StringComparison.OrdinalIgnoreCase);

        /// <summary>The same exceptions <see cref="FileStream"/> gives, so callers and exit codes see no difference.</summary>
        internal static Exception ErrorFor(int code, string path) => code == 5
            ? new UnauthorizedAccessException($"Access to {path} is denied.")
            : new IOException($"{new Win32Exception(code).Message} : '{path}'", unchecked((int)0x80070000) | code);

        private static SafeFileHandle OpenHandle(string path, uint access, uint share, uint disposition, uint flags)
        {
            var handle = CreateFile(path, access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int code = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw ErrorFor(code, path);
        }

        private static bool IsReparsePoint(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out var info, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0;
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new char[32768];
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, VolumeNameNt);
            if (length == 0 || length >= buffer.Length) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new string(buffer, 0, (int)length);
        }

        private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, FileListDirectory = 0x1, FileReadAttributes = 0x80;
        private const uint ShareRead = 0x1, ShareWrite = 0x2;
        private const uint OpenExisting = 3, OpenAlways = 4;
        private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        private const int FileAttributeTagInfoClass = 9;
        private const uint VolumeNameNt = 0x2;   // works for a volume without a drive letter too

        [StructLayout(LayoutKind.Sequential)]
        private struct FileAttributeTagInfo
        {
            public uint Attributes;
            public uint ReparseTag;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileAttributeTagInfo info, uint size);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

        private static bool IsLink(FileSystemInfo info) => info.Exists && info.LinkTarget is not null;

        /// <summary>True for the "someone else has it open" errors, as opposed to a full disk or a bad path.</summary>
        internal static bool IsHeldByAnother(IOException error) =>
            (error.HResult & 0xffff) is var code && (OperatingSystem.IsWindows()
                ? code is 32 or 33     // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
                : code is 35 or 11);   // EWOULDBLOCK on macOS and Linux, where only the tests run
    }
}
