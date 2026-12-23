using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rapu.Http;

namespace DocSearch;

/// <summary>
/// <c>DocSearch embed &lt;in.jsonl&gt; &lt;out.jsonl&gt; --embedder http://localhost:8080 [--dims 0] [--batch 16] [--threads 4]</c>:
/// embeds every document in a JSONL file via an OpenAI-compatible embeddings endpoint and writes a new JSONL
/// with each document's <c>"vector"</c> array attached, ready for <c>DocSearch build</c>.
/// </summary>
static class Embed
{
    static readonly HashSet<string> SkipFacets = new(StringComparer.OrdinalIgnoreCase)
    {
        "_name", "in_stock", "instock", "availability", "available", "stores", "sku", "id",
    };

    public static int Run(string inPath, string outPath, string embedderUrl, int dims, int batchSize, int concurrency,
        int maxChars, bool gemmaPrompts, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(embedderUrl))
        {
            Console.Error.WriteLine("embed: --embedder <url> is required (e.g. --embedder http://localhost:8080)");
            return 2;
        }
        batchSize = Math.Clamp(batchSize, 1, 256);
        concurrency = Math.Clamp(concurrency, 1, 16);
        maxChars = Math.Clamp(maxChars, 128, 16384);

        var lines = File.ReadAllLines(inPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        log($"embedding {lines.Length:N0} docs from {inPath} -> {outPath} (batch={batchSize}, threads={concurrency}, dims={(dims > 0 ? dims.ToString() : "full")})");
        var t0 = Stopwatch.GetTimestamp();

        using var embedder = new Embedder(embedderUrl, dims: dims, gemmaPrompts: gemmaPrompts);
        var batches = new List<(int Start, int Count)>();
        for (int i = 0; i < lines.Length; i += batchSize)
            batches.Add((i, Math.Min(batchSize, lines.Length - i)));

        var outLines = new string[lines.Length];
        int doneDocs = 0;
        int actualDims = 0;

        Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, b =>
        {
            var inputs = new (string? Title, string Text)[b.Count];
            for (int k = 0; k < b.Count; k++)
                inputs[k] = ExtractText(lines[b.Start + k], maxChars);

            var vecs = embedder.EmbedDocumentsAsync(inputs).GetAwaiter().GetResult();
            if (vecs.Length > 0 && actualDims == 0) Interlocked.CompareExchange(ref actualDims, vecs[0].Length, 0);

            var buf = new ArrayBufferWriter<byte>(8192);
            for (int k = 0; k < b.Count; k++)
            {
                buf.Clear();
                outLines[b.Start + k] = AttachVector(lines[b.Start + k], vecs[k], buf);
            }

            int cur = Interlocked.Add(ref doneDocs, b.Count);
            if (cur == lines.Length || cur % 500 < b.Count)
            {
                double sec = Stopwatch.GetElapsedTime(t0).TotalSeconds;
                double rate = sec > 0 ? cur / sec : 0;
                double eta = rate > 0 ? (lines.Length - cur) / rate : 0;
                log($"  embedded {cur:N0}/{lines.Length:N0} ({rate:F0} docs/s, eta {eta:F0}s)");
            }
        });

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllLines(outPath, outLines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        double totalSec = Stopwatch.GetElapsedTime(t0).TotalSeconds;
        long bytes = new FileInfo(outPath).Length;
        log($"wrote {lines.Length:N0} docs ({actualDims}d vectors, {bytes / 1048576.0:F1} MB) in {totalSec:F1}s ({lines.Length / Math.Max(0.01, totalSec):F0} docs/s)");
        return 0;
    }

    static (string? Title, string Text) ExtractText(string line, int maxChars)
    {
        using var jd = JsonDocument.Parse(line);
        var root = jd.RootElement;
        string? title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var sb = new StringBuilder(Math.Min(maxChars + 128, 1024));

        // Include informative taxonomy/attribute facets (e.g. group/category/brand/origin) before chunk text.
        if (root.TryGetProperty("facets", out var fc) && fc.ValueKind == JsonValueKind.Object)
        {
            var facetVals = new List<string>();
            foreach (var prop in fc.EnumerateObject())
            {
                if (SkipFacets.Contains(prop.Name)) continue;
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? s = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) facetVals.Add(s.Trim());
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in prop.Value.EnumerateArray())
                        if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
                            facetVals.Add(s.Trim());
                }
            }
            // Drop shorter prefixes when a deeper hierarchy path is already present (e.g. "Grocery" inside "Grocery › Baking").
            for (int i = 0; i < facetVals.Count; i++)
            {
                string val = facetVals[i];
                bool covered = false;
                for (int j = 0; j < facetVals.Count; j++)
                    if (i != j && facetVals[j].Length > val.Length && facetVals[j].Contains(val, StringComparison.OrdinalIgnoreCase))
                    { covered = true; break; }
                if (covered) continue;
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(val);
            }
        }

        if (root.TryGetProperty("chunks", out var ch) && ch.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in ch.EnumerateArray())
            {
                if (sb.Length >= maxChars) break;
                if (!c.TryGetProperty("text", out var tx) || tx.ValueKind != JsonValueKind.String) continue;
                string s = tx.GetString() ?? "";
                if (s.Length == 0) continue;
                if (sb.Length > 0) sb.Append('\n');
                int take = Math.Min(s.Length, maxChars - sb.Length);
                sb.Append(s, 0, take);
            }
        }
        return (title, sb.ToString());
    }

    static string AttachVector(string line, float[] vec, ArrayBufferWriter<byte> buf)
    {
        using var jd = JsonDocument.Parse(line);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            foreach (var prop in jd.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("vector")) continue;
                prop.WriteTo(w);
            }
            w.WriteStartArray("vector");
            for (int i = 0; i < vec.Length; i++)
                w.WriteNumberValue(MathF.Round(vec[i], 5));
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }
}
