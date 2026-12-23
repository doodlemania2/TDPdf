using System.IO;
using System.Text.RegularExpressions;

namespace TDPdf.Services
{
    /// <summary>
    /// Naming, tracking and sweeping of the working copies TDPdf writes under %TEMP%.
    /// </summary>
    /// <remarks>
    /// A decrypted copy of a password-protected file, a pre-redaction snapshot and every structural
    /// edit's working file used to be left in %TEMP% forever. Each tab now owns a
    /// <see cref="TempFileSet"/> that is emptied when the tab closes and when the window closes;
    /// <see cref="Sweep"/> collects what a crash or a kill left behind.
    /// </remarks>
    internal static class TempFilePolicy
    {
        /// <summary>
        /// <c>tdpdf_&lt;tag&gt;_&lt;32 hex&gt;.pdf</c> — the only names TDPdf ever writes here. The digits
        /// name the process that wrote the file; see <see cref="TempFileOwner"/>. Up to 3.0.1.0 a crop
        /// added <c>.crop-&lt;32 hex&gt;</c>, and nothing ever deleted those.
        /// </summary>
        private static readonly Regex s_name = new(
            @"^tdpdf_[a-z][a-z_]*_([0-9a-f]{32})(\.crop-[0-9a-f]{32})*\.pdf$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // The two ages below are only for a file whose name does not say who wrote it (an older TDPdf's,
        // or one handed to another window) or whose writer cannot be looked up.

        /// <summary>No other TDPdf is running: anything this old and unlocked is somebody's leftover.</summary>
        internal static readonly TimeSpan AloneMinAge = TimeSpan.FromHours(1);

        /// <summary>
        /// Another TDPdf process is running. Its working files are written once and then only read,
        /// so their timestamps do not advance while the document stays open; a day is not long
        /// enough to tell "abandoned" from "open since yesterday".
        /// </summary>
        internal static readonly TimeSpan OthersRunningMinAge = TimeSpan.FromDays(7);

        /// <summary>A fresh working-file path in the temp folder.</summary>
        internal static string NewPath(string tag, string? directory = null) =>
            PathFor(tag, directory, TempFileOwner.NewId());

        /// <summary>
        /// Copies a working file for another TDPdf window to open. The copy's name claims no process: this
        /// one may close long before the window that receives it, and the sweep must not take a file
        /// from a running window because the TDPdf that wrote it has gone.
        /// </summary>
        internal static string CopyForAnotherWindow(string path, string? directory = null)
        {
            string copy = PathFor("handed", directory, Guid.NewGuid().ToString("N"));
            File.Copy(path, copy);
            File.SetLastWriteTimeUtc(copy, DateTime.UtcNow);   // a copy keeps the old time, and the sweep goes by age here
            return copy;
        }

        private static string PathFor(string tag, string? directory, string id)
        {
            string clean = Regex.Replace((tag ?? "").ToLowerInvariant(), "[^a-z_]", "_").Trim('_');
            if (clean.Length == 0) clean = "temp";
            return Path.Combine(directory ?? Path.GetTempPath(), $"tdpdf_{clean}_{id}.pdf");
        }

        /// <summary>True for a file TDPdf wrote into the temp folder (by name and by location).</summary>
        internal static bool IsOurs(string? path, string? tempDirectory = null)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string full = Path.GetFullPath(path);
                if (!s_name.IsMatch(Path.GetFileName(full))) return false;
                string dir = Path.GetFullPath(tempDirectory ?? Path.GetTempPath())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string? parent = Path.GetDirectoryName(full);
                return parent is not null && string.Equals(
                    parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), dir,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch { return false; }
        }

