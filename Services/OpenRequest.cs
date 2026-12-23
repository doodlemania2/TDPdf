using System.Globalization;
using System.IO;
using System.Text;

namespace TDPdf.Services
{
    /// <summary>
    /// A document to open and, when asked for, the page to show: <c>--page N</c> on the command line, or
    /// <c>file.pdf#page=N</c> as a browser writes it. Also the form in which one launch hands the request
    /// to the window that is already running. Pure, so tests/PdfCore can pin it.
    /// </summary>
    /// <param name="Path">Full path: the running window has another current folder than the launch.</param>
    /// <param name="Page">The page from 1, or null for wherever the document opens by itself.</param>
    internal sealed record OpenRequest(string Path, int? Page)
    {
        private const string PageKey = "page=";

        /// <summary>
        /// The request in <paramref name="launch"/>, or null when it names no file that exists. A file
        /// really called <c>plan#page=2.pdf</c> or even <c>plan.pdf#page=2</c> is opened as itself: the
        /// ending is read as a page only when no such file exists and the part before it does.
        /// <c>--page</c> wins over the ending.
        /// </summary>
        public static OpenRequest? Resolve(WindowLaunch launch, Func<string, bool> exists)
        {
            if (string.IsNullOrWhiteSpace(launch.Path)) return null;
            if (exists(launch.Path)) return new OpenRequest(Full(launch.Path), launch.Page);
            int hash = launch.Path.LastIndexOf('#');
            if (hash <= 0) return null;
            string file = launch.Path[..hash];
            string? page = launch.Path[(hash + 1)..].Split('&')
                .FirstOrDefault(part => part.StartsWith(PageKey, StringComparison.OrdinalIgnoreCase));
            if (page is null || !exists(file)) return null;
            return new OpenRequest(Full(file), launch.Page ?? ParsePage(page[PageKey.Length..]));
        }

        /// <summary>A page number from 1; null for anything else, so a bad number opens the document normally.</summary>
        public static int? ParsePage(string? text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : null;

        /// <summary>
        /// The page to show (from 0) in a document of <paramref name="pageCount"/> pages. A number past the
        /// end shows the last page, and <c>Beyond</c> says so.
        /// </summary>
        public static (int Index, bool Beyond) PageIndex(int page, int pageCount) =>
            (Math.Clamp(page - 1, 0, Math.Max(0, pageCount - 1)), page > pageCount);

        /// <summary>
        /// Hands the request to the running window: the plain path on the first line, and the page on a
        /// second one. A TDPdf up to 3.0.1.0 reads one line, opens it and closes the pipe, so it still opens
        /// the file. Returns once the first line is delivered, whatever happens to the second; throws when
        /// the first is not.
        /// </summary>
        /// <remarks>
        /// Each line is one write of all its bytes. The path and the page are two writes and not one: when a
        /// write fails there is no telling how much of it was read, so with both lines in one write an older
        /// window that closed after a long path looked like a window that never got it, and a second one
        /// opened the same file.
        /// </remarks>
        public static void Send(Stream pipe, OpenRequest? request)
        {
            pipe.Write(Encoding.UTF8.GetBytes((request?.Path ?? "") + "\r\n"));
            if (request?.Page is not int page) return;
            try { pipe.Write(Encoding.UTF8.GetBytes(PageKey + page.ToString(CultureInfo.InvariantCulture) + "\r\n")); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* an older window has gone already, with the file */ }
        }

        /// <summary>
        /// Reads what <see cref="Send"/> wrote. The second line is absent from an older TDPdf, and may be lost
        /// with the connection: the file is opened all the same.
        /// </summary>
        public static (string? Path, int? Page) ReadMessage(TextReader reader)
        {
            string? path = reader.ReadLine();
            if (string.IsNullOrEmpty(path)) return (path, null);
            string? second;
            try { second = reader.ReadLine(); }
            catch (IOException) { second = null; }
            return (path, second is not null && second.StartsWith(PageKey, StringComparison.Ordinal) ? ParsePage(second[PageKey.Length..]) : null);
        }

        private static string Full(string path)
        {
            try { return System.IO.Path.GetFullPath(path); }
            catch { return path; }
        }
    }
}
