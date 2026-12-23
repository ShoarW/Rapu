using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Rapu;

/// <summary>
/// Facets: any document may carry "facets": {"field": value | [values]}. A string is a keyword value,
/// a number a number (filterable by range, bucketed in counts), a boolean the keyword "true"/"false".
/// Nothing is declared up front: every field of every doc is filterable and countable.
///
/// Query semantics (the usual multi-select faceting):
///  - Filters on different fields AND, values (and a range) within one field OR.
///  - Counts are over the docs matching every query word. A field's counts ignore that field's own
///    filter (so picking "Actor" still shows how many "Singer" results there would be), and respect
///    every other filter.
/// </summary>
internal sealed class FacetField
{
    readonly SegBytes buf;
    public readonly string Name;
    /// <summary>Docs with any value of this field.</summary>
    public readonly int Docs;
    public readonly int NumValues, NumKeywordDocs, NumNumberDocs, NumNumbers;
    readonly int valBlob, valOffs, kDocs, kStart, kVals, nKVals, vStart, vDocs, nDocs, nStart, nums, sNums, sDocs;

    internal FacetField(SegBytes buf, int b, ReadOnlySpan<int> r)
    {
        this.buf = buf;
        Name = Encoding.UTF8.GetString(buf.AsSpan(b + r[0], r[1]));
        Docs = r[2];
        NumValues = r[3];
        valBlob = b + r[4];
        valOffs = b + r[5];
        NumKeywordDocs = r[6];
        kDocs = b + r[7];
        kStart = b + r[8];
        nKVals = r[9];
        kVals = b + r[10];
        vStart = b + r[11];
        vDocs = b + r[12];
        NumNumberDocs = r[13];
        nDocs = b + r[14];
        nStart = b + r[15];
        NumNumbers = r[16];
        nums = b + r[17];
        sNums = b + r[18];
        sDocs = b + r[19];
    }

    ReadOnlySpan<int> I(int off, int n) => MemoryMarshal.Cast<byte, int>(buf.AsSpan(off, n * 4));
    ReadOnlySpan<double> D(int off, int n) => MemoryMarshal.Cast<byte, double>(buf.AsSpan(off, n * 8));

    /// <summary>Docs with keyword values (ascending): KDocs[i] has value ids KVals[KStart[i]..KStart[i+1]).</summary>
    public ReadOnlySpan<int> KDocs => I(kDocs, NumKeywordDocs);
    public ReadOnlySpan<int> KStart => I(kStart, NumKeywordDocs + 1);
    public ReadOnlySpan<int> KVals => I(kVals, nKVals);
    /// <summary>Per value id, its docs (ascending): VDocs[VStart[v]..VStart[v+1]).</summary>
    public ReadOnlySpan<int> VStart => I(vStart, NumValues + 1);
    public ReadOnlySpan<int> VDocs => I(vDocs, nKVals);
    /// <summary>Docs with numbers (ascending), laid out like the keywords.</summary>
    public ReadOnlySpan<int> NDocs => I(nDocs, NumNumberDocs);
    public ReadOnlySpan<int> NStart => I(nStart, NumNumberDocs + 1);
    public ReadOnlySpan<double> Nums => D(nums, NumNumbers);
    /// <summary>Every (number, doc), sorted by number: a range filter is one binary search.</summary>
    public ReadOnlySpan<double> SortedNums => D(sNums, NumNumbers);
    public ReadOnlySpan<int> SortedDocs => I(sDocs, NumNumbers);

    internal ReadOnlySpan<byte> ValueBytes(int id)
    {
        var offs = I(valOffs, NumValues + 1);
        return buf.AsSpan(valBlob + offs[id], offs[id + 1] - offs[id]);
    }

    public string Value(int id) => Encoding.UTF8.GetString(ValueBytes(id));

