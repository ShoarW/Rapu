using System.Text.Json;

namespace Rapu;

/// <summary>
/// Ranking settings. Build them in code and apply them with <see cref="RapuEngine.SetConfig"/> (or
/// <see cref="RapuEngine.Options.Config"/>), keeping them wherever you like; or leave them in a search.json file in the
/// index, which the engine reads by default and rereads when it changes. Everything here applies at query time, with
/// no rebuild. The JSON form (all keys optional; <see cref="Parse"/> and <see cref="ToJson"/>):
///
///   {
///     "fields":     { "title": 2.5, "body": 1.0 },
///     "boost":      { "field": "popularity", "weight": 0.6, "scale": "log" },   (or a list of them)
///     "synonyms":   { "weight": 0.9, "rules": ["soda, cola, pop", "car =&gt; automobile"] },
///     "titleMatch": { "weight": 50 },
///     "phrase":     { "weight": 3, "distance": 4, "window": 30 },
///     "categoryMatch": { "fields": ["shelf", "section"], "weight": 1000 },
///     "pins":       [{ "query": "kettle", "id": "sku-1042", "position": 3 }]
///   }
///
/// fields      weight of a word found in the title vs the text (BM25 per field).
/// boost       a per-document score added to every match: weight * ln(1 + value) ("log") or weight * value
///             ("linear") of the doc's numeric facet or column `field` (first value; missing or negative = 0).
///             A list adds them up: [{"field": "popularity", "weight": 0.5}, {"field": "rating", "scale": "linear"}].
///             Typical text scores are 5-40 per word.
/// synonyms    "a, b, c": any of them finds all of them. "a =&gt; b, c": a also finds b and c (not back).
///             Supports single words and multi-word phrases ("ice cream, gelato", "running shoe =&gt; sneaker").
///             A synonym scores `weight` times the word as typed.
/// titleMatch  a query that is exactly a doc's title or one of its aliases (case, accents and punctuation
///             ignored) puts that doc first: it counts as matching every word, plus `weight`. 0 = off.
/// phrase      query words found next to each other, in order, in a result's title or best passage add
///             weight / gap per pair of neighbouring words (gap 1 = adjacent; beyond `distance` nothing).
///             Applied to the top `window` results. "Quoted words" must be adjacent: results with the
///             phrase come first. weight 0 = off.
/// categoryMatch  a query naming a category puts that category's docs first: a doc gains `weight` (1000:
///             ahead of every doc outside, among those matching as many words) when one of its values in
///             `fields` names the query. A value names it when its last level (after `separator`, default
///             " › "), or one of the names it lists ("LED &amp; LCD TVs": LED TVs, LCD TVs), ends with the query's
///             words, plurals folded (English): "laptop" names "Traditional Laptops" but not "Laptop Accessories",
///             so a product's own category counts, not the accessories for it. Exact: the category's best docs
///             come from a second search filtered to it, merged with the usual top results. 0 = off.
/// pins        results placed at fixed positions for a query: [{"query": "kettle", "id": "sku-1042", "position": 3}].
///             "query" may be a list; it matches a search with exactly those words (case and accents ignored).
///             The doc must pass the search's filters; it appears only there, marked pinned. Relevance order only.
/// </summary>
public sealed class SearchConfig
{
    double titleWeight = 2.5, bodyWeight = 1.0, synonymWeight = 0.9, titleMatchWeight = 50,
        phraseWeight = 3, categoryWeight = 1000;
    int phraseDistance = 4, phraseWindow = 30;
    string categorySeparator = " › ";
    IReadOnlyList<Boost> boosts = [];
    IReadOnlyList<string> synonyms = [], categoryFields = [];
    IReadOnlyList<PinRule> pins = [];
    readonly List<string> parseWarnings = [];
    /// <summary>Synonym and pin lookups, built once from the rules (see <see cref="Rules"/>).</summary>
    Compiled? compiled;

