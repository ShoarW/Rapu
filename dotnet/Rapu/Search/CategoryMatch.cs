using System.Runtime.CompilerServices;

namespace Rapu;

/// <summary>
/// search.json "categoryMatch":
///  1. Positive category match: the category values a query names. A value's last level is split into the names
///     it lists ("LED &amp; LCD TVs": "led tv", "lcd tv"); the query names it when
///      - the query's words are the end of one of those names ("laptop": "Traditional Laptops", not "Laptop Accessories"),
///      - the query ends with a whole name ("black air fryer": "Air Fryers"), or
///      - (fallback when neither matches) a query tail ends one of those names ("smart tv": "LED &amp; LCD TVs").
///     Mixed umbrella leaves ("Household Batteries, Chargers &amp; Accessories") and brand/device leaves under
///     accessory/component ancestors ("Keyboards › iPad") are skipped unless the query names that ancestor.
///     Of the values named, only the most specific count: one with a named subcategory is left out.
///  2. Non-accessory preference: when a query names no category and asks for no accessory word ("iphone",
///     "macbook", "ipad", "kindle", "dyson", "gopro"), documents outside accessory/parts categories gain
///     CategoryWeight so primary products rank ahead of cases, screen protectors, chargers and mounts.
/// Words compare singular (simple English plural rules), case and accents ignored (Tokenizer).
/// </summary>
static class CategoryMatch
{
    /// <summary>Per segment field (immutable once built; a live segment's facets are rebuilt as it grows).</summary>
    sealed class Names(string separator)
    {
        public readonly string Separator = separator;
        /// <summary>Every word-suffix of every name -&gt; value ids; and whole names -&gt; value ids.</summary>
        public readonly Dictionary<string, List<int>> Suffix = new(StringComparer.Ordinal), Whole = new(StringComparer.Ordinal);
        /// <summary>Value ids whose leaf sits under an accessory/component ancestor: only match when query contains one of these singular words.</summary>
        public readonly Dictionary<int, HashSet<string>> RequireAncestor = new();
        /// <summary>Value ids whose non-root path contains an accessory/parts category segment.</summary>
        public readonly List<int> AccessoryIds = new();
    }

    sealed class AccessoryCache(int docs, string key, byte[]? mask)
    {
        public readonly int Docs = docs;
        public readonly string Key = key;
        public readonly byte[]? Mask = mask; // null when no doc in this segment is in an accessory category
    }

    static readonly ConditionalWeakTable<FacetField, Names> cache = new();
    static readonly ConditionalWeakTable<Segment, AccessoryCache> accCache = new();

    /// <summary>Longer queries name no category (they describe something more specific).</summary>
    const int MaxWords = 6;

    /// <summary>What categoryMatch will boost for one query: either specific named categories, or non-accessory docs.</summary>
    internal sealed class Plan
    {
        public List<FacetFilter>? Named;
        public bool ExcludeAccessories;
        public IReadOnlyList<string> Fields = [];
        public string Separator = " › ";

        public string Note => Named != null
            ? $"{string.Join(", ", Named.Select(f => $"{f.Field}: {f.Values.Count}"))} named"
            : "non-accessory preference";
    }

    /// <summary>Full categoryMatch plan for a query (positive match if any, else non-accessory preference, else null).</summary>
    public static Plan? Match(string query, Segment[] segs, SearchConfig cfg)
    {
        if (cfg.CategoryFields.Count == 0 || cfg.CategoryWeight == 0) return null;
        var named = Filters(query, segs, cfg);
        if (named.Count > 0)
            return new Plan { Named = named, Fields = cfg.CategoryFields, Separator = cfg.CategorySeparator };

        var q = Tokenizer.Tokenize(query).Select(Singular).ToList();
        if (q.Count == 0 || q.Count > MaxWords) return null;
        bool anyContent = false;
        foreach (var w in q)
        {
            if (TitleIntent.IsAccessoryWord(w)) return null;
            if (!Morphology.IsStopWord(w)) anyContent = true;
        }
        if (!anyContent) return null;

        bool anyAcc = false;
        foreach (var s in segs)
            if (AccessoryMask(s, cfg.CategoryFields, cfg.CategorySeparator) != null) { anyAcc = true; break; }
        if (!anyAcc) return null;

        return new Plan { ExcludeAccessories = true, Fields = cfg.CategoryFields, Separator = cfg.CategorySeparator };
    }

