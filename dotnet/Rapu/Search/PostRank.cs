namespace Rapu;

/// <summary>
/// Ranking steps after the engine's top-k (search.json "titleMatch" and "phrase"):
///  - title match: docs whose title or an alias equals the whole query (as NameKey: words only) join the
///    results, ranked as matching every word plus the weight;
///  - phrase: the top `window` results gain weight / gap for each pair of neighbouring query words found
///    in order within `distance` words in the title or the best passage; with "quoted words", results
///    lacking a quoted pair side by side go after those that have them.
/// The engine ranks `window` results instead of the page (SearchOptions.Window) so that phrase matches
/// from further down can move up.
/// </summary>
sealed class PostRank
{
    readonly SearchConfig cfg;
    /// <summary>Query tokens in order (duplicates kept), and the distinct ones: the engine's word groups.</summary>
    readonly List<string> seq, words = new();
    /// <summary>Neighbouring query words (group indices), and exact quoted word-group sequences.</summary>
    readonly List<(int A, int B)> pairs = new();
    readonly List<int[]> quotedSeqs = new();
    public readonly int Window;
    /// <summary>Max docs one title match adds.</summary>
    const int MaxTitleDocs = 20;

    public PostRank(string query, SearchConfig cfg, SearchOptions? o = null, IRankLayer[]? layers = null)
    {
        this.cfg = cfg;
        seq = Tokenizer.Tokenize(query);
        Dictionary<string, int>? idx = seq.Count > 8 ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
        int IndexOfWord(string w)
        {
            if (idx != null) return idx.TryGetValue(w, out int pos) ? pos : -1;
            return words.IndexOf(w);
        }
        foreach (var w in seq)
            if (IndexOfWord(w) < 0 && words.Count < 32)
            {
                if (idx != null) idx[w] = words.Count;
                words.Add(w);
            }
        for (int i = 0; i + 1 < seq.Count; i++)
        {
            int a = IndexOfWord(seq[i]), b = IndexOfWord(seq[i + 1]);
            if (a >= 0 && b >= 0 && a != b && !pairs.Contains((a, b))) pairs.Add((a, b));
        }
        foreach (var span in QuotedSpans(query))
        {
            var toks = Tokenizer.Tokenize(span);
            if (toks.Count < 2) continue;
            var ids = new List<int>(toks.Count);
            foreach (var tok in toks)
                if (IndexOfWord(tok) is int g and >= 0) ids.Add(g);
            if (ids.Count >= 2) quotedSeqs.Add(ids.ToArray());
        }
        Window = phraseWindow = (cfg.PhraseWeight > 0 && pairs.Count > 0) || quotedSeqs.Count > 0 ? cfg.PhraseWindow : 0;
        if (TitleIntentActive && cfg.CategoryFields.Count > 0 && !(seq.Count == 1 && Morphology.IsStopWord(seq[0])))
            Window = Math.Max(Window, cfg.PhraseWindow);
        hostLayers = layers ?? [];
        var rulePins = cfg.PinsFor(query);
        if (o?.Pins is { Count: > 0 } || rulePins.Count > 0)
        {
            pins = [.. o?.Pins ?? [], .. rulePins];
            // One more ranked result per pin: a pinned doc taken out of the ranked list leaves the page full.
            Window = Math.Max(Window, Math.Min((o?.Limit ?? 10) + pins.Count, SearchOptions.MaxLayerWindow));
        }
        if (o?.Prefer is { Count: > 0 } || hostLayers.Length > 0)
        {
            request = new RankRequest { Query = query, Limit = o?.Limit ?? 10, Preferences = o?.Prefer ?? [] };
            if (request.Preferences.Count > 0) Window = Math.Max(Window, Math.Clamp(o!.PreferWindow, 1, SearchOptions.MaxLayerWindow));
            foreach (var layer in hostLayers) Window = Math.Max(Window, Math.Min(layer.Window(request), SearchOptions.MaxLayerWindow));
        }
    }

    static IEnumerable<string> QuotedSpans(string q)
    {
        int open = -1;
        for (int i = 0; i < q.Length; i++)
        {
            if (q[i] is not ('"' or '“' or '”')) continue;
            if (open < 0) open = i + 1;
            else
            {
                yield return q[open..i];
                open = -1;
            }
        }
        if (open >= 0) yield return q[open..]; // still typing the closing quote
    }