    /// <summary>"fields": the weight of a word found in the title. Default 2.5.</summary>
    public double TitleWeight { get => titleWeight; init => titleWeight = Finite(value); }
    /// <summary>"fields": the weight of a word found in the text. Default 1.</summary>
    public double BodyWeight { get => bodyWeight; init => bodyWeight = Finite(value); }
    /// <summary>"boost": number fields or columns added to every match's score, summed. Empty: no boost.</summary>
    public IReadOnlyList<Boost> Boosts { get => boosts; init => boosts = [.. value.Select(b => b ?? throw new ArgumentNullException(nameof(Boosts)))]; }
    /// <summary>"synonyms": rules such as "soda, cola, pop" (all find each other), "car =&gt; automobile" (one way), or multi-word phrases such as "ice cream, gelato".</summary>
    public IReadOnlyList<string> Synonyms { get => synonyms; init { synonyms = [.. value]; compiled = null; } }
    /// <summary>"synonyms": what a synonym scores, as a share of the word as typed. Default 0.9.</summary>
    public double SynonymWeight { get => synonymWeight; init => synonymWeight = Finite(value); }
    /// <summary>"titleMatch": the bonus for a query that is exactly a title or alias. Default 50; 0 turns it off.</summary>
    public double TitleMatchWeight { get => titleMatchWeight; init => titleMatchWeight = Finite(value); }
    /// <summary>"phrase": the bonus for query words found side by side. Default 3; 0 turns it off.</summary>
    public double PhraseWeight { get => phraseWeight; init => phraseWeight = Finite(value); }
    /// <summary>"phrase": the farthest apart, in words, two query words can be and still count: 1 to 50. Default 4.</summary>
    public int PhraseDistance { get => phraseDistance; init => phraseDistance = InRange(value, 1, 50); }
    /// <summary>"phrase": how many top results are checked for phrases: 0 to 1,000. Default 30.</summary>
    public int PhraseWindow { get => phraseWindow; init => phraseWindow = InRange(value, 0, 1000); }
    /// <summary>"categoryMatch": the category fields whose values a query can name. Empty: off.</summary>
    public IReadOnlyList<string> CategoryFields
    {
        get => categoryFields;
        init => categoryFields = value.Count < FacetQuery.MaxFilterFields ? [.. value]
            : throw new ArgumentOutOfRangeException(nameof(CategoryFields), $"at most {FacetQuery.MaxFilterFields - 1} fields");
    }
    /// <summary>"categoryMatch": the bonus for a document in the category a query names. Default 1000; 0 turns it off.</summary>
    public double CategoryWeight { get => categoryWeight; init => categoryWeight = Finite(value); }
    /// <summary>"categoryMatch": what separates the levels of a category path. Default " › ".</summary>
    public string CategorySeparator
    {
        get => categorySeparator;
        init => categorySeparator = !string.IsNullOrEmpty(value) ? value : throw new ArgumentException("empty separator", nameof(CategorySeparator));
    }
    /// <summary>"pins": documents placed at fixed positions for a query.</summary>
    public IReadOnlyList<PinRule> Pins { get => pins; init { pins = [.. value]; compiled = null; } }

    /// <summary>Problems found while reading the JSON or the rules, such as unknown keys or empty rules. The rest still applies.</summary>
    public IReadOnlyList<string> Warnings => Rules.Warnings;
    /// <summary>The JSON these settings were read from, or null when they were built in code.</summary>
    public string? Source { get; init; }

    internal static readonly SearchConfig Default = new();

    internal double FieldWeight(int f) => f == Fmt.FText ? BodyWeight : TitleWeight;
    /// <summary>word -&gt; single-word synonyms it also finds.</summary>
    internal Dictionary<string, string[]> SynonymMap => Rules.Synonyms;
    /// <summary>multi-word phrase (space-joined) -&gt; single-word synonyms it also finds.</summary>
    internal Dictionary<string, string[]> MultiToSingleSynonyms => Rules.MultiToSingle;
    /// <summary>word or phrase (space-joined) -&gt; multi-word synonym phrases it also finds.</summary>
    internal Dictionary<string, string[][]> PhraseSynonyms => Rules.PhraseSynonyms;
    /// <summary>Longest left-hand phrase token count across multi-word synonym rules (0 when none).</summary>
    internal int MaxMultiSynWords => Rules.MaxMultiSynWords;

