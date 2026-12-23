using System.Text;

namespace TDPdf.Services
{
    /// <summary>
    /// The objects of a PDF as its bytes spell them, for comparing a damaged file with its repaired copy.
    /// A PDF library hides exactly what that needs: a reference to an object that is gone comes back as
    /// null, and a broken object comes back as whatever could be made of it.
    /// </summary>
    /// <remarks>
    /// It sees plain objects only. Those packed into an object stream, and files whose
    /// cross-reference is itself a stream, are reported as unknown, never as absent.
    /// <para>The work is limited to a few passes over the file, because a hostile one can make every object
    /// run on to the end. Past the limit any member throws <see cref="WorkLimitException"/>.</para>
    /// </remarks>
    internal sealed class PdfRawObjects
    {
        internal sealed class WorkLimitException() : Exception("The file takes too much work to check.");

        internal enum Kind { Null, Name, Ref, Number, String, Array, Dict }

        internal sealed class Node(Kind kind)
        {
            internal Kind Kind { get; } = kind;
            internal string Text { get; init; } = "";
            /// <summary>The object number of a reference; the value of a whole number.</summary>
            internal long Value { get; init; } = -1;
            internal List<Node> Items { get; } = [];
            internal List<(string Key, Node Value)> Entries { get; } = [];
            internal Node? this[string key] => Entries.LastOrDefault(e => e.Key == key).Value;
        }

        internal sealed class Obj
        {
            internal required Node Root { get; init; }
            /// <summary>Things in the object that belong to no entry, such as a value whose key is gone.</summary>
            internal List<Node> Strays { get; } = [];
            /// <summary>Overwritten or cut off: it holds something that is not PDF, or it never closes.</summary>
            internal bool Damaged { get; set; }
            /// <summary>Where the stream's data starts, or -1.</summary>
            internal int StreamStart { get; set; } = -1;
        }

        private const int MaxDepth = 256;
        private readonly byte[] _b;
        private long _workLeft;
        private readonly Dictionary<int, List<int>> _headers = [];   // object number -> positions after "obj"
        private readonly List<int> _headerStarts = [];
        private readonly Dictionary<int, int> _xref = [];            // object number -> offset, -1 when free
        private readonly Dictionary<int, Obj?> _byXref = [];

        internal PdfRawObjects(byte[] bytes)
        {
            _b = bytes;
            _workLeft = 16L * bytes.Length + 1_000_000;
            FindHeaders();
            XrefReadable = ReadXrefChain();
        }

        /// <summary>The cross-reference tables can be followed from the end of the file to the first.</summary>
        internal bool XrefReadable { get; }

        /// <summary>The newest trailer, when <see cref="XrefReadable"/>.</summary>
        internal Node? Trailer { get; private set; }

        /// <summary>
        /// True when the file itself says there is no such object: it is marked free, or it is neither
        /// listed nor found anywhere. A reference to one means null, and nothing was lost.
        /// </summary>
        internal bool NeverHad(int number) =>
            XrefReadable && (_xref.TryGetValue(number, out int at) ? at < 0 : !_headers.ContainsKey(number));

        /// <summary>The object the cross-reference table points at, or null.</summary>
        internal Obj? Listed(int number)
        {
            if (_byXref.TryGetValue(number, out var known)) return known;
            Obj? found = null;
            if (_xref.TryGetValue(number, out int at) && at >= 0 && _headers.TryGetValue(number, out var places))
            {
                int p = SkipSpace(at);
                int nearest = places.FirstOrDefault(x => x > p && x - p < 32, -1);
                if (nearest >= 0) found = ReadObject(nearest);
            }
            return _byXref[number] = found;
        }

        /// <summary>Every version of the object that is in the file in plain sight.</summary>
        internal IEnumerable<Obj> Versions(int number) =>
            _headers.TryGetValue(number, out var places) ? places.Select(ReadObject) : [];

        /// <summary>
        /// The length of a stream's data. False when its end is gone: the next object begins, or the
        /// file ends, before any "endstream".
        /// </summary>
        internal bool TryStreamLength(Obj o, out int length)
        {
            length = 0;
            var declared = o.Root["/Length"];
            if (declared?.Kind == Kind.Ref)
                declared = Listed((int)declared.Value)?.Root ?? Versions((int)declared.Value).FirstOrDefault()?.Root;
            if (declared is { Kind: Kind.Number, Value: >= 0 } && declared.Value <= _b.Length - o.StreamStart)
            {
                length = (int)declared.Value;
                if (At(SkipSpace(o.StreamStart + length), "endstream"u8)) return true;
            }
            int next = _headerStarts.BinarySearch(o.StreamStart);
            if (next < 0) next = ~next;
            int limit = (next < _headerStarts.Count ? _headerStarts[next] : _b.Length) - o.StreamStart;
            Spend(limit);
            int end = _b.AsSpan(o.StreamStart, limit).IndexOf("endstream"u8);
            if (end < 0) return false;
            length = end;
            // The line end before the keyword is not data.
            if (length > 0 && _b[o.StreamStart + length - 1] == '\n') length--;
            if (length > 0 && _b[o.StreamStart + length - 1] == '\r') length--;
            return true;
        }