    /// <summary>One filter per configured field holding values the query names (none: the query names no category).</summary>
    public static List<FacetFilter> Filters(string query, Segment[] segs, SearchConfig cfg)
    {
        var res = new List<FacetFilter>();
        if (cfg.CategoryFields.Count == 0 || cfg.CategoryWeight == 0) return res;
        var q = Tokenizer.Tokenize(query).Select(Singular).ToList();
        if (q.Count == 0 || q.Count > MaxWords) return res;
        var qSet = new HashSet<string>(q, StringComparer.Ordinal);
        string all = string.Join(' ', q);
        var tails = Enumerable.Range(1, q.Count - 1).Select(i => string.Join(' ', q.Skip(i))).ToList();

        static void AddAllowed(FacetField f, Names names, List<int>? ids, HashSet<string> qSet, HashSet<string> vals)
        {
            if (ids == null) return;
            foreach (int id in ids)
            {
                if (names.RequireAncestor.TryGetValue(id, out var req))
                {
                    bool ok = false;
                    foreach (var w in qSet) if (req.Contains(w)) { ok = true; break; }
                    if (!ok) continue;
                }
                vals.Add(f.Value(id));
            }
        }

        // Tier 1 & 2: whole query matches a suffix, or a query tail matches a whole category name.
        foreach (var field in cfg.CategoryFields)
        {
            var vals = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in segs)
            {
                if (!s.Facets.Fields.TryGetValue(field, out var f)) continue;
                var names = NamesOf(f, cfg.CategorySeparator);
                AddAllowed(f, names, names.Suffix.GetValueOrDefault(all), qSet, vals);
                foreach (var t in tails) AddAllowed(f, names, names.Whole.GetValueOrDefault(t), qSet, vals);
            }
            if (vals.Count > 0) res.Add(new FacetFilter { Field = field, Values = vals.Order(StringComparer.Ordinal).ToList() });
        }

