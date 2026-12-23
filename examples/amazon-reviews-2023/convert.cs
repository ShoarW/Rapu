// Amazon Reviews 2023 product metadata (McAuley Lab, huggingface.co/datasets/McAuley-Lab/Amazon-Reviews-2023)
// -> docsearch JSONL:
//
//   convert <out.jsonl> [--per N] <Category or file.jsonl> ...
//
// A category name (Electronics, Pet_Supplies, …) is streamed straight from Hugging Face and reading stops once
// N products (default 100,000) are kept, so the raw files (up to 18 GB each) never touch the disk. Kept: products
// with a category path, an image and a price.
//
// type = department; aisle, shelf, section, subsection = the path's next levels, each the full path
// ("Pet Supplies › Dogs"), so same-named levels in different departments stay apart; brand, color (groups),
// price, rating, reviews. Text: features (one paragraph each) then the description, in chunks of at most 160
// words, at most 4 chunks a product.
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

const int ChunkWords = 160, MaxChunks = 4;
const string Hf = "https://huggingface.co/datasets/McAuley-Lab/Amazon-Reviews-2023/resolve/main/raw/meta_categories/meta_";
// Plain UTF-8 out (no  escapes for › and quotes): smaller files, same JSON.
var Json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
string outPath = args[0];
int per = 100_000;
var sources = new List<string>();
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--per") per = int.Parse(args[++i]);
    else sources.Add(args[i]);
}

int docs = 0, chunks = 0;
var seen = new HashSet<string>();
var depts = new Dictionary<string, int>();
using var w = new StreamWriter(outPath, false, new UTF8Encoding(false), 1 << 16);
using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
http.DefaultRequestHeaders.UserAgent.ParseAdd("docsearch-example/1.0");
foreach (var src in sources)
{
    bool local = File.Exists(src);
    Stream s = local
        ? File.OpenRead(src)
        : await (await http.GetAsync(Hf + src + ".jsonl", HttpCompletionOption.ResponseHeadersRead)).EnsureSuccessStatusCode().Content.ReadAsStreamAsync();
    using var r = new StreamReader(s, Encoding.UTF8, false, 1 << 16);
    // The department a file's products belong to (Clothing_Shoes_and_Jewelry -> "Clothing, Shoes & Jewelry"); a
    // local file: none, its paths are taken as they are.
    string? dept = local ? null : src.Replace("_and_", " & ").Replace('_', ' ').Replace("Clothing Shoes", "Clothing, Shoes");
    int read = 0, kept = 0;
    string? line;
    while (kept < per && (line = await r.ReadLineAsync()) != null)
    {
        read++;
        if (line.Length == 0) continue;
        var o = Convert(JsonNode.Parse(line)!.AsObject(), dept);
        if (o == null || !seen.Add((string)o["id"]!)) continue;
        w.WriteLine(o.ToJsonString(Json));
        kept++;
        docs++;
        chunks += ((JsonArray)o["chunks"]!).Count;
        string top = (string)o["facets"]!["type"]!;
        depts[top] = depts.GetValueOrDefault(top) + 1;
    }
    Console.Error.WriteLine($"{src}: kept {kept:N0} of {read:N0} read");
}
Console.WriteLine($"{docs:N0} docs, {chunks:N0} chunks; departments:");
foreach (var (k, v) in depts.OrderByDescending(x => x.Value)) Console.WriteLine($"  {v,9:N0}  {k}");

/**
 * One product -> a doc, or null when it has no title, category path, image or price. A path that starts below
 * the department ("Power & Hand Tools › …" in Tools & Home Improvement) gets the department put on top.
 */
static JsonObject? Convert(JsonObject d, string? dept)
{
    string asin = (string?)d["parent_asin"] ?? "";
    string title = ((string?)d["title"] ?? "").Trim();
    if (asin.Length == 0 || title.Length == 0) return null;
    var path = (d["categories"] as JsonArray ?? []).Select(c => ((string?)c ?? "").Trim()).Where(c => c.Length > 0).ToArray();
    if (path.Length == 0) return null;
    if (dept != null && path[0] != dept) path = [dept, .. path];
    if (d["price"] is not JsonValue pv || !pv.TryGetValue(out double price) || price <= 0) return null;
    string? image = null;
    if (d["images"] is JsonArray imgs)
    {
        var main = imgs.FirstOrDefault(x => (string?)x?["variant"] == "MAIN") ?? imgs.FirstOrDefault();
        image = (string?)main?["large"] ?? (string?)main?["hi_res"];
    }
    if (image == null || !image.StartsWith("https://", StringComparison.Ordinal)) return null;

    var facets = new JsonObject { ["type"] = path[0] };
    string[] levels = ["aisle", "shelf", "section", "subsection"];
    string at = path[0];
    for (int k = 1; k < path.Length && k <= levels.Length; k++) facets[levels[k - 1]] = at += " › " + path[k];
    var details = d["details"] as JsonObject;
    string? brand = (details?["Brand"] as JsonValue)?.TryGetValue(out string? b) == true ? b : (string?)d["store"];
    if (brand?.Trim() is { Length: > 0 } br) facets["brand"] = br;
    if ((details?["Color"] as JsonValue)?.TryGetValue(out string? colour) == true && ColorGroups(colour!) is { Length: > 0 } groups)
        facets["color"] = groups.Length == 1 ? groups[0] : new JsonArray(groups.Select(g => (JsonNode)g!).ToArray());
    facets["price"] = price;
    if (d["average_rating"] is JsonValue rv && rv.TryGetValue(out double rating) && rating > 0) facets["rating"] = rating;
    facets["reviews"] = d["rating_number"] is JsonValue cv && cv.TryGetValue(out double cnt) ? cnt : 0;

    var paras = new List<string>();
    foreach (var key in new[] { "features", "description" })
        if (d[key] is JsonArray xs)
            foreach (var x in xs)
                if ((x as JsonValue)?.TryGetValue(out string? p) == true && p!.Trim() is { Length: > 0 } t) paras.Add(t);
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
        for (int i = 0; i < words.Length && outChunks.Count < MaxChunks; )
        {
            if (curWords >= ChunkWords) Flush();
            if (outChunks.Count >= MaxChunks) break;
            int take = Math.Min(words.Length - i, ChunkWords - curWords);
            if (cur.Length > 0) cur.Append(i == 0 ? '\n' : ' ');
            cur.Append(string.Join(" ", words, i, take));
            curWords += take;
            i += take;
        }
    }
    if (outChunks.Count < MaxChunks) Flush();
    if (outChunks.Count == 0) outChunks.Add(new JsonObject { ["text"] = title });
    var meta = new JsonObject { ["url"] = "https://www.amazon.com/dp/" + asin, ["image"] = image };
    return new JsonObject { ["id"] = "amz:" + asin, ["title"] = title, ["meta"] = meta, ["facets"] = facets, ["chunks"] = outChunks };
}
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