        // ── Finding objects ───────────────────────────────────────────────────────────────

        private void FindHeaders()
        {
            for (int from = 0; from < _b.Length;)
            {
                int hit = _b.AsSpan(from).IndexOf("obj"u8);
                if (hit < 0) return;
                int at = from + hit;
                from = at + 3;
                if (from < _b.Length && char.IsAsciiLetterOrDigit((char)_b[from])) continue;
                int p = at;
                if (!Back(ref p, IsSpace) || !Back(ref p, IsDigit) || !Back(ref p, IsSpace)) continue;
                int end = p;
                if (!Back(ref p, IsDigit) || end - p > 9) continue;
                int number = int.Parse(Encoding.ASCII.GetString(_b, p, end - p));
                if (!_headers.TryGetValue(number, out var places)) _headers[number] = places = [];
                places.Add(from);
                _headerStarts.Add(p);
            }
        }

        private void Spend(int bytes)
        {
            if ((_workLeft -= bytes + 1L) < 0) throw new WorkLimitException();
        }

        private bool Back(ref int p, Func<byte, bool> while_)
        {
            int start = p;
            while (p > 0 && while_(_b[p - 1])) p--;
            return p < start;
        }

        private bool ReadXrefChain()
        {
            int last = _b.AsSpan().LastIndexOf("startxref"u8);
            if (last < 0) return false;
            int p = last + 9;
            if (Next(ref p, 0, null) is not { Kind: Kind.Number, Value: >= 0 } start) return false;
            var seen = new HashSet<long>();
            for (long at = start.Value; ;)
            {
                if (at >= _b.Length || !seen.Add(at)) return false;
                p = SkipSpace((int)at);
                if (!At(p, "xref"u8)) return false;   // a cross-reference stream, or nothing
                p += 4;
                while (!At(p = SkipSpace(p), "trailer"u8))
                {
                    if (!Digits(ref p, out long first) || !Digits(ref p, out long count) || first + count > int.MaxValue) return false;
                    for (long i = 0; i < count; i++)
                    {
                        if (!Digits(ref p, out long offset) || !Digits(ref p, out _)) return false;
                        p = SkipSpace(p);
                        if (p >= _b.Length || _b[p] is not ((byte)'n' or (byte)'f')) return false;
                        // The newest table comes first and wins.
                        _xref.TryAdd((int)(first + i), _b[p] == 'n' && offset > 0 && offset < _b.Length ? (int)offset : _b[p] == 'n' ? _b.Length : -1);
                        p++;
                    }
                }
                var trailer = ReadObject(p + 7);
                if (trailer.Damaged || trailer.Root.Kind != Kind.Dict || trailer.Root["/XRefStm"] is not null) return false;
                Trailer ??= trailer.Root;
                if (trailer.Root["/Prev"] is not { } prev) return true;
                if (prev is not { Kind: Kind.Number, Value: >= 0 }) return false;
                at = prev.Value;
            }
        }

        private bool Digits(ref int p, out long value)
        {
            p = SkipSpace(p);
            int start = p;
            value = 0;
            while (p < _b.Length && IsDigit(_b[p]) && p - start < 15) value = value * 10 + _b[p++] - '0';
            return p > start;
        }

        // ── Reading one object ────────────────────────────────────────────────────────────

        private Obj ReadObject(int p)
        {
            var strays = new List<Node>();
            bool damaged = false;
            var state = new State(strays, () => damaged = true);
            var root = Next(ref p, 0, state);
            while (root is null && !AtEnd(p) && !damaged) root = Next(ref p, 0, state);   // a stray closing bracket
            if (root is null) { damaged = true; root = new Node(Kind.Null); }
            var o = new Obj { Root = root, Damaged = damaged };
            o.Strays.AddRange(strays);
            if (root.Kind != Kind.Dict) return o;
            p = SkipSpace(p);
            if (At(p, "stream"u8))
            {
                p += 6;
                if (p < _b.Length && _b[p] == '\r') p++;
                if (p < _b.Length && _b[p] == '\n') p++;
                o.StreamStart = p;
            }
            else if (root["/Length"] is not null) o.Damaged = true;   // only a stream has one: its data is gone
            return o;
        }

        private sealed record State(List<Node> Strays, Action Damage);

