using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace DocSearch;

/// <summary>
/// MediaWiki XML dump (.xml.bz2 or .xml; any wiki, or one part of a split dump) -&gt; normalized JSONL, one doc
/// per line: {"id","title","facets","chunks":[{"text","loc"?}]}. Ids are "&lt;dbname&gt;:&lt;page id&gt;", dbname from the
/// dump's siteinfo (simplewiki, enwiki, ...). Wikitext cleanup is heuristic.
///
/// Text: templates, tables, refs and markup are dropped; paragraphs are grouped into chunks of at most
/// 160 words, each with its section heading.
///
/// Facets, from the page's infobox (or taxobox/chembox) and categories:
///   type        coarse kind from the infobox (Person, Place, Country, Organization, ...)
///   infobox     the infobox's own name ("musical artist", "settlement", ...)
///   born, died  years, from "1879 births" categories or the infobox dates (BC years negative)
///   category    the page's categories, minus maintenance ones
///   every other infobox parameter under its own name: numbers as numbers (years for date-like
///   parameters), the rest split into keyword values. A few names are merged into one field
///   (population_total -&gt; population, profession -&gt; occupation, ...).
/// </summary>
public static partial class Normalize
{
    const int ChunkWords = 160;
    const int MinDocWords = 5;

    public static void Run(string input, string output, string bunzip2, Action<string> log)
    {
        var t0 = Stopwatch.GetTimestamp();
        Process? proc = null;
        Stream src;
        if (input.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase))
        {
            proc = Process.Start(new ProcessStartInfo(bunzip2, ["-c", input])
            {
                RedirectStandardOutput = true, UseShellExecute = false,
            }) ?? throw new InvalidOperationException($"could not start {bunzip2}");
            src = proc.StandardOutput.BaseStream;
        }
        else src = File.OpenRead(input);

        using var outFile = new FileStream(output + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var xr = XmlReader.Create(src, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore });
        var batch = new List<RawPage>(4096);
        long pages = 0, docs = 0, chunks = 0, words = 0, facetValues = 0;
        var fieldDocs = new Dictionary<string, int>(StringComparer.Ordinal);
        // siteinfo comes before the first page.
        string idPrefix = (xr.ReadToFollowing("dbname") ? xr.ReadElementContentAsString() : "wiki") + ":";