    /// <summary>The host's layers (IRankLayer), run after the engine's own; and the request they see (null: neither preferences nor host layers).</summary>
    readonly IRankLayer[] hostLayers;
    readonly RankRequest? request;
    readonly int phraseWindow;
    /// <summary>The request's pins, then search.json's for this query (null: none).</summary>
    readonly List<Pin>? pins;

    internal bool TitleMatchActive => cfg.TitleMatchWeight > 0 && seq.Count > 0;
    internal bool TitleIntentActive => cfg.TitleMatchWeight > 0 && seq.Count > 0 && seq.Count <= 6;
    internal bool PhraseActive(SearchResult r) => phraseWindow > 0 && r.Hits.Count > 0 && (r.Groups.Count > 1 || quotedSeqs.Count > 0);

    public SearchResult Apply(SearchResult r, int limit, Segment[] segs, FacetRun? fr, long t0, SearchProfile? prof = null, CategoryMatch.Members? catInside = null,
        IdMap? docMap = null, Action<SearchResult>? fuse = null, DistinctRun? distinct = null)
    {
        var ctx = new RankContext { Request = request!, Result = r, Segs = segs, Fr = fr, CatInside = catInside, Prof = prof, Post = this };
        bool reorder = false;
        // The engine's own layers, then optional hybrid vector RRF fusion, then preferences and host layers.
        reorder |= TitleMatchLayer.Instance.Apply(ctx);
        reorder |= TitleIntentLayer.Instance.Apply(ctx);
        reorder |= PhraseLayer.Instance.Apply(ctx);
        if (fuse != null)
        {
            if (reorder)
            {
                var sorted = r.Hits.OrderByDescending(h => h.PhraseOk).ThenByDescending(h => h.Rank).ToList();
                r.Hits.Clear();
                r.Hits.AddRange(sorted);
                reorder = false;
            }
            fuse(r);
        }
        if (request != null)
        {
            reorder |= PreferenceLayer.Instance.Apply(ctx);
            foreach (var layer in hostLayers)
            {
                bool changed = layer.Apply(ctx);
                reorder |= changed;
                prof?.Mark("layer " + layer.Name, changed ? "changed" : null);
            }
        }
        if (reorder)
        {
            // Stable: equal ranks keep the engine's order (segment, then doc order).
            var sorted = r.Hits.OrderByDescending(h => h.PhraseOk).ThenByDescending(h => h.Rank).ToList();
            r.Hits.Clear();
            r.Hits.AddRange(sorted);
        }
        if (distinct != null) distinct.CollapseHits(r.Hits, limit, distinct.MaxPerGroup);
        if (pins != null && docMap != null) Place(r, limit, segs, fr, docMap, prof);
        if (r.Hits.Count > limit) r.Hits.RemoveRange(limit, r.Hits.Count - limit);
        // Title matches count as matching every word: the total is at least the full matches shown. Not every
        // hit: when few docs match every word, docs matching some of them fill the page, and don't count.
        if (distinct != null)
        {
            var fullGroups = new HashSet<long>();
            foreach (var h in r.Hits)
                if (h.Matched >= r.Groups.Count)
                {
                    int d = (int)h.Seg.ChunkDoc[h.Chunk];
                    int g = distinct.GroupId(h.Seg, d);
                    fullGroups.Add(g >= 0 ? g : -(((long)h.Chunk << 32) | (uint)d) - 1);
                }
            r.Total = Math.Max(r.Total, fullGroups.Count);
        }
        else
        {
            int full = 0;
            foreach (var h in r.Hits) if (h.Matched >= r.Groups.Count) full++;
            r.Total = Math.Max(r.Total, full);
        }
        r.TookMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        return r;
    }

