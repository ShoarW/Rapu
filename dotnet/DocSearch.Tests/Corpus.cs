using System.Text;

namespace DocSearch.Tests;

/// <summary>A generated doc, kept on the test side so results can be checked against brute force.</summary>
public sealed class TDoc
{
    public string Id = "", Title = "";
    public List<string> Chunks = new();
    public string Type = "";
    public List<string> Cats = new();
    public int? Born, Inlinks;

    public DocInput ToInput()
    {
        var f = new StringBuilder();
        f.Append($"{{\"type\":\"{Type}\",\"category\":[{string.Join(",", Cats.Select(c => $"\"{c}\""))}]");
        if (Born is int b) f.Append($",\"born\":{b}");
        if (Inlinks is int l) f.Append($",\"inlinks\":{l}");
        f.Append('}');
        var d = new DocInput { Id = Id, Title = Title, FacetsJson = f.ToString() };
        foreach (var c in Chunks) d.Chunks.Add((c, null));
        return d;
    }

    HashSet<string>[]? chunkWords;

    /// <summary>Words of the title and of each chunk (the generator's text is lowercase words and spaces).</summary>
    public HashSet<string>[] ChunkWords()
    {
        if (chunkWords != null) return chunkWords;
        var t = Title.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return chunkWords = Chunks.Select(c => new HashSet<string>([.. t, .. c.Split(' ', StringSplitOptions.RemoveEmptyEntries)])).ToArray();
    }

    /// <summary>Has a chunk holding every word (title words count in every chunk): what "matches every word" means.</summary>
    public bool Matches(string[] words) => ChunkWords().Any(ws => words.All(ws.Contains));
}

/// <summary>
/// Deterministic synthetic text: made-up words with a Zipf distribution (a few very common words, as
/// in real text: what pruning and the top-values facet path are for), keyword facets with a few
/// common values and a long tail of rare ones (so per-segment value maps get built), and numbers.
/// </summary>
public sealed class Corpus
{
    public static readonly string[] Stop = ["the", "of", "and", "in", "a", "to", "was", "is", "for", "on"];
    public static readonly string[] Types = ["Person", "Place", "Thing", "Event", "Work"];

    public readonly string[] Words;
    readonly double[] cum;
    readonly Random rnd;

    public Corpus(int seed, int vocab = 4000)
    {
        rnd = new Random(seed);
        var ws = new List<string>(Stop);
        var seen = new HashSet<string>(ws);
        const string cons = "bcdfghklmnprstvz", vow = "aeiou";
        var gen = new Random(1); // the same words whatever the seed
        while (ws.Count < vocab)
        {
            var sb = new StringBuilder();
            int syl = 2 + gen.Next(3);
            for (int i = 0; i < syl; i++) sb.Append(cons[gen.Next(cons.Length)]).Append(vow[gen.Next(vow.Length)]);
            if (gen.Next(3) == 0) sb.Append(cons[gen.Next(cons.Length)]);
            if (seen.Add(sb.ToString())) ws.Add(sb.ToString());
        }
        Words = ws.ToArray();
        cum = new double[vocab];
        double s = 0;
        for (int i = 0; i < vocab; i++) cum[i] = s += 1.0 / (i + 1);
        for (int i = 0; i < vocab; i++) cum[i] /= s;
    }

    public string Word()
    {
        int i = Array.BinarySearch(cum, rnd.NextDouble());
        return Words[Math.Min(Words.Length - 1, i < 0 ? ~i : i)];
    }

