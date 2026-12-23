using System.IO;
using Kind = TDPdf.Services.PdfRawObjects.Kind;
using Node = TDPdf.Services.PdfRawObjects.Node;

namespace TDPdf.Services
{
    /// <summary>A damaged file could be opened, but not all of what it held is still there.</summary>
    internal sealed class PdfContentLostException(string lost, Exception? inner = null)
        : Exception($"The file is damaged and parts of it are gone ({lost}). It was not used.", inner);

    /// <summary>
    /// Finds what a damaged PDF lost on the way into its repaired copy. PDFium repairs by leaving out what
    /// it cannot read and says nothing, so a page whose content was overwritten comes back empty.
    /// </summary>
    /// <remarks>
    /// Everything the copy's catalog leads to is checked: a reference to an object that is not there, an
    /// object with less in it than the damaged file spells out, a stream that was cut short, and pages
    /// that are missing. A page that was blank all along has none of these.
    /// <para>What this cannot see, because the file no longer shows it:</para>
    /// <list type="bullet">
    /// <item>stream data overwritten in place, with the object around it intact (the strict reader accepts
    /// such a file too, so it needs no repair and never comes here on that account);</item>
    /// <item>an entry of a dictionary overwritten with spaces or zeros, and a changed number or string;</item>
    /// <item>part of an object that was packed into a damaged object stream (one that is missing entirely
    /// is seen);</item>
    /// <item>an older version of an object standing in for a newer one that was wiped out completely.</item>
    /// </list>
    /// When in doubt it reports a loss: the file is then refused, as it was before there was a repair.
    /// </remarks>
    internal static class PdfRepairLoss
    {
        private const int MaxPageNodes = 20_000;

        /// <summary>What <paramref name="repairedPath"/> lacks, in words, or null when it lacks nothing.</summary>
        internal static string? Find(string damagedPath, string repairedPath) =>
            Find(File.ReadAllBytes(damagedPath), File.ReadAllBytes(repairedPath));

        internal static string? Find(byte[] damaged, byte[] repaired)
        {
            var source = new PdfRawObjects(damaged);
            var copy = new PdfRawObjects(repaired);
            if (copy.Trailer is not { } trailer || trailer["/Root"] is not { Kind: Kind.Ref } root
                || copy.Listed((int)root.Value)?.Root is not { Kind: Kind.Dict } catalog)
                return "its structure";

            // Everything reachable, once.
            var lost = new HashSet<int>();
            var seen = new HashSet<int>();
            var todo = new Stack<int>();
            todo.Push((int)root.Value);
            if (trailer["/Info"] is { Kind: Kind.Ref } info) todo.Push((int)info.Value);
            while (todo.TryPop(out int number))
            {
                if (!seen.Add(number)) continue;
                if (IsLost(source, copy, number)) lost.Add(number);
                if (copy.Listed(number) is { } o) foreach (int to in Refs(o.Root)) todo.Push(to);
            }

            // Pages in order; a missing one still takes its place.
            var pages = new List<(Node? Page, int Number, List<Node> Above)>();
            long declared = WalkPages(copy, catalog["/Pages"], pages);
            var where = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
            void Note(string what, int page)
            {
                if (!where.TryGetValue(what, out var list)) where[what] = list = [];
                if (list.Count == 0 || list[^1] != page) list.Add(page);
            }
            for (int i = 0; i < pages.Count; i++)
                if (pages[i].Page is null) Note("the whole page", i + 1);
            if (lost.Count == 0 && where.Count == 0 && declared <= pages.Count) return null;

            var explained = new HashSet<int>();
            for (int i = 0; i < pages.Count; i++)
                if (pages[i].Page is { } page)
                {
                    if (lost.Contains(pages[i].Number)) { Note("page data", i + 1); explained.Add(pages[i].Number); }
                    foreach (var (key, value) in page.Entries.Concat(pages[i].Above.SelectMany(a => a.Entries).Where(e => e.Key == "/Resources")))
                    {
                        if (key == "/Parent") continue;
                        // Resources by kind, so the message can say what is missing.
                        var parts = key == "/Resources" && Resolve(copy, value) is { Kind: Kind.Dict } r
                            ? r.Entries.Select(e => (What: e.Key switch { "/Font" => "a font", "/XObject" => "a picture or drawing", _ => "a resource" }, e.Value)).Append((What: "a resource", Value: Shallow(value)))
                            : [(What: key switch { "/Contents" => "page content", "/Annots" => "annotations or form fields", "/Resources" => "a resource", _ => "page data" }, Value: value)];
                        foreach (var (what, part) in parts)
                            foreach (int number in LostUnder(copy, part, lost))
                            {
                                Note(what, i + 1);
                                explained.Add(number);
                            }
                    }
                }

            var said = where.Select(w => $"{w.Key} on {Pages(w.Value)}").ToList();
            if (declared > pages.Count) said.Add($"{declared - pages.Count} page(s)");
            if (lost.Any(n => !explained.Contains(n)) && (said.Count == 0 || lost.Count > explained.Count))
            {
                foreach (var (key, value) in catalog.Entries)
                    if (key != "/Pages" && LostUnder(copy, value, lost).Any(n => !explained.Contains(n)))
                        said.Add(key switch { "/AcroForm" => "form fields", "/Outlines" => "bookmarks", _ => "document data" });
                if (said.Count == 0) said.Add("document data");
            }
            return string.Join("; ", said.Distinct());
        }