    /// <summary>
    /// Put each pinned doc at its position (Pin): taken out of the ranked list if it is there, else looked up by
    /// id. Skipped when the id is unknown or deleted, or the search's filters exclude it. With fewer results
    /// than its position the doc goes last; past the page asked for (limit) it is only taken out of the ranked
    /// list, so that paging shows it once, at its position. Two pins on one position keep their order (the
    /// request's before search.json's); a doc pinned twice takes its first pin.
    /// </summary>
    void Place(SearchResult r, int limit, Segment[] segs, FacetRun? fr, IdMap docMap, SearchProfile? prof)
    {
        var placed = new List<(Hit Hit, int Position)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var added = new List<Hit>();
        foreach (var pin in pins!)
        {
            if (!seen.Add(pin.Id) || !docMap.TryGet(pin.Id, out var loc)) continue;
            int si = Array.IndexOf(segs, loc.Seg);
            if (si < 0) continue;
            var excl = fr?.Excl(si, false) ?? loc.Seg.Deleted;
            if (loc.Ord < excl.Length && excl[loc.Ord] != 0) continue;
            int at = r.Hits.FindIndex(h => h.Seg == loc.Seg && h.Seg.ChunkDoc[h.Chunk] == loc.Ord);
            if (at >= 0 && pin.Position > limit)
            {
                r.Hits.RemoveAt(at); // shown on a later page, at its position
                continue;
            }
            if (pin.Position > limit) continue;
            Hit hit;
            if (at >= 0)
            {
                hit = r.Hits[at];
                r.Hits.RemoveAt(at);
            }
            else
            {
                if (loc.Seg.DocChunks(loc.Ord, out int first) == 0) continue;
                hit = new Hit { Seg = loc.Seg, Chunk = first };
                added.Add(hit);
            }
            hit.Pinned = true;
            placed.Add((hit, pin.Position));
        }
        if (added.Count > 0) SearchIndex.Materialize(added);
        // Lowest positions first (stable: equal positions keep pin order), so each lands where asked with the
        // ones before it already in place; a second pin on a taken position goes right after the first.
        int prev = -1;
        foreach (var (hit, position) in placed.OrderBy(p => p.Position))
        {
            int at = Math.Min(Math.Max(position - 1, prev + 1), r.Hits.Count);
            r.Hits.Insert(at, hit);
            prev = at;
        }
        prof?.Mark("pins", $"{placed.Count} of {pins.Count} placed");
    }

    internal bool TitleMatch(SearchResult r, Segment[] segs, FacetRun? fr, CategoryMatch.Members? catInside)
    {
        var keys = new List<string> { string.Join(' ', seq) };
        if (r.Corrections.Count > 0)
        {
            string fixedKey = string.Join(' ', seq.Select(w => r.Corrections.GetValueOrDefault(w, w)));
            if (fixedKey != keys[0]) keys.Add(fixedKey);
        }
        var found = new List<(int Si, int Doc, float Boost)>();
        var seen = new HashSet<(int, int)>();
        for (int si = 0; si < segs.Length; si++)
        {
            var seg = segs[si];
            if (!seg.Facets.Fields.TryGetValue(DocInput.NameField, out var f)) continue;
            var excl = fr?.Excl(si, false) ?? seg.Deleted;
            float[]? boost = null;
            bool boostRead = false;
            foreach (var key in keys)
            {
                int id = f.ValueId(key);
                if (id < 0) continue;
                var vs = f.VStart;
                foreach (int d in f.VDocs[vs[id]..vs[id + 1]])
                {
                    if (d < excl.Length && excl[d] != 0) continue;
                    if (!seen.Add((si, d))) continue;
                    if (!boostRead)
                    {
                        boost = SearchIndex.Boosts(seg, cfg).B;
                        boostRead = true;
                    }
                    found.Add((si, d, boost?[d] ?? 0));
                }
            }
        }
        if (found.Count == 0) return false;
        int matched = r.Groups.Count, exact = r.Pass == 2 ? r.Groups.Count : 0;
        var added = new List<Hit>();
        foreach (var (si, d, b) in found.OrderByDescending(x => x.Boost).Take(MaxTitleDocs))
        {
            var seg = segs[si];
            var have = r.Hits.Find(h => h.Seg == seg && h.Seg.ChunkDoc[h.Chunk] == d);
            if (have != null)
            {
                // Already a result: it counts as matching every word, plus the weight.
                have.Matched = Math.Max(have.Matched, matched);
                have.Exact = Math.Max(have.Exact, exact);
                have.Bonus += cfg.TitleMatchWeight;
                continue;
            }
            if (seg.DocChunks(d, out int first) == 0) continue;
            double bonus = cfg.TitleMatchWeight + (catInside?.Has(seg, d) == true ? cfg.CategoryWeight : 0);
            var h = new Hit { Seg = seg, Chunk = first, Matched = matched, Exact = exact, Boost = b, Bonus = bonus };
            added.Add(h);
            r.Hits.Add(h);
        }
        SearchIndex.Materialize(added);
        return true;
    }