    /// <summary>Id of a keyword value (values are sorted by UTF-8 bytes), or -1.</summary>
    public int ValueId(string v)
    {
        Span<byte> tmp = stackalloc byte[256];
        int n = Encoding.UTF8.GetMaxByteCount(v.Length) <= tmp.Length ? Encoding.UTF8.GetBytes(v, tmp) : -1;
        ReadOnlySpan<byte> key = n >= 0 ? tmp[..n] : Encoding.UTF8.GetBytes(v);
        int lo = 0, hi = NumValues - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            int c = ValueBytes(mid).SequenceCompareTo(key);
            if (c == 0) return mid;
            if (c < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    /// <summary>First id at or after `from` whose value is &gt;= key (NumValues if none).</summary>
    public int LowerBound(ReadOnlySpan<byte> key, int from = 0)
    {
        int lo = from, hi = NumValues;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (ValueBytes(mid).SequenceCompareTo(key) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}

/// <summary>
/// The facet values of one segment's docs, by field. Stored as one binary blob (built by Encode,
/// kept inside the .seg file) and read in place: opening a segment parses only the field directory.
///
/// Blob (little-endian int32 unless noted, arrays 8-byte aligned):
///   header: magic "FCT1", numDocs, numFields, dirOff, docFieldStartOff, docFieldsOff, numDocFields
///   per field (directory entry, 20 ints): name off/len, docs, numValues, values blob off, value offsets
///     off (numValues+1), keyword docs n/off, keyword starts off (n+1), keyword values n/off, inverted
///     starts off (numValues+1), inverted docs off, number docs n/off, number starts off (n+1),
///     numbers n/off (double), sorted numbers off (double), sorted docs off
///   keyword values are sorted by UTF-8 bytes; a doc's values are ascending ids, each once.
/// </summary>
internal sealed class FacetIndex
{
    public const uint Magic = 0x31544346; // "FCT1"
    public static readonly FacetIndex Empty = Open(SegBytes.Of(Encode(0, _ => null)), 0);

    public readonly int NumDocs;
    public readonly Dictionary<string, FacetField> Fields;
    public readonly FacetField[] FieldList;
    readonly SegBytes buf;
    readonly int docFieldStart, docFields, numDocFields;
    public readonly int Bytes;

    FacetIndex(SegBytes buf, int b)
    {
        this.buf = buf;
        var h = MemoryMarshal.Cast<byte, int>(buf.AsSpan(b, 28));
        if ((uint)h[0] != Magic) throw new InvalidDataException("facets: bad magic");
        NumDocs = h[1];
        int nf = h[2];
        docFieldStart = b + h[4];
        docFields = b + h[5];
        numDocFields = h[6];
        var dir = MemoryMarshal.Cast<byte, int>(buf.AsSpan(b + h[3], nf * 20 * 4));
        FieldList = new FacetField[nf];
        Fields = new Dictionary<string, FacetField>(nf, StringComparer.Ordinal);
        for (int i = 0; i < nf; i++)
        {
            FieldList[i] = new FacetField(buf, b, dir.Slice(i * 20, 20));
            Fields[FieldList[i].Name] = FieldList[i];
        }
        Bytes = h[3] + nf * 80;
    }

    public static FacetIndex Open(SegBytes buf, int offset) => new(buf, offset);

    /// <summary>Per doc, the fields it has (ids into FieldList): for "which fields do these results have".</summary>
    public ReadOnlySpan<int> DocFieldStart => MemoryMarshal.Cast<byte, int>(buf.AsSpan(docFieldStart, (NumDocs + 1) * 4));
    public ReadOnlySpan<int> DocFields => MemoryMarshal.Cast<byte, int>(buf.AsSpan(docFields, numDocFields * 4));

    /// <summary>Build from in-memory docs (the live segment).</summary>
    public static FacetIndex Build(int numDocs, Func<int, string?> json) => Open(SegBytes.Of(Encode(numDocs, json)), 0);

    [ThreadStatic] static ArrayBufferWriter<byte>? docJsonBuf;
    [ThreadStatic] static Utf8JsonWriter? docJsonWriter;
    static readonly JsonWriterOptions DocJsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Doc d's facets as JSON (field order by first use in the segment; keywords, then numbers), or null.
    /// `only`: just these fields (null if the doc has none of them).
    /// </summary>
    public string? DocJson(int d, IReadOnlySet<string>? only = null, bool hidden = false)
    {
        var dfs = DocFieldStart;
        if (d >= NumDocs || dfs[d] == dfs[d + 1]) return null;
        var ids = DocFields[dfs[d]..dfs[d + 1]];
        if (only != null)
        {
            bool any = false;
            foreach (int id in ids)
                if (only.Contains(FieldList[id].Name)) { any = true; break; }
            if (!any) return null;
        }
        var buf = docJsonBuf ??= new ArrayBufferWriter<byte>(512);
        buf.Clear();
        var w = docJsonWriter;
        if (w == null) docJsonWriter = w = new Utf8JsonWriter(buf, DocJsonOpts);
        else w.Reset(buf);
        int written = 0;
        w.WriteStartObject();
        foreach (int id in ids)
        {
            var f = FieldList[id];
            if (only != null && !only.Contains(f.Name)) continue;
            if (!hidden && only == null && f.Name.StartsWith('_')) continue;
            written++;
            int k = f.KDocs.BinarySearch(d), n = f.NDocs.BinarySearch(d);
            int nk = k >= 0 ? f.KStart[k + 1] - f.KStart[k] : 0, nn = n >= 0 ? f.NStart[n + 1] - f.NStart[n] : 0;
            w.WritePropertyName(f.Name);
            if (nk + nn > 1) w.WriteStartArray();
            if (nk > 0)
            {
                int ks = f.KStart[k];
                var kv = f.KVals;
                for (int i = 0; i < nk; i++) w.WriteStringValue(f.ValueBytes(kv[ks + i]));
            }
            if (nn > 0)
            {
                int ns = f.NStart[n];
                var nums = f.Nums;
                for (int i = 0; i < nn; i++) w.WriteNumberValue(nums[ns + i]);
            }
            if (nk + nn > 1) w.WriteEndArray();
        }
        w.WriteEndObject();
        w.Flush();
        return written == 0 ? null : Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    /// <summary>Facets JSON without the hidden fields ("_name", ...), or null if nothing is left.</summary>
    public static string? WithoutHidden(string? json)
    {
        if (json == null || !json.Contains("\"_", StringComparison.Ordinal)) return json;
        using var doc = JsonDocument.Parse(json);
        var ms = new MemoryStream();
        int n = 0;
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            foreach (var p in doc.RootElement.EnumerateObject())
                if (!p.Name.StartsWith('_'))
                {
                    p.WriteTo(w);
                    n++;
                }
            w.WriteEndObject();
        }
        return n == 0 ? null : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    // --- building ---------------------------------------------------------------------------

    sealed class Builder(string name, int id)
    {
        public readonly string Name = name;
        public readonly int Id = id;
        public readonly List<int> KDocs = new(), KStart = new(), NDocs = new(), NStart = new();
        public readonly List<string> KRaw = new();
        public readonly List<double> Nums = new();
        public int LastK = -1, LastN = -1, LastAny = -1, Docs;
    }

    sealed class Built
    {
        public string Name = "";
        public int Docs;
        public byte[] ValBlob = [];
        public int[] ValOffs = [0];
        public int NumValues;
        public int[] KDocs = [], KStart = [0], KVals = [], VStart = [0], VDocs = [], NDocs = [], NStart = [0], SortedDocs = [];
        public double[] Nums = [], SortedNums = [];
    }

    /// <summary>The blob for docs 0..numDocs-1 (json(d): the doc's facets object, or null).</summary>
    public static byte[] Encode(int numDocs, Func<int, string?> json)
    {
        var parsed = new (string F, string? S, double N)[numDocs][];
        Parallel.For(0, numDocs, Threads.Options(), () => (Utf8: new byte[4096], Buf: new List<(string, string?, double)>(16)), (d, _, st) =>
        {
            var j = json(d);
            if (string.IsNullOrEmpty(j))
            {
                parsed[d] = None;
                return st;
            }
            int maxBytes = Encoding.UTF8.GetMaxByteCount(j.Length);
            if (st.Utf8.Length < maxBytes) st.Utf8 = new byte[Math.Max(maxBytes, st.Utf8.Length * 2)];
            int len = Encoding.UTF8.GetBytes(j, st.Utf8);
            st.Buf.Clear();
            ParseInto(st.Utf8.AsSpan(0, len), st.Buf);
            parsed[d] = st.Buf.Count == 0 ? None : st.Buf.ToArray();
            return st;
        }, _ => { });
        var byName = new Dictionary<string, Builder>(StringComparer.Ordinal);
        var builders = new List<Builder>();
        var dfStart = new int[numDocs + 1];
        var dfs = new List<int>(numDocs * 4);
        for (int d = 0; d < numDocs; d++)
        {
            foreach (var (f, s, n) in parsed[d])
            {
                if (!byName.TryGetValue(f, out var b))
                {
                    byName[f] = b = new Builder(f, builders.Count);
                    builders.Add(b);
                }
                if (s != null)
                {
                    if (b.LastK != d)
                    {
                        b.LastK = d;
                        b.KDocs.Add(d);
                        b.KStart.Add(b.KRaw.Count);
                    }
                    b.KRaw.Add(s);
                }
                else
                {
                    if (b.LastN != d)
                    {
                        b.LastN = d;
                        b.NDocs.Add(d);
                        b.NStart.Add(b.Nums.Count);
                    }
                    b.Nums.Add(n);
                }
                if (b.LastAny != d)
                {
                    b.LastAny = d;
                    b.Docs++;
                    dfs.Add(b.Id);
                }
            }
            dfStart[d + 1] = dfs.Count;
            parsed[d] = null!;
        }
        var built = new Built[builders.Count];
        Parallel.For(0, builders.Count, Threads.Options(), i => built[i] = Finish(builders[i]));

        // Pre-compute approximate blob size to avoid repeated MemoryStream copies.
        long est = 64 + (long)(dfStart.Length + dfs.Count) * 4 + built.Length * 128;
        foreach (var f in built)
            est += f.ValBlob.Length + (long)(f.ValOffs.Length + f.KDocs.Length + f.KStart.Length + f.KVals.Length * 2 + f.VStart.Length + f.NDocs.Length + f.NStart.Length + f.SortedDocs.Length) * 4
                + (long)(f.Nums.Length + f.SortedNums.Length) * 8 + 128;
        var w = new BlobWriter((int)Math.Min(int.MaxValue - 1024, Math.Max(4096, est)));
        w.Ints([(int)Magic, numDocs, built.Length, 0, 0, 0, dfs.Count]);
        int dfStartOff = w.Ints(dfStart), dfsOff = w.Ints(CollectionsMarshal.AsSpan(dfs));
        var dir = new int[built.Length * 20];
        for (int i = 0; i < built.Length; i++)
        {
            var f = built[i];
            var nameBytes = Encoding.UTF8.GetBytes(f.Name);
            int r = i * 20;
            dir[r + 0] = w.Raw(nameBytes);
            dir[r + 1] = nameBytes.Length;
            dir[r + 2] = f.Docs;
            dir[r + 3] = f.NumValues;
            dir[r + 4] = w.Raw(f.ValBlob);
            dir[r + 5] = w.Ints(f.ValOffs);
            dir[r + 6] = f.KDocs.Length;
            dir[r + 7] = w.Ints(f.KDocs);
            dir[r + 8] = w.Ints(f.KStart);
            dir[r + 9] = f.KVals.Length;
            dir[r + 10] = w.Ints(f.KVals);
            dir[r + 11] = w.Ints(f.VStart);
            dir[r + 12] = w.Ints(f.VDocs);
            dir[r + 13] = f.NDocs.Length;
            dir[r + 14] = w.Ints(f.NDocs);
            dir[r + 15] = w.Ints(f.NStart);
            dir[r + 16] = f.Nums.Length;
            dir[r + 17] = w.Doubles(f.Nums);
            dir[r + 18] = w.Doubles(f.SortedNums);
            dir[r + 19] = w.Ints(f.SortedDocs);
        }
        int dirOff = w.Ints(dir);
        var blob = w.ToArray();
        BitConverter.TryWriteBytes(blob.AsSpan(12), dirOff);
        BitConverter.TryWriteBytes(blob.AsSpan(16), dfStartOff);
        BitConverter.TryWriteBytes(blob.AsSpan(20), dfsOff);
        return blob;
    }

    sealed class BlobWriter(int capacity)
    {
        readonly ByteBuf buf = new(capacity);
        public int Position => buf.Length;

        void Align() => buf.Align(8);

        public int Raw(ReadOnlySpan<byte> b)
        {
            int at = Position;
            if (b.Length > 0) buf.Bytes(b);
            return at;
        }

        public int Ints(ReadOnlySpan<int> xs)
        {
            Align();
            return Raw(MemoryMarshal.AsBytes(xs));
        }

        public int Doubles(ReadOnlySpan<double> xs)
        {
            Align();
            return Raw(MemoryMarshal.AsBytes(xs));
        }

        public byte[] ToArray()
        {
            Align();
            return buf.Span.ToArray();
        }
    }

    static Built Finish(Builder b)
    {
        var f = new Built { Name = b.Name, Docs = b.Docs };
        if (b.KDocs.Count > 0)
        {
            // Single-pass deduplication into raw ids, then UTF-8 sort over distinct values in one flat buffer.
            int nRaw = b.KRaw.Count;
            var rawMap = new Dictionary<string, int>(Math.Min(nRaw, 65536), StringComparer.Ordinal);
            var rawStr = new List<string>(Math.Min(nRaw, 65536));
            var rawIds = new int[nRaw];
            var kRawSpan = CollectionsMarshal.AsSpan(b.KRaw);
            for (int i = 0; i < nRaw; i++)
            {
                string s = kRawSpan[i];
                ref int id = ref CollectionsMarshal.GetValueRefOrAddDefault(rawMap, s, out bool exists);
                if (!exists)
                {
                    id = rawStr.Count;
                    rawStr.Add(s);
                }
                rawIds[i] = id;
            }
            int u = rawStr.Count;
            int totalBytes = 0;
            for (int i = 0; i < u; i++) totalBytes += Encoding.UTF8.GetByteCount(rawStr[i]);
            var uBuf = new byte[totalBytes];
            var uOff = new int[u + 1];
            var ord = new int[u];
            int pos = 0;
            for (int i = 0; i < u; i++)
            {
                uOff[i] = pos;
                pos += Encoding.UTF8.GetBytes(rawStr[i], uBuf.AsSpan(pos));
                ord[i] = i;
            }
            uOff[u] = pos;
            Array.Sort(ord, (x, y) =>
                uBuf.AsSpan(uOff[x], uOff[x + 1] - uOff[x]).SequenceCompareTo(uBuf.AsSpan(uOff[y], uOff[y + 1] - uOff[y])));

            var remap = new int[u];
            var valBlob = new byte[totalBytes];
            var valOffs = new int[u + 1];
            int wp = 0;
            for (int i = 0; i < u; i++)
            {
                int orig = ord[i];
                remap[orig] = i;
                int len = uOff[orig + 1] - uOff[orig];
                valOffs[i] = wp;
                uBuf.AsSpan(uOff[orig], len).CopyTo(valBlob.AsSpan(wp));
                wp += len;
            }
            valOffs[u] = wp;

            b.KStart.Add(nRaw);
            int nKDocs = b.KDocs.Count;
            var kStart = new int[nKDocs + 1];
            var kVals = new int[nRaw];
            int kvLen = 0;
            var per = new List<int>(16);
            var bKStart = CollectionsMarshal.AsSpan(b.KStart);
            for (int i = 0; i < nKDocs; i++)
            {
                int a = bKStart[i], e = bKStart[i + 1];
                if (e - a == 1)
                {
                    kVals[kvLen++] = remap[rawIds[a]];
                }
                else
                {
                    per.Clear();
                    for (int j = a; j < e; j++) per.Add(remap[rawIds[j]]);
                    per.Sort();
                    for (int j = 0; j < per.Count; j++)
                        if (j == 0 || per[j] != per[j - 1]) kVals[kvLen++] = per[j];
                }
                kStart[i + 1] = kvLen;
            }
            if (kvLen != kVals.Length) Array.Resize(ref kVals, kvLen);

            f.ValBlob = valBlob;
            f.ValOffs = valOffs;
            f.NumValues = u;
            f.KDocs = b.KDocs.ToArray();
            f.KStart = kStart;
            f.KVals = kVals;
            // Inverted lists: counting sort by value, docs stay ascending.
            var vStart = new int[u + 1];
            for (int i = 0; i < kvLen; i++) vStart[kVals[i] + 1]++;
            for (int v = 0; v < u; v++) vStart[v + 1] += vStart[v];
            var fill = (int[])vStart.Clone();
            var vDocs = new int[kvLen];
            var kDocsArr = f.KDocs;
            for (int i = 0; i < nKDocs; i++)
            {
                int d = kDocsArr[i];
                for (int j = kStart[i]; j < kStart[i + 1]; j++) vDocs[fill[kVals[j]]++] = d;
            }
            f.VStart = vStart;
            f.VDocs = vDocs;
        }
        if (b.NDocs.Count > 0)
        {
            b.NStart.Add(b.Nums.Count);
            f.NDocs = b.NDocs.ToArray();
            f.NStart = b.NStart.ToArray();
            f.Nums = b.Nums.ToArray();
            int nn = f.Nums.Length;
            var pairs = new (double Val, int Doc)[nn];
            for (int i = 0; i < f.NDocs.Length; i++)
            {
                int d = f.NDocs[i];
                for (int j = f.NStart[i]; j < f.NStart[i + 1]; j++) pairs[j] = (f.Nums[j], d);
            }
            Array.Sort(pairs);
            var sNums = new double[nn];
            var sDocs = new int[nn];
            for (int i = 0; i < nn; i++)
            {
                sNums[i] = pairs[i].Val;
                sDocs[i] = pairs[i].Doc;
            }
            f.SortedNums = sNums;
            f.SortedDocs = sDocs;
        }
        return f;
    }

    static readonly (string, string?, double)[] None = [];

    /// <summary>{"field": value | [values]} -&gt; (field, keyword or null, number). Bad values are skipped.</summary>
    public static (string F, string? S, double N)[] Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return None;
        var res = new List<(string, string?, double)>();
        ParseInto(Encoding.UTF8.GetBytes(json), res);
        return res.Count == 0 ? None : res.ToArray();
    }

    static void ParseInto(ReadOnlySpan<byte> utf8, List<(string, string?, double)> res)
    {
        var r = new Utf8JsonReader(utf8);
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            string field = r.GetString()!;
            r.Read();
            if (r.TokenType == JsonTokenType.StartArray)
            {
                while (r.Read() && r.TokenType != JsonTokenType.EndArray) Value(ref r, field, res);
            }
            else Value(ref r, field, res);
        }
    }

    static void Value(ref Utf8JsonReader r, string field, List<(string, string?, double)> res)
    {
        switch (r.TokenType)
        {
            case JsonTokenType.String:
                string s = r.GetString()!.Trim();
                if (s.Length > 0) res.Add((field, s, 0));
                break;
            case JsonTokenType.Number:
                double n = r.GetDouble();
                if (double.IsFinite(n)) res.Add((field, null, n));
                break;
            case JsonTokenType.True:
                res.Add((field, "true", 0));
                break;
            case JsonTokenType.False:
                res.Add((field, "false", 0));
                break;
            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                r.Skip();
                break;
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Queries

/// <summary>Keeps documents with any of <see cref="Values"/> in a field, or a number in its range. Get one with <see cref="FacetQuery.Filter"/>.</summary>
public sealed class FacetFilter
{
    /// <summary>The field filtered on.</summary>
    public string Field = "";
    /// <summary>Keyword values, any of which passes.</summary>
    public List<string> Values = new();
    /// <summary>Number range (inclusive), also OR-ed with the values.</summary>
    public bool HasRange;
    /// <summary>The range's ends, inclusive, used when <see cref="HasRange"/> is set. Default: no bound.</summary>
    public double Min = double.NegativeInfinity, Max = double.PositiveInfinity;
    /// <summary>
    /// Instead of Field and Values: docs with any of these fields' values pass (one filter over several fields;
    /// Field is then only its name). Internal: categoryMatch's "in any named category".
    /// </summary>
    internal List<FacetFilter>? AnyOf;
    /// <summary>Optional cached per-segment doc membership mask (nonzero = matches). Internal: categoryMatch accessory exclusion.</summary>
    internal Func<Segment, byte[]?>? DocMask;
    /// <summary>When true, invert this filter: documents NOT matching the values/range pass (excluded from hits and facet counts).</summary>
    public bool Negate;
}

/// <summary>Asks a search to count a field's values: keyword counts, or for numbers min, max and buckets.</summary>
public sealed class FacetRequest
{
    /// <summary>The field to count.</summary>
    public string Field = "";
    /// <summary>Keyword values returned (highest counts).</summary>
    public int Size = 10;
    /// <summary>Number bucket width; 0 = picked from the data.</summary>
    public double Interval;
}

/// <summary>The filters and counts for one search (<see cref="SearchOptions.Facets"/>).</summary>
public sealed class FacetQuery
{
    /// <summary>One per field: at most MaxFilterFields fields.</summary>
    public List<FacetFilter> Filters = new();
    /// <summary>The fields to count, in the order they come back in <see cref="FacetResult.Counts"/>.</summary>
    public List<FacetRequest> Requests = new();
    /// <summary>Also count, for every field, how many matching docs have it.</summary>
    public bool Fields;
    /// <summary>The most fields one query can filter on.</summary>
    public const int MaxFilterFields = 8;
    /// <summary>
    /// Conditional facets: when Value is the top value of Field and at least half the matching docs
    /// with Field have it, Requests are counted too (same docs, same request). Lets a client ask for
    /// the fields that matter for whatever most results turn out to be, without a second request.
    /// </summary>
    public List<(string Field, string Value, List<FacetRequest> Requests)> Then = new();

    /// <summary>
    /// From request parameters (each may repeat):
    ///   filter=field:value     keep docs with this value (values of one field OR together)
    ///   range=field:min..max   keep docs with a number in [min, max]; either end may be left out
    ///   facets=f1,f2:50        count these fields (f2: 50 values)      facetSize=N   values per field (default 10)
    ///   interval=field:width   number bucket width     fields=1      which fields the matches have
    ///   then=field:value=&gt;f1,f2:50   when value leads field (half or more of its docs), count f1, f2 too
    /// Returns null when none is given.
    /// </summary>
    public static FacetQuery? Parse(Func<string, IEnumerable<string>> get)
    {
        var q = new FacetQuery();
        foreach (var s in get("filter"))
        {
            int i = s.IndexOf(':');
            if (i <= 0) throw new ArgumentException($"filter \"{s}\": expected field:value");
            q.Filter(s[..i]).Values.Add(s[(i + 1)..]);
        }
        foreach (var s in get("range"))
        {
            int i = s.IndexOf(':'), j = s.IndexOf("..", StringComparison.Ordinal);
            if (i <= 0 || j < i) throw new ArgumentException($"range \"{s}\": expected field:min..max");
            var f = q.Filter(s[..i]);
            string lo = s[(i + 1)..j], hi = s[(j + 2)..];
            f.HasRange = true;
            f.Min = lo.Length == 0 ? double.NegativeInfinity : Num(lo, s);
            f.Max = hi.Length == 0 ? double.PositiveInfinity : Num(hi, s);
        }
        foreach (var s in get("exclude"))
        {
            int i = s.IndexOf(':');
            if (i <= 0) throw new ArgumentException($"exclude \"{s}\": expected field:value");
            q.Exclude(s[..i]).Values.Add(s[(i + 1)..]);
        }
        foreach (var s in get("excludeRange"))
        {
            int i = s.IndexOf(':'), j = s.IndexOf("..", StringComparison.Ordinal);
            if (i <= 0 || j < i) throw new ArgumentException($"excludeRange \"{s}\": expected field:min..max");
            var f = q.Exclude(s[..i]);
            string lo = s[(i + 1)..j], hi = s[(j + 2)..];
            f.HasRange = true;
            f.Min = lo.Length == 0 ? double.NegativeInfinity : Num(lo, s);
            f.Max = hi.Length == 0 ? double.PositiveInfinity : Num(hi, s);
        }
        int size = 10;
        foreach (var s in get("facetSize")) size = Math.Clamp((int)Num(s, s), 1, 1000);
        void Items(string list, List<FacetRequest> into)
        {
            foreach (var item in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // "field" or "field:N" (N values for this field).
                string name = item;
                int n = size, c = item.LastIndexOf(':');
                if (c > 0 && int.TryParse(item[(c + 1)..], out int k))
                {
                    name = item[..c];
                    n = Math.Clamp(k, 1, 1000);
                }
                if (!into.Any(r => r.Field == name)) into.Add(new FacetRequest { Field = name, Size = n });
            }
        }
        foreach (var list in get("facets")) Items(list, q.Requests);
        foreach (var s in get("then"))
        {
            int i = s.IndexOf(':'), j = s.LastIndexOf("=>", StringComparison.Ordinal);
            if (i <= 0 || j < i) throw new ArgumentException($"then \"{s}\": expected field:value=>f1,f2");
            var reqs = new List<FacetRequest>();
            Items(s[(j + 2)..], reqs);
            if (reqs.Count > 0) q.Then.Add((s[..i], s[(i + 1)..j], reqs));
        }
        foreach (var s in get("interval"))
        {
            int i = s.LastIndexOf(':');
            if (i <= 0) throw new ArgumentException($"interval \"{s}\": expected field:width");
            double w = Num(s[(i + 1)..], s);
            if (!(w > 0)) throw new ArgumentException($"interval \"{s}\": width must be positive");
            foreach (var r in q.Requests) if (r.Field == s[..i]) r.Interval = w;
            foreach (var t in q.Then) foreach (var r in t.Requests) if (r.Field == s[..i]) r.Interval = w;
        }
        q.Fields = get("fields").Any(s => s == "1" || s == "true");
        return q.Active ? q : null;
    }

    static double Num(string s, string ctx) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            ? v : throw new ArgumentException($"\"{ctx}\": {s} is not a number");

    /// <summary>Whether the query counts anything (<see cref="Requests"/> or <see cref="Fields"/>).</summary>
    public bool Counting => Requests.Count > 0 || Fields;
    /// <summary>Whether the query filters or counts anything.</summary>
    public bool Active => Filters.Count > 0 || Counting;

    /// <summary>The positive filter on `field`, added if there is none yet. Throws <see cref="ArgumentException"/> past <see cref="MaxFilterFields"/> filters.</summary>
    public FacetFilter Filter(string field)
    {
        var f = Filters.Find(x => !x.Negate && x.Field == field);
        if (f == null)
        {
            if (Filters.Count >= MaxFilterFields) throw new ArgumentException($"at most {MaxFilterFields} filtered fields");
            Filters.Add(f = new FacetFilter { Field = field });
        }
        return f;
    }

    /// <summary>The negated (exclusion) filter on `field`, added if there is none yet. Documents matching its values/range are excluded.</summary>
    public FacetFilter Exclude(string field)
    {
        var f = Filters.Find(x => x.Negate && x.Field == field);
        if (f == null)
        {
            if (Filters.Count >= MaxFilterFields) throw new ArgumentException($"at most {MaxFilterFields} filtered fields");
            Filters.Add(f = new FacetFilter { Field = field, Negate = true });
        }
        return f;
    }

    /// <summary>Canonical form, for the result cache.</summary>
    public string Key()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var f in Filters.OrderBy(f => f.Field, StringComparer.Ordinal).ThenBy(f => f.Negate))
        {
            if (f.Negate) sb.Append('!');
            sb.Append(f.Field).Append('=');
            foreach (var v in f.Values.Order(StringComparer.Ordinal)) sb.Append(v).Append('\u0001');
            if (f.HasRange) sb.Append(f.Min).Append("..").Append(f.Max);
            sb.Append('\u0002');
        }
        sb.Append('|');
        foreach (var r in Requests) sb.Append(r.Field).Append(':').Append(r.Size).Append(':').Append(r.Interval).Append('\u0002');
        sb.Append(Fields ? "F" : "");
        foreach (var t in Then)
        {
            sb.Append((char)3).Append(t.Field).Append((char)1).Append(t.Value).Append((char)1);
            foreach (var r in t.Requests) sb.Append(r.Field).Append(':').Append(r.Size).Append(':').Append(r.Interval).Append((char)2);
        }
        return sb.ToString();
    }
}

/// <summary>The counts for one field in a search's matches.</summary>
public sealed class FacetCount
{
    /// <summary>The field counted.</summary>
    public string Field = "";
    /// <summary>Highest counts first (ties by value), plus any filtered value.</summary>
    public List<(string Value, int Count)> Values = new();
    /// <summary>Distinct values not listed, or -1 when they weren't counted.</summary>
    public int More;
    /// <summary>Matching docs with a keyword value / a number in this field.</summary>
    public int Docs, NumDocs;
    /// <summary>For numbers: the smallest and largest value in the matches, and the bucket width used.</summary>
    public double Min, Max, Interval;
    /// <summary>Where 98% of the numbers lie (1st to 99th percentile, to bucket starts): a view that skips outliers.</summary>
    public double Low, High;
    /// <summary>Number buckets [From, From + Interval), ascending.</summary>
    public List<(double From, int Count)> Buckets = new();
}

/// <summary>A search's facet counts (<see cref="SearchResult.Facets"/>).</summary>
public sealed class FacetResult
{
    /// <summary>One entry per counted field.</summary>
    public List<FacetCount> Counts = new();
    /// <summary>With FacetQuery.Fields: every field present in the matches, most common first.</summary>
    public List<(string Field, int Docs)> Fields = new();
}

/// <summary>Counts from one segment (per requested field: counts by the segment's value ids, numbers).</summary>
sealed class SegCounts
{
    /// <summary>Per request: value counts (pooled: only the first KLen entries count) and numbers (first NLen).</summary>
    public int[][] Keyword = [];
    public int[] KLen = [], KDocs = [];
    /// <summary>
    /// Per request, when counted sparsely: the value ids with a nonzero count (TLen of them), so
    /// readers can skip the rest of Keyword (all zeros); null when counted densely.
    /// </summary>
    public int[]?[] Touched = [];
    public int[] TLen = [];
    /// <summary>Per request: matched doc indices into FacetField.NDocs (pooled in Pool&lt;int&gt;), plus value count and range (allocated lazily when numeric fields appear).</summary>
    public int[]?[]? NIdx;
    public int[]? NIdxLen, NValCount;
    public double[]? NMin, NMax;
    public bool[]? NInts;
    public Dictionary<string, int>? Fields;
    /// <summary>
    /// Per request, when left for top-k counting (FacetRun.TopByBits): the docs that count, one bit
    /// each (pooled; shared by the requests deferred in this segment), and how many there are (lazy).
    /// </summary>
    public ulong[]?[]? Bits;
    public int[]? BitsN;

    public int[]? TouchedOf(int r) => r < Touched.Length ? Touched[r] : null;
    public ulong[]? BitsOf(int r) => Bits != null && r < Bits.Length ? Bits[r] : null;
    public int NValCountOf(int r) => NValCount != null ? NValCount[r] : 0;

    public void EnsureNumbers(int nr)
    {
        if (Volatile.Read(ref NIdx) != null) return;
        lock (this)
        {
            if (NIdx != null) return;
            NIdxLen = new int[nr];
            NValCount = new int[nr];
            NMin = new double[nr];
            NMax = new double[nr];
            NInts = new bool[nr];
            Volatile.Write(ref NIdx, new int[]?[nr]); // publish last so readers see all arrays initialized
        }
    }

    public void EnsureBits(int nr)
    {
        if (Bits != null) return;
        Bits = new ulong[]?[nr];
        BitsN = new int[nr];
    }
}

/// <summary>
/// One query's facet state: per segment the docs passing each filter (one bit per filtered field),
/// and from that two exclusion arrays the scoring kernels use exactly like deletions:
///   ExclRank: deleted, or fails any filter (not a result).
///   ExclCount: deleted, or fails two or more filtered fields (can't count toward any field).
/// </summary>
sealed class FacetRun : IDisposable
{
    public readonly FacetQuery Q;
    readonly Segment[] segs;
    readonly byte full;
    /// <summary>Per segment; null without filters.</summary>
    readonly byte[]?[] mask, rank, count;
    readonly List<byte[]> rented = new();
    readonly List<int[]> rentedInts = new();

    readonly FacetGlobals? globals;
    public FacetGlobals? Globals => globals;

    /// <summary>Per request: the field's global ids when its top values can be found without counting every value (see TopByBits).</summary>
    readonly GlobalValues?[] topGv;

    /// <summary>DOCSEARCH_NOTOPFACETS=1: always count every value (for A/B runs and exactness checks; tests switch it).</summary>
    internal static bool TopOff = Tuning.Get("DOCSEARCH_NOTOPFACETS") == "1";

    public FacetRun(FacetQuery q, Segment[] segs, FacetGlobals? globals = null)
    {
        Q = q;
        this.globals = globals;
        this.segs = segs;
        int nf = q.Filters.Count;
        topGv = new GlobalValues?[q.Requests.Count];
        // Unfiltered only: every match counts for every field (filters make per-field doc sets).
        if (nf == 0 && q.Counting && !TopOff && globals != null)
            for (int r = 0; r < q.Requests.Count; r++)
                if (q.Requests[r].Size > 0) topGv[r] = globals.Get(q.Requests[r].Field, segs);
        full = (byte)((1 << nf) - 1);
        mask = new byte[]?[segs.Length];
        rank = new byte[]?[segs.Length];
        count = new byte[]?[segs.Length];
        if (nf == 0) return;
        for (int si = 0; si < segs.Length; si++) BuildSegment(si);
    }

    /// <summary>Each segment's counted docs (pooled), kept so then-rules can count more fields over them.</summary>
    (int[] Docs, int N)?[] kept = [];
    /// <summary>Set once a counting pass kept every segment's docs.</summary>
    public bool KeptAll;

    public void ClearKept()
    {
        foreach (var k in kept) if (k is { } x) Pool<int>.Shared.Return(x.Docs);
        kept = new (int[] Docs, int N)?[segs.Length];
        KeptAll = false;
    }

    /// <summary>Takes ownership of `docs` (from Pool&lt;int&gt;.Shared).</summary>
    public void Keep(int si, int[] docs, int n) => kept[si] = (docs, n);

    public (int[] Docs, int N)? Kept(int si) => kept[si];

    public bool Filtered => Q.Filters.Count > 0;
    public bool Counting => Q.Counting;

    byte[] Rent(int n)
    {
        var a = Pool<byte>.Shared.Rent(Math.Max(n, 1));
        rented.Add(a);
        return a;
    }

    /// <summary>Pooled until Dispose (counts live until Finish has read them). Not cleared.</summary>
    int[] RentInts(int n)
    {
        var a = Pool<int>.Shared.Rent(Math.Max(n, 1));
        lock (rentedInts) rentedInts.Add(a);
        return a;
    }

    /// <summary>Count sparsely when the matches carry fewer than 1/SparseDiv as many values as the field has.</summary>
    static readonly int SparseDiv = int.TryParse(Tuning.Get("DOCSEARCH_SPARSE_DIV"), out int sd) ? sd : 4;

    /// <summary>Sparse counts in use: returned to ZeroInts (zeroing just the touched entries) on Dispose.</summary>
    readonly List<(int[] Counts, int[] Touched, int N)> zeroed = new();

    readonly List<ulong[]> rentedBits = new();

    public void Dispose()
    {
        foreach (var a in rentedBits) Pool<ulong>.Shared.Return(a);
        rentedBits.Clear();
        ClearKept();
        foreach (var (a, t, n) in zeroed) ZeroInts.Return(a, t, n);
        zeroed.Clear();
        foreach (var a in rented) Pool<byte>.Shared.Return(a);
        rented.Clear();
        foreach (var a in rentedInts) Pool<int>.Shared.Return(a);
        rentedInts.Clear();
    }

    void BuildSegment(int si)
    {
        var seg = segs[si];
        int n = seg.NumDocs;
        // Fast path: 1+ negated DocMask filters without facet counting (e.g. -term exclusion and/or categoryMatch non-accessory).
        // SIMD-ORs all masks (and seg.Deleted when present) directly into rank[si] with no intermediate bitmask pass.
        if (!Counting && Q.Filters.Count > 0)
        {
            bool allNegMask = true;
            for (int k = 0; k < Q.Filters.Count; k++)
                if (Q.Filters[k].DocMask == null || !Q.Filters[k].Negate) { allNegMask = false; break; }
            if (allNegMask)
            {
                byte[]? first = null;
                byte[]? r = null;
                for (int k = 0; k < Q.Filters.Count; k++)
                {
                    var dm = Q.Filters[k].DocMask!(seg);
                    if (dm == null) continue;
                    if (first == null) { first = dm; continue; }
                    if (r == null)
                    {
                        r = Rent(n);
                        int i = 0;
                        if (Vector.IsHardwareAccelerated)
                            for (; i + Vector<byte>.Count <= n; i += Vector<byte>.Count)
                                (new Vector<byte>(first, i) | new Vector<byte>(dm, i)).CopyTo(r, i);
                        for (; i < n; i++) r[i] = (byte)(first[i] | dm[i]);
                    }
                    else
                    {
                        int i = 0;
                        if (Vector.IsHardwareAccelerated)
                            for (; i + Vector<byte>.Count <= n; i += Vector<byte>.Count)
                                (new Vector<byte>(r, i) | new Vector<byte>(dm, i)).CopyTo(r, i);
                        for (; i < n; i++) r[i] |= dm[i];
                    }
                }
                if (first == null)
                {
                    rank[si] = seg.Deleted;
                    return;
                }
                if (seg.NumDeleted == 0)
                {
                    rank[si] = r ?? first;
                    return;
                }
                if (r == null)
                {
                    r = Rent(n);
                    int i = 0;
                    if (Vector.IsHardwareAccelerated)
                        for (; i + Vector<byte>.Count <= n; i += Vector<byte>.Count)
                            (new Vector<byte>(first, i) | new Vector<byte>(seg.Deleted, i)).CopyTo(r, i);
                    for (; i < n; i++) r[i] = (byte)(first[i] | seg.Deleted[i]);
                }
                else
                {
                    int i = 0;
                    if (Vector.IsHardwareAccelerated)
                        for (; i + Vector<byte>.Count <= n; i += Vector<byte>.Count)
                            (new Vector<byte>(r, i) | new Vector<byte>(seg.Deleted, i)).CopyTo(r, i);
                    for (; i < n; i++) r[i] |= seg.Deleted[i];
                }
                rank[si] = r;
                return;
            }
        }
        var fx = seg.Facets;
        var m = Rent(n);
        Array.Clear(m, 0, n);
        for (int k = 0; k < Q.Filters.Count; k++)
        {
            byte bit = (byte)(1 << k);
            var qf = Q.Filters[k];
            if (qf.DocMask != null)
            {
                if (qf.DocMask(seg) is { } dm)
                    for (int d = 0; d < n; d++) if (dm[d] != 0) m[d] |= bit;
            }
            else foreach (var flt in qf.AnyOf ?? [qf])
            {
                // A column of the field's name answers the range in place of the docs' own numbers.
                var col = flt.HasRange ? seg.ColumnDef(flt.Field) : null;
                bool ranged = col != null;
                if (col != null)
                {
                    var (cn, cd) = seg.ColumnValues(col).Sorted();
                    int lo = LowerBound(cn, flt.Min, false), hi = LowerBound(cn, flt.Max, true);
                    foreach (int d in cd.AsSpan(lo, Math.Max(0, hi - lo))) m[d] |= bit;
                }
                if (!fx.Fields.TryGetValue(flt.Field, out var f)) continue;
                foreach (var v in flt.Values)
                {
                    int id = f.ValueId(v);
                    if (id < 0) continue;
                    var vStart = f.VStart;
                    foreach (int d in f.VDocs[vStart[id]..vStart[id + 1]]) m[d] |= bit;
                }
                if (flt.HasRange && !ranged)
                {
                    var sorted = f.SortedNums;
                    int lo = LowerBound(sorted, flt.Min, false), hi = LowerBound(sorted, flt.Max, true);
                    foreach (int d in f.SortedDocs[lo..hi]) m[d] |= bit;
                }
            }
            if (qf.Negate)
                for (int d = 0; d < n; d++) m[d] ^= bit;
        }
        mask[si] = m;
        rank[si] = Rent(n);
        // One filtered field: failing it means failing nothing else, so only deletions exclude.
        count[si] = !Counting ? null : Q.Filters.Count == 1 ? seg.Deleted : Rent(n);
        Exclusions(m, full, seg.Deleted, n, rank[si]!, Q.Filters.Count > 1 ? count[si] : null);
    }

    /// <summary>First index with a[i] &gt;= x (or &gt; x when after).</summary>
    static int LowerBound(ReadOnlySpan<double> a, double x, bool after)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid] < x || (after && a[mid] == x)) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>rank = deleted | (failed != 0); count = deleted | (two or more failed bits). Vectorized.</summary>
    static void Exclusions(byte[] mask, byte full, byte[] deleted, int n, byte[] rank, byte[]? count)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var vf = new Vector<byte>(full);
            for (; i + Vector<byte>.Count <= n; i += Vector<byte>.Count)
            {
                var del = new Vector<byte>(deleted, i);
                var x = Vector.AndNot(vf, new Vector<byte>(mask, i));
                (Vector.OnesComplement(Vector.Equals(x, Vector<byte>.Zero)) | del).CopyTo(rank, i);
                if (count != null)
                {
                    var y = x & (x - Vector<byte>.One);
                    (Vector.OnesComplement(Vector.Equals(y, Vector<byte>.Zero)) | del).CopyTo(count, i);
                }
            }
        }
        for (; i < n; i++)
        {
            int x = full & ~mask[i];
            rank[i] = (byte)(x != 0 || deleted[i] != 0 ? 1 : 0);
            if (count != null) count[i] = (byte)((x & (x - 1)) != 0 || deleted[i] != 0 ? 1 : 0);
        }
    }