        /// <summary>
        /// Reads the next value. Null for a closing bracket (consumed), an "endobj" or "stream" (not
        /// consumed), the end of the file, or something that is not PDF (reported as damage).
        /// </summary>
        private Node? Next(ref int p, int depth, State? state)
        {
            p = SkipSpace(p);
            if (p >= _b.Length) { state?.Damage(); return null; }
            if (depth > MaxDepth) { state?.Damage(); p = _b.Length; return null; }
            switch (_b[p])
            {
                case (byte)'/':
                    return new Node(Kind.Name) { Text = ReadName(ref p) };
                case (byte)'(':
                    int open = 0, from = p;
                    for (; p < _b.Length; p++)
                    {
                        if (_b[p] == '\\') p++;
                        else if (_b[p] == '(') open++;
                        else if (_b[p] == ')' && --open == 0) { Spend(++p - from); return new Node(Kind.String); }
                    }
                    p = _b.Length;
                    Spend(p - from);
                    state?.Damage();
                    return new Node(Kind.String);
                case (byte)'<' when p + 1 < _b.Length && _b[p + 1] == '<':
                    p += 2;
                    return ReadDict(ref p, depth, state);
                case (byte)'<':
                    int hex = p;
                    for (p++; p < _b.Length && (IsSpace(_b[p]) || char.IsAsciiHexDigit((char)_b[p])); p++) { }
                    if (p < _b.Length && _b[p] == '>') p++; else state?.Damage();
                    Spend(p - hex);
                    return new Node(Kind.String);
                case (byte)'[':
                    p++;
                    var array = new Node(Kind.Array);
                    while (true)
                    {
                        p = SkipSpace(p);
                        if (p < _b.Length && _b[p] == ']') { p++; return array; }
                        if (Closes(p, ">>"u8) || AtEnd(p)) { state?.Damage(); return array; }
                        if (Next(ref p, depth + 1, state) is { } item) array.Items.Add(item);
                    }
                case (byte)']' or (byte)'{' or (byte)'}' or (byte)')':
                    p++;
                    return null;
                case (byte)'>':
                    p += Closes(p, ">>"u8) ? 2 : 1;
                    return null;
            }
            if (AtEnd(p)) return null;
            int start = p;
            while (p < _b.Length && IsRegular(_b[p])) p++;
            Spend(p - start);
            string word = Encoding.Latin1.GetString(_b, start, Math.Min(p - start, 64));
            if (word == "null") return new Node(Kind.Null);
            if (word is "true" or "false") return new Node(Kind.Number);
            if (!word.All(c => char.IsAsciiDigit(c) || c is '+' or '-' or '.')) { state?.Damage(); return null; }
            if (!long.TryParse(word, out long value) || value < 0) return new Node(Kind.Number);
            // "12 0 R"
            int q = p;
            if (value is > 0 and < int.MaxValue && Digits(ref q, out _) && (q = SkipSpace(q)) < _b.Length && _b[q] == 'R'
                && (q + 1 >= _b.Length || !IsRegular(_b[q + 1])))
            {
                p = q + 1;
                return new Node(Kind.Ref) { Value = value };
            }
            return new Node(Kind.Number) { Value = value };
        }

        private Node ReadDict(ref int p, int depth, State? state)
        {
            var dict = new Node(Kind.Dict);
            while (true)
            {
                p = SkipSpace(p);
                if (Closes(p, ">>"u8)) { p += 2; return dict; }
                if (AtEnd(p)) { state?.Damage(); return dict; }
                if (_b[p] != '/')
                {
                    if (Next(ref p, depth + 1, state) is { } stray) state?.Strays.Add(stray);
                    continue;
                }
                string key = ReadName(ref p);
                p = SkipSpace(p);
                if (Closes(p, ">>"u8) || AtEnd(p)) { state?.Damage(); continue; }   // the value is gone
                if (Next(ref p, depth + 1, state) is { } value) dict.Entries.Add((key, value));
                else state?.Damage();
            }
        }

        private string ReadName(ref int p)
        {
            int start = p++;
            while (p < _b.Length && IsRegular(_b[p])) p++;
            Spend(p - start);
            string name = Encoding.Latin1.GetString(_b, start, p - start);
            if (!name.Contains('#')) return name;
            var sb = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
                if (name[i] == '#' && i + 2 < name.Length && char.IsAsciiHexDigit(name[i + 1]) && char.IsAsciiHexDigit(name[i + 2]))
                {
                    sb.Append((char)Convert.ToInt32(name.Substring(i + 1, 2), 16));
                    i += 2;
                }
                else sb.Append(name[i]);
            return sb.ToString();
        }

        /// <summary>
        /// The object is over here, whether or not everything in it was closed: at its closing keyword, or
        /// where the next object begins.
        /// </summary>
        private bool AtEnd(int p) => p >= _b.Length || IsDigit(_b[p]) && _headerStarts.BinarySearch(p) >= 0 || At(p, "endobj"u8) || At(p, "stream"u8) || At(p, "endstream"u8);

        private bool Closes(int p, ReadOnlySpan<byte> what) => At(p, what);

        private bool At(int p, ReadOnlySpan<byte> what) => p <= _b.Length - what.Length && _b.AsSpan(p, what.Length).SequenceEqual(what);

        private int SkipSpace(int p)
        {
            int start = p;
            for (; p < _b.Length; p++)
            {
                if (_b[p] == '%') { while (p < _b.Length && _b[p] is not ((byte)'\r' or (byte)'\n')) p++; }
                else if (!IsSpace(_b[p])) break;
            }
            p = Math.Min(p, _b.Length);
            Spend(Math.Max(0, p - start));
            return p;
        }

        private static bool IsDigit(byte c) => c is >= (byte)'0' and <= (byte)'9';
        private static bool IsSpace(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;
        private static bool IsRegular(byte c) => !IsSpace(c)
            && c is not ((byte)'/' or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'%');
    }
}