    internal bool TitleIntentScore(SearchResult r)
    {
        if (r.Hits.Count <= 1 || r.Groups.Count == 0) return false;
        double penalty = Math.Min(cfg.TitleMatchWeight * 0.5, 25);
        if (penalty <= 0) return false;
        var qSing = new HashSet<string>(StringComparer.Ordinal);
        bool asksAcc = false;
        foreach (var w in seq)
        {
            string s = CategoryMatch.Singular(w);
            qSing.Add(s);
            if (TitleIntent.IsAccessoryWord(s)) asksAcc = true;
        }
        if (r.Corrections.Count > 0)
            foreach (var cw in r.Corrections.Values)
            {
                string s = CategoryMatch.Singular(cw);
                qSing.Add(s);
                if (TitleIntent.IsAccessoryWord(s)) asksAcc = true;
            }
        var snippetTerms = SearchIndex.GetSnippetTerms(r);
        int ng = Math.Min(r.Groups.Count, 32);
        bool changed = false;
        foreach (var h in r.Hits)
        {
            double delta = TitleIntent.ScoreTitle(h.Title, snippetTerms, ng, qSing, asksAcc, penalty);
            if (delta != 0)
            {
                h.Bonus += delta;
                changed = true;
            }
        }
        return changed;
    }

    internal void Phrase(SearchResult r)
    {
        int ng = Math.Min(r.Groups.Count, 32);
        var activePairs = pairs.Where(p => p.A < ng && p.B < ng).ToArray();
        var activeQuoted = quotedSeqs.Where(s => s.All(g => g < ng)).ToArray();
        if (activePairs.Length == 0 && activeQuoted.Length == 0) return;
        // Share the cached term -> group mask dictionary with MakeSnippets.
        var lookup = SearchIndex.GetSnippetTerms(r).GetAlternateLookup<ReadOnlySpan<char>>();
        SearchIndex.PrefetchChunks(r.Hits);
        // Passages on up to 8 threads only while few searches run (under load, splitting costs others CPU).
        Parallel.ForEach(r.Hits, new ParallelOptions { MaxDegreeOfParallelism = Threads.Limit(r.Hits.Count >= 4 && SearchIndex.FewSearching(8) ? Math.Min(8, r.Hits.Count) : 1) }, h =>
        {
            Span<char> scratch = stackalloc char[Tokenizer.MaxTokenLen];
            h.Stored ??= h.Seg.ReadChunk(h.Chunk);
            Span<int> gaps = activePairs.Length <= 64 ? stackalloc int[activePairs.Length] : new int[activePairs.Length];
            gaps.Fill(int.MaxValue);
            Span<bool> qFound = activeQuoted.Length <= 32 ? stackalloc bool[activeQuoted.Length] : new bool[activeQuoted.Length];
            Span<int> last = stackalloc int[32];
            var seqMasks = activeQuoted.Length > 0 ? new List<uint>(64) : null;
            for (int ti = 0; ti < 2; ti++)
            {
                string text = ti == 0 ? h.Title : h.Stored.Value.Text;
                last.Fill(-1);
                seqMasks?.Clear();
                int p = 0;
                var words = new Tokenizer.Words(text, scratch);
                while (words.Next())
                {
                    uint m = lookup.TryGetValue(words.Word, out uint gm) ? gm : 0;
                    seqMasks?.Add(m);
                    if (m != 0)
                    {
                        for (int i = 0; i < activePairs.Length; i++)
                        {
                            var (a, b) = activePairs[i];
                            if ((m >> b & 1) != 0 && last[a] >= 0) gaps[i] = Math.Min(gaps[i], p - last[a]);
                        }
                        for (int g = 0; g < ng; g++)
                            if ((m >> g & 1) != 0) last[g] = p;
                    }
                    p++;
                }
                if (seqMasks != null)
                {
                    var sm = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(seqMasks);
                    for (int qi = 0; qi < activeQuoted.Length; qi++)
                    {
                        if (qFound[qi]) continue;
                        var qs = activeQuoted[qi];
                        int ql = qs.Length;
                        if (sm.Length < ql) continue;
                        uint firstBit = 1u << qs[0];
                        for (int pos = 0; pos + ql <= sm.Length; pos++)
                        {
                            if ((sm[pos] & firstBit) == 0) continue;
                            bool match = true;
                            for (int j = 1; j < ql; j++)
                                if ((sm[pos + j] & (1u << qs[j])) == 0) { match = false; break; }
                            if (match) { qFound[qi] = true; break; }
                        }
                    }
                }
            }
            double bonus = 0;
            for (int i = 0; i < activePairs.Length; i++)
                if (gaps[i] <= cfg.PhraseDistance) bonus += 1.0 / gaps[i];
            bool ok = true;
            for (int qi = 0; qi < activeQuoted.Length; qi++)
                if (!qFound[qi]) { ok = false; break; }
            h.Bonus += cfg.PhraseWeight * bonus;
            h.PhraseOk = ok;
        });
    }
}
