using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rapu;

/// <summary>
/// A document to index: its id, title, text chunks, facets and meta. Set facets and meta in code through
/// <see cref="Facets"/> and <see cref="Meta"/>, or as JSON text through <see cref="FacetsJson"/> and
/// <see cref="MetaJson"/> when you already have it (not both). See docs/documents.md for the format.
/// </summary>
public sealed class DocInput
{
    string? facetsJson, metaJson;
    JsonObject? facets, meta;
    /// <summary>Whether facetsJson / metaJson were written by Prepare from the typed values (not set by the caller).</summary>
    bool facetsFromTyped, metaFromTyped;

    /// <summary>Unique within the index. Adding a document with an id that exists replaces it.</summary>
    public string Id { get; set; } = "";
    /// <summary>Searched with every chunk, weighted above the text. Null: no title.</summary>
    public string? Title { get; set; }
    /// <summary>Other names people search for it by: former names, abbreviations, model numbers. A query equal to one puts the document first.</summary>
    public List<string> Aliases { get; set; } = [];

    /// <summary>
    /// Fields to filter, count, sort and boost by: <c>Facets = { ["type"] = "Product", ["price"] = 34.99 }</c>, or
    /// <c>doc.Facets.Add("colors", new JsonArray("red", "blue"))</c>. Text becomes a keyword, a number a number.
    /// </summary>
    public JsonObject Facets { get => facets ??= new(); set => facets = value; }
    /// <summary>Returned with every hit and not searched, such as a URL or an image: <c>Meta = { ["url"] = "/kettles/1042" }</c>.</summary>
    public JsonObject Meta { get => meta ??= new(); set => meta = value; }

    /// <summary>The facets as a JSON object in text, for when you already have JSON. Use this or <see cref="Facets"/>, not both.</summary>
    public string? FacetsJson { get => facetsJson; set { facetsJson = value; facetsFromTyped = false; } }
    /// <summary>The meta as JSON text, for when you already have JSON. Use this or <see cref="Meta"/>, not both.</summary>
    public string? MetaJson { get => metaJson; set { metaJson = value; metaFromTyped = false; } }

    /// <summary>The searchable text in passages, each with optional JSON saying where it is (a section, a page). Words match within one chunk.</summary>
    public List<(string Text, string? LocJson)> Chunks { get; set; } = new();

    /// <summary>Optional dense embedding vector for semantic / hybrid search (null: none).</summary>
    public float[]? Vector { get; set; }

    /// <summary>Adds a passage of text, with where it is in the source (a page number, a section name, a timestamp) if you like.</summary>
    public DocInput AddChunk(string text, JsonNode? loc = null)
    {
        Chunks.Add((text, loc?.ToJsonString()));
        return this;
    }

    /// <summary>
    /// Readies the doc for writing, as Engine.Add and Ingest.Add do: typed facets and meta become their JSON text, and
    /// the title and aliases go into the hidden name field. Throws when both the typed and the JSON form are set.
    /// </summary>
    /// <summary>About how many bytes the doc takes in memory, as text and objects (after Prepare).</summary>
    internal long MemoryEstimate()
    {
        long chars = (Title?.Length ?? 0) + (facetsJson?.Length ?? 0) + (metaJson?.Length ?? 0);
        foreach (var (text, loc) in Chunks) chars += text.Length + (loc?.Length ?? 0);
        return 2 * chars + 64L * Chunks.Count + 4L * (Vector?.Length ?? 0) + 200;
    }

    internal void Prepare()
    {
        if (facets != null)
        {
            if (facetsJson != null && !facetsFromTyped) throw new ArgumentException($"doc \"{Id}\": set Facets or FacetsJson, not both");
            facetsJson = facets.Count > 0 ? facets.ToJsonString() : null;
            facetsFromTyped = true;
        }
        if (meta != null)
        {
            if (metaJson != null && !metaFromTyped) throw new ArgumentException($"doc \"{Id}\": set Meta or MetaJson, not both");
            metaJson = meta.Count > 0 ? meta.ToJsonString() : null;
            metaFromTyped = true;
        }
        AddNames(Aliases.Count > 0 ? Aliases : null);
    }

