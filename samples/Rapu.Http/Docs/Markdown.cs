using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Rapu.Http;

/// <summary>
/// Markdown to HTML for the docs site: the GitHub-flavoured subset the pages in docs/ use, so the same files read
/// well on GitHub and in an editor. Blocks: ATX headings (ids made the way GitHub makes them, so links to
/// "page.md#some-heading" work in both places), paragraphs, bullet and numbered lists (nested by indentation),
/// fenced code, pipe tables, block quotes, GitHub alerts (<c>&gt; [!NOTE]</c>, TIP, IMPORTANT, WARNING, CAUTION),
/// rules, and HTML blocks passed through. Inline: code spans, links, autolinks, bold, italics (<c>*x*</c>),
/// backslash escapes, entities, and a few tags (kbd, br, sub, sup).
///
/// A fence's info string may carry <c>title="…"</c> (a label over the block) and <c>tab="…"</c>: fences with a tab that
/// follow one another become one block with tabs. GitHub reads only the first word (the language).
///
/// Also returns what the site needs besides the HTML: the title (the first # heading), the ## and ### headings for
/// "On this page", and the page's text by section, for search.
/// </summary>
public static partial class Markdown
{
    public sealed record Heading(int Level, string Id, string Text);

    /// <summary>A part of a page, from a heading (# ## or ###) to the next: Id "" for the part under the title.</summary>
    public sealed record Section(string Id, string Heading, string Text);

    public sealed class Result
    {
        public string Title = "";
        public string Html = "";
        public List<Heading> Headings = new();
        public List<Section> Sections = new();
        /// <summary>Every link target as written (before `link` rewrote it), for checking.</summary>
        public List<string> Links = new();
        /// <summary>Every heading id, ## and below included.</summary>
        public HashSet<string> Ids = new();
    }

    /// <summary>`link` rewrites a link's target (relative .md links to routes, say); null leaves them as written.</summary>
    public static Result Render(string markdown, Func<string, string>? link = null) => new Renderer(link ?? (u => u)).Run(markdown);

