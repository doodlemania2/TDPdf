using System.IO;

namespace TDPdf.Services
{
    /// <summary>
    /// Which drives and shares answer, for one launch. An offline share can take many seconds to say no, so
    /// one that did not answer is not asked again until TDPdf is started again. One that did answer is asked
    /// again whenever it matters: it is quick, and the connection may have gone since.
    /// </summary>
    /// <param name="answers">Whether a drive or share (<c>D:\</c>, <c>\\server\share</c>) can be read now.</param>
    /// <param name="rootOf">Test seam for <see cref="Path.GetPathRoot(string)"/>.</param>
    internal sealed class SessionRoots(Func<string, bool> answers, Func<string, string?>? rootOf = null)
    {
        private readonly HashSet<string> _dead = new(StringComparer.OrdinalIgnoreCase);

        public string RootOf(string path) => (rootOf ?? Path.GetPathRoot)(path) ?? "";

        /// <summary>Whether the drive or share <paramref name="path"/> is on answers.</summary>
        public bool Answers(string path)
        {
            string root = RootOf(path);
            if (root.Length == 0) return true;
            if (_dead.Contains(root)) return false;
            bool ok;
            try { ok = answers(root); } catch { ok = false; }
            if (!ok) _dead.Add(root);
            return ok;
        }

        /// <summary>
        /// Asks Windows about a drive or share. "Access denied" is an answer: someone may open a file on a
        /// share whose top folder they cannot look at.
        /// </summary>
        public static bool AskSystem(string root)
        {
            try { File.GetAttributes(root); return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
        }
    }
}