        private static bool IsLost(PdfRawObjects source, PdfRawObjects copy, int number)
        {
            var got = copy.Listed(number);
            var versions = source.Versions(number).ToList();
            if (got is null || got.Root.Kind == Kind.Null)
                return !source.NeverHad(number) && !versions.Any(v => !v.Damaged && v.Root.Kind == Kind.Null);
            // No version in plain sight: it came out of an object stream.
            return versions.Count > 0 && !versions.Any(v => Covers(source, v, copy, got));
        }

        /// <summary>True when the copy has everything this version of the object spells out.</summary>
        private static bool Covers(PdfRawObjects source, PdfRawObjects.Obj was, PdfRawObjects copy, PdfRawObjects.Obj now)
        {
            if (was.Damaged) return false;
            Dictionary<string, int> had = Tally(was, source), has = Tally(now, null);
            foreach (var (what, count) in had)
                if (has.GetValueOrDefault(what) < count) return false;
            if (was.StreamStart < 0) return true;
            return now.StreamStart >= 0 && source.TryStreamLength(was, out int before)
                && copy.TryStreamLength(now, out int after) && after >= before;
        }

        /// <summary>
        /// Counts names and references by value, numbers and strings by kind (they may be written another
        /// way). Leaves out what may rightly change: empty entries and a stream's /Length.
        /// </summary>
        private static Dictionary<string, int> Tally(PdfRawObjects.Obj o, PdfRawObjects? source)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            void Add(string what) => counts[what] = counts.GetValueOrDefault(what) + 1;
            void Count(Node n)
            {
                switch (n.Kind)
                {
                    case Kind.Name: Add(n.Text); break;
                    case Kind.Ref: if (source?.NeverHad((int)n.Value) != true) Add("ref " + n.Value); break;
                    case Kind.Number: Add("number"); break;
                    case Kind.String: Add("string"); break;
                    case Kind.Array: n.Items.ForEach(Count); break;
                    case Kind.Dict:
                        foreach (var (key, value) in n.Entries)
                        {
                            if (key == "/Length" || value.Kind == Kind.Null) continue;
                            if (value.Kind == Kind.Ref && source?.NeverHad((int)value.Value) == true) continue;
                            Add(key);
                            Count(value);
                        }
                        break;
                }
            }
            Count(o.Root);
            o.Strays.ForEach(Count);
            return counts;
        }

        /// <summary>Lists the pages in order and returns how many the tree says there are.</summary>
        private static long WalkPages(PdfRawObjects copy, Node? top, List<(Node?, int, List<Node>)> pages)
        {
            var seen = new HashSet<long>();
            Walk(top, []);
            return top is null ? 0 : Resolve(copy, top)?["/Count"] is { Kind: Kind.Number } count ? count.Value : 0;

            void Walk(Node? at, List<Node> above)
            {
                var node = Resolve(copy, at);
                if (at is { Kind: Kind.Ref } && !seen.Add(at.Value) && node?["/Kids"] is not null) return;   // a loop
                if (node is not { Kind: Kind.Dict }) { pages.Add((null, -1, above)); return; }
                if (Resolve(copy, node["/Kids"]) is not { Kind: Kind.Array } kids || above.Count > PdfItems.MaxAncestorDepth)
                {
                    if (node["/Type"]?.Text != "/Pages") pages.Add((node, at is { Kind: Kind.Ref } ? (int)at.Value : -1, above));
                    return;
                }
                foreach (var kid in kids.Items) Walk(kid, [.. above, node]);
            }
        }

        /// <summary>The lost objects under a node, without leaving the page it belongs to.</summary>
        private static List<int> LostUnder(PdfRawObjects copy, Node start, HashSet<int> lost)
        {
            var found = new List<int>();
            if (lost.Count == 0) return found;
            var seen = new HashSet<int>();
            var todo = new Queue<int>(Refs(start));
            while (todo.TryDequeue(out int number) && seen.Count < MaxPageNodes)
            {
                if (!seen.Add(number)) continue;
                var root = copy.Listed(number)?.Root;
                if (root?["/Type"]?.Text is "/Page" or "/Pages") continue;
                if (lost.Contains(number)) found.Add(number);
                if (root is not null) foreach (int to in Refs(root)) todo.Enqueue(to);
            }
            return found;
        }

        /// <summary>The node by itself, so a resource dictionary that is lost is not blamed on what is in it.</summary>
        private static Node Shallow(Node value) => value.Kind == Kind.Ref ? value : new Node(Kind.Null);

        private static Node? Resolve(PdfRawObjects file, Node? node) =>
            node is { Kind: Kind.Ref } ? file.Listed((int)node.Value)?.Root : node;

        /// <summary>The objects a node refers to. A stream's /Length may be written out in the copy.</summary>
        private static IEnumerable<int> Refs(Node node) => node.Kind switch
        {
            Kind.Ref => [(int)node.Value],
            Kind.Array => node.Items.SelectMany(Refs),
            Kind.Dict => node.Entries.Where(e => e.Key != "/Length").SelectMany(e => Refs(e.Value)),
            _ => [],
        };

        /// <summary>"page 3", "pages 3-5, 9".</summary>
        private static string Pages(List<int> pages)
        {
            var runs = new List<string>();
            for (int i = 0; i < pages.Count;)
            {
                int j = i;
                while (j + 1 < pages.Count && pages[j + 1] == pages[j] + 1) j++;
                runs.Add(i == j ? $"{pages[i]}" : $"{pages[i]}-{pages[j]}");
                i = j + 1;
            }
            const int shown = 8;
            string list = string.Join(", ", runs.Take(shown)) + (runs.Count > shown ? " and more" : "");
            return (pages.Count == 1 ? "page " : "pages ") + list;
        }
    }
}