    /// <summary>Docs to skip: for ranking (any failed filter), or for counting (two or more failed fields).</summary>
    public byte[] Excl(int si, bool counting) => (counting ? count[si] : rank[si]) ?? segs[si].Deleted;


    // --- counting -----------------------------------------------------------------------------

    /// <summary>
    /// Count the facets of one segment's matching docs (ascending; any doc failing at most one filter).
    /// A doc counts toward a field if it passes every filter, or fails only that field's.
    /// </summary>
    public SegCounts CountSegment(int si, int[] docsArr, int nDocs)
    {
        ReadOnlySpan<int> docs = docsArr.AsSpan(0, nDocs);
        var seg = segs[si];
        var fx = seg.Facets;
        var m = mask[si];
        int nr = Q.Requests.Count;
        var res = new SegCounts
        {
            Keyword = new int[nr][],
            KLen = new int[nr],
            KDocs = new int[nr],
            Touched = new int[]?[nr],
            TLen = new int[nr],
        };
        ulong[]? segBits = null;
        // Each field counts only its own docs: those passing every filter, or (for a filtered field)
        // failing just its own. One list per distinct case (usually one or two), each with a per-doc
        // mark when long, so a field is one pass over its own docs with no per-doc filter checks.
        var lists = new List<(byte Ok, int[]? Docs, int N, byte[]? Mark)>();
        int[]? scratch = null;
        try
        {
            // Which docs count for each field (built here, in order, since lists are shared).
            var fieldOf = new FacetField?[nr];
            var listOf = new int[nr];
            long work = 0;
            bool anyNumbers = false;
            for (int r = 0; r < nr; r++)
            {
                res.Keyword[r] = [];
                if (!fx.Fields.TryGetValue(Q.Requests[r].Field, out var f)) continue;
                // Many matches, a field with global ids: mark the docs and leave the counting to Finish,
                // which counts only the values that can still make the top (TopByBits).
                if (topGv[r] is { } tg && m == null && f.NumNumberDocs == 0 && (long)docs.Length * TopMinShare >= seg.NumDocs &&
                    tg.PartOf(f) >= 0)
                {
                    if (segBits == null)
                    {
                        int words = (seg.NumDocs + 63) >> 6;
                        segBits = Pool<ulong>.Shared.Rent(words);
                        lock (rentedBits) rentedBits.Add(segBits);
                        Array.Clear(segBits, 0, words);
                        foreach (int d in docs) segBits[d >> 6] |= 1UL << d;
                    }
                    res.EnsureBits(nr);
                    res.Bits![r] = segBits;
                    res.BitsN![r] = docs.Length;
                    var has = HasField(f, seg.NumDocs);
                    int kd = 0;
                    for (int w = 0; w < has.Length; w++) kd += BitOperations.PopCount(segBits[w] & has[w]);
                    res.KDocs[r] = kd;
                    continue;
                }
                if (f.NumNumberDocs > 0) anyNumbers = true;
                int k = FindFilterIndex(Q.Filters, f.Name);
                fieldOf[r] = f;
                listOf[r] = Eligible(lists, docs, m, full, k >= 0 ? (byte)(full & ~(1 << k)) : full, seg.NumDocs);
                work += lists[listOf[r]].N;
            }
            if (anyNumbers) res.EnsureNumbers(nr);
            // Fields are independent: count them on several cores when there is enough to count.
            if (work >= 100_000 && SearchIndex.FewSearching(8))
            {
                Parallel.For(0, nr, Threads.Options(), r =>
                {
                    if (fieldOf[r] is not { } f) return;
                    var el = lists[listOf[r]];
                    int[]? sc = null;
                    try
                    {
                        CountField(f, el.Docs != null ? el.Docs.AsSpan(0, el.N) : docsArr.AsSpan(0, nDocs), el.Mark, seg.NumDocs, ref sc, res, r);
                    }
                    finally
                    {
                        if (sc != null) Pool<int>.Shared.Return(sc);
                    }
                });
            }
            else
                for (int r = 0; r < nr; r++)
                {
                    if (fieldOf[r] is not { } f) continue;
                    var el = lists[listOf[r]];
                    CountField(f, el.Docs != null ? el.Docs.AsSpan(0, el.N) : docs, el.Mark, seg.NumDocs, ref scratch, res, r);
                }
            if (Q.Fields)
            {
                var el = lists[Eligible(lists, docs, m, full, full, seg.NumDocs)];
                var per = new int[fx.FieldList.Length];
                ReadOnlySpan<int> dfStart = fx.DocFieldStart, dfs = fx.DocFields;
                foreach (int d in el.Docs != null ? el.Docs.AsSpan(0, el.N) : docs)
                    foreach (int id in dfs[dfStart[d]..dfStart[d + 1]]) per[id]++;
                res.Fields = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < per.Length; i++)
                    if (per[i] > 0 && !fx.FieldList[i].Name.StartsWith('_')) res.Fields[fx.FieldList[i].Name] = per[i];
            }
        }
        finally
        {
            if (scratch != null) Pool<int>.Shared.Return(scratch);
            foreach (var el in lists)
            {
                if (el.Docs != null) Pool<int>.Shared.Return(el.Docs);
                if (el.Mark != null) Pool<byte>.Shared.Return(el.Mark);
            }
        }
        return res;
    }

    /// <summary>A segment defers a field to TopByBits when at least 1/TopMinShare of its docs match.</summary>
    const int TopMinShare = 8;
    /// <summary>TopByBits counts only when the matches are at least this many docs (fewer: counting them all is cheap).</summary>
    internal static int TopMinDocs = int.TryParse(Tuning.Get("DOCSEARCH_TOP_MIN_DOCS"), out int tmd) ? tmd : 20_000;
    /// <summary>TopByBits gives up (and counts every value) once it has read this many times the postings a full count would.</summary>
    static readonly double TopBudget = double.TryParse(Tuning.Get("DOCSEARCH_TOP_BUDGET"), System.Globalization.CultureInfo.InvariantCulture, out double tb) ? tb : 2;

    /// <summary>Rank indexes of a field's keyword docs and number docs (built on first use).</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FacetField, DocRank> kRank = new(), nRank = new();

    static DocRank KRank(FacetField f, int numDocs) => kRank.GetValue(f, f => new DocRank(f.KDocs, numDocs));
    static DocRank NRank(FacetField f, int numDocs) => nRank.GetValue(f, f => new DocRank(f.NDocs, numDocs));

    /// <summary>One bit per doc of the segment: has the field (keyword values).</summary>
    static ulong[] HasField(FacetField f, int numDocs) => KRank(f, numDocs).Bits;

    /// <summary>
    /// The top values of a field without counting every value: visit values by their total doc count
    /// (most first) and count each one exactly on the matches' bitsets (its doc list against one bit per
    /// doc, per segment); stop once the next value's total can't reach the k-th count so far. Exact:
    /// a value's count never exceeds its total (plus what the fully counted segments add, at most U).
    /// Categories: 16M values over 92 segments, of which a common-word query visits a few hundred.
    /// False (nothing set) when it would read more than a full count: the caller then counts.
    /// </summary>
    bool TopByBits(GlobalValues gv, FacetRequest req, SegCounts?[] perSeg, int r, FacetCount fc)
    {
        // Segments that deferred (bits) and those that counted every value (small, or not mapped).
        var bitSegs = new List<int>();
        long matches = 0, fullCost = 0;
        int u = 0;
        for (int si = 0; si < segs.Length; si++)
        {
            var sc = perSeg[si];
            if (sc == null) continue;
            if (sc.BitsOf(r) != null)
            {
                bitSegs.Add(si);
                matches += sc.BitsN![r];
                var f = segs[si].Facets.Fields[req.Field];
                fullCost += f.NumValues + (long)sc.KDocs[r] * f.KVals.Length / Math.Max(1, f.NumKeywordDocs);
            }
            // Counted in full: a mapped segment's docs are already in each value's total (Df); an
            // unmapped one's aren't, so they add to every bound.
            else if (sc.KLen[r] > 0 && gv.PartOf(segs[si].Facets.Fields[req.Field]) < 0) u += sc.KDocs[r];
        }
        if (matches < TopMinDocs) return false;
        var rk = gv.Ranked();
        int np = gv.Parts.Length;
        var partOf = new int[segs.Length];
        foreach (int si in bitSegs) partOf[si] = gv.PartOf(segs[si].Facets.Fields[req.Field]);

        // Exact counts from the fully counted segments: a mapped one's are read per visited value
        // (its local id from the ranking); unmapped ones (few values) go to a dictionary by global id or,
        // for values no mapped segment has, by value.
        var counted = new List<(int[] Counts, int P)>();
        IntCountMap? known = null;
        Dictionary<string, int>? extra = null;
        try
        {
        for (int si = 0; si < segs.Length; si++)
        {
            var sc = perSeg[si];
            if (sc == null || sc.BitsOf(r) != null || sc.KLen[r] == 0) continue;
            var field = segs[si].Facets.Fields[req.Field];
            var counts = sc.Keyword[r];
            var tch = sc.TouchedOf(r);
            int p = gv.PartOf(field);
            if (p >= 0)
            {
                if (tch != null)
                {
                    if (known == null) { known = mergeMap ?? new IntCountMap(); mergeMap = null; known.Reset(); }
                    var map = gv.Map[p];
                    for (int i = 0, nt = sc.TLen[r]; i < nt; i++) known.Add(map[tch[i]], counts[i]);
                }
                else counted.Add((counts, p));
                continue;
            }
            int nt2 = tch != null ? sc.TLen[r] : sc.KLen[r];
            if (known == null) { known = mergeMap ?? new IntCountMap(); mergeMap = null; known.Reset(); }
            var kn = known;
            void Add(int g, int c) => kn.Add(g, c);
            AddUnmapped(gv, field, counts, tch, nt2, Add, ref extra);
        }

        // The best k so far, best first: (count, global id or -1 with the value).
        int k = req.Size;
        var top = new List<(int C, int G, string? S)>(k + 1);
        int Cmp((int C, int G, string? S) a, (int C, int G, string? S) b)
        {
            if (a.C != b.C) return b.C.CompareTo(a.C);
            if (a.G >= 0 && b.G >= 0) return a.G.CompareTo(b.G);
            return CodePointOrder.Instance.Compare(a.S ?? gv.Value(a.G), b.S ?? gv.Value(b.G));
        }
        void Offer((int C, int G, string? S) x)
        {
            if (x.C <= 0 || (top.Count == k && Cmp(x, top[^1]) >= 0)) return;
            int at = top.Count;
            while (at > 0 && Cmp(x, top[at - 1]) < 0) at--;
            top.Insert(at, x);
            if (top.Count > k) top.RemoveAt(k);
        }
        if (extra != null) foreach (var (s, c) in extra) Offer((c, -1, s));

        long budget = (long)(fullCost * TopBudget);
        int m = rk.Order.Length, batch = 32;
        var batchCounts = Pool<int>.Shared.Rent(1024);
        try
        {
        for (int i = 0; ;)
        {
            int kth = top.Count == k ? top[^1].C : 0;
            if (i == m)
            {
                // Every value visited, or the rest can't make it.
                if (m == gv.Count || (kth > 0 && rk.DfAfter + u < kth)) break;
                return false;
            }
            if (kth > 0 && rk.Df[i] + u < kth) break;
            // What the rest can cost at most: the values whose totals still reach the k-th count. More
            // than counting everything (or past the ranked list): count everything, having read little.
            if (i > 0)
            {
                int stop = kth > 0 ? FirstBelow(rk.Df, i, kth - u) : m;
                if ((stop == m && m < gv.Count) || rk.Read[stop] - rk.Read[i] > budget)
                {
                    if (SearchIndex.Trace) Console.WriteLine($"      top {req.Field}: declined at value {i} (kth {kth}, rest {rk.Read[stop] - rk.Read[i]:N0} > budget {budget:N0}), matches {matches:N0}");
                    return false;
                }
            }
            int end = Math.Min(m, i + batch);
            Array.Clear(batchCounts, 0, end - i);
            int i0 = i;
            Parallel.ForEach(bitSegs, SplitOptions(), si =>
            {
                var bits = perSeg[si]!.Bits![r]!;
                var f = segs[si].Facets.Fields[req.Field];
                ReadOnlySpan<int> vs = f.VStart, vd = f.VDocs;
                int p = partOf[si];
                for (int j = i0; j < end; j++)
                {
                    int l = rk.Local[j * np + p];
                    if (l < 0) continue;
                    int c = CountBits(vd[vs[l]..vs[l + 1]], bits);
                    if (c != 0) Interlocked.Add(ref batchCounts[j - i0], c);
                }
            });
            for (int j = i0; j < end; j++)
            {
                int g = rk.Order[j], c = batchCounts[j - i0] + (known != null ? known.Get(g) : 0);
                foreach (var (counts, p) in counted)
                    if (rk.Local[j * np + p] is int l and >= 0) c += counts[l];
                Offer((c, g, null));
            }
            i = end;
            batch = Math.Min(batch * 2, 1024);
        }
        }
        finally
        {
            Pool<int>.Shared.Return(batchCounts);
        }
        fc.Values = top.Select(x => (x.S ?? gv.Value(x.G), x.C)).ToList();
        fc.More = -1; // not counted: rarer values were never visited
        if (SearchIndex.Trace) Console.WriteLine($"      top {req.Field}: {matches:N0} matches, {fc.Values.Count} values (budget {budget:N0}) over {bitSegs.Count} segments");
        return true;
        }
        finally
        {
            if (known != null) mergeMap = known;
        }
    }

    /// <summary>First index &gt;= from with df[i] &lt; x (df descending), or df.Length.</summary>
    static int FirstBelow(int[] df, int from, int x)
    {
        int lo = from, hi = df.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (df[mid] >= x) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>Matches among `docs` (ascending), one bit per doc in `bits`.</summary>
    static int CountBits(ReadOnlySpan<int> docs, ulong[] bits)
    {
        int c = 0;
        ref ulong b0 = ref MemoryMarshal.GetArrayDataReference(bits);
        foreach (int d in docs) c += (int)((System.Runtime.CompilerServices.Unsafe.Add(ref b0, d >> 6) >> d) & 1);
        return c;
    }

    /// <summary>TopByBits declined: count the deferred segments' fields in full after all.</summary>
    void CountDeferred(SegCounts?[] perSeg, int r)
    {
        var f0 = Q.Requests[r].Field;
        Parallel.For(0, segs.Length, SplitOptions(), si =>
        {
            var sc = perSeg[si];
            if (sc?.BitsOf(r) is not { } bits) return;
            var seg = segs[si];
            var docs = Pool<int>.Shared.Rent(Math.Max(1, sc.BitsN![r]));
            int[]? scratch = null;
            int n = 0;
            for (int w = 0; w < (seg.NumDocs + 63) >> 6; w++)
                for (ulong x = bits[w]; x != 0; x &= x - 1) docs[n++] = (w << 6) + BitOperations.TrailingZeroCount(x);
            byte[]? mark = null;
            if ((long)n * 2 > seg.NumDocs)
            {
                mark = Pool<byte>.Shared.Rent(seg.NumDocs);
                Array.Clear(mark, 0, seg.NumDocs);
                foreach (int d in docs.AsSpan(0, n)) mark[d] = 1;
            }
            CountField(seg.Facets.Fields[f0], docs.AsSpan(0, n), mark, seg.NumDocs, ref scratch, sc, r);
            sc.Bits![r] = null;
            Pool<int>.Shared.Return(docs);
            if (scratch != null) Pool<int>.Shared.Return(scratch);
            if (mark != null) Pool<byte>.Shared.Return(mark);
        });
    }

    /// <summary>Index in `lists` of the docs counting for fields whose own filter bit is the one missing from `ok`.</summary>
    static int Eligible(List<(byte Ok, int[]? Docs, int N, byte[]? Mark)> lists, ReadOnlySpan<int> docs, byte[]? m,
        byte full, byte ok, int numDocs)
    {
        for (int i = 0; i < lists.Count; i++)
            if (lists[i].Ok == ok) return i;
        int[]? arr = null;
        int n = docs.Length;
        // Matches fail at most one filter; with one filter, all of them count for that filter's field.
        bool all = m == null || (ok != full && BitOperations.PopCount((uint)full) == 1);
        if (!all)
        {
            arr = Pool<int>.Shared.Rent(Math.Max(1, docs.Length));
            n = 0;
            foreach (int d in docs)
                if (m![d] == full || m[d] == ok) arr[n++] = d;
        }
        byte[]? mark = null;
        if ((long)n * 2 > numDocs)
        {
            mark = Pool<byte>.Shared.Rent(numDocs);
            Array.Clear(mark, 0, numDocs);
            foreach (int d in arr != null ? arr.AsSpan(0, n) : docs) mark[d] = 1;
        }
        lists.Add((ok, arr, n, mark));
        return lists.Count - 1;
    }

    /// <summary>Count one field over the docs that count for it (ascending; marked in inM when given).</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long[]> TraceField = new();
    void CountField(FacetField f, ReadOnlySpan<int> docs, byte[]? inM, int numDocs, ref int[]? scratch, SegCounts res, int r)
    {
        long tf0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int nv = f.NumValues;
        int[] counts;
        int kd = 0;
        int[]? touched = null;
        int tn = 0;
        ReadOnlySpan<int> kDocs = f.KDocs, kStart = f.KStart, kVals = f.KVals;
        if (f.NumKeywordDocs > 0 && inM != null && (long)docs.Length * 2 > numDocs)
        {
            // Most docs count: start from each value's doc count (its inverted list) and take away
            // the docs that don't count. Values are unique per doc, so this is exact.
            counts = RentInts(nv);
            ReadOnlySpan<int> vStart = f.VStart;
            for (int v = 0; v < nv; v++) counts[v] = vStart[v + 1] - vStart[v];
            kd = kDocs.Length;
            for (int j = 0; j < kDocs.Length; j++)
            {
                if (inM[kDocs[j]] != 0) continue;
                kd--;
                foreach (int v in kVals[kStart[j]..kStart[j + 1]]) counts[v]--;
            }
        }
        else if (f.NumKeywordDocs > 0)
        {
            if (scratch == null || scratch.Length < docs.Length)
            {
                if (scratch != null) Pool<int>.Shared.Return(scratch);
                scratch = Pool<int>.Shared.Rent(Math.Max(1, docs.Length));
            }
            int nb = Positions(docs, kDocs, f, false, numDocs, scratch);
            kd = nb;
            long occ = 0;
            for (int t = 0; t < nb; t++) occ += kStart[scratch[t] + 1] - kStart[scratch[t]];
            if (occ == 0)
            {
                counts = [];
            }
            else if (occ * SparseDiv < nv)
            {
                // Few values touched out of many (categories): store compact parallel (touched[..tn], counts[..tn])
                // instead of holding a multi-MB ZeroInts array across all segments until Dispose (saves ~180 MB/search
                // on 92-segment indexes under concurrency).
                if (occ <= 256)
                {
                    touched = RentInts((int)occ);
                    int n = 0;
                    for (int t = 0; t < nb; t++)
                    {
                        int j = scratch[t];
                        foreach (int v in kVals[kStart[j]..kStart[j + 1]]) touched[n++] = v;
                    }
                    Array.Sort(touched, 0, n);
                    counts = RentInts(n);
                    for (int i = 0; i < n;)
                    {
                        int v = touched[i], e = i + 1;
                        while (e < n && touched[e] == v) e++;
                        touched[tn] = v;
                        counts[tn++] = e - i;
                        i = e;
                    }
                }
                else
                {
                    var tmp = ZeroInts.Rent(nv);
                    touched = RentInts((int)occ);
                    for (int t = 0; t < nb; t++)
                    {
                        int j = scratch[t];
                        foreach (int v in kVals[kStart[j]..kStart[j + 1]])
                            if (tmp[v]++ == 0) touched[tn++] = v;
                    }
                    counts = RentInts(tn);
                    for (int i = 0; i < tn; i++)
                    {
                        int v = touched[i];
                        counts[i] = tmp[v];
                        tmp[v] = 0;
                    }
                    ZeroInts.ReturnClean(tmp);
                }
            }
            else if (nv >= 8192)
            {
                var tmp = Pool<int>.Shared.Rent(nv);
                Array.Clear(tmp, 0, nv);
                for (int t = 0; t < nb; t++)
                {
                    int j = scratch[t];
                    foreach (int v in kVals[kStart[j]..kStart[j + 1]]) tmp[v]++;
                }
                int nz = 0;
                for (int v = 0; v < nv; v++) if (tmp[v] != 0) nz++;
                if (nz * 3 < nv)
                {
                    touched = RentInts(nz);
                    counts = RentInts(nz);
                    for (int v = 0; v < nv; v++)
                    {
                        int c = tmp[v];
                        if (c != 0)
                        {
                            touched[tn] = v;
                            counts[tn++] = c;
                        }
                    }
                    Pool<int>.Shared.Return(tmp);
                }
                else
                {
                    counts = tmp;
                    lock (rentedInts) rentedInts.Add(tmp);
                }
            }
            else
            {
                counts = RentInts(nv);
                Array.Clear(counts, 0, nv);
                for (int t = 0; t < nb; t++)
                {
                    int j = scratch[t];
                    foreach (int v in kVals[kStart[j]..kStart[j + 1]]) counts[v]++;
                }
            }
        }
        else
        {
            counts = RentInts(nv);
            Array.Clear(counts, 0, nv);
        }
        if (SearchIndex.Trace)
        {
            var a = TraceField.GetOrAdd(f.Name, _ => new long[4]);
            Interlocked.Add(ref a[0], System.Diagnostics.Stopwatch.GetElapsedTime(tf0).Ticks);
            Interlocked.Add(ref a[1], docs.Length);
            Interlocked.Add(ref a[2], nv);
            Interlocked.Increment(ref a[3]);
        }
        res.Keyword[r] = counts;
        res.KLen[r] = counts.Length == 0 ? 0 : nv;
        res.KDocs[r] = kd;
        res.Touched[r] = touched;
        res.TLen[r] = tn;
        if (f.NumNumberDocs > 0)
        {
            ReadOnlySpan<int> nDocs = f.NDocs, nStart = f.NStart;
            ReadOnlySpan<double> fNums = f.Nums;
            var numBuf = Pool<int>.Shared.Rent(Math.Max(1, docs.Length));
            int nb = Positions(docs, nDocs, f, true, numDocs, numBuf);
            if (nb > 0)
            {
                int[] idx;
                if (nb * 4 < numBuf.Length)
                {
                    idx = RentInts(nb);
                    numBuf.AsSpan(0, nb).CopyTo(idx);
                    Pool<int>.Shared.Return(numBuf);
                }
                else
                {
                    idx = numBuf;
                    lock (rentedInts) rentedInts.Add(idx);
                }
                double min = double.PositiveInfinity, max = double.NegativeInfinity;
                bool ints = true;
                int nn = 0;
                if (f.NumNumbers == f.NumNumberDocs)
                {
                    nn = nb;
                    for (int t = 0; t < nb; t++)
                    {
                        double x = fNums[idx[t]];
                        if (x < min) min = x;
                        if (x > max) max = x;
                        if (ints && x != Math.Floor(x)) ints = false;
                    }
                }
                else
                {
                    for (int t = 0; t < nb; t++)
                    {
                        int j = idx[t];
                        foreach (double x in fNums[nStart[j]..nStart[j + 1]])
                        {
                            if (x < min) min = x;
                            if (x > max) max = x;
                            if (ints && x != Math.Floor(x)) ints = false;
                            nn++;
                        }
                    }
                }
                res.EnsureNumbers(Q.Requests.Count);
                res.NIdx![r] = idx;
                res.NIdxLen![r] = nb;
                res.NValCount![r] = nn;
                res.NMin![r] = min;
                res.NMax![r] = max;
                res.NInts![r] = ints;
            }
            else
            {
                Pool<int>.Shared.Return(numBuf);
            }
        }
    }

    /// <summary>
    /// Indices j of the field's docs (ascending) that are among the matches (ascending). Few matches:
    /// gallop through the field's docs; more: the field's rank index, one step per match (walking the
    /// field's docs instead cost a pass over most of the segment per field and segment).
    /// </summary>
    static int Positions(ReadOnlySpan<int> matched, ReadOnlySpan<int> fieldDocs, FacetField f, bool numbers, int numDocs, int[] outIdx) =>
        (long)matched.Length * 64 < fieldDocs.Length ? Intersect(matched, fieldDocs, outIdx)
        : (numbers ? NRank(f, numDocs) : KRank(f, numDocs)).Positions(matched, outIdx);

    /// <summary>
    /// Indices j into b (ascending) with b[j] in a; both sorted ascending. Gallops through the
    /// longer list, so the cost follows the shorter one.
    /// </summary>
    static int Intersect(ReadOnlySpan<int> a, ReadOnlySpan<int> b, int[] outIdx)
    {
        int n = 0;
        if (a.Length <= b.Length)
        {
            int j = 0;
            foreach (int x in a)
            {
                j = Gallop(b, j, x);
                if (j >= b.Length) break;
                if (b[j] == x) outIdx[n++] = j;
            }
        }
        else
        {
            int i = 0;
            for (int j = 0; j < b.Length; j++)
            {
                i = Gallop(a, i, b[j]);
                if (i >= a.Length) break;
                if (a[i] == b[j]) outIdx[n++] = j;
            }
        }
        return n;
    }

    static int Gallop(ReadOnlySpan<int> a, int i, int x)
    {
        if (i >= a.Length || a[i] >= x) return i;
        int lo = i, step = 1, hi = i + 1;
        while (hi < a.Length && a[hi] < x)
        {
            lo = hi;
            step <<= 1;
            hi = lo + step;
        }
        if (hi > a.Length) hi = a.Length;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid] < x) lo = mid;
            else hi = mid;
        }
        return hi;
    }

    /// <summary>Merge per-segment counts (null entries: segments with no matches).</summary>
    /// <summary>The k ids with the highest counts (&gt; 0), highest first, ties by lower id; `distinct` = ids with a count.</summary>
    /// <summary>
    /// Several segments, a field with global ids: counts add up by global id (unmapped segments'
    /// values found by binary search; values no mapped segment has go to a small dictionary), then
    /// the top values, exactly as the string merge would pick them.
    /// </summary>
    /// <summary>
    /// Generation-stamped open-addressed int -&gt; int count map reused per thread in MergeGlobal.
    /// Reset is O(1) (no Array.Clear over a grown bucket array between queries) and entries stay packed.
    /// </summary>
    sealed class IntCountMap
    {
        int[] table = new int[2048], gens = new int[2048];
        public int[] Keys = new int[1024];
        public int[] Vals = new int[1024];
        int gen = 1, mask = 2047, shift = 21;
        public int Count { get; private set; }

        public void Reset()
        {
            Count = 0;
            if (++gen == int.MaxValue)
            {
                Array.Clear(gens);
                gen = 1;
            }
        }

        public void Add(int key, int delta)
        {
            if (delta == 0) return;
            int h = (int)((uint)key * 0x9E3779B1u >> shift);
            while (gens[h] == gen)
            {
                int e = table[h];
                if (Keys[e] == key)
                {
                    Vals[e] += delta;
                    return;
                }
                h = (h + 1) & mask;
            }
            if (Count == Keys.Length)
            {
                Grow();
                Add(key, delta);
                return;
            }
            gens[h] = gen;
            table[h] = Count;
            Keys[Count] = key;
            Vals[Count++] = delta;
        }

        public int Get(int key)
        {
            int h = (int)((uint)key * 0x9E3779B1u >> shift);
            while (gens[h] == gen)
            {
                int e = table[h];
                if (Keys[e] == key) return Vals[e];
                h = (h + 1) & mask;
            }
            return 0;
        }

        void Grow()
        {
            int n = Count;
            Array.Resize(ref Keys, n * 2);
            Array.Resize(ref Vals, n * 2);
            int cap = n * 4;
            table = new int[cap];
            gens = new int[cap];
            mask = cap - 1;
            shift = 32 - BitOperations.Log2((uint)cap);
            gen = 1;
            for (int e = 0; e < n; e++)
            {
                int h = (int)((uint)Keys[e] * 0x9E3779B1u >> shift);
                while (gens[h] == gen) h = (h + 1) & mask;
                gens[h] = gen;
                table[h] = e;
            }
        }
    }

    [ThreadStatic] static IntCountMap? mergeMap;

    static void OfferTop(Span<(int Id, int C)> top, ref int cnt, int k, ref int minC, ref int minId, int id, int c)
    {
        if (cnt == k && (c < minC || (c == minC && id > minId))) return;
        int at = cnt;
        while (at > 0 && (top[at - 1].C < c || (top[at - 1].C == c && top[at - 1].Id > id))) at--;
        if (cnt < k) cnt++;
        for (int j = cnt - 1; j > at; j--) top[j] = top[j - 1];
        top[at] = (id, c);
        if (cnt == k) { minC = top[k - 1].C; minId = top[k - 1].Id; }
    }

    static List<(int Id, int C)> TopPairs(ReadOnlySpan<int> ids, ReadOnlySpan<int> counts, int k, out int distinct)
    {
        distinct = 0;
        if (k <= 0)
        {
            for (int i = 0; i < ids.Length; i++) if (counts[i] != 0) distinct++;
            return new List<(int, int)>(0);
        }
        if (k <= 64)
        {
            Span<(int Id, int C)> top = stackalloc (int, int)[k];
            int cnt = 0, minC = 0, minId = int.MaxValue;
            for (int i = 0; i < ids.Length; i++)
            {
                int c = counts[i];
                if (c == 0) continue;
                distinct++;
                if (cnt == k && (c < minC || (c == minC && ids[i] > minId))) continue;
                OfferTop(top, ref cnt, k, ref minC, ref minId, ids[i], c);
            }
            var res = new List<(int Id, int C)>(cnt);
            for (int i = 0; i < cnt; i++) res.Add(top[i]);
            return res;
        }
        var heap = new PriorityQueue<(int Id, int C), (int C, int NegId)>(k + 1);
        for (int i = 0; i < ids.Length; i++)
        {
            int c = counts[i];
            if (c == 0) continue;
            distinct++;
            int id = ids[i];
            var prio = (c, -id);
            if (heap.Count < k) heap.Enqueue((id, c), prio);
            else
            {
                var pk = heap.Peek();
                if (prio.CompareTo((pk.C, -pk.Id)) > 0) heap.EnqueueDequeue((id, c), prio);
            }
        }
        var list = new List<(int Id, int C)>(heap.Count);
        while (heap.Count > 0) list.Add(heap.Dequeue());
        list.Reverse();
        return list;
    }

    void MergeGlobal(GlobalValues gv, FacetRequest req, FacetFilter? flt, SegCounts?[] perSeg, int r, FacetCount fc)
    {
        // Sparse when every segment counted sparsely: then only the touched global ids are added,
        // ranked and (on Dispose) zeroed again.
        bool sparse = true;
        long touchedAll = 0, mappedValues = 0;
        for (int si = 0; si < segs.Length; si++)
        {
            var sc = perSeg[si];
            if (sc == null || sc.KLen[r] == 0) continue;
            if (sc.TouchedOf(r) == null) sparse = false;
            else touchedAll += sc.TLen[r];
            if (gv.PartOf(segs[si].Facets.Fields[req.Field]) >= 0) mappedValues += sc.KLen[r];
        }
        int[] gc;
        List<int> top;
        int distinct;
        Dictionary<string, int>? extra = null;
        long tmg = System.Diagnostics.Stopwatch.GetTimestamp();
        if (SearchIndex.Trace) Console.WriteLine($"      merge {req.Field}: sparse {sparse}, touched {touchedAll:N0}, mapped values {mappedValues:N0}");
        // Compact generation-stamped map merge when sparse and either very few touched values
        // or gv.Count is large (avoids renting a multi-MB ZeroInts[gv.Count] LOH array per search).
        if (sparse && touchedAll < ParallelSparseMin && touchedAll * 8 < gv.Count && (gv.Count > 262_144 || touchedAll < 256))
        {
            var gmap = mergeMap ?? new IntCountMap();
            mergeMap = null; // in use (a nested merge on this thread would make its own)
            gmap.Reset();
            void AddMap(int g, int c) => gmap.Add(g, c);
            for (int si = 0; si < segs.Length; si++)
            {
                var sc = perSeg[si];
                int nv = sc?.KLen[r] ?? 0;
                if (nv == 0) continue;
                var counts = sc!.Keyword[r];
                var tch = sc.TouchedOf(r)!;
                int nt = sc.TLen[r];
                var field = segs[si].Facets.Fields[req.Field];
                int p = gv.PartOf(field);
                if (p >= 0)
                {
                    var map = gv.Map[p];
                    for (int i = 0; i < nt; i++) gmap.Add(map[tch[i]], counts[i]);
                }
                else AddUnmapped(gv, field, counts, tch, nt, AddMap, ref extra);
            }
            var picked = TopPairs(gmap.Keys.AsSpan(0, gmap.Count), gmap.Vals.AsSpan(0, gmap.Count), req.Size, out int dist);
            var vals = new List<(string Value, int Count)>(picked.Count + (flt?.Values.Count ?? 0));
            for (int i = 0; i < picked.Count; i++) vals.Add((gv.Value(picked[i].Id), picked[i].C));
            if (extra != null)
            {
                vals = vals.Concat(extra.Select(x => (Value: x.Key, Count: x.Value)))
                    .OrderByDescending(x => x.Count).ThenBy(x => x.Value, CodePointOrder.Instance).Take(req.Size).ToList();
                dist += extra.Count;
            }
            fc.Values = vals;
            fc.More = dist - fc.Values.Count;
            if (flt != null)
                foreach (var v in flt.Values)
                    if (!fc.Values.Any(x => x.Value == v))
                    {
                        int g = gv.Find(v);
                        fc.Values.Add((v, g >= 0 ? gmap.Get(g) : extra?.GetValueOrDefault(v) ?? 0));
                    }
            mergeMap = gmap;
            return;
        }
        int[]? gTouchedToReturn = null;
        int gnToReturn = 0;
        bool returnGcToPool = false;
        if (!sparse && mappedValues >= ParallelMergeMin && Environment.ProcessorCount > 1 && SearchIndex.FewSearching(8))
        {
            (gc, top, distinct, extra) = MergeRanges(gv, req, perSeg, r);
            returnGcToPool = true;
        }
        else if (sparse && touchedAll >= ParallelSparseMin && Environment.ProcessorCount > 1 && SearchIndex.FewSearching(8))
            (gc, top, distinct, extra, gTouchedToReturn, gnToReturn) = MergeSparse(gv, req, perSeg, r, touchedAll);
        else
        {
            int[]? gTouched = null;
            int gn = 0;
            if (sparse)
            {
                gc = ZeroInts.Rent(gv.Count);
                gTouched = RentInts((int)Math.Max(1, touchedAll));
            }
            else
            {
                gc = Pool<int>.Shared.Rent(gv.Count);
                returnGcToPool = true;
                Array.Clear(gc, 0, gv.Count);
            }
            var gcl = gc;
            void Add(int g, int c)
            {
                if (gTouched != null && gcl[g] == 0) gTouched[gn++] = g;
                gcl[g] += c;
            }
            for (int si = 0; si < segs.Length; si++)
            {
                var sc = perSeg[si];
                int nv = sc?.KLen[r] ?? 0;
                if (nv == 0) continue;
                var counts = sc!.Keyword[r];
                var tch = sc.TouchedOf(r);
                int nt = tch != null ? sc.TLen[r] : nv;
                var field = segs[si].Facets.Fields[req.Field];
                int p = gv.PartOf(field);
                if (p >= 0)
                {
                    var map = gv.Map[p];
                    if (tch != null)
                        for (int i = 0; i < nt; i++) Add(map[tch[i]], counts[i]);
                    else
                        for (int i = 0; i < nt; i++) if (counts[i] != 0) Add(map[i], counts[i]);
                    continue;
                }
                AddUnmapped(gv, field, counts, tch, nt, Add, ref extra);
            }
            gTouchedToReturn = gTouched;
            gnToReturn = gn;
            top = gTouched != null
                ? TopIds(gc, gTouched.AsSpan(0, gn), req.Size, out distinct)
                : TopIds(gc.AsSpan(0, gv.Count), req.Size, out distinct);
        }
        var values = new List<(string Value, int Count)>(top.Count + (flt?.Values.Count ?? 0));
        for (int i = 0; i < top.Count; i++) values.Add((gv.Value(top[i]), gc[top[i]]));
        if (extra != null)
        {
            // Values only unmapped segments have: compete with the global top on the same order.
            values = values.Concat(extra.Select(x => (Value: x.Key, Count: x.Value)))
                .OrderByDescending(x => x.Count).ThenBy(x => x.Value, CodePointOrder.Instance).Take(req.Size).ToList();
            distinct += extra.Count;
        }
        fc.Values = values;
        fc.More = distinct - fc.Values.Count;
        if (flt != null)
            foreach (var v in flt.Values)
                if (!fc.Values.Any(x => x.Value == v))
                {
                    int g = gv.Find(v);
                    fc.Values.Add((v, g >= 0 ? gc[g] : extra?.GetValueOrDefault(v) ?? 0));
                }
        if (gTouchedToReturn != null) ZeroInts.Return(gc, gTouchedToReturn, gnToReturn);
        else if (returnGcToPool) Pool<int>.Shared.Return(gc);
    }

    /// <summary>An unmapped segment's counts, by binary search for each value (values no part has go to `extra`).</summary>
    static void AddUnmapped(GlobalValues gv, FacetField field, int[] counts, int[]? tch, int nt, Action<int, int> add,
        ref Dictionary<string, int>? extra)
    {
        for (int i = 0; i < nt; i++)
        {
            int v = tch != null ? tch[i] : i;
            int c = counts[i];
            if (c == 0) continue;
            int g = gv.Find(field.ValueBytes(v));
            if (g >= 0) add(g, c);
            else
            {
                extra ??= new Dictionary<string, int>(StringComparer.Ordinal);
                string s = field.Value(v);
                extra[s] = extra.GetValueOrDefault(s) + c;
            }
        }
    }

    /// <summary>
    /// Dense merges this big (summed per-segment value ranges) split the global ids into ranges, one
    /// task each. Maps are increasing (global ids keep each segment's value order), so a global range
    /// is one contiguous local range per segment: each task reads its slice of every segment's counts
    /// in order and adds into its own slice of the global array (cache-sized, no sharing), then ranks
    /// it. The ranges' tops combine into the same top as one pass would give.
    /// </summary>
    const long ParallelMergeMin = 1_000_000;
    /// <summary>Sparse counts with at least this many touched values merge on several cores (Sara: 890k, 35 -&gt; a few ms).</summary>
    const long ParallelSparseMin = 100_000;

    /// <summary>
    /// Sparse counts (each segment lists the values it touched) added up by global id on several cores:
    /// atomic adds, the value listed by whoever took it from zero; then the top of each slice of that
    /// list, and the best of those.
    /// </summary>
    (int[] Gc, List<int> Top, int Distinct, Dictionary<string, int>? Extra, int[] GTouched, int Gn) MergeSparse(GlobalValues gv, FacetRequest req,
        SegCounts?[] perSeg, int r, long touchedAll)
    {
        var gc = ZeroInts.Rent(gv.Count);
        var gTouched = RentInts((int)touchedAll);
        int gn = 0;
        var mapped = new List<(int Si, int[] Map)>();
        var unmapped = new List<int>();
        for (int si = 0; si < segs.Length; si++)
        {
            var sc = perSeg[si];
            if (sc == null || sc.KLen[r] == 0) continue;
            int p = gv.PartOf(segs[si].Facets.Fields[req.Field]);
            if (p >= 0) mapped.Add((si, gv.Map[p]));
            else unmapped.Add(si);
        }
        var opts = new ParallelOptions { MaxDegreeOfParallelism = Threads.Limit(Math.Max(1, Environment.ProcessorCount / 2)) };
        Parallel.ForEach(mapped, opts, x =>
        {
            var sc = perSeg[x.Si]!;
            var counts = sc.Keyword[r];
            var tch = sc.Touched[r]!;
            var map = x.Map;
            for (int i = 0, nt = sc.TLen[r]; i < nt; i++)
            {
                int c = counts[i];
                if (c == 0) continue;
                int g = map[tch[i]];
                if (Interlocked.Add(ref gc[g], c) == c) gTouched[Interlocked.Increment(ref gn) - 1] = g;
            }
        });
        Dictionary<string, int>? extra = null;
        foreach (int si in unmapped)
        {
            var sc = perSeg[si]!;
            AddUnmapped(gv, segs[si].Facets.Fields[req.Field], sc.Keyword[r], sc.TouchedOf(r), sc.TLen[r], (g, c) =>
            {
                if ((gc[g] += c) == c) gTouched[gn++] = g;
            }, ref extra);
        }
        int parts = Math.Max(1, Math.Min(opts.MaxDegreeOfParallelism, gn / 16384));
        var tops = new List<int>[parts];
        int n = gn;
        Parallel.For(0, parts, opts, t =>
        {
            int a = (int)((long)n * t / parts), b = (int)((long)n * (t + 1) / parts);
            tops[t] = TopIds(gc, gTouched.AsSpan(a, b - a), req.Size, out _);
        });
        var all = tops.SelectMany(x => x).OrderByDescending(g => gc[g]).ThenBy(g => g).Take(req.Size).ToList();
        return (gc, all, n, extra, gTouched, n);
    }

    (int[] Gc, List<int> Top, int Distinct, Dictionary<string, int>? Extra) MergeRanges(GlobalValues gv, FacetRequest req,
        SegCounts?[] perSeg, int r)
    {
        int n = gv.Count;
        var gc = Pool<int>.Shared.Rent(n);
        var mappedDense = new List<(int[] Counts, int[] Map)>();
        var mappedSparse = new List<(int Si, int[] Map)>();
        var unmapped = new List<int>();
        for (int si = 0; si < segs.Length; si++)
        {
            var sc = perSeg[si];
            if (sc == null || sc.KLen[r] == 0) continue;
            int p = gv.PartOf(segs[si].Facets.Fields[req.Field]);
            if (p >= 0)
            {
                if (sc.TouchedOf(r) != null) mappedSparse.Add((si, gv.Map[p]));
                else mappedDense.Add((sc.Keyword[r], gv.Map[p]));
            }
            else unmapped.Add(si);
        }
        int parts = Math.Min(Environment.ProcessorCount, 64);
        var tops = new List<int>[parts];
        var distincts = new int[parts];
        Parallel.For(0, parts, Threads.Options(), t =>
        {
            int a = (int)((long)n * t / parts), b = (int)((long)n * (t + 1) / parts);
            Array.Clear(gc, a, b - a);
            foreach (var (counts, map) in mappedDense)
            {
                int lo = LowerBound(map, a), hi = LowerBound(map, b);
                for (int v = lo; v < hi; v++)
                {
                    int c = counts[v];
                    if (c != 0) gc[map[v]] += c;
                }
            }
        });
        foreach (var (si, map) in mappedSparse)
        {
            var sc = perSeg[si]!;
            var counts = sc.Keyword[r];
            var tch = sc.Touched[r]!;
            for (int i = 0, nt = sc.TLen[r]; i < nt; i++) gc[map[tch[i]]] += counts[i];
        }
        // Small unmapped segments (live, freshly frozen): sequentially, before ranking.
        Dictionary<string, int>? extra = null;
        foreach (int si in unmapped)
        {
            var sc = perSeg[si]!;
            var tch = sc.TouchedOf(r);
            AddUnmapped(gv, segs[si].Facets.Fields[req.Field], sc.Keyword[r], tch, tch != null ? sc.TLen[r] : sc.KLen[r],
                (g, c) => gc[g] += c, ref extra);
        }
        Parallel.For(0, parts, Threads.Options(), t =>
        {
            int a = (int)((long)n * t / parts), b = (int)((long)n * (t + 1) / parts);
            var top = TopIds(gc.AsSpan(a, b - a), req.Size, out distincts[t]);
            for (int i = 0; i < top.Count; i++) top[i] += a;
            tops[t] = top;
        });
        var all = tops.SelectMany(x => x).OrderByDescending(g => gc[g]).ThenBy(g => g).Take(req.Size).ToList();
        return (gc, all, distincts.Sum(), extra);
    }

    /// <summary>First index with a[i] &gt;= x in an ascending array.</summary>
    static int LowerBound(int[] a, int x)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid] < x) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    static List<int> TopIds(ReadOnlySpan<int> counts, int k, out int distinct)
    {
        distinct = 0;
        if (k <= 0)
        {
            for (int v = 0; v < counts.Length; v++) if (counts[v] != 0) distinct++;
            return new List<int>(0);
        }
        if (k <= 64)
        {
            Span<(int Id, int C)> top = stackalloc (int, int)[k];
            int cnt = 0, minC = 0, minId = int.MaxValue;
            for (int v = 0; v < counts.Length; v++)
            {
                int c = counts[v];
                if (c == 0) continue;
                distinct++;
                if (cnt == k && (c < minC || (c == minC && v > minId))) continue;
                OfferTop(top, ref cnt, k, ref minC, ref minId, v, c);
            }
            var res = new List<int>(cnt);
            for (int i = 0; i < cnt; i++) res.Add(top[i].Id);
            return res;
        }
        // A min-heap of the best k so far, keyed (count, -id).
        var heap = new PriorityQueue<int, (int C, int NegId)>(k + 1);
        for (int v = 0; v < counts.Length; v++)
        {
            int c = counts[v];
            if (c == 0) continue;
            distinct++;
            if (heap.Count < k) heap.Enqueue(v, (c, -v));
            else if (heap.TryPeek(out _, out var lo) && (c > lo.C || (c == lo.C && -v > lo.NegId))) heap.EnqueueDequeue(v, (c, -v));
        }
        var list = new List<int>(heap.Count);
        while (heap.Count > 0) list.Add(heap.Dequeue());
        list.Reverse();
        return list;
    }

    /// <summary>TopIds over just the listed ids (the nonzero ones), with the same order and ties.</summary>
    static List<int> TopIds(int[] counts, ReadOnlySpan<int> ids, int k, out int distinct)
    {
        distinct = 0;
        if (k <= 0)
        {
            foreach (int v in ids) if (counts[v] != 0) distinct++;
            return new List<int>(0);
        }
        if (k <= 64)
        {
            Span<(int Id, int C)> top = stackalloc (int, int)[k];
            int cnt = 0, minC = 0, minId = int.MaxValue;
            foreach (int v in ids)
            {
                int c = counts[v];
                if (c == 0) continue;
                distinct++;
                if (cnt == k && (c < minC || (c == minC && v > minId))) continue;
                OfferTop(top, ref cnt, k, ref minC, ref minId, v, c);
            }
            var res = new List<int>(cnt);
            for (int i = 0; i < cnt; i++) res.Add(top[i].Id);
            return res;
        }
        var heap = new PriorityQueue<int, (int C, int NegId)>(k + 1);
        foreach (int v in ids)
        {
            int c = counts[v];
            if (c == 0) continue;
            distinct++;
            if (heap.Count < k) heap.Enqueue(v, (c, -v));
            else if (heap.TryPeek(out _, out var lo) && (c > lo.C || (c == lo.C && -v > lo.NegId))) heap.EnqueueDequeue(v, (c, -v));
        }
        var list = new List<int>(heap.Count);
        while (heap.Count > 0) list.Add(heap.Dequeue());
        list.Reverse();
        return list;
    }

    static int FindFilterIndex(List<FacetFilter> filters, string field)
    {
        for (int i = 0; i < filters.Count; i++)
            if (!filters[i].Negate && filters[i].Field == field) return i;
        return -1;
    }

    /// <summary>Segments on several cores only while few searches run (under load, splitting costs others CPU).</summary>
    static ParallelOptions SplitOptions() => new() { MaxDegreeOfParallelism = Threads.Limit(SearchIndex.FewSearching(8) ? Math.Max(1, Environment.ProcessorCount / 2) : 1) };

    public FacetResult Finish(SegCounts?[]? perSeg)
    {
        var res = new FacetResult();
        for (int r = 0; r < Q.Requests.Count; r++)
        {
            var req = Q.Requests[r];
            var fc = new FacetCount { Field = req.Field };
            long tr0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int withCounts = 0, only = -1, nTotal = 0;
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            bool ints = true;
            for (int si = 0; si < segs.Length; si++)
            {
                var sc = perSeg?[si];
                if (sc == null) continue;
                fc.Docs += sc.KDocs[r];
                if (sc.NValCountOf(r) > 0)
                {
                    nTotal += sc.NValCount![r];
                    if (sc.NMin![r] < min) min = sc.NMin[r];
                    if (sc.NMax![r] > max) max = sc.NMax[r];
                    if (ints && !sc.NInts![r]) ints = false;
                }
                if (sc.KLen[r] > 0 && sc.KDocs[r] > 0)
                {
                    withCounts++;
                    only = si;
                }
            }
            int fltIdx = FindFilterIndex(Q.Filters, req.Field);
            var flt = fltIdx >= 0 ? Q.Filters[fltIdx] : null;
            bool topDone = false;
            if (topGv[r] is { } tgv && perSeg != null && perSeg.Any(sc => sc?.BitsOf(r) != null))
            {
                long tt0 = System.Diagnostics.Stopwatch.GetTimestamp();
                topDone = TopByBits(tgv, req, perSeg, r, fc);
                long tt1 = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!topDone)
                {
                    CountDeferred(perSeg, r);
                    if (SearchIndex.Trace) Console.WriteLine($"      top try {System.Diagnostics.Stopwatch.GetElapsedTime(tt0, tt1).TotalMilliseconds:F1}ms, count deferred {System.Diagnostics.Stopwatch.GetElapsedTime(tt1).TotalMilliseconds:F1}ms");
                    withCounts = 0;
                    for (int si = 0; si < segs.Length; si++)
                        if (perSeg[si] is { } sc && sc.KLen[r] > 0 && sc.KDocs[r] > 0)
                        {
                            withCounts++;
                            only = si;
                        }
                }
            }
            if (topDone) { }
            else if (withCounts == 1)
            {
                // One segment: pick the top values by id (value ids are in code-point order), decode only those.
                var sc = perSeg![only]!;
                var counts = sc.Keyword[r];
                var field = segs[only].Facets.Fields[req.Field];
                var tch = sc.TouchedOf(r);
                if (tch != null)
                {
                    int nt = sc.TLen[r];
                    var top = TopPairs(tch.AsSpan(0, nt), counts.AsSpan(0, nt), req.Size, out int distinct);
                    fc.Values = new List<(string Value, int Count)>(top.Count + (flt?.Values.Count ?? 0));
                    for (int i = 0; i < top.Count; i++) fc.Values.Add((field.Value(top[i].Id), top[i].C));
                    fc.More = distinct - top.Count;
                    if (flt != null)
                        foreach (var v in flt.Values)
                            if (!fc.Values.Any(x => x.Value == v))
                            {
                                int id = field.ValueId(v);
                                int pos = id >= 0 ? tch.AsSpan(0, nt).IndexOf(id) : -1;
                                fc.Values.Add((v, pos >= 0 ? counts[pos] : 0));
                            }
                }
                else
                {
                    var top = TopIds(counts.AsSpan(0, sc.KLen[r]), req.Size, out int distinct);
                    fc.Values = top.Select(v => (field.Value(v), counts[v])).ToList();
                    fc.More = distinct - top.Count;
                    // Filtered values always come back (with their count, maybe 0), so a UI can show them.
                    if (flt != null)
                        foreach (var v in flt.Values)
                            if (!fc.Values.Any(x => x.Value == v))
                            {
                                int id = field.ValueId(v);
                                fc.Values.Add((v, id >= 0 ? counts[id] : 0));
                            }
                }
            }
            else if (globals?.Get(req.Field, segs) is { } gv)
                MergeGlobal(gv, req, flt, perSeg!, r, fc);
            else
            {
                var kw = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int si = 0; si < segs.Length; si++)
                {
                    var counts = perSeg?[si]?.Keyword[r];
                    int nv = perSeg?[si]?.KLen[r] ?? 0;
                    if (counts == null || nv == 0) continue;
                    var field = segs[si].Facets.Fields[req.Field];
                    var tch = perSeg![si]!.TouchedOf(r);
                    int nt = tch != null ? perSeg[si]!.TLen[r] : nv;
                    for (int i = 0; i < nt; i++)
                    {
                        int v = tch != null ? tch[i] : i;
                        int c = counts[i];
                        if (c == 0) continue;
                        ref int slot = ref CollectionsMarshal.GetValueRefOrAddDefault(kw, field.Value(v), out _);
                        slot += c;
                    }
                }
                var top = kw.OrderByDescending(x => x.Value).ThenBy(x => x.Key, CodePointOrder.Instance).Take(req.Size).ToList();
                fc.Values = top.Select(x => (x.Key, x.Value)).ToList();
                fc.More = kw.Count - top.Count;
                if (flt != null)
                    foreach (var v in flt.Values)
                        if (!fc.Values.Any(x => x.Value == v)) fc.Values.Add((v, kw.GetValueOrDefault(v)));
            }
            // Numbers: stream directly from each segment's mmap'd FacetField.Nums via the matched indices (no double[] copies).
            fc.NumDocs = nTotal;
            if (nTotal > 0)
            {
                fc.Min = min;
                fc.Max = max;
                var (p1, p99) = Percentiles(perSeg!, r, req.Field, nTotal, min, max);
                double iv = req.Interval > 0 ? req.Interval : NiceInterval(p99 - p1, ints);
                fc.Interval = iv;
                fc.Low = Math.Floor(p1 / iv) * iv;
                fc.High = Math.Floor(p99 / iv) * iv;
                double first = Math.Floor(min / iv);
                double span = Math.Floor(max / iv) - first;
                if (span >= 0 && span < 100_000)
                {
                    int nb = (int)span + 1;
                    var b = new int[nb];
                    for (int si = 0; si < segs.Length; si++)
                    {
                        var sc = perSeg![si];
                        if (sc == null || sc.NValCountOf(r) == 0) continue;
                        var f = segs[si].Facets.Fields[req.Field];
                        var fNums = f.Nums;
                        var idx = sc.NIdx![r]!.AsSpan(0, sc.NIdxLen![r]);
                        if (f.NumNumbers == f.NumNumberDocs)
                        {
                            foreach (int j in idx)
                                b[Math.Clamp((int)(Math.Floor(fNums[j] / iv) - first), 0, nb - 1)]++;
                        }
                        else
                        {
                            var nStart = f.NStart;
                            foreach (int j in idx)
                                foreach (double x in fNums[nStart[j]..nStart[j + 1]])
                                    b[Math.Clamp((int)(Math.Floor(x / iv) - first), 0, nb - 1)]++;
                        }
                    }
                    for (int i = 0; i < nb; i++)
                        if (b[i] > 0) fc.Buckets.Add(((first + i) * iv, b[i]));
                }
                else
                {
                    var b = new SortedDictionary<double, int>();
                    for (int si = 0; si < segs.Length; si++)
                    {
                        var sc = perSeg![si];
                        if (sc == null || sc.NValCountOf(r) == 0) continue;
                        var f = segs[si].Facets.Fields[req.Field];
                        var fNums = f.Nums;
                        var idx = sc.NIdx![r]!.AsSpan(0, sc.NIdxLen![r]);
                        if (f.NumNumbers == f.NumNumberDocs)
                        {
                            foreach (int j in idx)
                            {
                                double bk = Math.Floor(fNums[j] / iv);
                                b[bk] = b.GetValueOrDefault(bk) + 1;
                            }
                        }
                        else
                        {
                            var nStart = f.NStart;
                            foreach (int j in idx)
                                foreach (double x in fNums[nStart[j]..nStart[j + 1]])
                                {
                                    double bk = Math.Floor(x / iv);
                                    b[bk] = b.GetValueOrDefault(bk) + 1;
                                }
                        }
                    }
                    foreach (var (k, c) in b) fc.Buckets.Add((k * iv, c));
                }
            }
            if (SearchIndex.Trace) Console.WriteLine($"      finish {req.Field} {System.Diagnostics.Stopwatch.GetElapsedTime(tr0).TotalMilliseconds:F3}ms nums {fc.NumDocs}");
            res.Counts.Add(fc);
        }
        if (Q.Fields)
        {
            var all = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sc in perSeg ?? [])
                if (sc?.Fields != null)
                    foreach (var (f, c) in sc.Fields)
                    {
                        ref int t = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(all, f, out _);
                        t += c;
                    }
            res.Fields = all.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => (x.Key, x.Value)).ToList();
        }
        return res;
    }

    /// <summary>About 20 buckets of width 1, 2 or 5 x 10^k (whole numbers for whole-number data).</summary>
    /// <summary>
    /// About the 1st and 99th percentiles, from 4096 equal bins over [min, max] (one pass, no sort):
    /// the low edge of the bin holding the 1st, the high edge of the bin holding the 99th, clamped.
    /// </summary>
    (double P1, double P99) Percentiles(SegCounts?[] perSeg, int r, string fieldName, int total, double min, double max)
    {
        if (max <= min) return (min, max);
        const int Bins = 4096;
        Span<int> bins = stackalloc int[Bins];
        bins.Clear();
        double scale = (Bins - 1) / (max - min);
        if (!double.IsFinite(scale) || scale <= 0) return (min, max);
        for (int si = 0; si < segs.Length; si++)
        {
            var sc = perSeg[si];
            if (sc == null || sc.NValCountOf(r) == 0) continue;
            var f = segs[si].Facets.Fields[fieldName];
            var fNums = f.Nums;
            var idx = sc.NIdx![r]!.AsSpan(0, sc.NIdxLen![r]);
            if (f.NumNumbers == f.NumNumberDocs)
            {
                foreach (int j in idx) bins[Math.Clamp((int)((fNums[j] - min) * scale), 0, Bins - 1)]++;
            }
            else
            {
                var nStart = f.NStart;
                foreach (int j in idx)
                    foreach (double x in fNums[nStart[j]..nStart[j + 1]])
                        bins[Math.Clamp((int)((x - min) * scale), 0, Bins - 1)]++;
            }
        }
        long lo = (long)Math.Ceiling(total * 0.01), hi = (long)Math.Ceiling(total * 0.99);
        int b1 = -1, b99 = Bins - 1;
        long cum = 0;
        for (int b = 0; b < Bins; b++)
        {
            cum += bins[b];
            if (b1 < 0 && cum >= lo) b1 = b;
            if (cum >= hi)
            {
                b99 = b;
                break;
            }
        }
        double p1 = min + Math.Max(0, b1) / scale, p99 = Math.Min(max, min + (b99 + 1) / scale);
        return (p1, p99);
    }

    /// <summary>
    /// Exact group-deduped facet counts when <see cref="SearchOptions.DistinctField"/> is set:
    /// each distinct group counts at most once per keyword value, once toward <see cref="FacetCount.Docs"/> /
    /// <see cref="FacetCount.NumDocs"/>, and once per numeric histogram bucket. Multi-select self-filter exclusion
    /// matches <see cref="CountSegment"/>.
    /// </summary>
    sealed class GroupedDocs : IDisposable
    {
        public int[] DocSi = [];
        public int[] DocId = [];
        public int[] Next = [];
        public int[] Heads = [];
        public int NumGroups;

        public void Dispose()
        {
            if (DocSi.Length > 0) ArrayPool<int>.Shared.Return(DocSi);
            if (DocId.Length > 0) ArrayPool<int>.Shared.Return(DocId);
            if (Next.Length > 0) ArrayPool<int>.Shared.Return(Next);
            if (Heads.Length > 0) ArrayPool<int>.Shared.Return(Heads);
            DocSi = DocId = Next = Heads = [];
        }
    }

    internal FacetResult CountDistinct(DistinctRun distinct, int[]?[] segDocs, int[] segN)
    {
        var res = new FacetResult();
        int maxTotal = 0;
        for (int si = 0; si < segs.Length; si++) maxTotal += segN[si];

        // Cache flat linked-list groups per distinct eligibility mask `ok` (zero List<(int,int)> allocations).
        var byMask = new Dictionary<byte, GroupedDocs>(4);
        int[]? flatHead = distinct.NumGroups <= DistinctRun.FlatCountLimit && maxTotal > 0
            ? ArrayPool<int>.Shared.Rent(distinct.NumGroups)
            : null;
        if (flatHead != null) flatHead.AsSpan(0, distinct.NumGroups).Fill(-1);
        int[]? touchedG = flatHead != null ? ArrayPool<int>.Shared.Rent(Math.Min(Math.Max(16, maxTotal), distinct.NumGroups)) : null;

        GroupedDocs GroupsFor(byte ok)
        {
            if (byMask.TryGetValue(ok, out var cached)) return cached;
            var gd = new GroupedDocs();
            if (maxTotal == 0) { byMask[ok] = gd; return gd; }
            var gSi = ArrayPool<int>.Shared.Rent(maxTotal);
            var gDoc = ArrayPool<int>.Shared.Rent(maxTotal);
            var gNext = ArrayPool<int>.Shared.Rent(maxTotal);
            var heads = ArrayPool<int>.Shared.Rent(maxTotal);
            int idx = 0, nGrp = 0, touchedN = 0;
            Dictionary<long, int>? dictHead = flatHead == null ? new Dictionary<long, int>(Math.Min(maxTotal, 4096)) : null;

            for (int si = 0; si < segs.Length; si++)
            {
                int n = segN[si];
                if (n == 0 || segDocs[si] is not { } docs) continue;
                var m = mask[si];
                for (int i = 0; i < n; i++)
                {
                    int d = docs[i];
                    if (m != null && (m[d] & ok) != ok) continue;
                    gSi[idx] = si;
                    gDoc[idx] = d;
                    int gid = distinct.GroupId(si, d);
                    if (gid < 0)
                    {
                        // Singleton: own 1-doc group directly, no lookup.
                        gNext[idx] = -1;
                        heads[nGrp++] = idx;
                    }
                    else if (flatHead != null)
                    {
                        int hIdx = flatHead[gid];
                        if (hIdx < 0)
                        {
                            flatHead[gid] = nGrp;
                            gNext[idx] = -1;
                            heads[nGrp++] = idx;
                            if (touchedN == touchedG!.Length)
                            {
                                var nt = ArrayPool<int>.Shared.Rent(Math.Min(distinct.NumGroups, touchedG.Length * 2));
                                Array.Copy(touchedG, nt, touchedN);
                                ArrayPool<int>.Shared.Return(touchedG);
                                touchedG = nt;
                            }
                            touchedG[touchedN++] = gid;
                        }
                        else
                        {
                            gNext[idx] = heads[hIdx];
                            heads[hIdx] = idx;
                        }
                    }
                    else
                    {
                        if (!dictHead!.TryGetValue(gid, out int hIdx))
                        {
                            dictHead[gid] = nGrp;
                            gNext[idx] = -1;
                            heads[nGrp++] = idx;
                        }
                        else
                        {
                            gNext[idx] = heads[hIdx];
                            heads[hIdx] = idx;
                        }
                    }
                    idx++;
                }
            }
            if (flatHead != null)
            {
                for (int i = 0; i < touchedN; i++) flatHead[touchedG![i]] = -1;
            }
            gd.DocSi = gSi;
            gd.DocId = gDoc;
            gd.Next = gNext;
            gd.Heads = heads;
            gd.NumGroups = nGrp;
            byMask[ok] = gd;
            return gd;
        }

        try
        {
            var seenKw = new HashSet<string>(StringComparer.Ordinal);
            var seenBuckets = new HashSet<long>();
            var segField = new FacetField?[segs.Length];
            var segKRank = new DocRank?[segs.Length];
            var segNRank = new DocRank?[segs.Length];

            for (int r = 0; r < Q.Requests.Count; r++)
            {
                var req = Q.Requests[r];
                var fc = new FacetCount { Field = req.Field };
                res.Counts.Add(fc);
                int fi = FindFilterIndex(Q.Filters, req.Field);
                var flt = fi >= 0 ? Q.Filters[fi] : null;
                byte ok = fi >= 0 ? (byte)(full & ~(1 << fi)) : full;
                var groups = GroupsFor(ok);

                // Hoist field and rank lookups out of the per-doc loop.
                int kwSegCount = 0, kwOnlySi = -1;
                bool anyNum = false;
                for (int si = 0; si < segs.Length; si++)
                {
                    segField[si] = null;
                    segKRank[si] = null;
                    segNRank[si] = null;
                    if (segN[si] == 0) continue;
                    if (!segs[si].Facets.Fields.TryGetValue(req.Field, out var f)) continue;
                    segField[si] = f;
                    if (f.NumKeywordDocs > 0)
                    {
                        segKRank[si] = KRank(f, segs[si].NumDocs);
                        kwSegCount++;
                        kwOnlySi = si;
                    }
                    if (f.NumNumberDocs > 0)
                    {
                        segNRank[si] = NRank(f, segs[si].NumDocs);
                        anyNum = true;
                    }
                }

                Dictionary<string, int>? kw = null;
                var numReps = anyNum ? new List<double>(Math.Min(groups.NumGroups, 1024)) : null;
                var groupNums = anyNum ? new List<List<double>>(Math.Min(groups.NumGroups, 1024)) : null;
                double min = double.PositiveInfinity, max = double.NegativeInfinity;
                bool ints = true;
                int kDocs = 0, nDocs = 0;

                var gSi = groups.DocSi;
                var gDoc = groups.DocId;
                var gNext = groups.Next;
                var heads = groups.Heads;
                int nGrp = groups.NumGroups;

                if (kwSegCount == 1 && !anyNum)
                {
                    // Ultra-fast single-segment keyword path: pure integer arrays, zero strings/hashes in inner loop.
                    var f0 = segField[kwOnlySi]!;
                    var kr0 = segKRank[kwOnlySi]!;
                    var ks0 = f0.KStart;
                    var kv0 = f0.KVals;
                    int nv = f0.NumValues;
                    var valCounts = ArrayPool<int>.Shared.Rent(nv);
                    var valStamp = ArrayPool<int>.Shared.Rent(nv);
                    valCounts.AsSpan(0, nv).Clear();
                    valStamp.AsSpan(0, nv).Clear();
                    try
                    {
                        for (int gi = 0; gi < nGrp; gi++)
                        {
                            int stamp = gi + 1;
                            bool hasKw = false;
                            for (int p = heads[gi]; p >= 0; p = gNext[p])
                            {
                                if (gSi[p] != kwOnlySi) continue;
                                int pos = kr0.Pos(gDoc[p]);
                                if (pos < 0) continue;
                                hasKw = true;
                                for (int j = ks0[pos], end = ks0[pos + 1]; j < end; j++)
                                {
                                    int vid = kv0[j];
                                    if (valStamp[vid] != stamp)
                                    {
                                        valStamp[vid] = stamp;
                                        valCounts[vid]++;
                                    }
                                }
                            }
                            if (hasKw) kDocs++;
                        }
                        kw = new Dictionary<string, int>(StringComparer.Ordinal);
                        for (int vid = 0; vid < nv; vid++)
                            if (valCounts[vid] > 0) kw[f0.Value(vid)] = valCounts[vid];
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(valCounts);
                        ArrayPool<int>.Shared.Return(valStamp);
                    }
                }
                else if (kwSegCount > 0 || anyNum)
                {
                    // General path (multi-segment keywords and/or numeric facets): cache decoded value strings per segment.
                    string?[]?[]? valCache = null;
                    int[]? singleCounts = null, singleStamp = null;
                    if (kwSegCount == 1)
                    {
                        int nv = segField[kwOnlySi]!.NumValues;
                        singleCounts = ArrayPool<int>.Shared.Rent(nv);
                        singleStamp = ArrayPool<int>.Shared.Rent(nv);
                        singleCounts.AsSpan(0, nv).Clear();
                        singleStamp.AsSpan(0, nv).Clear();
                    }
                    else if (kwSegCount > 1)
                    {
                        kw = new Dictionary<string, int>(StringComparer.Ordinal);
                        valCache = new string?[]?[segs.Length];
                        for (int si = 0; si < segs.Length; si++)
                            if (segKRank[si] != null) valCache[si] = new string?[segField[si]!.NumValues];
                    }
                    try
                    {
                        for (int gi = 0; gi < nGrp; gi++)
                        {
                            int stamp = gi + 1;
                            bool hasKw = false, hasNum = false;
                            double gMin = double.PositiveInfinity;
                            List<double>? gVals = null;
                            int head = heads[gi];
                            bool multi = gNext[head] >= 0;
                            if (multi && kwSegCount > 1) seenKw.Clear();
                            for (int p = head; p >= 0; p = gNext[p])
                            {
                                int si = gSi[p];
                                var f = segField[si];
                                if (f == null) continue;
                                int d = gDoc[p];
                                if (segKRank[si] is { } kr)
                                {
                                    int pos = kr.Pos(d);
                                    if (pos >= 0)
                                    {
                                        hasKw = true;
                                        var ks = f.KStart;
                                        var kv = f.KVals;
                                        if (singleCounts != null)
                                        {
                                            for (int j = ks[pos], end = ks[pos + 1]; j < end; j++)
                                            {
                                                int vid = kv[j];
                                                if (singleStamp![vid] != stamp)
                                                {
                                                    singleStamp[vid] = stamp;
                                                    singleCounts[vid]++;
                                                }
                                            }
                                        }
                                        else
                                        {
                                            var vc = valCache![si]!;
                                            for (int j = ks[pos], end = ks[pos + 1]; j < end; j++)
                                            {
                                                int vid = kv[j];
                                                string v = vc[vid] ??= f.Value(vid);
                                                if (!multi || seenKw.Add(v))
                                                    kw![v] = kw.GetValueOrDefault(v) + 1;
                                            }
                                        }
                                    }
                                }
                                if (segNRank[si] is { } nr)
                                {
                                    int pos = nr.Pos(d);
                                    if (pos >= 0)
                                    {
                                        hasNum = true;
                                        var ns = f.NStart;
                                        var nums = f.Nums;
                                        for (int j = ns[pos], end = ns[pos + 1]; j < end; j++)
                                        {
                                            double x = nums[j];
                                            if (x < min) min = x;
                                            if (x > max) max = x;
                                            if (x < gMin) gMin = x;
                                            if (ints && Math.Truncate(x) != x) ints = false;
                                            (gVals ??= new List<double>(2)).Add(x);
                                        }
                                    }
                                }
                            }
                            if (hasKw) kDocs++;
                            if (hasNum)
                            {
                                nDocs++;
                                numReps!.Add(gMin);
                                groupNums!.Add(gVals!);
                            }
                        }
                        if (singleCounts != null)
                        {
                            var f0 = segField[kwOnlySi]!;
                            kw = new Dictionary<string, int>(StringComparer.Ordinal);
                            for (int vid = 0; vid < f0.NumValues; vid++)
                                if (singleCounts[vid] > 0) kw[f0.Value(vid)] = singleCounts[vid];
                        }
                    }
                    finally
                    {
                        if (singleCounts != null) ArrayPool<int>.Shared.Return(singleCounts);
                        if (singleStamp != null) ArrayPool<int>.Shared.Return(singleStamp);
                    }
                }

                fc.Docs = kDocs;
                if ((kw != null && kw.Count > 0) || flt != null)
                {
                    kw ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    var top = kw.OrderByDescending(x => x.Value).ThenBy(x => x.Key, CodePointOrder.Instance).Take(req.Size).ToList();
                    fc.Values = top.Select(x => (x.Key, x.Value)).ToList();
                    fc.More = kw.Count - top.Count;
                    if (flt != null)
                        foreach (var v in flt.Values)
                            if (!fc.Values.Any(x => x.Value == v)) fc.Values.Add((v, kw.GetValueOrDefault(v)));
                }
                fc.NumDocs = nDocs;
                if (nDocs > 0)
                {
                    fc.Min = min;
                    fc.Max = max;
                    numReps!.Sort();
                    double p1 = numReps[Math.Clamp((int)Math.Ceiling(nDocs * 0.01) - 1, 0, nDocs - 1)];
                    double p99 = numReps[Math.Clamp((int)Math.Ceiling(nDocs * 0.99) - 1, 0, nDocs - 1)];
                    double iv = req.Interval > 0 ? req.Interval : NiceInterval(p99 - p1, ints);
                    fc.Interval = iv;
                    fc.Low = Math.Floor(p1 / iv) * iv;
                    fc.High = Math.Floor(p99 / iv) * iv;
                    var b = new SortedDictionary<long, int>();
                    foreach (var gVals in groupNums!)
                    {
                        seenBuckets.Clear();
                        for (int i = 0; i < gVals.Count; i++)
                        {
                            long bk = (long)Math.Floor(gVals[i] / iv);
                            if (seenBuckets.Add(bk)) b[bk] = b.GetValueOrDefault(bk) + 1;
                        }
                    }
                    foreach (var (bk, cnt) in b) fc.Buckets.Add((bk * iv, cnt));
                }
            }

            if (Q.Fields)
            {
                var groups = GroupsFor(full);
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                var gSi = groups.DocSi;
                var gDoc = groups.DocId;
                var gNext = groups.Next;
                var heads = groups.Heads;
                for (int gi = 0; gi < groups.NumGroups; gi++)
                {
                    seenKw.Clear();
                    for (int p = heads[gi]; p >= 0; p = gNext[p])
                    {
                        var fx = segs[gSi[p]].Facets;
                        var dfStart = fx.DocFieldStart;
                        var dfs = fx.DocFields;
                        int d = gDoc[p];
                        foreach (int id in dfs[dfStart[d]..dfStart[d + 1]])
                        {
                            string name = fx.FieldList[id].Name;
                            if (!name.StartsWith('_') && seenKw.Add(name))
                                counts[name] = counts.GetValueOrDefault(name) + 1;
                        }
                    }
                }
                res.Fields = counts.OrderByDescending(x => x.Value).ThenBy(x => x.Key, CodePointOrder.Instance)
                    .Select(x => (x.Key, x.Value)).ToList();
            }
            return res;
        }
        finally
        {
            foreach (var gd in byMask.Values) gd.Dispose();
            if (flatHead != null) ArrayPool<int>.Shared.Return(flatHead);
            if (touchedG != null) ArrayPool<int>.Shared.Return(touchedG);
        }
    }

    static double NiceInterval(double span, bool ints)
    {
        if (span <= 0) return 1;
        double raw = span / 20;
        double p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double m = raw / p;
        double iv = (m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10) * p;
        return ints && iv < 1 ? 1 : iv;
    }
}

