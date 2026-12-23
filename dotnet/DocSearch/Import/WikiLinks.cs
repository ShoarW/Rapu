using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace DocSearch;

/// <summary>
/// `links`: one pass over a MediaWiki dump (a .xml.bz2 file or a folder of parts) for what only the whole
/// wiki knows about an article:
///   inlinks   how many articles link to it (each linking article once, links through redirects included):
///             a popularity signal for search.json "boost"
///   aliases   the titles that redirect to it ("USA", "JFK", "Big Apple"): search.json "titleMatch"
/// Output: a patch file, one line per article that has either,
///   {"id":"enwiki:3434750","aliases":["USA","U.S.",...],"facets":{"inlinks":285133}}
/// for `patch` to merge into normalized JSONL (ids as in `normalize`).
/// </summary>
public static partial class WikiLinks
{
    [GeneratedRegex(@"\[\[([^\[\]\|\n]{1,255})(?:\|[^\[\]]*)?\]\]")]
    private static partial Regex LinkRe();

    sealed class Part
    {
        public readonly Dictionary<string, int> Counts = new(StringComparer.Ordinal);
        public readonly List<(string From, string To)> Redirects = new();
        public readonly List<(string Title, string Id)> Articles = new();
    }

    public static void Run(string input, string output, string bunzip2, int parallel, Action<string> log)
    {
        var t0 = Stopwatch.GetTimestamp();
        // A dump file, or a folder of them (split dumps are named like ...articles1.xml-p1p41242.bz2).
        var files = Directory.Exists(input)
            ? Directory.EnumerateFiles(input).Where(f => Path.GetFileName(f).Contains(".xml") && (f.EndsWith(".bz2") || f.EndsWith(".xml"))).OrderByDescending(f => new FileInfo(f).Length).ToList()
            : [input];
        log($"links: {files.Count} dump files, {parallel} at a time");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var redirects = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        string? idPrefix = null;
        int done = 0;
        var gate = new object();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = parallel }, f =>
        {
            var (prefix, part) = ReadPart(f, bunzip2);
            lock (gate)
            {
                idPrefix ??= prefix;
                foreach (var (k, v) in part.Counts) counts[k] = counts.GetValueOrDefault(k) + v;
                foreach (var (from, to) in part.Redirects) redirects[from] = to;
                foreach (var (title, id) in part.Articles) ids[title] = id;
                done++;
                log($"  [{done}/{files.Count}] {Path.GetFileName(f)}: {part.Articles.Count} articles, {part.Redirects.Count} redirects; " +
                    $"{counts.Count} link targets so far, {Stopwatch.GetElapsedTime(t0).TotalSeconds:F0}s, process {Environment.WorkingSet >> 30} GB");
            }
        });

        // Redirect targets (one more hop for double redirects): their aliases and the links they receive.
        var aliases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var inlinks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (title, _) in ids) inlinks[title] = counts.GetValueOrDefault(title);
        foreach (var (from, to0) in redirects)
        {
            string to = !ids.ContainsKey(to0) && redirects.TryGetValue(to0, out var to1) ? to1 : to0;
            if (!ids.ContainsKey(to) || to == from) continue;
            (aliases.TryGetValue(to, out var l) ? l : aliases[to] = new()).Add(from);
            inlinks[to] += counts.GetValueOrDefault(from);
        }
        counts.Clear();

        using var outFile = ImportFiles.CreateOutput(output + ".tmp");
        var opts = new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        long lines = 0, withAliases = 0;
        foreach (var (title, id) in ids.OrderBy(x => x.Value, StringComparer.Ordinal))
        {
            int n = inlinks[title];
            aliases.TryGetValue(title, out var al);
            if (n == 0 && al == null) continue;
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, opts))
            {
                w.WriteStartObject();
                w.WriteString("id", id);
                if (al != null)
                {
                    w.WriteStartArray("aliases");
                    foreach (var a in al.Order(StringComparer.Ordinal)) w.WriteStringValue(a);
                    w.WriteEndArray();
                    withAliases++;
                }
                w.WriteStartObject("facets");
                w.WriteNumber("inlinks", n);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            ms.WriteByte((byte)'\n');
            outFile.Write(ms.GetBuffer(), 0, (int)ms.Length);
            lines++;
        }
        outFile.Close();
        File.Move(output + ".tmp", output, true);
        var top = inlinks.OrderByDescending(x => x.Value).Take(8).Select(x => $"{x.Key} ({x.Value})");
        log($"done: {ids.Count} articles, {redirects.Count} redirects -> {lines} lines ({withAliases} with aliases) in {Stopwatch.GetElapsedTime(t0).TotalSeconds:F0}s");
        log($"  most linked: {string.Join(", ", top)}");
    }

    static (string Prefix, Part Part) ReadPart(string file, string bunzip2)
    {
        Process? proc = null;
        Stream src;
        if (file.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase))
        {
            proc = Process.Start(new ProcessStartInfo(bunzip2, ["-c", file]) { RedirectStandardOutput = true, UseShellExecute = false })
                   ?? throw new InvalidOperationException($"could not start {bunzip2}");
            src = proc.StandardOutput.BaseStream;
        }
        else src = File.OpenRead(file);
        var part = new Part();
        string prefix = "wiki:";
        using (src)
        {
            var xr = XmlReader.Create(src, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore });
            // Namespace names ("Category", "File", ...): links into them aren't article links.
            var namespaces = new HashSet<string>(["Image", "WP", "Project"], StringComparer.OrdinalIgnoreCase);
            if (xr.ReadToFollowing("dbname")) prefix = xr.ReadElementContentAsString() + ":";
            if (xr.ReadToFollowing("namespaces"))
                using (var ns = xr.ReadSubtree())
                    while (ns.ReadToFollowing("namespace"))
                        if (ns.ReadElementContentAsString() is { Length: > 0 } name) namespaces.Add(name);
            var targets = new HashSet<string>(StringComparer.Ordinal);
            while (xr.ReadToFollowing("page"))
            {
                string? title = null, ns = null, id = null, text = null, redirect = null;
                using (var r = xr.ReadSubtree())
                {
                    r.Read();
                    while (!r.EOF)
                    {
                        if (r.NodeType == XmlNodeType.Element)
                            switch (r.Name)
                            {
                                case "title": title = r.ReadElementContentAsString(); continue;
                                case "ns": ns = r.ReadElementContentAsString(); continue;
                                case "id" when id == null: id = r.ReadElementContentAsString(); continue;
                                case "redirect": redirect = r.GetAttribute("title"); break;
                                case "text" when ns == "0": text = r.ReadElementContentAsString(); continue;
                            }
                        r.Read();
                    }
                }
                if (ns != "0" || title == null || id == null) continue;
                if (redirect != null)
                {
                    if (Norm(redirect, namespaces) is { } to) part.Redirects.Add((title, to));
                    continue;
                }
                part.Articles.Add((title, prefix + id));
                if (text == null) continue;
                targets.Clear();
                foreach (Match m in LinkRe().Matches(text))
                    if (Norm(m.Groups[1].Value, namespaces) is { } t && t != title) targets.Add(t);
                foreach (var t in targets)
                {
                    ref int c = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(part.Counts, t, out _);
                    c++;
                }
            }
        }
        proc?.WaitForExit();
        if (proc != null && proc.ExitCode != 0) throw new InvalidOperationException($"{bunzip2} exited with {proc.ExitCode} on {file}");
        return (prefix, part);
    }

    /// <summary>A link target as a page title: no section, spaces for underscores, first letter capital; null for other namespaces.</summary>
    static string? Norm(string t, HashSet<string> namespaces)
    {
        int hash = t.IndexOf('#');
        if (hash >= 0) t = t[..hash];
        t = t.Replace('_', ' ').Trim();
        if (t.StartsWith(':')) t = t[1..].TrimStart();
        if (t.Length == 0) return null;
        if (t.Contains("  ")) t = string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        int colon = t.IndexOf(':');
        if (colon > 0 && namespaces.Contains(t[..colon].TrimEnd())) return null;
        if (t.Contains('&')) t = System.Net.WebUtility.HtmlDecode(t);
        return char.IsLower(t[0]) ? char.ToUpperInvariant(t[0]) + t[1..] : t;
    }
}

