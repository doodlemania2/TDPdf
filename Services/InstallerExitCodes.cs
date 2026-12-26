using System.ComponentModel;
using System.IO;
using System.Security;

namespace TDPdf.Services
{
    /// <summary>
    /// Process exit codes for <c>/install</c> and <c>/uninstall</c> (upstream KillerPDF 1.8.90). The
    /// lock behind <see cref="Busy"/> is <see cref="InstallLock"/>.
    /// </summary>
    /// <remarks>
    /// Every failure used to exit 1, which tells a deployment tool nothing it can act on. These are
    /// the standard Windows codes, so Intune and other tools read them as intended: 1618 ("another
    /// installation is in progress") is the one Intune retries by itself, and it is exactly what a
    /// second concurrent install now returns rather than racing the first over the same files.
    /// </remarks>
    internal static class InstallerExitCodes
    {
        internal const int Success      = 0;
        internal const int Failure      = 1;
        internal const int AccessDenied = 5;
        internal const int DiskFull     = 112;
        internal const int Cancelled    = 1223;
        // Also returned by a silent uninstall while TDPdf is running from the install folder:
        // like a concurrent install, it clears by itself, and 1618 is what Intune retries.
        internal const int Busy         = 1618;

        private const int HandleDiskFull = 39;   // ERROR_HANDLE_DISK_FULL, the other "no space" code

        /// <summary>Maps a failure to the most specific exit code its exception chain supports.</summary>
        internal static int FromException(Exception error)
        {
            for (Exception? current = error; current is not null; current = current.InnerException)
            {
                if (current is OperationCanceledException) return Cancelled;
                if (current is UnauthorizedAccessException or SecurityException) return AccessDenied;
                int code = current is Win32Exception native ? native.NativeErrorCode
                         : current is IOException ? current.HResult & 0xffff
                         : 0;
                if (code is HandleDiskFull or DiskFull) return DiskFull;
                if (code is AccessDenied or Cancelled or Busy) return code;
            }
            return Failure;
        }
    }
}
