using System.Globalization;

namespace Rapu;

/// <summary>
/// A rank layer: a step that runs over the top results after the engine's own ranking and adds to (or takes
/// from) their bonus; results are then put back in rank order. The engine's own steps are layers too (title
/// match, phrase, preferences); a host adds its own with RapuEngine.AddLayer. Layers run in order: built-in first,
/// then the host's in the order added. A layer sees only the top `Window` results, so it reorders what the
/// engine found; it cannot bring in docs from further down than that.
///
/// A search with no active layer pays nothing for the mechanism.
/// </summary>
public interface IRankLayer
{
    /// <summary>A short name, shown in search profiles (<see cref="SearchOptions.Profile"/>).</summary>
    string Name { get; }
    /// <summary>How many top results this layer needs ranked for this request (0: it will not run, or the page is enough).</summary>
    int Window(RankRequest request) => 0;
    /// <summary>Adjust bonuses (RankContext.Add). True when anything changed: the results are then re-sorted.</summary>
    bool Apply(RankContext context);
}

/// <summary>
/// One request-time preference: results with `Value` in `Field` (or with the id, for Field "_id") gain Weight;
/// with no Value, results gain Weight times their number in `Field` (a column or a number field).
/// A request may carry many (a shopper's brands and viewed items): ids and values are looked up per result, so
/// the cost stays flat as they grow; preferences no result in the window has cost only their table entry.
/// </summary>
public sealed record Preference(string Field, string? Value, double Weight)
{
    /// <summary>Use as <see cref="Field"/> to prefer a document by its id: <c>new Preference(Preference.IdField, "sku-1042", 10)</c>.</summary>
    public const string IdField = "_id";

    /// <summary>"field:value", "field:value*2.5", "_id:abc*3", "field*0.1" (a number field or column). Null when empty.</summary>
    public static Preference? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        double weight = 1;
        int star = s.LastIndexOf('*');
        if (star > 0 && double.TryParse(s.AsSpan(star + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double w) && double.IsFinite(w))
        {
            weight = w;
            s = s[..star];
        }
        int colon = s.IndexOf(':');
        if (colon == 0) return null;
        return colon < 0 ? new Preference(s, null, weight) : new Preference(s[..colon], s[(colon + 1)..], weight);
    }
}

/// <summary>
/// A result placed at a fixed position (1 = first), whatever its rank: a promoted product, an editor's pick.
/// The doc may be anywhere in the index (it needn't match the query words or rank near the top), but it must
/// pass the search's filters and ranges; a deleted or unknown id, or a filtered-out doc, is skipped. It appears
/// only at its position, not again further down, and is marked Hit.Pinned. Relevance order only (not with Sort).
/// </summary>
public sealed record Pin(string Id, int Position)
{
    /// <summary>"id@3". Null when there is no "@position" (a positive whole number) after a non-empty id.</summary>
    public static Pin? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        int at = s.LastIndexOf('@');
        return at > 0 && int.TryParse(s.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int pos) && pos >= 1
            ? new Pin(s[..at], pos)
            : null;
    }

    /// <summary>The text form <see cref="Parse"/> reads: "id@position".</summary>
    public override string ToString() => $"{Id}@{Position}";
}

/// <summary>What a layer may know about the request before it runs.</summary>
public sealed class RankRequest
{
    /// <summary>The query as typed.</summary>
    public string Query { get; internal init; } = "";
    /// <summary>Results on the page.</summary>
    public int Limit { get; internal init; }
    /// <summary>The search's preferences (<see cref="SearchOptions.Prefer"/>), empty when it has none.</summary>
    public IReadOnlyList<Preference> Preferences { get; internal init; } = [];
}

/// <summary>The results a layer works on, and what it can read about them.</summary>
public sealed class RankContext
{
    /// <summary>What the search asked for.</summary>
    public RankRequest Request { get; internal init; } = null!;
    /// <summary>The top results, best first as ranked so far (at least the page; up to the largest window asked for).</summary>
    public IReadOnlyList<Hit> Hits => Result.Hits;

    internal SearchResult Result = null!;
    internal Segment[] Segs = [];
    internal FacetRun? Fr;
    internal CategoryMatch.Members? CatInside;
    internal SearchProfile? Prof;
    internal PostRank Post = null!;

    /// <summary>Add to a result's rank (negative: demote). Scores are BM25-sized: a few units move a result a long way.</summary>
    public void Add(Hit hit, double bonus) => hit.Bonus += bonus;

    /// <summary>The result's number in `field`: a column of that name, else the doc's own first value. NaN: none.</summary>
    public double Number(Hit hit, string field)
    {
        var seg = hit.Seg;
        int d = (int)seg.ChunkDoc[hit.Chunk];
        if (seg.ColumnDef(field) is { } col) return seg.ColumnValues(col).V[d];
        if (!seg.Facets.Fields.TryGetValue(field, out var f) || f.NumNumberDocs == 0) return double.NaN;
        int k = f.NDocs.BinarySearch(d);
        return k < 0 ? double.NaN : f.Nums[f.NStart[k]];
    }

