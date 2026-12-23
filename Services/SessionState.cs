using System.Text.Json;

namespace TDPdf.Services
{
    /// <summary>
    /// The saved-session view state (page, zoom, fit, view mode per document) and the pure parts of
    /// restoring a session. The list of paths itself is merged across windows by
    /// <see cref="FilePathPolicy.MergeSession"/>; this adds what each tab looked like. Stored as one
    /// small JSON string in the per-user settings. Never holds a password or document content.
    /// </summary>
    internal static class SessionState
    {
        /// <summary>Upper bound on what is read back, so a damaged or hand-edited setting cannot cost memory.</summary>
        private const int MaxEntries = 200;

        public static string Serialize(IEnumerable<TabViewState> states)
        {
            var list = Sanitize(states);
            return list.Count == 0 ? "" : JsonSerializer.Serialize(list);
        }

        /// <summary>Reads what <see cref="Serialize"/> wrote. Anything unreadable yields an empty list.</summary>
        public static List<TabViewState> Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new();
            try
            {
                var raw = JsonSerializer.Deserialize<List<TabViewState?>>(json);
                return raw is null ? new() : Sanitize(raw);
            }
            catch { return new(); }
        }

        /// <summary>
        /// The saved states after one window closes: states already saved stay for the paths still in
        /// the merged session list, and this window's own states replace any saved for the same file.
        /// </summary>
        public static string Merge(string? savedJson, IEnumerable<string?> mergedPaths, IEnumerable<TabViewState> mine)
        {
            var keep = new HashSet<string>(FilePathPolicy.NormalizeDistinct(mergedPaths), StringComparer.OrdinalIgnoreCase);
            var byPath = new Dictionary<string, TabViewState>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in Parse(savedJson))
                if (keep.Contains(s.Path)) byPath[s.Path] = s;
            foreach (var s in Sanitize(mine))
                if (keep.Contains(s.Path)) byPath[s.Path] = s;
            return Serialize(byPath.Values);
        }

        /// <summary>The saved state for <paramref name="path"/>, or a bare "open it normally" state when there is none.</summary>
        public static TabViewState For(IEnumerable<TabViewState> states, string path)
        {
            foreach (var s in states)
                if (FilePathPolicy.SamePath(s.Path, path)) return s;
            return new TabViewState(path, 0, 0, "None", "");
        }

        /// <summary>
        /// Sorts a saved path list into what can be reopened, what has gone for good, and what cannot be
        /// reached now because its drive or share does not answer (a disconnected network, an unplugged
        /// stick): those files may well still exist, so they must not be forgotten. Anything under
        /// <paramref name="tempRoot"/> is dropped (a working copy, never a document to reopen on its
        /// own). Order is kept. Each root is asked once, and an unanswered one is not asked again for
        /// every file on it, because an offline share can take many seconds to say no.
        /// </summary>
        /// <param name="rootAnswers">Whether a drive or share (<c>D:\</c>, <c>\\server\share</c>) can be read now.</param>
        /// <param name="rootOf">Test seam for <see cref="System.IO.Path.GetPathRoot(string)"/>.</param>
        public static (List<string> Present, List<string> Gone, List<string> Unreachable) Triage(
            IEnumerable<string?> paths, Func<string, bool> exists, Func<string, bool> rootAnswers, string? tempRoot,
            Func<string, string?>? rootOf = null)
        {
            var present = new List<string>();
            var gone = new List<string>();
            var unreachable = new List<string>();
            var roots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            string? temp = FilePathPolicy.Normalize(tempRoot);
            static bool Ask(Func<string, bool> question, string about) { try { return question(about); } catch { return false; } }
            foreach (var p in FilePathPolicy.NormalizeDistinct(paths))
            {
                if (temp is not null && p.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) continue;
                string root = (rootOf ?? System.IO.Path.GetPathRoot)(p) ?? "";
                bool known = roots.TryGetValue(root, out bool answers);
                if (known && !answers) { unreachable.Add(p); continue; }
                if (Ask(exists, p)) { present.Add(p); continue; }
                if (!known) roots[root] = answers = root.Length == 0 || Ask(rootAnswers, root);
                (answers ? gone : unreachable).Add(p);
            }
            return (present, gone, unreachable);
        }

        /// <summary>
        /// What one window writes to the shared session: the other windows' files as they are, then its
        /// own open files, then the files it still owes the user from the last session (not reopened yet
        /// because the restore is running, or not reachable).
        /// </summary>
        /// <param name="mine">The active tab's file, or null.</param>
        /// <param name="restoring">The restore has not finished, so the tab in front is not the user's choice yet.</param>
        /// <returns>The merged list, this window's part of it, and the file to select next time.</returns>
        public static (List<string> Files, List<string> Contributed, string Active) Combine(
            IEnumerable<string?> saved, string savedActive, IEnumerable<string?> contributed,
            IReadOnlyCollection<string> open, IEnumerable<string> owed, string? mine, bool restoring)
        {
            var own = FilePathPolicy.NormalizeDistinct(open.Concat(owed));
            var files = FilePathPolicy.MergeSession(saved, contributed, own);
            string kept = files.Any(f => FilePathPolicy.SamePath(f, savedActive)) ? savedActive : "";
            string? chosen = FilePathPolicy.Normalize(mine);
            if (chosen is null || !open.Any(f => FilePathPolicy.SamePath(f, chosen))) chosen = kept;
            else if (restoring && kept.Length > 0) chosen = kept;
            return (files, own, chosen);
        }

        private static List<TabViewState> Sanitize(IEnumerable<TabViewState?> states)
        {
            var result = new List<TabViewState>();
            foreach (var s in states)
            {
                if (s is null) continue;
                string? path = FilePathPolicy.Normalize(s.Path);
                if (path is null) continue;
                double zoom = double.IsNaN(s.Zoom) || double.IsInfinity(s.Zoom) || s.Zoom < 0 ? 0 : s.Zoom;
                result.Add(new TabViewState(path, Math.Max(0, s.Page), zoom, s.Fit ?? "None", s.ViewMode ?? ""));
                if (result.Count >= MaxEntries) break;
            }
            return result;
        }
    }
}