    /// <summary>The pins the rules give this query (none: empty).</summary>
    internal IReadOnlyList<Pin> PinsFor(string query)
    {
        var map = Rules.Pins;
        return map.Count > 0 && map.TryGetValue(QueryKey(query), out var p) ? p : [];
    }

    /// <summary>A query as pins match it: its words (as the tokenizer makes them: case and accents folded), one space apart.</summary>
    internal static string QueryKey(string query) => string.Join(' ', Tokenizer.Tokenize(query));

    internal sealed record Compiled(
        Dictionary<string, string[]> Synonyms,
        Dictionary<string, string[]> MultiToSingle,
        Dictionary<string, string[][]> PhraseSynonyms,
        int MaxMultiSynWords,
        Dictionary<string, List<Pin>> Pins,
        List<string> Warnings);

    /// <summary>The rules as lookups, built on first use (the engine builds them before it applies the settings).</summary>
    internal Compiled Rules
    {
        get
        {
            if (compiled is { } c) return c;
            c = Compile();
            return Interlocked.CompareExchange(ref compiled, c, null) ?? c;
        }
    }

    Compiled Compile()
    {
        var warnings = new List<string>(parseWarnings);
        var syn = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var multiToSingle = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var phraseSyn = new Dictionary<string, string[][]>(StringComparer.Ordinal);
        int maxMulti = 0;
        foreach (var rule in synonyms) AddRule(rule, syn, multiToSingle, phraseSyn, ref maxMulti, warnings);
        var pinMap = new Dictionary<string, List<Pin>>(StringComparer.Ordinal);
        foreach (var p in pins)
        {
            string key = QueryKey(p.Query);
            if (key.Length == 0) { warnings.Add($"pins: query \"{p.Query}\" has no words"); continue; }
            if (!pinMap.TryGetValue(key, out var list)) pinMap[key] = list = new();
            list.Add(new Pin(p.Id, p.Position));
        }
        return new Compiled(syn, multiToSingle, phraseSyn, maxMulti, pinMap, warnings);
    }

