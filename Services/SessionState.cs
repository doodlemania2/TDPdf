using System.Globalization;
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
        /// own). Order is kept. The root is asked before the file, so a dead one costs one wait, not two.
        /// </summary>
        public static (List<string> Present, List<string> Gone, List<string> Unreachable) Triage(
            IEnumerable<string?> paths, Func<string, bool> exists, SessionRoots roots, string? tempRoot)
        {
            var present = new List<string>();
            var gone = new List<string>();
            var unreachable = new List<string>();
            string? temp = FilePathPolicy.Normalize(tempRoot);
            foreach (var p in FilePathPolicy.NormalizeDistinct(paths))
            {
                if (temp is not null && p.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) continue;
                if (!roots.Answers(p)) { unreachable.Add(p); continue; }
                bool there;
                try { there = exists(p); } catch { there = false; }
                // Asked again before a file is given up: the connection may have gone since.
                if (there) present.Add(p);
                else (roots.Answers(p) ? gone : unreachable).Add(p);
            }
            return (present, gone, unreachable);
        }

        /// <summary>
        /// On how many different days in a row a drive or share may fail to answer before its files are dropped
        /// from the session. Days and not launches: someone who starts TDPdf ten times on one day away from the
        /// office has not lost the server. Few enough that a retired one stops costing a wait and a notice.
        /// </summary>
        public const int MaxMissedDays = 5;

        /// <summary>
        /// Notes today for every root that did not answer. Files whose root has now failed on
        /// <see cref="MaxMissedDays"/> different days, with no answer in between, are dropped; a root not in
        /// <paramref name="unreachable"/> starts again from nothing.
        /// </summary>
        /// <param name="stored">What the last launch returned as <c>Misses</c>; empty in a session saved by an older version.</param>
        /// <param name="today">The local date. A noted day that is not before it is let go, so a second launch on
        /// one day adds nothing, and a clock set backwards can only make the count smaller.</param>
        public static (List<string> Kept, List<string> Dropped, string Misses) CountMisses(
            string? stored, IEnumerable<string> unreachable, Func<string, string> rootOf, DateOnly today)
        {
            var before = ParseMisses(stored);
            var now = new Dictionary<string, List<DateOnly>>(StringComparer.OrdinalIgnoreCase);
            var kept = new List<string>();
            var dropped = new List<string>();
            foreach (string p in unreachable)
            {
                string root = rootOf(p);
                var days = now[root] = before.GetValueOrDefault(root, []).Where(d => d < today).Distinct().Append(today).ToList();
                (days.Count >= MaxMissedDays ? dropped : kept).Add(p);
            }
            return (kept, dropped, FormatMisses(now.Where(m => m.Value.Count < MaxMissedDays)));
        }

        /// <summary>
        /// The counts to keep when a window saves its session: a root with a file open from it has answered,
        /// and one with no file left in the session no longer matters.
        /// </summary>
        public static string KeepMisses(string? stored, IEnumerable<string> session, IEnumerable<string> open, Func<string, string> rootOf)
        {
            var wanted = new HashSet<string>(session.Select(rootOf), StringComparer.OrdinalIgnoreCase);
            wanted.ExceptWith(open.Select(rootOf));
            return FormatMisses(ParseMisses(stored).Where(m => wanted.Contains(m.Key)));
        }

        // "20261222,20261223 \\server\share|20261223 E:\": '|' is illegal in Windows paths.
        private const string DayFormat = "yyyyMMdd";

        private static string FormatMisses(IEnumerable<KeyValuePair<string, List<DateOnly>>> misses) =>
            string.Join("|", misses.Select(m =>
                string.Join(",", m.Value.Select(d => d.ToString(DayFormat, CultureInfo.InvariantCulture))) + " " + m.Key));

        private static Dictionary<string, List<DateOnly>> ParseMisses(string? stored)
        {
            var result = new Dictionary<string, List<DateOnly>>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in (stored ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                int space = part.IndexOf(' ');
                if (space <= 0) continue;
                var days = new List<DateOnly>();
                foreach (string day in part[..space].Split(','))
                    if (DateOnly.TryParseExact(day, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) days.Add(d);
                if (days.Count is > 0 and < MaxMissedDays) result[part[(space + 1)..]] = days;
            }
            return result;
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