        void Flush()
        {
            var lines = new byte[]?[batch.Count];
            var stats = new (int Chunks, int Words, string[] Fields, int Values)[batch.Count];
            Parallel.For(0, batch.Count, i =>
            {
                var doc = Page(batch[i], idPrefix);
                if (doc == null) return;
                var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms, Relaxed)) doc.Value.Doc.WriteJson(w);
                ms.WriteByte((byte)'\n');
                lines[i] = ms.ToArray();
                stats[i] = (doc.Value.Doc.Chunks.Count, doc.Value.Words, doc.Value.Fields, doc.Value.Values);
            });
            for (int i = 0; i < batch.Count; i++)
            {
                if (lines[i] is not { } line) continue;
                outFile.Write(line);
                docs++;
                chunks += stats[i].Chunks;
                words += stats[i].Words;
                facetValues += stats[i].Values;
                foreach (var f in stats[i].Fields) fieldDocs[f] = fieldDocs.GetValueOrDefault(f) + 1;
            }
            batch.Clear();
        }

        while (xr.ReadToFollowing("page"))
        {
            RawPage? p;
            using (var sub = xr.ReadSubtree()) p = ReadPage(sub);
            pages++;
            if (p != null) batch.Add(p);
            if (batch.Count >= 4096) Flush();
            if (pages % 100_000 == 0) log($"{pages} pages, {docs} docs, {Stopwatch.GetElapsedTime(t0).TotalSeconds:F1}s");
        }
        Flush();
        outFile.Flush(true);
        outFile.Close();
        proc?.WaitForExit();
        if (proc != null && proc.ExitCode != 0) throw new InvalidOperationException($"{bunzip2} exited with {proc.ExitCode}");
        File.Move(output + ".tmp", output, true);
        log($"done: {pages} pages -> {docs} docs, {chunks} chunks, {words / 1e6:F1}M words, {facetValues / 1e6:F2}M facet values " +
            $"in {fieldDocs.Count} fields, {Stopwatch.GetElapsedTime(t0).TotalSeconds:F1}s");
        foreach (var (f, n) in fieldDocs.OrderByDescending(x => x.Value).Take(25)) log($"  {f,-22} {n,7} docs");
    }

    sealed record RawPage(string Id, string Title, string Text);

    /// <summary>Article pages (namespace 0) that aren't redirects.</summary>
    static RawPage? ReadPage(XmlReader r)
    {
        string? title = null, ns = null, id = null, text = null;
        bool redirect = false;
        r.Read();
        while (!r.EOF)
        {
            // ReadElementContentAsString already moves to the next node.
            if (r.NodeType == XmlNodeType.Element)
            {
                switch (r.Name)
                {
                    case "title": title = r.ReadElementContentAsString(); continue;
                    case "ns": ns = r.ReadElementContentAsString(); continue;
                    case "id" when id == null: id = r.ReadElementContentAsString(); continue; // the page id comes first
                    case "text": text = r.ReadElementContentAsString(); continue;
                    case "redirect": redirect = true; break;
                }
            }
            r.Read();
        }
        if (redirect || ns != "0" || id == null || text == null) return null;
        return new RawPage(id, title ?? "", text);
    }

    static (DocInput Doc, int Words, string[] Fields, int Values)? Page(RawPage p, string idPrefix)
    {
        var chunks = ChunkText(CleanWikitext(p.Text));
        int n = chunks.Sum(c => c.Words);
        if (n < MinDocWords) return null;
        var facets = Facets(p.Text);
        var doc = new DocInput { Id = idPrefix + p.Id, Title = p.Title };
        foreach (var c in chunks)
            doc.Chunks.Add((c.Text, c.Section.Length > 0 ? Json(w => { w.WriteStartObject(); w.WriteString("section", c.Section); w.WriteEndObject(); }) : null));
        int values = 0;
        if (facets.Count > 0)
        {
            doc.FacetsJson = Json(w =>
            {
                w.WriteStartObject();
                foreach (var (f, vs) in facets)
                {
                    values += vs.Count;
                    if (vs.Count == 1) WriteValue(w, f, vs[0]);
                    else
                    {
                        w.WriteStartArray(f);
                        foreach (var v in vs) WriteValue(w, null, v);
                        w.WriteEndArray();
                    }
                }
                w.WriteEndObject();
            });
        }
        return (doc, n, facets.Keys.ToArray(), values);
    }

    static readonly JsonWriterOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string Json(Action<Utf8JsonWriter> write)
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, Relaxed)) write(w);
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    static void WriteValue(Utf8JsonWriter w, string? name, object v)
    {
        if (name != null) w.WritePropertyName(name);
        if (v is double d) w.WriteNumberValue(d);
        else w.WriteStringValue((string)v);
    }

    // ---------------------------------------------------------------------------------------------
    // Text (a port of the old normalizer: same output)

    [GeneratedRegex(@"<!--[\s\S]*?-->")] private static partial Regex Comment();
    [GeneratedRegex(@"<ref\b[^>]*/>", RegexOptions.IgnoreCase)] private static partial Regex RefSelf();
    [GeneratedRegex(@"<ref\b[^>]*>[\s\S]*?</ref\s*>", RegexOptions.IgnoreCase)] private static partial Regex RefPair();
    [GeneratedRegex(@"<(gallery|timeline|math|chem|score|syntaxhighlight|source|imagemap|mapframe|graph|templatedata)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();
    [GeneratedRegex(@"\{\{[^{}]*\}\}")] private static partial Regex Template();
    [GeneratedRegex(@"\{\|(?:(?!\{\|)[\s\S])*?\|\}")] private static partial Regex Table();
    [GeneratedRegex(@"\[\[([^\[\]]*)\]\]")] private static partial Regex Link();
    [GeneratedRegex(@"^(file|image|category|media|kategorie)\s*:", RegexOptions.IgnoreCase)] private static partial Regex DropNs();
    [GeneratedRegex(@"^:?[a-z-]+:", RegexOptions.IgnoreCase)] private static partial Regex Interwiki();
    [GeneratedRegex(@"#.*$")] private static partial Regex Anchor();
    [GeneratedRegex(@"\[(?:https?:)?//[^\s\]]+\s*([^\]]*)\]")] private static partial Regex ExtLink();
    [GeneratedRegex(@"'{2,}")] private static partial Regex Quotes();
    [GeneratedRegex(@"</?[a-z][^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Tag();
    [GeneratedRegex(@"__[A-Z]+__")] private static partial Regex Magic();
    [GeneratedRegex(@"&(#x[0-9a-f]+|#[0-9]+|[a-z]+);", RegexOptions.IgnoreCase)] private static partial Regex Entity();
    [GeneratedRegex(@"^(={2,6})\s*(.*?)\s*\1$")] private static partial Regex Heading();
    [GeneratedRegex(@"^[*#:;]+\s*")] private static partial Regex ListMark();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    static readonly Dictionary<string, string> Entities = new()
    {
        ["nbsp"] = " ", ["amp"] = "&", ["lt"] = "<", ["gt"] = ">", ["quot"] = "\"", ["apos"] = "'", ["ndash"] = "–",
        ["mdash"] = "—", ["minus"] = "−", ["times"] = "×", ["deg"] = "°", ["hellip"] = "…", ["lsquo"] = "‘",
        ["rsquo"] = "’", ["ldquo"] = "“", ["rdquo"] = "”", ["middot"] = "·",
    };

    static string Repeat(string s, Regex re, MatchEvaluator ev, int max)
    {
        for (int i = 0; i < max; i++)
        {
            string next = re.Replace(s, ev);
            if (next == s) break;
            s = next;
        }
        return s;
    }

    static string StripRefs(string s)
    {
        s = Comment().Replace(s, "");
        s = RefSelf().Replace(s, "");
        return RefPair().Replace(s, "");
    }

    static string CleanWikitext(string s)
    {
        s = StripRefs(s);
        s = BlockTags().Replace(s, "");
        s = Repeat(s, Template(), _ => "", 12);
        s = Repeat(s, Table(), _ => "", 6);
        s = Links(s);
        s = ExtLink().Replace(s, "$1");
        s = Quotes().Replace(s, "");
        s = Tag().Replace(s, "");
        s = Magic().Replace(s, "");
        return DecodeEntities(s);
    }

    /// <summary>Internal links -&gt; their label (innermost first, so captions resolve before files are dropped).</summary>
    static string Links(string s) => Repeat(s, Link(), m =>
    {
        string inner = m.Groups[1].Value;
        if (DropNs().IsMatch(inner.StartsWith(':') ? inner[1..] : inner)) return "";
        int pipe = inner.IndexOf('|');
        string label = pipe >= 0 ? inner[(pipe + 1)..] : inner;
        if (pipe < 0) label = Interwiki().Replace(label, "", 1);
        return pipe >= 0 ? label : Anchor().Replace(label, "", 1);
    }, 6);

    static string DecodeEntities(string s) => Entity().Replace(s, m =>
    {
        string e = m.Groups[1].Value;
        if (e[0] == '#')
        {
            bool hex = e.Length > 1 && (e[1] == 'x' || e[1] == 'X');
            if (!int.TryParse(hex ? e[2..] : e[1..], hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out int cp))
                return "";
            return cp > 0 && cp < 0x110000 && (cp < 0xD800 || cp > 0xDFFF) ? char.ConvertFromUtf32(cp) : "";
        }
        return Entities.TryGetValue(e.ToLowerInvariant(), out var r) ? r : m.Value;
    });

    readonly record struct RawChunk(string Text, string Section, int Words);

    static List<RawChunk> ChunkText(string s)
    {
        var res = new List<RawChunk>();
        string section = "";
        var cur = new List<string>();
        int curWords = 0;
        void Emit()
        {
            if (curWords > 0) res.Add(new RawChunk(string.Join("\n", cur), section, curWords));
            cur.Clear();
            curWords = 0;
        }
        foreach (var raw in s.Split('\n'))
        {
            string line = raw.Trim();
            var h = Heading().Match(line);
            if (h.Success)
            {
                Emit();
                section = h.Groups[2].Value;
                continue;
            }
            if (line.Length == 0 || "|!{}".Contains(line[0])) continue;
            line = Spaces().Replace(ListMark().Replace(line, "", 1), " ").Trim();
            if (line.Length == 0) continue;
            var lineWords = line.Split(' ');
            for (int i = 0; i < lineWords.Length; i += ChunkWords)
            {
                var piece = lineWords.AsSpan(i, Math.Min(ChunkWords, lineWords.Length - i));
                if (curWords > 0 && curWords + piece.Length > ChunkWords) Emit();
                cur.Add(string.Join(' ', piece.ToArray()));
                curWords += piece.Length;
            }
        }
        Emit();
        return res;
    }

    // ---------------------------------------------------------------------------------------------
    // Facets

    [GeneratedRegex(@"\[\[\s*Category\s*:\s*([^\]|]+)", RegexOptions.IgnoreCase)] private static partial Regex CategoryLink();
    [GeneratedRegex(@"^([0-9]{1,4})( BC)? (births|deaths)$")] private static partial Regex LifeCategory();
    [GeneratedRegex(@"\{\{\s*(infobox|taxobox|automatic taxobox|speciesbox|subspeciesbox|chembox|drugbox)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InfoboxStart();
    [GeneratedRegex(@"articles|pages|wikipedia|stubs?\b|infobox|templates|redirects|disambiguation|cs1|webarchive|use (dmy|mdy)|^all |coordinates|errors|wikidata|short description|lacking|needing|missing|sources|unsourced|cleanup", RegexOptions.IgnoreCase)]
    private static partial Regex MaintenanceCategory();
    [GeneratedRegex(@"<br\s*/?>|\n", RegexOptions.IgnoreCase)] private static partial Regex Break();
    [GeneratedRegex(@"\([^()]*\)")] private static partial Regex Parens();
    [GeneratedRegex(@"(?<![0-9])([0-9]{1,4})(?![0-9])(\s*(BC|BCE)\b)?")] private static partial Regex YearLike();
    [GeneratedRegex(@"^[-+]?[0-9]{1,3}(,[0-9]{3})+(\.[0-9]+)?$|^[-+]?[0-9]+(\.[0-9]+)?$")] private static partial Regex PlainNumber();
    [GeneratedRegex(@"(^|_)(date|founded|foundation|established|formed|formation|year|years|released|release|born|died|opened|built|launched|introduced|first|start|end|dissolved|defunct|inception|discovered)(_|$|\d)")]
    private static partial Regex DateParam();
    [GeneratedRegex(@"^(image|img|caption|alt|signature|logo|map|seal|flag|coat_of_arms|website|url|homepage|footnotes|coordinates|coord|coor|pushpin|mapsize|imagesize|image_size|module|embed|child|name|blank|lat|long|native_name_lang|ref|refs|notes|note|source|sources|qid|wikidata|onlysourced|fetchwikidata|caption_align|border|background|bgcolor|color|colour|width|alt_text|label_name|data|header|above|below|subheader|title|honorific|smallimage|smallcaption)(_|\d|$)")]
    private static partial Regex SkipParam();
    [GeneratedRegex(@"(size|_ref|_refs|_footnote|_footnotes|_note|_notes|_caption|_alt|_image|zoom|_link|_px|_upright|_align|_style|_class)[0-9]*$|^mapframe|^shield")]
    private static partial Regex SkipSuffix();

    /// <summary>Infobox parameter -&gt; merged field name.</summary>
    static readonly Dictionary<string, string> Alias = new(StringComparer.Ordinal)
    {
        ["occupation"] = "occupation", ["occupations"] = "occupation", ["profession"] = "occupation",
        ["nationality"] = "nationality", ["citizenship"] = "nationality",
        ["population_total"] = "population", ["population"] = "population", ["population_estimate"] = "population",
        ["population_census"] = "population",
        ["genre"] = "genre", ["genres"] = "genre",
        ["founded"] = "founded", ["foundation"] = "founded", ["established"] = "founded", ["formation"] = "founded",
        ["founded_date"] = "founded", ["formed"] = "founded", ["established_date"] = "founded",
        ["birth_date"] = "born", ["death_date"] = "died",
        ["country"] = "country", ["location_country"] = "country",
        ["instrument"] = "instrument", ["instruments"] = "instrument",
    };

    /// <summary>Coarse page type from the infobox name: first matching rule wins.</summary>
    static readonly (string Type, string[] Words)[] TypeRules =
    [
        ("Country", ["country", "former country"]),
        ("Living thing", ["taxobox", "automatic taxobox", "speciesbox", "subspeciesbox", "dog breed", "cat breed", "horse breed", "breed", "plant", "animal"]),
        ("Chemistry", ["chembox", "drugbox", "chemical element", "element", "mineral", "drug"]),
        ("Music", ["album", "song", "single", "musical", "opera"]),
        ("Film & TV", ["film", "television", "tv", "anime", "broadcast", "character", "comics"]),
        ("Software", ["software", "programming language", "operating system", "video game", "website", "file format", "computer", "web browser"]),
        ("Event", ["military conflict", "election", "event", "war", "battle", "olympics", "games", "tournament", "hurricane", "storm", "cyclone",
            "earthquake", "disaster", "season", "championship", "cup", "competition", "attack", "pandemic", "outbreak"]),
        ("Organization", ["company", "organization", "organisation", "club", "team", "university", "school", "college", "party", "league",
            "agency", "airline", "broadcaster", "newspaper", "band", "government", "union", "institution", "military unit", "brand", "record label"]),
        ("Building", ["building", "stadium", "bridge", "church", "castle", "museum", "airport", "station", "venue", "tower", "temple",
            "mosque", "dam", "palace", "monument", "historic site", "hospital", "library", "skyscraper", "lighthouse"]),
        ("Place", ["settlement", "city", "town", "village", "location", "commune", "comune", "municipality", "district", "province",
            "state", "county", "region", "subdivision", "place", "island", "mountain", "river", "lake", "park", "protected area",
            "body of water", "street", "road", "neighbourhood", "neighborhood", "ward", "prefecture", "canton", "department", "oblast",
            "parish", "borough", "hamlet", "valley", "desert", "volcano", "sea", "ocean", "glacier", "waterfall", "cave", "forest"]),
        ("Language", ["language", "writing system", "script"]),
        ("Science", ["planet", "star", "galaxy", "nebula", "constellation", "asteroid", "comet", "moon", "disease", "medical", "symptom",
            "anatomy", "bone", "muscle", "nerve", "protein", "gene", "enzyme", "physical quantity", "unit", "scientific", "spaceflight",
            "spacecraft", "rocket", "satellite", "mathematical"]),
        ("Person", ["person", "biography", "artist", "player", "officeholder", "royalty", "scientist", "writer", "actor", "philosopher",
            "politician", "monarch", "president", "minister", "sportsperson", "driver", "wrestler", "boxer", "cyclist", "swimmer", "athlete",
            "skier", "skater", "comedian", "model", "chef", "pope", "saint", "criminal", "astronaut", "architect", "economist", "engineer",
            "journalist", "noble", "religious", "cardinal", "bishop", "judge", "military person", "musician", "singer", "dancer", "coach",
            "manager", "cricketer", "golfer", "chess", "fighter", "racer", "gymnast", "rower", "pageant", "youtube personality", "prime minister",
            "governor", "mayor", "senator", "economist", "mountaineer", "spy", "philosopher", "poet", "author", "rapper", "dj"]),
    ];

    static string? TypeOf(string infobox)
    {
        string padded = " " + infobox + " ";
        foreach (var (type, words) in TypeRules)
            foreach (var w in words)
                if (padded.Contains(" " + w + " ", StringComparison.Ordinal) || padded.Contains(" " + w + "s ", StringComparison.Ordinal))
                    return type;
        return null;
    }

    /// <summary>Field -&gt; values (strings or doubles), insertion order.</summary>
    static Dictionary<string, List<object>> Facets(string raw)
    {
        var res = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        void Add(string f, object v)
        {
            if (!res.TryGetValue(f, out var l)) res[f] = l = new List<object>();
            if (l.Count < 20 && !l.Contains(v)) l.Add(v);
        }
        string s = StripRefs(raw);

        // Infobox: the first one on the page.
        var ib = InfoboxStart().Match(s);
        if (ib.Success)
        {
            int end = TemplateEnd(s, ib.Index);
            string body = s[(ib.Index + 2)..end];
            var parts = SplitTop(body);
            // "Infobox musical artist" -> "musical artist"; taxobox, chembox ... are their own kind.
            string name = ib.Groups[1].Value.ToLowerInvariant();
            string kind = name == "infobox" ? parts[0].Trim()[7..] : name;
            kind = Spaces().Replace(kind.Replace('_', ' '), " ").Trim().ToLowerInvariant();
            if (kind.Length is > 0 and <= 40)
            {
                Add("infobox", kind);
                if (TypeOf(kind) is { } t) Add("type", t);
            }
            var pars = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in parts.Skip(1))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string p = Spaces().Replace(part[..eq].Trim().ToLowerInvariant(), "_");
                string v = part[(eq + 1)..].Trim();
                if (p.Length == 0 || p.Length > 40 || v.Length == 0) continue;
                pars[p] = v;
            }
            // subdivision_name1 is the country when subdivision_type1 says so (settlement boxes).
            foreach (var (p, v) in pars)
            {
                if (SkipParam().IsMatch(p) || SkipSuffix().IsMatch(p)) continue;
                string field = Alias.GetValueOrDefault(p, p);
                // Names this normalizer derives itself: an infobox's own "type" (album: "Studio") is a subtype.
                if (field is "type" or "infobox" or "category") field = "sub" + field;
                if (p.StartsWith("subdivision_name", StringComparison.Ordinal))
                {
                    string ty = pars.GetValueOrDefault("subdivision_type" + p[16..], "");
                    if (ty.Contains("country", StringComparison.OrdinalIgnoreCase)) field = "country";
                }
                if (p.StartsWith("subdivision_type", StringComparison.Ordinal)) continue;
                foreach (var x in Values(field, v)) Add(field, x);
            }
        }

        // Categories: birth and death years, the rest as topics.
        foreach (Match m in CategoryLink().Matches(s))
        {
            string c = Spaces().Replace(m.Groups[1].Value.Replace('_', ' '), " ").Trim();
            if (c.Length == 0) continue;
            var life = LifeCategory().Match(c);
            if (life.Success)
            {
                double y = int.Parse(life.Groups[1].Value, CultureInfo.InvariantCulture) * (life.Groups[2].Success ? -1 : 1);
                string f = life.Groups[3].Value == "births" ? "born" : "died";
                // The category is the reliable source: it replaces a year parsed from the infobox.
                res[f] = [y];
                // Only people have birth years (a "musical artist" box can be a band or a person).
                if (f == "born") res["type"] = ["Person"];
                continue;
            }
            if (c == "Living people" && !res.ContainsKey("type")) Add("type", "Person");
            if (MaintenanceCategory().IsMatch(c) || c.Length > 60) continue;
            Add("category", char.ToUpperInvariant(c[0]) + c[1..]);
        }
        return res;
    }

    /// <summary>Index just past the "}}" closing the template that starts at `start` (or the text's end).</summary>
    static int TemplateEnd(string s, int start)
    {
        int depth = 0;
        for (int i = start; i + 1 < s.Length; i++)
        {
            if (s[i] == '{' && s[i + 1] == '{') { depth++; i++; }
            else if (s[i] == '}' && s[i + 1] == '}')
            {
                depth--;
                i++;
                if (depth == 0) return i - 1;
            }
        }
        return s.Length;
    }

    /// <summary>Split a template body on "|" outside nested templates and links.</summary>
    static List<string> SplitTop(string body)
    {
        var res = new List<string>();
        int depth = 0, from = 0;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (i + 1 < body.Length && ((c == '{' && body[i + 1] == '{') || (c == '[' && body[i + 1] == '[')))
            {
                depth++;
                i++;
            }
            else if (i + 1 < body.Length && ((c == '}' && body[i + 1] == '}') || (c == ']' && body[i + 1] == ']')))
            {
                depth = Math.Max(0, depth - 1);
                i++;
            }
            else if (c == '|' && depth == 0)
            {
                res.Add(body[from..i]);
                from = i + 1;
            }
        }
        res.Add(body[from..]);
        return res;
    }

    static readonly HashSet<string> ListTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        "hlist", "flatlist", "plainlist", "plain list", "ubl", "ublist", "unbulleted list", "bulleted list", "flowlist", "cslist",
        "enum", "unbulleted", "collapsible list", "br separated entries", "nowrap list", "endash separated entries",
    };
    static readonly HashSet<string> DateTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        "birth date", "birth date and age", "death date", "death date and age", "bda", "dda", "start date", "end date",
        "start date and age", "end date and age", "film date", "dob", "birth-date", "death-date", "birth year and age",
        "death year and age", "birth year", "death year", "date", "release date", "start year", "end year", "dts",
        "birth date and age2", "death date and given age", "b-da", "d-da", "birth based on age as of date", "age",
    };

    /// <summary>A parameter value -&gt; keyword strings and numbers.</summary>
    static List<object> Values(string field, string v)
    {
        // Templates, innermost first: lists become lines, dates their year, a few wrappers their text.
        v = Repeat(v, Template(), m =>
        {
            var parts = m.Value[2..^2].Split('|');
            string name = parts[0].Trim().Replace('_', ' ');
            int colon = name.IndexOf(':');
            if (colon > 0 && name[..colon].Trim().Equals("formatnum", StringComparison.OrdinalIgnoreCase)) return name[(colon + 1)..];
            var args = parts.Skip(1).Where(a => !a.Contains('=')).Select(a => a.Trim()).ToList();
            if (ListTemplates.Contains(name)) return "\n" + string.Join("\n", args) + "\n";
            if (DateTemplates.Contains(name))
                return args.FirstOrDefault(a => a.Length is >= 1 and <= 4 && a.All(char.IsAsciiDigit)) ?? "";
            string lower = name.ToLowerInvariant();
            if (lower.StartsWith("flag", StringComparison.Ordinal) || lower is "country flag" or "nowrap" or "nobr" or "small" or "big" or "abbr"
                or "ill" or "interlanguage link" or "nts" or "convert" or "cvt" or "smaller" or "larger" or "longitem" or "plainlist/item")
                return args.FirstOrDefault() ?? "";
            if (lower is "lang" or "sort") return args.Count > 1 ? args[1] : "";
            if (lower is "sortname") return string.Join(" ", args.Take(2));
            return "";
        }, 12);
        v = Links(v);
        v = ExtLink().Replace(v, "$1");
        v = Break().Replace(v, "\n");
        v = Quotes().Replace(v, "");
        v = Tag().Replace(v, "");
        v = DecodeEntities(v).Replace(' ', ' ');
        var res = new List<object>();
        bool dateLike = field is "born" or "died" or "founded" || DateParam().IsMatch(field);
        if (dateLike)
        {
            // Years only: the first number of 3-4 digits, or any marked BC ("28 January 1887" -> 1887).
            var y = YearLike().Matches(v).FirstOrDefault(m => m.Groups[1].Length >= 3 || m.Groups[3].Success);
            if (y != null)
            {
                int year = int.Parse(y.Groups[1].Value, CultureInfo.InvariantCulture);
                if (y.Groups[3].Success) year = -year;
                if (year != 0 && year <= 2100) res.Add((double)year);
            }
            return res;
        }
        foreach (var line in v.Split('\n'))
        {
            string l = Parens().Replace(line, "").Trim();
            l = ListMark().Replace(l, "", 1);
            if (PlainNumber().IsMatch(l.Replace(" ", "")))
            {
                if (double.TryParse(l.Replace(",", "").Replace(" ", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                    res.Add(num);
                continue;
            }
            foreach (var item in l.Split([',', ';', '•', '·'], StringSplitOptions.TrimEntries))
            {
                string x = Spaces().Replace(item, " ").Trim().Trim('.', ':', '-', '–', '*', '"', '\'', ' ');
                if (x.Length is < 2 or > 60 || x.Count(char.IsLetter) < 2) continue;
                if (x is "Unknown" or "unknown" or "None" or "none" or "N/A" or "n/a" or "TBA") continue;
                res.Add(char.ToUpperInvariant(x[0]) + x[1..]);
            }
        }
        return res;
    }
}