    /// <summary>Reads settings from JSON (search.json's format). Unknown keys become <see cref="Warnings"/>; a value of the wrong type throws <see cref="FormatException"/>, and malformed JSON throws <see cref="JsonException"/>.</summary>
    public static SearchConfig Parse(string json)
    {
        var c = new SearchConfig { Source = json };
        var w = c.parseWarnings;
        var synRules = new List<string>();
        var pinRules = new List<PinRule>();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("search.json: expected an object");
        foreach (var p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "fields":
                    foreach (var f in p.Value.EnumerateObject())
                        if (f.Name == "title") c.titleWeight = Num(f.Value, "fields.title");
                        else if (f.Name is "body" or "text") c.bodyWeight = Num(f.Value, "fields.body");
                        else w.Add($"fields.{f.Name}: unknown field (title, body)");
                    break;
                case "boost":
                    var list = new List<Boost>();
                    if (p.Value.ValueKind == JsonValueKind.Array)
                        foreach (var b in p.Value.EnumerateArray()) AddBoost(b, list, w);
                    else AddBoost(p.Value, list, w);
                    c.boosts = list;
                    break;
                case "synonyms":
                    var rules = p.Value;
                    if (p.Value.ValueKind == JsonValueKind.Object)
                    {
                        if (p.Value.TryGetProperty("weight", out var sw)) c.synonymWeight = Num(sw, "synonyms.weight");
                        rules = p.Value.TryGetProperty("rules", out var r) ? r : default;
                    }
                    if (rules.ValueKind == JsonValueKind.Array)
                        foreach (var r in rules.EnumerateArray())
                            if (r.ValueKind == JsonValueKind.String) synRules.Add(r.GetString()!);
                    break;
                case "titleMatch":
                    if (p.Value.TryGetProperty("weight", out var tw)) c.titleMatchWeight = Num(tw, "titleMatch.weight");
                    break;
                case "phrase":
                    foreach (var f in p.Value.EnumerateObject())
                        switch (f.Name)
                        {
                            case "weight": c.phraseWeight = Num(f.Value, "phrase.weight"); break;
                            case "distance": c.phraseDistance = Math.Clamp((int)Num(f.Value, "phrase.distance"), 1, 50); break;
                            case "window": c.phraseWindow = Math.Clamp((int)Num(f.Value, "phrase.window"), 0, 1000); break;
                            default: w.Add($"phrase.{f.Name}: unknown key"); break;
                        }
                    break;
                case "categoryMatch":
                    foreach (var f in p.Value.EnumerateObject())
                        switch (f.Name)
                        {
                            case "fields":
                                c.categoryFields = f.Value.ValueKind == JsonValueKind.Array
                                    ? f.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(FacetQuery.MaxFilterFields - 1).ToArray()
                                    : throw new FormatException("categoryMatch.fields: expected an array of field names");
                                break;
                            case "weight": c.categoryWeight = Num(f.Value, "categoryMatch.weight"); break;
                            case "separator": c.categorySeparator = f.Value.GetString() is { Length: > 0 } sep ? sep : c.categorySeparator; break;
                            default: w.Add($"categoryMatch.{f.Name}: unknown key"); break;
                        }
                    break;
                case "pins":
                    if (p.Value.ValueKind != JsonValueKind.Array) throw new FormatException("pins: expected an array of {\"query\", \"id\", \"position\"}");
                    foreach (var rule in p.Value.EnumerateArray())
                        ReadPin(rule, pinRules, w);
                    break;
                default:
                    w.Add($"{p.Name}: unknown key");
                    break;
            }
        }
        c.synonyms = synRules;
        c.pins = pinRules;
        return c;
    }

    /// <summary>The settings as JSON in search.json's format, which <see cref="Parse"/> reads back.</summary>
    public string ToJson(bool indented = true)
    {
        var buf = new System.Buffers.ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Indented = indented, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteStartObject("fields");
            w.WriteNumber("title", TitleWeight);
            w.WriteNumber("body", BodyWeight);
            w.WriteEndObject();
            if (Boosts.Count > 0)
            {
                // One boost as an object, as search.json files have long had it; several as a list.
                w.WritePropertyName("boost");
                if (Boosts.Count > 1) w.WriteStartArray();
                foreach (var b in Boosts)
                {
                    w.WriteStartObject();
                    w.WriteString("field", b.Field);
                    w.WriteNumber("weight", b.Weight);
                    w.WriteString("scale", b.Scale == BoostScale.Log ? "log" : "linear");
                    w.WriteEndObject();
                }
                if (Boosts.Count > 1) w.WriteEndArray();
            }
            w.WriteStartObject("synonyms");
            w.WriteNumber("weight", SynonymWeight);
            w.WriteStartArray("rules");
            foreach (var r in Synonyms) w.WriteStringValue(r);
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartObject("titleMatch");
            w.WriteNumber("weight", TitleMatchWeight);
            w.WriteEndObject();
            w.WriteStartObject("phrase");
            w.WriteNumber("weight", PhraseWeight);
            w.WriteNumber("distance", PhraseDistance);
            w.WriteNumber("window", PhraseWindow);
            w.WriteEndObject();
            w.WriteStartObject("categoryMatch");
            w.WriteStartArray("fields");
            foreach (var f in CategoryFields) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteNumber("weight", CategoryWeight);
            w.WriteString("separator", CategorySeparator);
            w.WriteEndObject();
            w.WriteStartArray("pins");
            foreach (var p in Pins)
            {
                w.WriteStartObject();
                w.WriteString("query", p.Query);
                w.WriteString("id", p.Id);
                w.WriteNumber("position", p.Position);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    /// <summary>One "boost" object: {"field", "weight", "scale"}. Without a field, or with a negative weight, it is skipped with a warning.</summary>
    static void AddBoost(JsonElement e, List<Boost> boosts, List<string> w)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new FormatException("boost: expected an object or a list of objects");
        string? field = null;
        double weight = 1;
        var scale = BoostScale.Log;
        foreach (var f in e.EnumerateObject())
            switch (f.Name)
            {
                case "field": field = f.Value.GetString(); break;
                case "weight": weight = Num(f.Value, "boost.weight"); break;
                case "scale":
                    string s = f.Value.GetString() ?? "";
                    if (s is "log" or "linear") scale = s == "log" ? BoostScale.Log : BoostScale.Linear;
                    else w.Add($"boost.scale: \"{s}\" (log or linear)");
                    break;
                default: w.Add($"boost.{f.Name}: unknown key"); break;
            }
        if (string.IsNullOrEmpty(field)) w.Add("boost: no field, skipped");
        else if (weight < 0) w.Add($"boost {field}: negative weight, skipped");
        else boosts.Add(new Boost(field, weight, scale));
    }

    static double Num(JsonElement e, string what) =>
        e.ValueKind == JsonValueKind.Number && double.IsFinite(e.GetDouble()) ? e.GetDouble() : throw new FormatException($"{what}: expected a number");

    static double Finite(double v) => double.IsFinite(v) ? v : throw new ArgumentOutOfRangeException(nameof(v), v, "expected a finite number");
    static int InRange(int v, int min, int max) => v >= min && v <= max ? v : throw new ArgumentOutOfRangeException(nameof(v), v, $"expected {min} to {max}");

    /// <summary>One "pins" rule: {"query": "cheese" (or several: ["cheese", "cheeses"]), "id": "doc id", "position": 3}; one PinRule per query.</summary>
    static void ReadPin(JsonElement rule, List<PinRule> into, List<string> warnings)
    {
        if (rule.ValueKind != JsonValueKind.Object) throw new FormatException("pins: each rule is an object {\"query\", \"id\", \"position\"}");
        var queries = new List<string>();
        string? id = null;
        int position = 0;
        foreach (var f in rule.EnumerateObject())
            switch (f.Name)
            {
                case "query" when f.Value.ValueKind == JsonValueKind.String: queries.Add(f.Value.GetString()!); break;
                case "query" when f.Value.ValueKind == JsonValueKind.Array:
                    queries.AddRange(f.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
                    break;
                case "id" when f.Value.ValueKind == JsonValueKind.String: id = f.Value.GetString(); break;
                case "position":
                    double n = Num(f.Value, "pins.position");
                    position = n >= 1 && n <= PinRule.MaxPosition && n == Math.Floor(n) ? (int)n : throw new FormatException("pins.position: a whole number from 1");
                    break;
                default: warnings.Add($"pins.{f.Name}: unknown key or wrong type (query: text or a list, id: text, position: number)"); break;
            }
        if (string.IsNullOrEmpty(id) || position == 0 || queries.Count == 0)
        {
            warnings.Add($"pins: rule skipped, it needs a query, an id and a position: {rule.GetRawText()}");
            return;
        }
        foreach (var q in queries) into.Add(new PinRule(q, id, position));
    }

    /// <summary>"a, b, c" (all find each other) or "a =&gt; b, c" (a finds b and c); supports single words and multi-word phrases.</summary>
    static void AddRule(string rule, Dictionary<string, string[]> syn, Dictionary<string, string[]> multiToSingle,
        Dictionary<string, string[][]> phraseSyn, ref int maxMulti, List<string> warnings)
    {
        int arrow = rule.IndexOf("=>", StringComparison.Ordinal);
        var from = Phrases(arrow >= 0 ? rule[..arrow] : rule, rule, warnings);
        var to = arrow >= 0 ? Phrases(rule[(arrow + 2)..], rule, warnings) : from;
        if (from == null || to == null || from.Count == 0 || to.Count == 0)
        {
            if (from != null && to != null) warnings.Add($"synonyms: \"{rule}\" has no terms on one side: rule skipped");
            return;
        }
        if (arrow < 0 && from.Count < 2)
        {
            warnings.Add($"synonyms: \"{rule}\" needs at least two terms: rule skipped");
            return;
        }
        foreach (var a in from)
        {
            string aKey = string.Join(' ', a);
            if (a.Length > maxMulti) maxMulti = a.Length;
            foreach (var b in to)
            {
                string bKey = string.Join(' ', b);
                if (aKey == bKey) continue;
                if (a.Length == 1 && b.Length == 1)
                {
                    syn[aKey] = syn.TryGetValue(aKey, out var have)
                        ? (have.Contains(b[0]) ? have : [.. have, b[0]])
                        : [b[0]];
                }
                else if (a.Length > 1 && b.Length == 1)
                {
                    multiToSingle[aKey] = multiToSingle.TryGetValue(aKey, out var have)
                        ? (have.Contains(b[0]) ? have : [.. have, b[0]])
                        : [b[0]];
                }
                else
                {
                    if (!phraseSyn.TryGetValue(aKey, out var have))
                        phraseSyn[aKey] = [b];
                    else if (!have.Any(x => string.Join(' ', x) == bKey))
                        phraseSyn[aKey] = [.. have, b];
                }
            }
        }
    }

    static List<string[]>? Phrases(string side, string rule, List<string> warnings)
    {
        var res = new List<string[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in side.Split(','))
        {
            var toks = Tokenizer.Tokenize(part);
            if (toks.Count == 0) continue;
            if (toks.Count > 6)
            {
                warnings.Add($"synonyms: \"{part.Trim()}\" in \"{rule}\" has more than 6 words: rule skipped");
                return null;
            }
            string k = string.Join(' ', toks);
            if (seen.Add(k)) res.Add(toks.ToArray());
        }
        return res;
    }

    /// <summary>An index's search.json (the defaults when it has none). Throws on a broken file.</summary>
    public static SearchConfig Load(IIndexStorage storage)
    {
        string text;
        try
        {
            text = storage.ReadText(FileName);
        }
        catch (FileNotFoundException)
        {
            return Default;
        }
        return Parse(text);
    }

    /// <summary>The settings file's name in an index folder: "search.json".</summary>
    public const string FileName = "search.json";
}

/// <summary>
/// A number added to every match's score: <see cref="Weight"/> × ln(1 + value) or × value, of the document's number
/// field or column <see cref="Field"/> (its first value; missing or 0 and below add nothing). Several boosts add up.
/// </summary>
public sealed record Boost
{
    /// <summary>A boost from a number field or column.</summary>
    public Boost(string field, double weight = 1, BoostScale scale = BoostScale.Log)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        if (!double.IsFinite(weight) || weight < 0) throw new ArgumentOutOfRangeException(nameof(weight), weight, "expected a finite number, 0 or more");
        if (!Enum.IsDefined(scale)) throw new ArgumentOutOfRangeException(nameof(scale));
        (Field, Weight, Scale) = (field, weight, scale);
    }

    /// <summary>The number field or column.</summary>
    public string Field { get; }
    /// <summary>The multiplier. 0 turns the boost off.</summary>
    public double Weight { get; }
    /// <summary>How the value becomes a score.</summary>
    public BoostScale Scale { get; }
}

/// <summary>How a <see cref="Boost"/>'s value becomes a score.</summary>
public enum BoostScale
{
    /// <summary>weight × ln(1 + value): a big value helps, but not without limit.</summary>
    Log,
    /// <summary>weight × value.</summary>
    Linear,
}

/// <summary>A document placed at a fixed position (from 1) for a query, matched by its exact words (case and accents ignored).</summary>
public sealed record PinRule
{
    /// <summary>The largest position a pin can take.</summary>
    public const int MaxPosition = 10_000;

    /// <summary>A pin for one query.</summary>
    public PinRule(string query, string id, int position)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (position < 1 || position > MaxPosition) throw new ArgumentOutOfRangeException(nameof(position), position, $"expected 1 to {MaxPosition}");
        (Query, Id, Position) = (query, id, position);
    }

    /// <summary>The search it applies to.</summary>
    public string Query { get; }
    /// <summary>The document's id.</summary>
    public string Id { get; }
    /// <summary>Its position, from 1.</summary>
    public int Position { get; }
}