/// <summary>
/// `patch`: merge per-doc additions into normalized JSONL by id. A patch line {"id", "aliases"?, "facets"?}
/// replaces the doc's aliases and adds (or overrides) facet fields; docs without a patch line are copied
/// unchanged, patch lines without a doc are ignored. Works on a file or a folder of .jsonl parts.
/// </summary>
public static class Patch
{
    public static void Run(string input, string patchFile, string output, int parallel, Action<string> log)
    {
        var t0 = Stopwatch.GetTimestamp();
        var patches = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(patchFile))
        {
            if (line.Length == 0) continue;
            using var d = JsonDocument.Parse(line);
            patches[d.RootElement.GetProperty("id").GetString()!] = Encoding.UTF8.GetBytes(line);
        }
        log($"patch: {patches.Count} patch lines read in {Stopwatch.GetElapsedTime(t0).TotalSeconds:F0}s, process {Environment.WorkingSet >> 20} MB");
        bool dir = Directory.Exists(input);
        var files = dir ? Directory.EnumerateFiles(input, "*.jsonl").Order(StringComparer.Ordinal).ToList() : [input];
        if (dir) Directory.CreateDirectory(output);
        long docs = 0, patched = 0;
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = parallel }, f =>
        {
            string outPath = dir ? Path.Combine(output, Path.GetFileName(f)) : output;
            long n = 0, p = 0;
            using (var outFile = ImportFiles.CreateOutput(outPath + ".tmp"))
            {
                var buf = new MemoryStream();
                foreach (var line in ReadLines(f))
                {
                    n++;
                    var id = IdOf(line);
                    if (id != null && patches.TryGetValue(id, out var patch))
                    {
                        buf.SetLength(0);
                        Merge(line, patch, buf);
                        outFile.Write(buf.GetBuffer(), 0, (int)buf.Length);
                        p++;
                    }
                    else outFile.Write(line);
                    outFile.WriteByte((byte)'\n');
                }
            }
            File.Move(outPath + ".tmp", outPath, true);
            Interlocked.Add(ref docs, n);
            Interlocked.Add(ref patched, p);
            log($"  {Path.GetFileName(f)}: {n} docs, {p} patched");
        });
        log($"done: {docs} docs, {patched} patched in {Stopwatch.GetElapsedTime(t0).TotalSeconds:F0}s");
    }

    /// <summary>Lines of a file as byte arrays (without the newline).</summary>
    static IEnumerable<byte[]> ReadLines(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var acc = new MemoryStream();
        var buf = new byte[1 << 20];
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            Io.Take(n);
            int start = 0;
            for (int i = 0; i < n; i++)
            {
                if (buf[i] != (byte)'\n') continue;
                acc.Write(buf, start, i - start);
                if (acc.Length > 0) yield return acc.ToArray();
                acc.SetLength(0);
                start = i + 1;
            }
            acc.Write(buf, start, n - start);
        }
        if (acc.Length > 0) yield return acc.ToArray();
    }

    static string? IdOf(byte[] line)
    {
        var r = new Utf8JsonReader(line);
        r.Read();
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            bool id = r.ValueTextEquals("id"u8);
            r.Read();
            if (id) return r.GetString();
            r.Skip();
        }
        return null;
    }

    /// <summary>The doc line with the patch's aliases and facets, other properties as they were (raw).</summary>
    static void Merge(byte[] line, byte[] patchLine, Stream outStream)
    {
        using var patch = JsonDocument.Parse(patchLine);
        var pr = patch.RootElement;
        bool hasAliases = pr.TryGetProperty("aliases", out var pAliases);
        bool hasFacets = pr.TryGetProperty("facets", out var pFacets) && pFacets.ValueKind == JsonValueKind.Object;
        using var w = new Utf8JsonWriter(outStream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true });
        w.WriteStartObject();
        var r = new Utf8JsonReader(line);
        r.Read();
        bool wroteAliases = false, wroteFacets = false;
        void Extra()
        {
            if (hasAliases && !wroteAliases)
            {
                w.WritePropertyName("aliases");
                pAliases.WriteTo(w);
                wroteAliases = true;
            }
            if (hasFacets && !wroteFacets)
            {
                w.WritePropertyName("facets");
                pFacets.WriteTo(w);
                wroteFacets = true;
            }
        }
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            string name = r.GetString()!;
            r.Read();
            int start = (int)r.TokenStartIndex;
            r.Skip();
            var raw = line.AsSpan(start, (int)r.BytesConsumed - start);
            // Patch properties go before the (long) chunks, so readers that stop early still see them.
            if (name == "chunks") Extra();
            if (name == "aliases" && hasAliases) continue;
            if (name == "facets" && hasFacets)
            {
                using var have = JsonDocument.Parse(raw.ToArray());
                w.WriteStartObject("facets");
                foreach (var p in pFacets.EnumerateObject()) p.WriteTo(w);
                if (have.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in have.RootElement.EnumerateObject())
                        if (!pFacets.TryGetProperty(p.Name, out _)) p.WriteTo(w);
                w.WriteEndObject();
                wroteFacets = true;
                continue;
            }
            w.WritePropertyName(name);
            w.WriteRawValue(raw, skipInputValidation: true);
        }
        Extra();
        w.WriteEndObject();
    }
}

static class ImportFiles
{
    /// <summary>A file for writing (buffered, so small writes are paced in 1 MB batches), at low I/O priority when a build budget asks for it.</summary>
    public static FileStream CreateOutput(string path)
    {
        var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        Io.Hint(fs.SafeFileHandle);
        return fs;
    }
}