/// <summary>Strings in Unicode code-point order (= UTF-8 byte order), unlike UTF-16 ordinal order around surrogates.</summary>
internal sealed class CodePointOrder : IComparer<string>
{
    public static readonly CodePointOrder Instance = new();

    public int Compare(string? a, string? b)
    {
        if (a == null || b == null) return a == null ? (b == null ? 0 : -1) : 1;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int x = a[i], y = b[i];
            if (x == y) continue;
            return Fix(x) - Fix(y);
        }
        return a.Length - b.Length;
    }

    // Surrogates (supplementary code points) go above U+E000..U+FFFF.
    static int Fix(int c) => c >= 0xE000 ? c - 0x800 : c >= 0xD800 ? c + 0x2000 : c;
}

/// <summary>
/// Rank index over a sorted doc list of one segment (a field's docs): one bit per doc of the segment
/// and the count of listed docs before each 64-doc word, so a doc's position in the list is one
/// popcount (1.5 bits per doc of the segment).
/// </summary>
sealed class DocRank
{
    public readonly ulong[] Bits;
    readonly int[] before;

    public DocRank(ReadOnlySpan<int> docs, int numDocs)
    {
        Bits = new ulong[(numDocs + 63) >> 6];
        foreach (int d in docs) Bits[d >> 6] |= 1UL << d;
        before = new int[Bits.Length];
        int n = 0;
        for (int w = 0; w < Bits.Length; w++)
        {
            before[w] = n;
            n += BitOperations.PopCount(Bits[w]);
        }
    }