    /// <summary>Whether the result's doc has `value` in keyword field `field`.</summary>
    public bool Has(Hit hit, string field, string value)
    {
        var seg = hit.Seg;
        if (!seg.Facets.Fields.TryGetValue(field, out var f)) return false;
        int id = f.ValueId(value);
        if (id < 0) return false;
        int k = f.KDocs.BinarySearch((int)seg.ChunkDoc[hit.Chunk]);
        if (k < 0) return false;
        var start = f.KStart;
        return f.KVals[start[k]..start[k + 1]].Contains(id);
    }
}

/// <summary>search.json "titleMatch" (PostRank.TitleMatch).</summary>
sealed class TitleMatchLayer : IRankLayer
{
    public static readonly TitleMatchLayer Instance = new();
    public string Name => "titleMatch";

    public bool Apply(RankContext c)
    {
        if (!c.Post.TitleMatchActive) return false;
        bool found = c.Post.TitleMatch(c.Result, c.Segs, c.Fr, c.CatInside);
        c.Prof?.Mark("title match", found ? "found" : null);
        return found;
    }
}

/// <summary>Title-intent adjustment: demotes compatibility-clause-only matches and accessory-modifier titles.</summary>
sealed class TitleIntentLayer : IRankLayer
{
    public static readonly TitleIntentLayer Instance = new();
    public string Name => "titleIntent";

    public bool Apply(RankContext c)
    {
        if (!c.Post.TitleIntentActive) return false;
        bool changed = c.Post.TitleIntentScore(c.Result);
        if (changed) c.Prof?.Mark("title intent", $"adjusted among {c.Result.Hits.Count} results");
        return changed;
    }
}

/// <summary>search.json "phrase" (PostRank.Phrase).</summary>
sealed class PhraseLayer : IRankLayer
{
    public static readonly PhraseLayer Instance = new();
    public string Name => "phrase";

    public bool Apply(RankContext c)
    {
        if (!c.Post.PhraseActive(c.Result)) return false;
        c.Post.Phrase(c.Result);
        c.Prof?.Mark("phrase scoring", $"{c.Result.Hits.Count} results (reads their passages)");
        return true;
    }
}

/// <summary>Request-time preferences (SearchOptions.Prefer): the caller's own signals, applied to the top results.</summary>
sealed class PreferenceLayer : IRankLayer
{
    public static readonly PreferenceLayer Instance = new();
    public string Name => "prefer";

    public bool Apply(RankContext c)
    {
        var prefs = c.Request.Preferences;
        if (prefs.Count == 0 || c.Result.Hits.Count == 0) return false;
        // Grouped so the cost per result doesn't grow with the number of preferences (a shopper's whole history):
        // ids in one table, values one table per field, numbers one weight per field.
        Dictionary<string, double>? ids = null;
        Dictionary<string, Dictionary<string, double>>? byField = null;
        Dictionary<string, double>? byNumber = null;
        foreach (var p in prefs)
        {
            if (p.Weight == 0) continue;
            if (p.Value == null)
            {
                byNumber ??= new(StringComparer.Ordinal);
                byNumber[p.Field] = byNumber.GetValueOrDefault(p.Field) + p.Weight;
            }
            else if (p.Field == Preference.IdField)
            {
                ids ??= new(StringComparer.Ordinal);
                ids[p.Value] = ids.GetValueOrDefault(p.Value) + p.Weight;
            }
            else
            {
                byField ??= new(StringComparer.Ordinal);
                if (!byField.TryGetValue(p.Field, out var values)) byField[p.Field] = values = new(StringComparer.Ordinal);
                values[p.Value] = values.GetValueOrDefault(p.Value) + p.Weight;
            }
        }
        // Per segment: each field's preferred values as the segment's value ids, with their weights.
        var segValues = byField != null ? new Dictionary<Segment, List<(FacetField F, Dictionary<int, double> W)>>(ReferenceEqualityComparer.Instance) : null;
        List<(FacetField F, Dictionary<int, double> W)> ValuesIn(Segment seg)
        {
            if (segValues!.TryGetValue(seg, out var parts)) return parts;
            parts = new();
            foreach (var (field, values) in byField!)
            {
                if (!seg.Facets.Fields.TryGetValue(field, out var f)) continue;
                var w = new Dictionary<int, double>();
                foreach (var (v, weight) in values)
                    if (f.ValueId(v) is int id and >= 0) w[id] = weight;
                if (w.Count > 0) parts.Add((f, w));
            }
            return segValues[seg] = parts;
        }
        bool changed = false;
        foreach (var h in c.Result.Hits)
        {
            double add = 0;
            if (ids != null && ids.TryGetValue(h.Id, out double w)) add += w;
            int d = (int)h.Seg.ChunkDoc[h.Chunk];
            if (segValues != null)
                foreach (var (f, weights) in ValuesIn(h.Seg))
                {
                    int k = f.KDocs.BinarySearch(d);
                    if (k < 0) continue;
                    var start = f.KStart;
                    var vals = f.KVals;
                    for (int i = start[k]; i < start[k + 1]; i++)
                        if (weights.TryGetValue(vals[i], out double vw)) add += vw;
                }
            if (byNumber != null)
                foreach (var (field, weight) in byNumber)
                {
                    double v = c.Number(h, field);
                    if (!double.IsNaN(v)) add += weight * v;
                }
            if (add == 0 || !double.IsFinite(add)) continue;
            h.Bonus += add;
            changed = true;
        }
        c.Prof?.Mark("preferences", $"{prefs.Count} over {c.Result.Hits.Count} results");
        return changed;
    }
}