        /// <summary><c>tdpdf-zip-&lt;8 hex&gt;</c> — the folder a dropped .zip is expanded into.</summary>
        private static readonly Regex s_zipDir = new(
            @"^tdpdf-zip-[0-9a-f]{8}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>Whether a folder name is one a dropped .zip was expanded into.</summary>
        internal static bool IsZipDirectoryName(string name) => s_zipDir.IsMatch(name);

        /// <summary>Whether a leftover zip-extraction folder is old enough to delete.</summary>
        internal static bool ShouldSweepDirectory(string name, DateTime lastActivityUtc, DateTime nowUtc, bool otherInstanceRunning)
        {
            if (!s_zipDir.IsMatch(name)) return false;
            TimeSpan min = otherInstanceRunning ? OthersRunningMinAge : AloneMinAge;
            return nowUtc - lastActivityUtc >= min;
        }

        /// <summary>
        /// Whether a leftover file may be deleted: at once when the TDPdf that wrote it has gone, never while
        /// it is running, and by age when that is not known.
        /// </summary>
        /// <param name="ownerState">Test seam for <see cref="TempFileOwner.StateOf"/>.</param>
        internal static bool ShouldSweep(string fileName, DateTime lastWriteUtc, DateTime nowUtc, bool otherInstanceRunning,
                                         Func<string, TempOwnerState>? ownerState = null)
        {
            var match = s_name.Match(fileName);
            if (!match.Success) return false;
            switch ((ownerState ?? TempFileOwner.StateOf)(match.Groups[1].Value))
            {
                case TempOwnerState.Running: return false;
                case TempOwnerState.Gone: return true;
            }
            TimeSpan min = otherInstanceRunning ? OthersRunningMinAge : AloneMinAge;
            return nowUtc - lastWriteUtc >= min;
        }

        /// <summary>
        /// Deletes stale <c>tdpdf_*</c> working files in <paramref name="directory"/>. A file another
        /// process has open is left alone. Never throws. Returns how many files were removed.
        /// </summary>
        internal static int Sweep(string directory, DateTime nowUtc, bool otherInstanceRunning,
                                  Func<string, bool>? isLocked = null, Func<string, TempOwnerState>? ownerState = null)
        {
            int removed = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "tdpdf_*.pdf"))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.LinkTarget is not null) continue;   // never follow a link planted in %TEMP%
                        if (!ShouldSweep(info.Name, info.LastWriteTimeUtc, nowUtc, otherInstanceRunning, ownerState)) continue;
                        if ((isLocked ?? IsLocked)(file)) continue;
                        File.Delete(file);
                        removed++;
                    }
                    catch { /* in use, or gone: next one */ }
                }
            }
            catch { /* the folder vanished or is unreadable: nothing to do */ }
            return removed + SweepZipDirectories(directory, nowUtc, otherInstanceRunning, isLocked);
        }

        /// <summary>
        /// Deletes stale <c>tdpdf-zip-*</c> folders (a dropped .zip's expansion) in
        /// <paramref name="directory"/>. A folder that is a link, or that holds a file another process
        /// has open, is left alone. Never throws. Returns how many folders were removed.
        /// </summary>
        internal static int SweepZipDirectories(string directory, DateTime nowUtc, bool otherInstanceRunning,
                                                Func<string, bool>? isLocked = null)
        {
            int removed = 0;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(directory, "tdpdf-zip-*"))
                {
                    try
                    {
                        var info = new DirectoryInfo(dir);
                        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        DateTime activity = info.LastWriteTimeUtc > info.CreationTimeUtc ? info.LastWriteTimeUtc : info.CreationTimeUtc;
                        if (!ShouldSweepDirectory(info.Name, activity, nowUtc, otherInstanceRunning)) continue;

                        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                        bool busy = false;
                        foreach (string f in Directory.EnumerateFiles(dir, "*", opts))
                            if ((isLocked ?? IsLocked)(f)) { busy = true; break; }
                        if (busy) continue;

                        Directory.Delete(dir, recursive: true);   // does not follow links inside it
                        removed++;
                    }
                    catch { /* in use, or gone: next one */ }
                }
            }
            catch { /* the folder vanished or is unreadable: nothing to do */ }
            return removed;
        }

        /// <summary>True if another process holds the file open (or it cannot be opened exclusively).</summary>
        internal static bool IsLocked(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch { return true; }
        }

        /// <summary>Best-effort delete of one temp file. The single deleter for working copies.</summary>
        internal static bool TryDelete(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch { return false; }   // locked or already gone; the startup sweep collects it later
        }
    }

    /// <summary>
    /// The working files one tab owns. Deleted when the tab closes or the window exits.
    /// </summary>
    internal sealed class TempFileSet
    {
        private readonly HashSet<string> _paths = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Superseded files that could not be deleted yet (a page render still had them open).
        private readonly HashSet<string> _retired = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        internal int Count => _paths.Count;

        internal bool Contains(string path) => _paths.Contains(path);

        /// <summary>Starts owning <paramref name="path"/>. Null and empty are ignored.</summary>
        internal void Track(string? path)
        {
            if (string.IsNullOrEmpty(path)) return;
            _paths.Add(path);
            _retired.Remove(path);
        }

        /// <summary>
        /// Deletes an owned file the tab has stopped using, along with any earlier one that was still open
        /// when it was retired. One that still cannot be deleted stays owned and is tried again next time.
        /// </summary>
        /// <param name="delete">Test seam for <see cref="TempFilePolicy.TryDelete"/>.</param>
        internal void Retire(string? path, Func<string, bool>? delete = null)
        {
            if (string.IsNullOrEmpty(path) || !_paths.Contains(path)) return;
            _retired.Add(path);
            foreach (string p in new List<string>(_retired))
                if ((delete ?? TempFilePolicy.TryDelete)(p) || !File.Exists(p)) Release(p);
        }

        /// <summary>Stops owning <paramref name="path"/> without deleting it.</summary>
        internal void Release(string? path)
        {
            if (string.IsNullOrEmpty(path)) return;
            _paths.Remove(path);
            _retired.Remove(path);
        }

        /// <summary>
        /// Deletes every owned file except <paramref name="keep"/> (a file handed to another window).
        /// Files that could not be deleted stay owned, so a later call retries them.
        /// </summary>
        internal int DeleteAll(string? keep = null)
        {
            int removed = 0;
            foreach (string p in new List<string>(_paths))
            {
                if (keep is not null && string.Equals(p, keep, StringComparison.OrdinalIgnoreCase))
                {
                    Release(p);   // ownership moves with the file
                    continue;
                }
                if (TempFilePolicy.TryDelete(p) || !File.Exists(p))
                {
                    Release(p);
                    removed++;
                }
            }
            return removed;
        }
    }
}