    /// <summary>Index of doc `d` in the list, or -1 if absent (O(1) bitset popcount).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int Pos(int d)
    {
        int wi = d >> 6;
        if ((uint)wi >= (uint)Bits.Length) return -1;
        ulong w = Bits[wi];
        if ((w >> d & 1) == 0) return -1;
        return before[wi] + BitOperations.PopCount(w & ((1UL << d) - 1));
    }

    /// <summary>For each doc of `matched` (ascending) in the list, its index there (ascending).</summary>
    public int Positions(ReadOnlySpan<int> matched, int[] outIdx)
    {
        ref ulong b0 = ref MemoryMarshal.GetArrayDataReference(Bits);
        ref int bf0 = ref MemoryMarshal.GetArrayDataReference(before);
        ref int o0 = ref MemoryMarshal.GetArrayDataReference(outIdx);
        int n = 0;
        foreach (int d in matched)
        {
            int wi = d >> 6;
            ulong w = System.Runtime.CompilerServices.Unsafe.Add(ref b0, wi);
            if ((w >> d & 1) == 0) continue;
            System.Runtime.CompilerServices.Unsafe.Add(ref o0, n++) =
                System.Runtime.CompilerServices.Unsafe.Add(ref bf0, wi) + BitOperations.PopCount(w & ((1UL << d) - 1));
        }
        return n;
    }
}