    public string Text(int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => Word()));

    public List<TDoc> Docs(int n, string idPrefix, string catPrefix = "Cat")
    {
        var docs = new List<TDoc>(n);
        for (int i = 0; i < n; i++)
        {
            var d = new TDoc { Id = $"{idPrefix}{i}" };
            d.Title = string.Join(' ', Enumerable.Range(0, 1 + rnd.Next(3)).Select(_ => Words[20 + rnd.Next(Words.Length - 20)]));
            int nc = 1 + rnd.Next(4);
            for (int c = 0; c < nc; c++) d.Chunks.Add(Text(8 + rnd.Next(40)));
            d.Type = Types[Math.Min(Types.Length - 1, (int)(-Math.Log(1 - rnd.NextDouble()) * 1.2))];
            // A common category (Zipf over 60) and two rare ones (150k values), sometimes another common one.
            d.Cats.Add($"{catPrefix} common {(int)Math.Floor(Math.Pow(60, rnd.NextDouble()))}");
            d.Cats.Add($"{catPrefix} {rnd.Next(150_000)}");
            d.Cats.Add($"{catPrefix} {rnd.Next(150_000)}");
            if (rnd.Next(4) == 0) d.Cats.Add($"{catPrefix} common {rnd.Next(60)}");
            d.Cats = d.Cats.Distinct().ToList();
            if (d.Type == "Person" || rnd.Next(10) == 0) d.Born = 1500 + rnd.Next(520);
            if (rnd.Next(10) != 0) d.Inlinks = (int)Math.Floor(Math.Pow(100_000, rnd.NextDouble())) - 1;
            docs.Add(d);
        }
        return docs;
    }

    /// <summary>
    /// Queries of every kind the engine treats differently: very common words, rare words, several
    /// words with stop words, prefixes, typos, exact titles, quoted phrases, words that don't exist.
    /// </summary>
    public List<string> Queries(IReadOnlyList<TDoc> docs, int perKind = 20)
    {
        var qs = new List<string> { "the", "of the", "the of a", "a" };
        string W(int lo, int hi) => Words[lo + rnd.Next(hi - lo)];
        for (int i = 0; i < perKind; i++)
        {
            qs.Add(W(0, 30));
            qs.Add(W(30, 400));
            qs.Add(W(400, Words.Length));
            qs.Add($"{W(0, 400)} {W(0, 2000)}");
            qs.Add($"{W(30, Words.Length)} {Stop[rnd.Next(Stop.Length)]} {W(10, 600)}");
            qs.Add($"{W(0, 15)} {W(0, 15)} {W(0, 15)}");
            string p = W(10, Words.Length);
            qs.Add(p[..Math.Min(p.Length, 2 + rnd.Next(3))]);
            qs.Add($"{W(0, 300)} {p[..Math.Min(p.Length, 2 + rnd.Next(3))]}");
            var t = W(50, Words.Length).ToCharArray();
            t[1 + rnd.Next(t.Length - 1)] = "aeioubcdk"[rnd.Next(9)];
            qs.Add(new string(t) + " ");
            qs.Add(docs[rnd.Next(docs.Count)].Title);
            var c = docs[rnd.Next(docs.Count)].Chunks[0].Split(' ');
            int at = rnd.Next(Math.Max(1, c.Length - 1));
            qs.Add($"\"{string.Join(' ', c.Skip(at).Take(2))}\"");
            qs.Add($"{W(0, 100)} zzqx");
        }
        return qs.Distinct().ToList();
    }

    /// <summary>Several words, no prefix, no typos: matches can be found by brute force.</summary>
    public List<string> PlainQueries(int n)
    {
        var qs = new List<string>();
        string W(int lo, int hi) => Words[lo + rnd.Next(hi - lo)];
        for (int i = 0; i < n; i++)
            qs.Add((i % 4) switch
            {
                0 => W(0, 50),
                1 => W(100, Words.Length),
                2 => $"{W(0, 200)} {W(0, 200)}",
                _ => $"{W(0, 10)} {W(20, 1000)} {W(0, 50)}",
            });
        return qs.Distinct().ToList();
    }
}

/// <summary>
/// An index on disk in a temp folder, as a real one is: frozen segments built with reordering (several,
/// so value maps and merges across segments run), plus a live segment holding new docs, replacements
/// of frozen ones (new categories too) and deletions on both sides. `Docs`: what the index holds now.
/// </summary>
public sealed class IndexFixture : IDisposable
{
    public const string Config = """
        {
          "fields": { "title": 2.5, "body": 1.0 },
          "boost": { "field": "inlinks", "weight": 0.5, "scale": "log" },
          "synonyms": { "weight": 0.9, "rules": ["soda, cola, pop"] },
          "titleMatch": { "weight": 50 },
          "phrase": { "weight": 3, "distance": 4, "window": 30 }
        }
        """;

    public readonly string Dir;
    public readonly RapuEngine Engine;
    public readonly Corpus Corpus = new(42);
    public readonly Dictionary<string, TDoc> Docs = new();

    public SearchIndex Ix => Engine.Current;

    public IndexFixture()
    {
        Dir = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
        var frozen = Corpus.Docs(40_000, "d");
        Builder.WriteIndex(Dir, [frozen.Select(d => d.ToInput()).ToList()], reorder: true, maxChunks: 25_000, _ => { });
        File.WriteAllText(Path.Combine(Dir, "search.json"), Config);
        foreach (var d in frozen) Docs[d.Id] = d;
        Engine = RapuEngine.Open(Dir, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000 });
        Engine.WaitForVocab(); // typo tolerance must not change between two runs of a query

        // Live: new docs, some with categories no frozen doc has; replacements; deletions.
        var live = Corpus.Docs(2_000, "live", "Fresh");
        var replaced = Corpus.Docs(300, "r");
        for (int i = 0; i < replaced.Count; i++) replaced[i].Id = $"d{i * 97}";
        Engine.Add(live.Concat(replaced).Select(d => d.ToInput()).ToList());
        foreach (var d in live.Concat(replaced)) Docs[d.Id] = d;
        for (int i = 0; i < 400; i++)
        {
            string id = i % 8 == 0 ? $"live{i}" : $"d{i * 89 + 5}";
            if (Engine.Delete(id)) Docs.Remove(id);
        }
    }

    public void Dispose()
    {
        Engine.Dispose();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

[CollectionDefinition("index")]
public sealed class IndexCollection : ICollectionFixture<IndexFixture>;
