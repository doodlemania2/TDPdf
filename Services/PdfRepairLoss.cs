using System.IO;
using Kind = TDPdf.Services.PdfRawObjects.Kind;
using Node = TDPdf.Services.PdfRawObjects.Node;

namespace TDPdf.Services
{
    /// <summary>A damaged file could be opened, but not all of what it held is still there.</summary>
    internal sealed class PdfContentLostException(string lost, Exception? inner = null)
        : Exception(lost == PdfRepairLoss.Unverifiable
            ? "The file is damaged, and whether anything in it is gone could not be checked. It was not used."
            : $"The file is damaged and parts of it are gone ({lost}). It was not used.", inner);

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
        /// <summary>The answer when the comparison itself could not be made. It counts as a loss.</summary>
        internal const string Unverifiable = "could not be checked";

        /// <summary>
        /// What <paramref name="repairedPath"/> lacks, in words, or null when it lacks nothing. Does not
        /// throw: a file that cannot be read, or takes too much work, is <see cref="Unverifiable"/>.
        /// </summary>
        internal static string? Find(string damagedPath, string repairedPath)
        {
            try { return Compare(File.ReadAllBytes(damagedPath), File.ReadAllBytes(repairedPath)); }
            catch (Exception) { return Unverifiable; }
        }

        /// <inheritdoc cref="Find(string, string)"/>
        internal static string? Find(byte[] damaged, byte[] repaired)
        {
            try { return Compare(damaged, repaired); }
            catch (Exception) { return Unverifiable; }
        }

        private static string? Compare(byte[] damaged, byte[] repaired)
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

