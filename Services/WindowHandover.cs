using System.Globalization;
using System.IO;

namespace TDPdf.Services
{
    /// <summary>
    /// What one TDPdf window tells another when it hands over a document. A document with no permanent home
    /// (a converted book, a new or recovered document) is a working file in the temp folder, and the window
    /// that receives it must know that, or it saves into a file that is deleted when the tab closes. The path
    /// decides it, so a message from an older TDPdf is read just as safely; the only thing added is the name.
    /// Everything read here comes from another process and is checked.
    /// </summary>
    internal static class WindowHandover
    {
        internal const string NameSwitch = "--handover-name=";

        private const string ImportVerb = "IMPORT";

        /// <summary>A TDPdf up to 3.0.1.0 answers this with "bad request", so the sender keeps its tab.</summary>
        private const string WorkingCopyVerb = "IMPORTWC";

        private const int MaxRequestChars = 34_000;   // a Windows path is at most 32,767
        private const int MaxNameChars = 150;

        /// <summary>True for a file TDPdf put in the temp folder: a working copy, or one taken out of a dropped .zip.</summary>
        internal static bool IsWorkingPath(string? path, string? tempDirectory = null)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (TempFilePolicy.IsOurs(path, tempDirectory)) return true;
            try
            {
                string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempDirectory ?? Path.GetTempPath()));
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                for (string? dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir is not null; dir = Path.GetDirectoryName(dir))
                    if (TempFilePolicy.IsZipDirectoryName(Path.GetFileName(dir))
                        && string.Equals(Path.GetDirectoryName(dir), temp, comparison)) return true;
                return false;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
        }

        /// <summary>True for a copy made for one hand-over. The window that opens it owns it.</summary>
        internal static bool IsHandedCopy(string? path, string? tempDirectory = null) =>
            TempFilePolicy.IsOurs(path, tempDirectory)
            && Path.GetFileName(path!).StartsWith("tdpdf_handed_", StringComparison.Ordinal);

        /// <summary>
        /// Whether an opened file is the document's own, the one Save writes to. Living in the temp folder
        /// does not count against it (a mail attachment does), being a file TDPdf put there does.
        /// </summary>
        internal static bool HasRealHome(bool recovered, bool exists, string path, string? tempDirectory = null) =>
            !recovered && exists && !IsWorkingPath(path, tempDirectory);

        /// <summary>The path a clean tab hands over: the user's file when there is one, never its decrypted copy.</summary>
        internal static string? SourcePath(string? originalPath, string? currentFile) => originalPath ?? currentFile;

        /// <summary>A plain ".pdf" file name out of what another process sent, or null when nothing is left.</summary>
        internal static string? SafeName(string? name)
        {
            if (name is null) return null;
            string last = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
            var kept = last.Where(c => !char.IsControl(c)
                    && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    && !"<>:\"|?*".Contains(c))
                .ToArray();
            string clean = new string(kept).Trim(' ', '.');
            if (clean.Length == 0) return null;
            bool pdf = clean.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
            if (clean.Length > MaxNameChars) return clean[..MaxNameChars] + ".pdf";
            return pdf ? clean : clean + ".pdf";
        }

        /// <summary>
        /// The pipe request that hands <paramref name="path"/> over. The user's own file goes in the form every
        /// TDPdf reads; a working file says so and carries the document's name.
        /// </summary>
        internal static string ImportRequest(string path, string? name, string? tempDirectory = null) =>
            IsWorkingPath(path, tempDirectory)
                ? $"{WorkingCopyVerb}|{SafeName(name)}|{path}"
                : $"{ImportVerb}|{path}";

        /// <summary>Reads either form. False for anything else, a relative path or one with control characters.</summary>
        internal static bool TryParseImport(string? request, out string path, out string? name)
        {
            path = "";
            name = null;
            if (request is null || request.Length > MaxRequestChars) return false;
            var head = request.Split('|', 2);
            if (head.Length != 2) return false;
            string rest = head[1];
            if (head[0] == WorkingCopyVerb)
            {
                var parts = rest.Split('|', 2);
                if (parts.Length != 2) return false;
                name = SafeName(parts[0]);
                rest = parts[1];
            }
            else if (head[0] != ImportVerb) return false;
            if (rest.Length == 0 || rest.Any(char.IsControl) || !Path.IsPathFullyQualified(rest)) return false;
            path = rest;
            return true;
        }

        /// <summary>The extra argument that tells a new window the name of a working file, or null.</summary>
        internal static string? NameArgument(string path, string? name, string? tempDirectory = null) =>
            IsWorkingPath(path, tempDirectory) && SafeName(name) is { } safe ? NameSwitch + safe : null;

        /// <summary>The name a launch gave for <paramref name="path"/>, or null when it was not launched with it.</summary>
        internal static string? NameFromArgs(IReadOnlyList<string> args, string path)
        {
            if (!args.Any(a => FilePathPolicy.SamePath(a, path))) return null;
            string? argument = args.FirstOrDefault(a => a.StartsWith(NameSwitch, StringComparison.OrdinalIgnoreCase));
            return argument is null ? null : SafeName(argument[NameSwitch.Length..]);
        }

        /// <summary>
        /// Whether an import really added the document at <paramref name="path"/>. A failed open leaves the tab
        /// that was there, and another file can open meanwhile. Neither may be taken for it: the sender closes
        /// its tab on that answer.
        /// </summary>
        internal static bool OpenedNewDocument(
            IReadOnlyCollection<object> before, IEnumerable<(object? Document, string? OpenedFrom)> after, string path) =>
            after.Any(t => t.Document is not null && !before.Contains(t.Document) && FilePathPolicy.SamePath(t.OpenedFrom, path));
    }
}