    /// <summary>The way GitHub turns a heading into an id: lowercase; letters, digits, spaces, - and _ kept; spaces become -.</summary>
    public static string Slug(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
            else if (c == ' ') sb.Append('-');
        }
        return sb.ToString();
    }

    static string Esc(string s) => WebUtility.HtmlEncode(s).Replace("&#39;", "'");

    [GeneratedRegex(@"^(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex HeadingRe();

    [GeneratedRegex(@"^(?:-[ \t]*){3,}$|^(?:\*[ \t]*){3,}$|^(?:_[ \t]*){3,}$")]
    private static partial Regex RuleRe();

    [GeneratedRegex(@"^( *)([-*+]|\d{1,9}[.)])( +|$)(.*)$")]
    private static partial Regex ItemRe();

    [GeneratedRegex(@"^\|?[ \t]*:?-+:?[ \t]*(\|[ \t]*:?-+:?[ \t]*)*\|?$")]
    private static partial Regex DelimiterRe();

    [GeneratedRegex(@"^<(?:div|table|details|section|figure|aside|p|hr|img|!--)[\s>/]", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockRe();

    [GeneratedRegex(@"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]$", RegexOptions.IgnoreCase)]
    private static partial Regex AlertRe();

    [GeneratedRegex(@"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)", RegexOptions.Singleline)]
    private static partial Regex CodeSpanRe();

    [GeneratedRegex(@"\\([\\`*_{}\[\]()#+\-.!|<>~""'])")]
    private static partial Regex EscapeRe();

    [GeneratedRegex(@"&(?:#\d{1,7}|#x[0-9a-fA-F]{1,6}|[a-zA-Z][a-zA-Z0-9]{1,31});")]
    private static partial Regex EntityRe();

    [GeneratedRegex(@"<(https?://[^\s<>]+)>")]
    private static partial Regex AutoLinkRe();

    [GeneratedRegex(@"</?(?:kbd|br|sub|sup)\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex TagRe();

    [GeneratedRegex(@"\[([^\[\]]*)\]\(([^()\s]*)(?:\s+""[^""]*"")?\)")]
    private static partial Regex LinkRe();

    [GeneratedRegex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*", RegexOptions.Singleline)]
    private static partial Regex StrongRe();

    [GeneratedRegex(@"(?<![\w*])\*(?=[^\s*])(.+?)(?<=[^\s*])\*(?![\w*])", RegexOptions.Singleline)]
    private static partial Regex EmRe();

    [GeneratedRegex("\u0001(\\d+)\u0002")]
    private static partial Regex HoleRe();

    [GeneratedRegex(@"(\w+)=""([^""]*)""")]
    private static partial Regex AttrRe();

    sealed class Renderer(Func<string, string> link)
    {
        readonly StringBuilder o = new();
        readonly Result r = new();
        readonly Dictionary<string, int> seen = new();
        string secId = "", secHead = "";
        readonly StringBuilder secText = new();
        int tabsEnd = -1;

        public Result Run(string md)
        {
            var lines = md.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n').ToList();
            Blocks(lines, tight: false);
            EndSection();
            r.Html = o.ToString();
            return r;
        }

        static bool Blank(string s) => string.IsNullOrWhiteSpace(s);

        static int Indent(string s)
        {
            int n = 0;
            while (n < s.Length && s[n] == ' ') n++;
            return n;
        }

        static bool IsFence(string t, out char c, out int len, out string info)
        {
            c = '\0';
            len = 0;
            info = "";
            if (t.Length < 3 || (t[0] != '`' && t[0] != '~')) return false;
            c = t[0];
            while (len < t.Length && t[len] == c) len++;
            if (len < 3) return false;
            info = t[len..].Trim();
            return c != '`' || !info.Contains('`');
        }

        /// <summary>Lines that end a paragraph without a blank line before them.</summary>
        static bool Interrupts(string t) =>
            IsFence(t, out _, out _, out _) || HeadingRe().IsMatch(t) || t.StartsWith('>') || RuleRe().IsMatch(t) ||
            HtmlBlockRe().IsMatch(t) || (ItemRe().Match(t) is { Success: true } m && m.Groups[4].Length > 0 &&
                                         (!char.IsDigit(m.Groups[2].Value[0]) || m.Groups[2].Value.StartsWith("1")));

        void Blocks(List<string> lines, bool tight)
        {
            int i = 0;
            while (i < lines.Count)
            {
                string line = lines[i];
                if (Blank(line))
                {
                    i++;
                    continue;
                }
                string t = line.TrimStart();
                if (IsFence(t, out char fc, out int flen, out string info))
                    i = Code(lines, i, Indent(line), fc, flen, info);
                else if (HeadingRe().Match(t) is { Success: true } h)
                {
                    Heading(h.Groups[1].Length, h.Groups[2].Value);
                    i++;
                }
                else if (RuleRe().IsMatch(t))
                {
                    o.Append("<hr>\n");
                    i++;
                }
                else if (t.StartsWith('>'))
                    i = Quote(lines, i);
                else if (i + 1 < lines.Count && t.Contains('|') && DelimiterRe().IsMatch(lines[i + 1].Trim()))
                    i = Table(lines, i);
                else if (ItemRe().IsMatch(line))
                    i = List(lines, i);
                else if (HtmlBlockRe().IsMatch(t))
                {
                    while (i < lines.Count && !Blank(lines[i])) o.Append(lines[i++]).Append('\n');
                }
                else
                    i = Paragraph(lines, i, tight);
            }
        }

        void EndSection()
        {
            string text = Regex.Replace(secText.ToString(), @"\s+", " ").Trim();
            if (text.Length > 0 || secHead.Length > 0) r.Sections.Add(new Section(secId, secHead, text));
            secText.Clear();
        }

        void Heading(int level, string raw)
        {
            string text = Plain(raw);
            string id = Markdown.Slug(text);
            if (seen.TryGetValue(id, out int n))
            {
                seen[id] = n + 1;
                id = $"{id}-{n}";
            }
            else seen[id] = 1;
            r.Ids.Add(id);
            if (level == 1 && r.Title.Length == 0) r.Title = text;
            if (level <= 3)
            {
                EndSection();
                secId = level == 1 ? "" : id;
                secHead = text;
            }
            if (level is 2 or 3) r.Headings.Add(new Heading(level, id, text));
            o.Append($"<h{level} id=\"{Esc(id)}\">{Inline(raw)}");
            if (level > 1) o.Append($"<a class=\"anchor\" href=\"#{Esc(id)}\" aria-label=\"Link to this section\">#</a>");
            o.Append($"</h{level}>\n");
        }

        int Code(List<string> lines, int i, int indent, char fc, int flen, string info)
        {
            var body = new StringBuilder();
            int j = i + 1;
            for (; j < lines.Count; j++)
            {
                string t = lines[j].Trim();
                if (t.Length >= flen && t.All(c => c == fc)) break;
                string l = lines[j];
                int cut = Math.Min(indent, Indent(l));
                body.Append(l[cut..]).Append('\n');
            }
            string code = body.ToString().TrimEnd('\n');
            string lang = info.Split(' ', 2)[0].ToLowerInvariant() switch
            {
                "cs" or "c#" or "csharp" => "csharp",
                "sh" or "bash" or "shell" or "console" or "powershell" or "ps" => "sh",
                "json" or "jsonc" => "json",
                "http" => "http",
                _ => "text",
            };
            string? tab = null, title = null;
            foreach (Match a in AttrRe().Matches(info))
            {
                if (a.Groups[1].Value == "tab") tab = a.Groups[2].Value;
                else if (a.Groups[1].Value == "title") title = a.Groups[2].Value;
            }
            string pre = $"<pre data-lang=\"{lang}\"{(tab != null ? $" data-tab=\"{Esc(tab)}\"" : "")}{(title != null ? $" data-title=\"{Esc(title)}\"" : "")}><code>{Esc(code)}</code></pre>\n";
            if (tab != null)
            {
                const string close = "</div>\n";
                if (tabsEnd == o.Length) o.Length -= close.Length; // straight after another tab: the same block
                else o.Append("<div class=\"tabbed\">\n");
                o.Append(pre).Append(close);
                tabsEnd = o.Length;
            }
            else o.Append(pre);
            // Code stays out of the search text: names and parameters are in the prose and tables around it.
            return Math.Min(j + 1, lines.Count);
        }

        int Quote(List<string> lines, int i)
        {
            var inner = new List<string>();
            while (i < lines.Count && !Blank(lines[i]) && lines[i].TrimStart().StartsWith('>'))
            {
                string t = lines[i].TrimStart()[1..];
                inner.Add(t.StartsWith(' ') ? t[1..] : t);
                i++;
            }
            if (inner.Count > 0 && AlertRe().Match(inner[0].Trim()) is { Success: true } a)
            {
                string kind = a.Groups[1].Value.ToLowerInvariant();
                string cls = kind switch { "tip" => "tip", "warning" or "caution" => "warn", _ => "note" };
                o.Append($"<div class=\"callout {cls}\"><span class=\"h\">{char.ToUpperInvariant(kind[0])}{kind[1..]}</span>\n");
                Blocks(inner.Skip(1).ToList(), tight: false);
                o.Append("</div>\n");
            }
            else
            {
                o.Append("<blockquote>\n");
                Blocks(inner, tight: false);
                o.Append("</blockquote>\n");
            }
            return i;
        }

        /// <summary>A table row's cells: split at | outside code spans and not escaped; \| becomes |.</summary>
        static List<string> Cells(string row)
        {
            string s = row.Trim();
            if (s.StartsWith('|')) s = s[1..];
            if (s.EndsWith('|') && !s.EndsWith("\\|")) s = s[..^1];
            var cells = new List<string>();
            var cur = new StringBuilder();
            int ticks = 0;
            for (int k = 0; k < s.Length; k++)
            {
                char c = s[k];
                if (c == '\\' && k + 1 < s.Length && s[k + 1] == '|')
                {
                    cur.Append('|');
                    k++;
                    continue;
                }
                if (c == '`')
                {
                    int run = 0;
                    while (k + run < s.Length && s[k + run] == '`') run++;
                    ticks = ticks == 0 ? run : ticks == run ? 0 : ticks;
                    cur.Append('`', run);
                    k += run - 1;
                    continue;
                }
                if (c == '|' && ticks == 0)
                {
                    cells.Add(cur.ToString().Trim());
                    cur.Clear();
                    continue;
                }
                cur.Append(c);
            }
            cells.Add(cur.ToString().Trim());
            return cells;
        }

        int Table(List<string> lines, int i)
        {
            var head = Cells(lines[i]);
            var align = Cells(lines[i + 1]).Select(c => c.StartsWith(':') && c.EndsWith(':') ? " style=\"text-align:center\"" : c.EndsWith(':') ? " style=\"text-align:right\"" : "").ToList();
            string Align(int k) => k < align.Count ? align[k] : "";
            o.Append("<div class=\"table\"><table>\n<thead><tr>");
            for (int k = 0; k < head.Count; k++) o.Append($"<th{Align(k)}>{Inline(head[k])}</th>");
            o.Append("</tr></thead>\n<tbody>\n");
            secText.Append(' ').Append(string.Join(' ', head.Select(Plain)));
            i += 2;
            while (i < lines.Count && !Blank(lines[i]) && lines[i].Contains('|'))
            {
                var cells = Cells(lines[i++]);
                o.Append("<tr>");
                for (int k = 0; k < head.Count; k++)
                {
                    string c = k < cells.Count ? cells[k] : "";
                    o.Append($"<td{Align(k)}>{Inline(c)}</td>");
                    secText.Append(' ').Append(Plain(c));
                }
                o.Append("</tr>\n");
            }
            o.Append("</tbody></table></div>\n");
            return i;
        }

        int List(List<string> lines, int i)
        {
            var first = ItemRe().Match(lines[i]);
            int indent = first.Groups[1].Length;
            bool ordered = char.IsDigit(first.Groups[2].Value[0]);
            int start = ordered ? int.Parse(first.Groups[2].Value[..^1]) : 1;
            var items = new List<List<string>>();
            bool loose = false;
            while (i < lines.Count)
            {
                var m = ItemRe().Match(lines[i]);
                if (!m.Success || m.Groups[1].Length != indent || char.IsDigit(m.Groups[2].Value[0]) != ordered) break;
                int content = m.Groups[1].Length + m.Groups[2].Length + Math.Clamp(m.Groups[3].Length, 1, 4);
                var item = new List<string> { m.Groups[4].Value };
                i++;
                bool sibling = false;
                while (i < lines.Count)
                {
                    string l = lines[i];
                    if (Blank(l))
                    {
                        int j = i;
                        while (j < lines.Count && Blank(lines[j])) j++;
                        if (j < lines.Count && Indent(lines[j]) >= content)
                        {
                            for (; i < j; i++) item.Add("");
                            loose = true;
                            continue;
                        }
                        if (j < lines.Count && ItemRe().Match(lines[j]) is { Success: true } next && next.Groups[1].Length == indent &&
                            char.IsDigit(next.Groups[2].Value[0]) == ordered)
                        {
                            loose = true;
                            i = j;
                            sibling = true;
                        }
                        break;
                    }
                    if (Indent(l) >= content)
                    {
                        item.Add(l[content..]);
                        i++;
                        continue;
                    }
                    string t = l.TrimStart();
                    if (ItemRe().IsMatch(l) || Interrupts(t) || Blank(item[^1])) break;
                    item.Add(t); // a paragraph's lazy continuation
                    i++;
                }
                items.Add(item);
                if (!sibling && (i >= lines.Count || Blank(lines[i]))) break;
            }
            o.Append(ordered ? (start != 1 ? $"<ol start=\"{start}\">\n" : "<ol>\n") : "<ul>\n");
            foreach (var item in items)
            {
                o.Append("<li>");
                Blocks(item, tight: !loose);
                o.Append("</li>\n");
            }
            o.Append(ordered ? "</ol>\n" : "</ul>\n");
            return i;
        }

        int Paragraph(List<string> lines, int i, bool tight)
        {
            var text = new List<string>();
            while (i < lines.Count && !Blank(lines[i]))
            {
                string t = lines[i].TrimStart();
                if (text.Count > 0 && (Interrupts(t) || (i + 1 < lines.Count && t.Contains('|') && DelimiterRe().IsMatch(lines[i + 1].Trim())))) break;
                text.Add(t);
                i++;
            }
            string s = string.Join("\n", text);
            o.Append(tight ? Inline(s) + "\n" : "<p>" + Inline(s) + "</p>\n");
            secText.Append(' ').Append(Plain(s));
            return i;
        }

        string Inline(string s)
        {
            var holes = new List<string>();
            string Hole(string html)
            {
                holes.Add(html);
                return "\u0001" + (holes.Count - 1) + "\u0002";
            }
            s = CodeSpanRe().Replace(s, m =>
            {
                string c = m.Groups[2].Value.Replace('\n', ' ');
                if (c.Length > 2 && c[0] == ' ' && c[^1] == ' ' && c.Trim().Length > 0) c = c[1..^1];
                return Hole("<code>" + Esc(c) + "</code>");
            });
            s = EscapeRe().Replace(s, m => Hole(Esc(m.Groups[1].Value)));
            s = EntityRe().Replace(s, m => Hole(m.Value));
            s = AutoLinkRe().Replace(s, m =>
            {
                r.Links.Add(m.Groups[1].Value);
                return Hole($"<a href=\"{Esc(m.Groups[1].Value)}\">{Esc(m.Groups[1].Value)}</a>");
            });
            s = TagRe().Replace(s, m => Hole(m.Value.ToLowerInvariant()));
            s = LinkRe().Replace(s, m =>
            {
                string target = m.Groups[2].Value;
                r.Links.Add(target);
                return Hole($"<a href=\"{Esc(link(target))}\">{Emphasis(Esc(m.Groups[1].Value))}</a>");
            });
            s = Emphasis(Esc(s)).Replace("\n", " ");
            while (s.Contains('\u0001')) s = HoleRe().Replace(s, m => holes[int.Parse(m.Groups[1].Value)]);
            return s;
        }

        static string Emphasis(string s) => EmRe().Replace(StrongRe().Replace(s, "<strong>$1</strong>"), "<em>$1</em>");

        /// <summary>The text a reader sees: markup gone, entities decoded (for titles, ids and search).</summary>
        static string Plain(string s)
        {
            s = CodeSpanRe().Replace(s, m => m.Groups[2].Value.Trim());
            s = LinkRe().Replace(s, "$1");
            s = TagRe().Replace(s, " ");
            s = StrongRe().Replace(s, "$1");
            s = EmRe().Replace(s, "$1");
            s = EscapeRe().Replace(s, "$1");
            return WebUtility.HtmlDecode(s).Replace('\n', ' ').Trim();
        }
    }
}