        // Tier 3 fallback: when neither matched, match the longest query tail against category suffixes
        // ("smart tv" -> tail "tv" -> "LED & LCD TVs", "OLED TVs"; "gaming laptop" -> "Traditional Laptops").
        if (res.Count == 0 && tails.Count > 0)
        {
            foreach (var t in tails)
            {
                foreach (var field in cfg.CategoryFields)
                {
                    var vals = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var s in segs)
                    {
                        if (!s.Facets.Fields.TryGetValue(field, out var f)) continue;
                        var names = NamesOf(f, cfg.CategorySeparator);
                        AddAllowed(f, names, names.Suffix.GetValueOrDefault(t), qSet, vals);
                    }
                    if (vals.Count > 0) res.Add(new FacetFilter { Field = field, Values = vals.Order(StringComparer.Ordinal).ToList() });
                }
                if (res.Count > 0) break;
            }
        }

        // Only the most specific: a named category with a named subcategory ("Camera & Photo" holding "Digital
        // Cameras") is about more than the query, so its other docs (straps, bags) gain nothing.
        string sep = cfg.CategorySeparator;
        if (res.Count > 0 && sep.Length > 0)
        {
            var named = res.SelectMany(f => f.Values).ToList();
            foreach (var f in res) f.Values.RemoveAll(v => named.Any(o => o.Length > v.Length + sep.Length && o.StartsWith(v + sep, StringComparison.Ordinal)));
            res.RemoveAll(f => f.Values.Count == 0);
        }
        return res;
    }

    /// <summary>Cached per-segment mask (1 = doc belongs to an accessory/parts category in `fields`, 0 = primary). Null if none.</summary>
    internal static byte[]? AccessoryMask(Segment seg, IReadOnlyList<string> fields, string sep)
    {
        if (seg.NumDocs == 0 || fields.Count == 0) return null;
        string key = sep + "\0" + string.Join('\0', fields);
        if (accCache.TryGetValue(seg, out var cached) && cached.Docs == seg.NumDocs && cached.Key == key)
            return cached.Mask;

        byte[]? mask = null;
        foreach (var field in fields)
        {
            if (!seg.Facets.Fields.TryGetValue(field, out var f)) continue;
            var ids = NamesOf(f, sep).AccessoryIds;
            if (ids.Count == 0) continue;
            var vStart = f.VStart;
            var vDocs = f.VDocs;
            foreach (int id in ids)
            {
                var span = vDocs[vStart[id]..vStart[id + 1]];
                if (span.Length == 0) continue;
                mask ??= new byte[seg.NumDocs];
                foreach (int d in span) if (d < mask.Length) mask[d] = 1;
            }
        }
        accCache.AddOrUpdate(seg, new AccessoryCache(seg.NumDocs, key, mask));
        return mask;
    }

    /// <summary>Whether a doc receives the categoryMatch bonus (either in a named category, or outside accessory categories).</summary>
    internal sealed class Members
    {
        readonly Plan plan;
        readonly Dictionary<Segment, List<(FacetField F, HashSet<int> Ids)>>? bySeg;

        public Members(Plan plan)
        {
            this.plan = plan;
            if (plan.Named != null) bySeg = new(ReferenceEqualityComparer.Instance);
        }

        public Members(List<FacetFilter> named) : this(new Plan { Named = named }) { }

        public bool Has(Segment seg, int d)
        {
            if (plan.ExcludeAccessories)
            {
                var mask = AccessoryMask(seg, plan.Fields, plan.Separator);
                return mask == null || (uint)d >= (uint)mask.Length || mask[d] == 0;
            }
            if (!bySeg!.TryGetValue(seg, out var parts))
            {
                parts = new();
                foreach (var flt in plan.Named!)
                    if (seg.Facets.Fields.TryGetValue(flt.Field, out var f))
                    {
                        var ids = new HashSet<int>();
                        foreach (var v in flt.Values)
                            if (f.ValueId(v) is int id and >= 0) ids.Add(id);
                        if (ids.Count > 0) parts.Add((f, ids));
                    }
                bySeg[seg] = parts;
            }
            foreach (var (f, ids) in parts)
            {
                int k = f.KDocs.BinarySearch(d);
                if (k < 0) continue;
                var start = f.KStart;
                var vals = f.KVals;
                for (int i = start[k]; i < start[k + 1]; i++)
                    if (ids.Contains(vals[i])) return true;
            }
            return false;
        }
    }

    static Names NamesOf(FacetField f, string sep)
    {
        if (cache.TryGetValue(f, out var n) && n.Separator == sep) return n;
        n = new Names(sep);
        for (int id = 0; id < f.NumValues; id++)
        {
            string v = f.Value(id);
            string[] levels = sep.Length > 0 ? v.Split(sep, StringSplitOptions.None) : [v];
            string leaf = levels[^1];

            // Detect accessory/parts categories across all non-root levels (or the sole level if unnested).
            int accStart = levels.Length >= 2 ? 1 : 0;
            bool isAccCategory = false;
            for (int li = accStart; li < levels.Length; li++)
                if (IsAccessorySegment(levels[li])) { isAccCategory = true; break; }
            if (isAccCategory) n.AccessoryIds.Add(id);

            var leafParts = Split(leaf);
            // Mixed umbrella leaves ("Household Batteries, Chargers & Accessories", "Cell Phones & Accessories")
            // hold accessories alongside main products: don't index them as positive matches for the main product.
            if (IsMixedUmbrella(leafParts)) continue;

            // Ancestor guard: a non-accessory leaf sitting under an accessory/component container
            // ("Tablet Keyboards, Stands, & Styluses › Keyboards › iPad", "GPS System Accessories › Batteries")
            // is only matched when the query also names a word from that container.
            if (levels.Length >= 3 && !IsAccessoryParts(leafParts))
            {
                HashSet<string>? req = null;
                for (int li = 1; li < levels.Length - 1; li++)
                {
                    var ancParts = Split(levels[li]);
                    if (IsAccessoryContainerAncestor(ancParts))
                    {
                        req ??= new HashSet<string>(StringComparer.Ordinal);
                        foreach (var part in ancParts)
                            foreach (var w in part) req.Add(w);
                    }
                }
                if (req != null) n.RequireAncestor[id] = req;
            }

            foreach (var words in leafParts)
            {
                Put(n.Whole, string.Join(' ', words), id);
                for (int i = 0; i < words.Count; i++) Put(n.Suffix, string.Join(' ', words.Skip(i)), id);
            }
        }
        cache.AddOrUpdate(f, n);
        return n;
    }

    /// <summary>True when a leaf has multiple parts including "accessory"/"part" alongside non-accessory main products.</summary>
    static bool IsMixedUmbrella(List<List<string>> parts)
    {
        if (parts.Count < 2) return false;
        bool hasAccOrPart = false, hasOther = false;
        foreach (var p in parts)
        {
            if (p.Count == 0) continue;
            string head = p[^1];
            if (head is "accessory" or "part") hasAccOrPart = true;
            else if (!TitleIntent.CategoryAccessoryNouns.Contains(head)) hasOther = true;
        }
        return hasAccOrPart && hasOther;
    }

    /// <summary>True when EVERY '&amp;'/',' part of a category segment is an accessory/parts head noun (or "remote control").</summary>
    static bool IsAccessorySegment(string segment) => IsAccessoryParts(Split(segment));

    static bool IsAccessoryParts(List<List<string>> parts)
    {
        if (parts.Count == 0) return false;
        foreach (var p in parts)
        {
            if (p.Count == 0) return false;
            string head = p[^1];
            bool isRemoteControl = p.Count >= 2 && p[^2] == "remote" && head == "control";
            if (!isRemoteControl && !TitleIntent.CategoryAccessoryNouns.Contains(head)) return false;
        }
        return true;
    }

    /// <summary>True when a non-root ancestor is an accessory/component container (e.g. "Keyboards", "Tablet Keyboards, Stands, &amp; Styluses", "GPS System Accessories").</summary>
    static bool IsAccessoryContainerAncestor(List<List<string>> parts)
    {
        if (parts.Count == 0) return false;
        if (IsAccessoryParts(parts)) return true;
        foreach (var p in parts)
            if (p.Count > 0 && p[^1] is "keyboard" or "stylus" or "stand" or "case" or "cover") return true;
        return false;
    }

    static void Put(Dictionary<string, List<int>> d, string key, int id)
    {
        if (!d.TryGetValue(key, out var l)) d[key] = l = new List<int>();
        if (l.Count == 0 || l[^1] != id) l.Add(id);
    }

    /// <summary>
    /// The names a category lists, as singular words: parts split at "&amp;" and ",". A lone singular word before
    /// a part of several words shares that part's last word ("LED &amp; LCD TVs": LED TVs; "Laptop &amp; Messenger
    /// Bags": laptop bags); a plural one stands alone ("Vacuums &amp; Floor Care": vacuums).
    /// </summary>
    internal static List<List<string>> Split(string leaf)
    {
        var parts = leaf.Split(['&', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => Tokenizer.Tokenize(p)).Where(t => t.Count > 0).ToList();
        var res = new List<List<string>>();
        for (int i = 0; i < parts.Count; i++)
        {
            var t = parts[i];
            var words = t.Select(Singular).ToList();
            if (i + 1 < parts.Count && t.Count == 1 && parts[i + 1].Count >= 2 && Singular(t[0]) == t[0])
                words.Add(Singular(parts[i + 1][^1]));
            res.Add(words);
        }
        return res;
    }

    /// <summary>English plurals, roughly: batteries -&gt; battery, boxes -&gt; box, glasses -&gt; glass, tvs -&gt; tv, bus stays.</summary>
    internal static string Singular(string w)
    {
        if (w.Length > 3 && w.EndsWith("ies", StringComparison.Ordinal)) return w[..^3] + "y";
        if (w.Length > 3 && (w.EndsWith("ches", StringComparison.Ordinal) || w.EndsWith("shes", StringComparison.Ordinal)
            || w.EndsWith("sses", StringComparison.Ordinal) || w.EndsWith("xes", StringComparison.Ordinal) || w.EndsWith("zzes", StringComparison.Ordinal)))
            return w[..^2];
        if (w.Length > 2 && w[^1] == 's' && !w.EndsWith("ss", StringComparison.Ordinal) && !w.EndsWith("us", StringComparison.Ordinal)
            && !w.EndsWith("is", StringComparison.Ordinal))
            return w[..^1];
        return w;
    }
}
