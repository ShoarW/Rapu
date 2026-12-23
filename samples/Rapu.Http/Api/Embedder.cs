using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Rapu.Http;

/// <summary>
/// OpenAI-compatible embeddings client (<c>POST /v1/embeddings</c>) for local servers like llama.cpp
/// (<c>llama-server --embeddings</c>), Ollama, vLLM, or hosted OpenAI-compatible endpoints.
///
/// Formats queries and documents with EmbeddingGemma 2 retrieval prompts by default, supports optional
/// Matryoshka dimension truncation with L2 re-normalization, and keeps a bounded cache of query vectors.
/// </summary>
public sealed class Embedder : IDisposable
{
    readonly HttpClient http;
    readonly bool ownsHttp;
    readonly string endpoint;
    readonly string model;
    readonly int dims;
    readonly bool gemmaPrompts;
    readonly ConcurrentDictionary<string, float[]> queryCache = new(StringComparer.Ordinal);
    const int MaxQueryCache = 4096;

    /// <summary>
    /// Create an embedder targeting <paramref name="baseUrl"/> (e.g. <c>http://localhost:8080</c> or a full
    /// <c>.../v1/embeddings</c> URL). <paramref name="dims"/> &gt; 0 truncates vectors (Matryoshka) and re-normalizes.
    /// </summary>
    public Embedder(string baseUrl, string model = "embeddinggemma", int dims = 0, bool gemmaPrompts = true, HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("baseUrl is required", nameof(baseUrl));
        string url = baseUrl.TrimEnd('/');
        endpoint = url.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase) ? url : url + "/v1/embeddings";
        this.model = model;
        this.dims = dims;
        this.gemmaPrompts = gemmaPrompts;
        ownsHttp = http == null;
        this.http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    public string Endpoint => endpoint;
    public int Dims => dims;

    /// <summary>Embeds a search query (cached in-memory for repeated queries).</summary>
    public async Task<float[]> EmbedQueryAsync(string query, CancellationToken ct = default)
    {
        string key = query.Trim();
        if (queryCache.TryGetValue(key, out var cached)) return cached;
        string prompt = gemmaPrompts ? $"task: search result | query: {key}" : key;
        var vecs = await RequestAsync([prompt], ct);
        var v = vecs[0];
        if (queryCache.Count >= MaxQueryCache) queryCache.Clear();
        queryCache[key] = v;
        return v;
    }

    /// <summary>Embeds a batch of documents in one HTTP call, returning vectors in the same order.</summary>
    public Task<float[][]> EmbedDocumentsAsync(IReadOnlyList<(string? Title, string Text)> docs, CancellationToken ct = default)
    {
        if (docs.Count == 0) return Task.FromResult(Array.Empty<float[]>());
        var inputs = new string[docs.Count];
        for (int i = 0; i < docs.Count; i++)
        {
            var (title, text) = docs[i];
            inputs[i] = gemmaPrompts
                ? $"title: {(string.IsNullOrWhiteSpace(title) ? "none" : title.Trim())} | text: {text.Trim()}"
                : (string.IsNullOrWhiteSpace(title) ? text : $"{title}\n{text}");
        }
        return RequestAsync(inputs, ct);
    }

    async Task<float[][]> RequestAsync(string[] inputs, CancellationToken ct)
    {
        var buf = new ArrayBufferWriter<byte>(inputs.Length * 256 + 64);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteString("model", model);
            w.WriteStartArray("input");
            for (int i = 0; i < inputs.Length; i++) w.WriteStringValue(inputs[i]);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ReadOnlyMemoryContent(buf.WrittenMemory),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Embedder HTTP {(int)resp.StatusCode} from {endpoint}: {err}");
        }
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var data = doc.RootElement.GetProperty("data");
        var result = new float[inputs.Length][];
        int seq = 0;
        foreach (var item in data.EnumerateArray())
        {
            int idx = item.TryGetProperty("index", out var ix) ? ix.GetInt32() : seq;
            seq++;
            var emb = item.GetProperty("embedding");
            int rawLen = emb.GetArrayLength();
            int len = dims > 0 && dims < rawLen ? dims : rawLen;
            var vec = new float[len];
            int k = 0;
            foreach (var x in emb.EnumerateArray())
            {
                if (k >= len) break;
                vec[k++] = x.GetSingle();
            }
            NormalizeInPlace(vec);
            result[idx] = vec;
        }
        for (int i = 0; i < result.Length; i++)
            if (result[i] == null) throw new InvalidDataException($"Embedder response missing embedding at index {i}");
        return result;
    }

    static void NormalizeInPlace(float[] v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++) sum += (double)v[i] * v[i];
        if (!(sum > 0)) return;
        float inv = (float)(1.0 / Math.Sqrt(sum));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
    }

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }
}
