using System.Text;
using System.Text.Json;

namespace DocSearch.Tests;

/// <summary>The docs site (samples/Rapu.Http/Docs): the pages in docs/ hang together, render, and can be searched.</summary>
public sealed class DocsTests
{
    static string DocsDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "docs", DocsSite.SidebarFile)))
                return Path.Combine(d.FullName, "docs");
        throw new DirectoryNotFoundException("docs/ not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void EveryLinkAndSidebarEntryResolves()
    {
        using var site = new DocsSite(DocsDir());
        var problems = site.Problems();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void EveryPageRenders()
    {
        using var site = new DocsSite(DocsDir());
        foreach (string f in Directory.GetFiles(site.Directory, "*.md"))
        {
            string slug = Path.GetFileNameWithoutExtension(f);
            if (slug.StartsWith('_')) continue;
            var r = site.Page(slug);
            Assert.Equal(200, r.Status);
            string html = Encoding.UTF8.GetString(r.Body.Span);
            Assert.Contains("<h1 id=", html);
            // No inline placeholder left behind. Ordinal: xUnit's string DoesNotContain compares by culture, which ignores control characters.
            Assert.False(html.Contains('\u0001'), slug + ": an inline placeholder was left behind");
        }
        Assert.Equal(404, site.Page("no-such-page").Status);
        Assert.Equal(404, site.Page("../README").Status);
    }

    [Fact]
    public async Task TheDocsCanBeSearched()
    {
        using var site = new DocsSite(DocsDir());
        var r = await site.SearchAsync("segment chunks throughput", CancellationToken.None);
        using var json = JsonDocument.Parse(r.Body);
        var urls = json.RootElement.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("url").GetString()).ToList();
        Assert.Contains(urls, u => u!.StartsWith("/docs/performance"));
        var none = await site.SearchAsync("", CancellationToken.None);
        using var empty = JsonDocument.Parse(none.Body);
        Assert.Equal(0, empty.RootElement.GetProperty("hits").GetArrayLength());
    }

    [Fact]
    public void MarkdownAsGitHubRendersIt()
    {
        var r = Markdown.Render("""
            # Title

            Intro with `code | pipe`, **bold**, *em*, snake_case_name and [a link](other.md#part).

            *Italic over
            two lines.*

            ## Same
            ## Same

            - one
              - nested
            - two

            1. first
            2. second

            | A | B |
            | --- | ---: |
            | `x \| y` | 2 |

            > [!WARNING]
            > Careful.

            ```sh tab="One"
            echo 1 < 2
            ```

            ```json tab="Two"
            {"a": 1}
            ```
            """, u => u.Replace(".md", ""));
        Assert.Equal("Title", r.Title);
        Assert.Contains("<code>code | pipe</code>", r.Html);
        Assert.Contains("<strong>bold</strong>", r.Html);
        Assert.Contains("<em>em</em>", r.Html);
        Assert.Contains("<em>Italic over two lines.</em>", r.Html);
        Assert.Contains("snake_case_name", r.Html);
        Assert.Contains("<a href=\"other#part\">a link</a>", r.Html);
        Assert.Contains("id=\"same\"", r.Html);
        Assert.Contains("id=\"same-1\"", r.Html);
        Assert.Contains("<li>one\n<ul>\n<li>nested\n</li>", r.Html);
        Assert.Contains("<ol>\n<li>first", r.Html);
        Assert.Contains("<td><code>x | y</code></td><td style=\"text-align:right\">2</td>", r.Html);
        Assert.Contains("<div class=\"callout warn\"><span class=\"h\">Warning</span>", r.Html);
        Assert.Contains("echo 1 &lt; 2", r.Html);
        Assert.Single(r.Html.Split("<div class=\"tabbed\">").Skip(1)); // both fences in one tab group
        Assert.Contains("data-tab=\"Two\"", r.Html);
        Assert.Equal(["same", "same-1"], r.Headings.Select(h => h.Id));
        Assert.Equal(["other.md#part"], r.Links);
    }
}