    internal void WriteJson(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("id", Id);
        if (Title != null) w.WriteString("title", Title);
        if (MetaJson != null)
        {
            w.WritePropertyName("meta");
            w.WriteRawValue(MetaJson, skipInputValidation: true);
        }
        if (FacetsJson != null)
        {
            w.WritePropertyName("facets");
            w.WriteRawValue(FacetsJson, skipInputValidation: true);
        }
        w.WriteStartArray("chunks");
        foreach (var (text, loc) in Chunks)
        {
            w.WriteStartObject();
            w.WriteString("text", text);
            if (loc != null)
            {
                w.WritePropertyName("loc");
                w.WriteRawValue(loc, skipInputValidation: true);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (Vector is { Length: > 0 } vec)
        {
            w.WriteStartArray("vector");
            for (int i = 0; i < vec.Length; i++) w.WriteNumberValue(vec[i]);
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>Hidden facet field holding the doc's names (title and aliases, as NameKey) for title matches.</summary>
    public const string NameField = "_name";
    const int MaxNames = 2000;

    /// <summary>A title or alias as compared with queries: its words, normalized like the index's, space-separated.</summary>
    internal static string NameKey(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        Span<char> scratch = stackalloc char[Tokenizer.MaxTokenLen];
        var words = new Tokenizer.Words(s, scratch);
        var sb = new System.Text.StringBuilder(s.Length);
        while (words.Next())
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(words.Word);
        }
        return sb.ToString();
    }

    /// <summary>Adds the _name facet (title plus aliases) unless the facets already have it (a stored doc).</summary>
    internal void AddNames(IEnumerable<string>? aliases)
    {
        if (FacetsJson != null && FacetsJson.Contains("\"" + NameField + "\"", StringComparison.Ordinal)) return;
        var keys = new List<string>(aliases == null ? 1 : 4);
        HashSet<string>? seen = aliases == null ? null : new HashSet<string>(StringComparer.Ordinal);
        if (Title != null)
        {
            string k = NameKey(Title);
            if (k.Length is > 0 and <= 200)
            {
                keys.Add(k);
                seen?.Add(k);
            }
        }
        if (aliases != null)
        {
            foreach (var s in aliases)
            {
                if (keys.Count >= MaxNames) break;
                string k = NameKey(s);
                if (k.Length is > 0 and <= 200 && seen!.Add(k)) keys.Add(k);
            }
        }
        if (keys.Count == 0) return;
        // NameKey only contains normalized word characters and ASCII spaces: no JSON escaping needed.
        var sb = new System.Text.StringBuilder(keys.Count * 24 + (FacetsJson?.Length ?? 0) + 16);
        sb.Append('{');
        if (FacetsJson != null)
        {
            var inner = FacetsJson.AsSpan().Trim();
            if (inner.Length >= 2) inner = inner[1..^1].Trim();
            if (inner.Length > 0) sb.Append(inner).Append(',');
        }
        sb.Append('"').Append(NameField).Append("\":[");
        for (int i = 0; i < keys.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(keys[i]).Append('"');
        }
        sb.Append("]}");
        facetsJson = sb.ToString(); // the field: a name added to typed facets keeps them typed
    }

    /// <summary>Parse {"id","title"?,"meta"?,"facets"?,"chunks":[{"text","loc"?}]}.</summary>
    public static DocInput Parse(JsonElement e)
    {
        var d = new DocInput { Id = e.GetProperty("id").GetString() ?? throw new FormatException("id") };
        if (e.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) d.Title = t.GetString();
        if (e.TryGetProperty("meta", out var m) && m.ValueKind != JsonValueKind.Undefined) d.MetaJson = m.GetRawText();
        if (e.TryGetProperty("facets", out var fc) && fc.ValueKind == JsonValueKind.Object) d.FacetsJson = fc.GetRawText();
        List<string>? aliases = null;
        if (e.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array)
            foreach (var a in al.EnumerateArray())
                if (a.ValueKind == JsonValueKind.String) (aliases ??= new()).Add(a.GetString()!);
        d.AddNames(aliases);
        foreach (var c in e.GetProperty("chunks").EnumerateArray())
        {
            string? loc = c.TryGetProperty("loc", out var l) ? l.GetRawText() : null;
            d.Chunks.Add((c.GetProperty("text").GetString() ?? "", loc));
        }
        if (e.TryGetProperty("vector", out var v) && v.ValueKind == JsonValueKind.Array)
        {
            int n = v.GetArrayLength();
            if (n > 0)
            {
                var arr = new float[n];
                int i = 0;
                foreach (var x in v.EnumerateArray()) arr[i++] = x.GetSingle();
                d.Vector = arr;
            }
        }
        return d;
    }
}

/// <summary>In-memory segment for ops not yet in a frozen segment (WAL replay/tail). Same behavior as the TS LiveSegment.</summary>
internal sealed class LiveSegment : Segment
{
    readonly List<DocEntry> docs = new();
    /// <summary>The docs as added (for freezing into a segment).</summary>
    public readonly List<DocInput> Inputs = new();
    readonly List<StoredChunk> records = new();
    readonly List<int> docFirst = new();
    readonly List<float[]?> vectors = new();
    int vectorDims;
    FacetIndex? facets;
    /// <summary>Per field: term -&gt; [chunk, tf, chunk, tf, ...].</summary>
    readonly Dictionary<string, List<int>>[] postings = [new(), new()];
    /// <summary>Per field: terms bucketed by first 1 and first 2 UTF-16 units (insertion order).</summary>
    readonly Dictionary<string, List<string>>[][] heads = [[new(), new()], [new(), new()]];

    public LiveSegment()
    {
        Name = "live";
        ChunkDoc = new uint[1024];
        ChunkLen = [new byte[1024], new byte[1024]];
        Deleted = new byte[1024];
    }

    public int Add(DocInput doc)
    {
        int d = NumDocs++;
        docs.Add(new DocEntry(doc.Id, doc.Title ?? "", doc.MetaJson));
        docFirst.Add(NumChunks);
        Inputs.Add(doc);
        if (doc.Vector is { Length: > 0 } v)
        {
            if (vectorDims == 0) vectorDims = v.Length;
            else if (v.Length != vectorDims)
                throw new ArgumentException($"doc \"{doc.Id}\": vector dimension mismatch (got {v.Length}, expected {vectorDims})");
            vectors.Add(VectorIndex.Normalize(v));
        }
        else vectors.Add(null);
        if (d >= Deleted.Length) Array.Resize(ref Deleted, Math.Max(d + 1, Deleted.Length * 2));
        var titleTokens = string.IsNullOrEmpty(doc.Title) ? new List<string>() : Tokenizer.Tokenize(doc.Title);
        int compatAt = TitleIntent.CompatIndex(titleTokens);
        var titleTf = new Dictionary<string, int>(StringComparer.Ordinal);
        // Cap title TF at 1 so repeating a keyword in a long title doesn't outrank a concise title.
        for (int i = 0; i < compatAt; i++) titleTf[titleTokens[i]] = 1;
        List<string>? compatTokens = null;
        if (compatAt < titleTokens.Count)
        {
            var seenCompat = new HashSet<string>(StringComparer.Ordinal);
            compatTokens = new List<string>(titleTokens.Count - compatAt);
            for (int i = compatAt; i < titleTokens.Count; i++)
                if (seenCompat.Add(titleTokens[i])) compatTokens.Add(titleTokens[i]);
        }
        foreach (var (text, loc) in doc.Chunks)
        {
            int c = NumChunks++;
            var tokens = Tokenizer.Tokenize(text);
            var chunkTf = CountTerms(tokens);
            int chunkLen = tokens.Count;
            if (compatTokens != null)
                foreach (var ct in compatTokens)
                    if (chunkTf.TryAdd(ct, 1)) chunkLen++;
            if (c >= ChunkDoc.Length)
            {
                int cap = Math.Max(c + 1, ChunkDoc.Length * 2);
                Array.Resize(ref ChunkDoc, cap);
                for (int f = 0; f < Fmt.NumFields; f++) Array.Resize(ref ChunkLen[f], cap);
            }
            ChunkDoc[c] = (uint)d;
            ChunkLen[Fmt.FTitle][c] = (byte)Fmt.LenCode(titleTokens.Count);
            ChunkLen[Fmt.FText][c] = (byte)Fmt.LenCode(chunkLen);
            SumLen[Fmt.FTitle] += Fmt.LenDecode(Fmt.LenCode(titleTokens.Count));
            SumLen[Fmt.FText] += Fmt.LenDecode(Fmt.LenCode(chunkLen));
            records.Add(new StoredChunk(text, loc));
            AddPostings(Fmt.FTitle, c, titleTf);
            AddPostings(Fmt.FText, c, chunkTf);
        }
        return d;
    }

    /// <summary>Term frequencies in first-occurrence order (Dictionary enumerates in insertion order).</summary>
    static Dictionary<string, int> CountTerms(List<string> tokens)
    {
        var m = new Dictionary<string, int>();
        foreach (var t in tokens) m[t] = m.TryGetValue(t, out int n) ? n + 1 : 1;
        return m;
    }

    void AddPostings(int field, int c, Dictionary<string, int> tf)
    {
        var map = postings[field];
        foreach (var (t, n) in tf)
        {
            if (map.TryGetValue(t, out var list)) list.Add(c);
            else
            {
                map[t] = list = new List<int> { c };
                for (int k = 0; k < 2 && t.Length > k; k++)
                {
                    var hm = heads[field][k];
                    string key = t[..(k + 1)];
                    if (!hm.TryGetValue(key, out var arr)) hm[key] = arr = new List<string>();
                    arr.Add(t);
                }
            }
            list.Add(n);
        }
    }

    public override DocEntry Doc(int d) => docs[d];

    public override bool Lookup(int field, string term, byte[] termBytes, out TermRef r)
    {
        r = default;
        if (!postings[field].TryGetValue(term, out var l)) return false;
        r.Df = l.Count >> 1;
        r.Live = l;
        return true;
    }

    public override int Decode(in TermRef r, uint[] ids, uint[] tfs)
    {
        var l = r.Live!;
        int n = l.Count >> 1;
        for (int i = 0, j = 0; i < n; i++, j += 2)
        {
            ids[i] = (uint)l[j];
            tfs[i] = (uint)l[j + 1];
        }
        return n;
    }

    public override void OrIdsInto(in TermRef r, ulong[] dst)
    {
        var l = r.Live!;
        for (int j = 0; j < l.Count; j += 2)
        {
            int c = l[j];
            dst[c >> 6] |= 1UL << c;
        }
    }

    public override int DecodeFiltered(in TermRef r, int[] cand, int nCand, uint[] ids, uint[] tfs, uint[] tmpA, uint[] tmpB)
    {
        var l = r.Live!;
        int outN = 0, ci = 0;
        for (int j = 0; j < l.Count && ci < nCand; j += 2)
        {
            int c = l[j];
            ci = Gallop(cand, nCand, ci, c);
            if (ci < nCand && cand[ci] == c)
            {
                ids[outN] = (uint)c;
                tfs[outN++] = (uint)l[j + 1];
            }
        }
        return outN;
    }

    public override IReadOnlyList<(string Term, int Df)> PrefixTerms(int field, string prefix, byte[] pb, int limit)
    {
        if (prefix.Length == 0) return [];
        string key = prefix.Length >= 2 ? prefix[..2] : prefix;
        if (!heads[field][Math.Min(prefix.Length, 2) - 1].TryGetValue(key, out var bucket)) return [];
        var top = new TopK<string>(limit);
        var map = postings[field];
        foreach (var t in bucket)
        {
            if (!t.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int df = map[t].Count >> 1;
            if (top.WouldAdd(df)) top.Add(df, t);
        }
        return top.Items.Select(x => (x.Item, x.Score)).ToArray();
    }

    public override StoredChunk ReadChunk(int c) => records[c];

    public override int DocChunks(int d, out int first)
    {
        first = docFirst[d];
        return (d + 1 < NumDocs ? docFirst[d + 1] : NumChunks) - first;
    }

    public override string? DocFacetsJson(int d, IReadOnlySet<string>? only = null) =>
        only == null ? FacetIndex.WithoutHidden(Inputs[d].FacetsJson) : Facets.DocJson(d, only);

    /// <summary>Rebuilt on first use after adds (the live segment is small). Read without the lock when current: every search reads it.</summary>
    public override FacetIndex Facets
    {
        get
        {
            if (Volatile.Read(ref facets) is { } cur && cur.NumDocs == NumDocs) return cur;
            lock (docFirst)
            {
                if (facets == null || facets.NumDocs != NumDocs) Volatile.Write(ref facets, FacetIndex.Build(NumDocs, d => Inputs[d].FacetsJson));
                return facets;
            }
        }
    }

    /// <summary>Terms within k edits of w (first char fixed), both fields: brute force over the first-char bucket.</summary>
    public void Fuzzy(string w, int k, bool prefix, Action<string, int, int> found)
    {
        if (w.Length == 0) return;
        for (int f = 0; f < Fmt.NumFields; f++)
        {
            if (!heads[f][0].TryGetValue(w[..1], out var bucket)) continue;
            foreach (var t in bucket)
            {
                int d = Vocabulary.Distance(w, t, k, prefix);
                if (d <= k) found(t, d, postings[f][t].Count >> 1);
            }
        }
    }

    public override int VectorDims => vectorDims;

    public override void SearchVectors(ReadOnlySpan<float> qNorm, ReadOnlySpan<sbyte> qQuant, float qScale,
        byte[] excl, bool exclAny, int limit, float minScore, List<(int Doc, float Score)> top,
        int[]? localGroups = null, int maxPerGroup = 0, int probes = 0)
    {
        if (limit <= 0 || vectorDims == 0 || qNorm.Length != vectorDims) return;
        int n = NumDocs;
        bool checkExcl = exclAny && excl.Length >= n;
        float cut = minScore;
        if (localGroups != null && maxPerGroup > 0)
        {
            var dq = new DistinctTopK<(int Doc, float Score)>(limit, maxPerGroup, (a, b) =>
            {
                int c = b.Score.CompareTo(a.Score);
                return c != 0 ? c : a.Doc.CompareTo(b.Doc);
            });
            for (int d = 0; d < n; d++)
            {
                if (checkExcl && excl[d] != 0) continue;
                var dv = vectors[d];
                if (dv == null) continue;
                float cos = VectorIndex.DotFloat(qNorm, dv);
                if (cos < cut) continue;
                if (dq.IsFull && cos <= dq.Worst.Score) continue;
                int lg = (uint)d < (uint)localGroups.Length ? localGroups[d] : -1;
                long key = lg >= 0 ? lg : -(long)d - 1;
                dq.Offer((d, cos), key);
                if (dq.IsFull && dq.Worst.Score > cut) cut = dq.Worst.Score;
            }
            top.AddRange(dq.ToList());
            return;
        }
        int cnt = top.Count;
        if (cnt >= limit && top[^1].Score > cut) cut = top[^1].Score;
        for (int d = 0; d < n; d++)
        {
            if (checkExcl && excl[d] != 0) continue;
            var dv = vectors[d];
            if (dv == null) continue;
            float cos = VectorIndex.DotFloat(qNorm, dv);
            if (cos < cut) continue;
            if (cnt >= limit && cos <= top[^1].Score) continue;
            int at = cnt;
            while (at > 0 && top[at - 1].Score < cos) at--;
            top.Insert(at, (d, cos));
            if (top.Count > limit) top.RemoveAt(limit);
            cnt = top.Count;
            if (cnt == limit && top[^1].Score > cut) cut = top[^1].Score;
        }
    }

    public int Df(string t)
    {
        int n = 0;
        for (int f = 0; f < Fmt.NumFields; f++) if (postings[f].TryGetValue(t, out var l)) n += l.Count >> 1;
        return n;
    }
}