            // Which objects lead to a lost one, worked out once for the whole file: pages share fonts and
            // pictures, and following those anew for each page took pages times objects.
            var leads = LeadingTo(copy, seen, lost);
            var fromPages = new List<int>();   // where the pages' own references go
            var known = new Dictionary<Node, List<string>>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < pages.Count; i++)
            {
                if (pages[i].Page is not { } page) continue;
                foreach (string what in LostBy(page, pages[i].Number)) Note(what, i + 1);
                foreach (var above in pages[i].Above)
                    foreach (string what in LostBy(above, -1, inherited: true)) Note(what, i + 1);
            }

            var said = where.Select(w => $"{w.Key} on {Pages(w.Value)}").ToList();
            if (declared > pages.Count) said.Add($"{declared - pages.Count} page(s)");
            var rest = lost.Except(Within(copy, fromPages)).Except(pages.Select(p => p.Number)).ToHashSet();
            if (rest.Count > 0)
            {
                leads = LeadingTo(copy, seen, rest);
                foreach (var (key, value) in catalog.Entries)
                    if (key != "/Pages" && Refs(value).Any(leads.Contains))
                        said.Add(key switch { "/AcroForm" => "form fields", "/Outlines" => "bookmarks", _ => "document data" });
                if (said.Count == 0) said.Add("document data");
            }
            return string.Join("; ", said.Distinct());

            // The kinds of thing lost through one page, or through what a page tree node hands down.
            List<string> LostBy(Node node, int number, bool inherited = false)
            {
                if (known.TryGetValue(node, out var kinds)) return kinds;
                known[node] = kinds = [];
                if (lost.Contains(number)) kinds.Add("page data");
                void Look(string what, Node value)
                {
                    bool gone = false;
                    foreach (int to in Refs(value)) { fromPages.Add(to); gone |= leads.Contains(to); }
                    if (gone && !kinds.Contains(what)) kinds.Add(what);
                }
                foreach (var (key, value) in node.Entries)
                {
                    if (key == "/Parent" || inherited && key != "/Resources") continue;
                    if (key != "/Resources")
                        Look(key switch { "/Contents" => "page content", "/Annots" => "annotations or form fields", _ => "page data" }, value);
                    else
                    {
                        // Resources by kind, so the message can say what is missing.
                        if (value.Kind == Kind.Ref)
                        {
                            fromPages.Add((int)value.Value);
                            if (lost.Contains((int)value.Value)) kinds.Add("a resource");
                        }
                        if (Resolve(copy, value) is not { Kind: Kind.Dict } resources) continue;
                        if (!known.TryGetValue(resources, out var shared))
                        {
                            var own = kinds;
                            known[resources] = kinds = shared = [];
                            foreach (var (kind, item) in resources.Entries)
                                Look(kind switch { "/Font" => "a font", "/XObject" => "a picture or drawing", _ => "a resource" }, item);
                            kinds = own;
                        }
                        foreach (string what in shared) if (!kinds.Contains(what)) kinds.Add(what);
                    }
                }
                return kinds;
            }
        }

        private static bool IsLost(PdfRawObjects source, PdfRawObjects copy, int number)
        {
            var got = copy.Listed(number);
            var versions = source.Versions(number).ToList();
            if (got is null || got.Root.Kind == Kind.Null)
                return !source.NeverHad(number) && !versions.Any(v => !v.Damaged && v.Root.Kind == Kind.Null);
            // No version in plain sight: it came out of an object stream.
            if (versions.Count == 0) return false;
            var has = Tally(got, null);
            return !versions.Any(v => Covers(source, v, copy, got, has));
        }

        /// <summary>True when the copy has everything this version of the object spells out.</summary>
        private static bool Covers(PdfRawObjects source, PdfRawObjects.Obj was, PdfRawObjects copy, PdfRawObjects.Obj now, Dictionary<string, int> has)
        {
            if (was.Damaged) return false;
            foreach (var (what, count) in Tally(was, source))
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
            var leaves = new Dictionary<long, Node>();   // a page can be listed many times
            Walk(top, []);
            return top is null ? 0 : Resolve(copy, top)?["/Count"] is { Kind: Kind.Number } count ? count.Value : 0;

            void Walk(Node? at, List<Node> above)
            {
                if (at is { Kind: Kind.Ref } && !seen.Add(at.Value))
                {
                    if (leaves.TryGetValue(at.Value, out var again)) pages.Add((again, (int)at.Value, above));
                    else if (copy.Listed((int)at.Value) is null) pages.Add((null, -1, above));
                    return;   // else a loop
                }
                var node = Resolve(copy, at);
                if (node is not { Kind: Kind.Dict }) { pages.Add((null, -1, above)); return; }
                if (Resolve(copy, node["/Kids"]) is not { Kind: Kind.Array } kids || above.Count > PdfItems.MaxAncestorDepth)
                {
                    if (node["/Type"]?.Text == "/Pages") return;
                    if (at is { Kind: Kind.Ref }) leaves[at.Value] = node;
                    pages.Add((node, at is { Kind: Kind.Ref } ? (int)at.Value : -1, above));
                    return;
                }
                List<Node> under = [.. above, node];
                foreach (var kid in kids.Items) Walk(kid, under);
            }
        }

        private static bool IsPageNode(Node? node) => node?["/Type"]?.Text is "/Page" or "/Pages";

        /// <summary>
        /// The objects from which one of <paramref name="targets"/> can be reached without going through a
        /// page, the targets among them. Visits each object and reference once.
        /// </summary>
        private static HashSet<int> LeadingTo(PdfRawObjects copy, IEnumerable<int> all, IEnumerable<int> targets)
        {
            var from = new Dictionary<int, List<int>>();
            var pages = new HashSet<int>();
            foreach (int number in all)
            {
                if (copy.Listed(number)?.Root is not { } root) continue;
                if (IsPageNode(root)) { pages.Add(number); continue; }
                foreach (int to in Refs(root))
                {
                    if (!from.TryGetValue(to, out var list)) from[to] = list = [];
                    list.Add(number);
                }
            }
            var found = new HashSet<int>();
            var todo = new Stack<int>(targets);
            while (todo.TryPop(out int number))
                if (!pages.Contains(number) && found.Add(number) && from.TryGetValue(number, out var back))
                    foreach (int b in back) todo.Push(b);
            return found;
        }

        /// <summary>Everything reachable from these objects without going through a page.</summary>
        private static HashSet<int> Within(PdfRawObjects copy, IEnumerable<int> start)
        {
            var found = new HashSet<int>();
            var todo = new Stack<int>(start);
            while (todo.TryPop(out int number))
            {
                if (found.Contains(number)) continue;
                var root = copy.Listed(number)?.Root;
                if (IsPageNode(root)) continue;
                found.Add(number);
                if (root is not null) foreach (int to in Refs(root)) todo.Push(to);
            }
            return found;
        }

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
