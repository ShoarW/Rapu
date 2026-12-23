// Amazon products JSONL -> docsearch JSONL: convert <products.jsonl> <out.jsonl>
// type = department; aisle, shelf, section, subsection = the category path's next levels, each the full path
// ("Pet Supplies › Dogs"), so same-named levels in different departments stay apart; brand, price, rating, reviews.
// Text: features (one paragraph each) then the description, grouped into chunks of at most 160 words.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

const int ChunkWords = 160;
int docs = 0, chunks = 0;
var depts = new Dictionary<string, int>();
using var w = new StreamWriter(args[1], false, new UTF8Encoding(false));
foreach (var line in File.ReadLines(args[0]))
{
    if (line.Length == 0) continue;
    var d = JsonNode.Parse(line)!.AsObject();
    string id = (string)d["id"]!;
    string title = ((string?)d["title"] ?? "").Trim();
    if (title.Length == 0) continue;
    var facets = new JsonObject();
    var path = ((string?)d["category_path"] ?? "").Split('>', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    string? dept = ((string?)d["category"] ?? (path.Length > 0 ? path[0] : null))?.Trim().Replace(" and ", " & ").Replace("Clothing Shoes", "Clothing, Shoes");
    if (path.Length > 0 && path[0].Replace(" and ", " & ") == dept) path = path[1..];
    if (!string.IsNullOrWhiteSpace(dept))
    {
        facets["type"] = dept;
        depts[dept] = depts.GetValueOrDefault(dept) + 1;
    }
    string[] levels = ["aisle", "shelf", "section", "subsection"];
    if (!string.IsNullOrWhiteSpace(dept))
    {
        string at = dept;
        for (int k = 0; k < path.Length && k < levels.Length; k++) facets[levels[k]] = at += " › " + path[k];
    }
    if ((string?)d["brand"] is { Length: > 0 } brand) facets["brand"] = brand.Trim();
    if (d["price"] is JsonValue pv && pv.TryGetValue(out double price)) facets["price"] = price;
    if (d["rating"] is JsonValue rv && rv.TryGetValue(out double rating)) facets["rating"] = rating;
    facets["reviews"] = d["rating_count"] is JsonValue cv && cv.TryGetValue(out double cnt) ? cnt : 0;
    if (d["attributes"]?["Color"] is JsonValue colv && colv.TryGetValue(out string? colour) && ColorGroups(colour) is { Length: > 0 } groups)
        facets["color"] = groups.Length == 1 ? groups[0] : new JsonArray(groups.Select(g => (JsonNode)g!).ToArray());

    var paras = new List<string>();
    if (d["features"] is JsonArray fs)
        foreach (var f in fs)
            if (((string?)f)?.Trim() is { Length: > 0 } s) paras.Add(s);
    if (((string?)d["description"])?.Trim() is { Length: > 0 } desc) paras.Add(desc);
    var outChunks = new JsonArray();
    var cur = new StringBuilder();
    int curWords = 0;
    void Flush()
    {
        if (curWords == 0) return;
        outChunks.Add(new JsonObject { ["text"] = cur.ToString() });
        cur.Clear();
        curWords = 0;
    }
    foreach (var p in paras)
    {
        var words = p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Long paragraphs are cut at word boundaries.
        for (int i = 0; i < words.Length; )
        {
            if (curWords >= ChunkWords) Flush();
            int take = Math.Min(words.Length - i, ChunkWords - curWords);
            if (cur.Length > 0) cur.Append(i == 0 ? '\n' : ' ');
            cur.Append(string.Join(" ", words, i, take));
            curWords += take;
            i += take;
        }
    }
    Flush();
    if (outChunks.Count == 0) outChunks.Add(new JsonObject { ["text"] = title });
    var meta = new JsonObject { ["url"] = "https://www.amazon.com/dp/" + id };
    if ((string?)d["image_url"] is { Length: > 0 } img && img.StartsWith("https://", StringComparison.Ordinal)) meta["image"] = img;
    var o = new JsonObject { ["id"] = "amazon:" + id, ["title"] = title, ["meta"] = meta, ["facets"] = facets, ["chunks"] = outChunks };
    w.WriteLine(o.ToJsonString());
    docs++;
    chunks += outChunks.Count;
}
Console.WriteLine($"{docs:N0} docs, {chunks:N0} chunks; departments:");
foreach (var (k, v) in depts.OrderByDescending(x => x.Value)) Console.WriteLine($"  {v,6:N0}  {k}");

/**
 * The seller's color text ("Matte Black", "rose gold", "Navy Blue/White") -> color groups to filter by, in the
 * order they appear ("Black", "Gold", "Blue" + "White"). Three or more colors, or "multi"/"assorted": Multi.
 */
static string[] ColorGroups(string text)
{
    string s = " " + text.ToLowerInvariant().Replace('-', ' ').Replace('/', ' ').Replace('&', ' ').Replace(',', ' ') + " ";
    if (s.Contains("multi") || s.Contains("assorted") || s.Contains("rainbow") || s.Contains("colorful")) return ["Multi"];
    // Longer names first, so "rose gold" isn't also Gold's "gold", "navy blue" isn't two groups, etc.
    (string Word, string Group)[] words =
    [
        ("rose gold", "Pink"), ("off white", "White"), ("warm white", "White"), ("cool white", "White"),
        ("oil rubbed bronze", "Brown"), ("stainless steel", "Silver"), ("brushed nickel", "Silver"),
        ("gunmetal", "Gray"), ("charcoal", "Gray"), ("graphite", "Gray"), ("grey", "Gray"), ("gray", "Gray"), ("slate", "Gray"),
        ("black", "Black"), ("white", "White"), ("ivory", "Beige"), ("cream", "Beige"), ("beige", "Beige"), ("tan", "Beige"),
        ("khaki", "Beige"), ("natural", "Beige"), ("sand", "Beige"),
        ("silver", "Silver"), ("chrome", "Silver"), ("nickel", "Silver"), ("aluminum", "Silver"), ("steel", "Silver"),
        ("gold", "Gold"), ("brass", "Gold"), ("champagne", "Gold"),
        ("bronze", "Brown"), ("copper", "Brown"), ("brown", "Brown"), ("coffee", "Brown"), ("chocolate", "Brown"),
        ("wood", "Brown"), ("walnut", "Brown"),
        ("burgundy", "Red"), ("maroon", "Red"), ("wine", "Red"), ("red", "Red"),
        ("pink", "Pink"), ("rose", "Pink"), ("magenta", "Pink"), ("fuchsia", "Pink"),
        ("orange", "Orange"), ("coral", "Orange"), ("yellow", "Yellow"),
        ("olive", "Green"), ("mint", "Green"), ("green", "Green"),
        ("navy", "Blue"), ("teal", "Blue"), ("turquoise", "Blue"), ("aqua", "Blue"), ("blue", "Blue"),
        ("purple", "Purple"), ("violet", "Purple"), ("lavender", "Purple"),
        ("clear", "Clear"), ("transparent", "Clear"),
    ];
    var found = new List<(int At, string Group)>();
    foreach (var (word, group) in words)
    {
        int at = s.IndexOf(" " + word + " ", StringComparison.Ordinal);
        if (at < 0) continue;
        s = s.Remove(at + 1, word.Length).Insert(at + 1, new string('_', word.Length)); // used up
        if (!found.Any(f => f.Group == group)) found.Add((at, group));
    }
    if (found.Count >= 3) return ["Multi"];
    return found.OrderBy(f => f.At).Select(f => f.Group).ToArray();
}
