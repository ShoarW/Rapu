namespace Rapu;

/// <summary>
/// Understands title structure for search precision:
///  1. Compatibility clauses ("Screen Protector for iPhone 11", "Case Compatible with MacBook Air",
///     "Cover Fits Kindle") — tokens from the compatibility marker onward describe the target device
///     rather than the item itself, so indexing demotes them from title to body weight.
///  2. Title-intent post-ranking — within the top window, demotes hits whose title only matches the
///     query inside a compatibility clause, or where every primary-title occurrence of the query's
///     head term is immediately modified by an unqueried accessory head noun ("Air Fryer Liners",
///     "AirPods Case", "Headphone Stand") before a clause boundary.
/// </summary>
static class TitleIntent
{
    /// <summary>
    /// Nouns (singular, lowercased) that indicate an accessory/part/container when they appear as the
    /// head noun right after the query term in a title ("Air Fryer Liners", "iPhone Case", "Headphone Stand")
    /// and were NOT asked for in the query.
    /// </summary>
    static readonly HashSet<string> AccessoryNouns = new(StringComparer.Ordinal)
    {
        "accessory", "adapter", "antenna", "attachment", "bag", "band", "base", "basket", "bracket", "brush",
        "bumper", "cable", "case", "charger", "clamp", "cleaner", "clip", "cord", "cover", "cozy",
        "cradle", "dock", "docking", "drawer", "earpad", "earpiece", "film", "filter", "folio", "glass",
        "grip", "guard", "holder", "holster", "hook", "housing", "hub", "kit", "lanyard", "lens",
        "lid", "liner", "mat", "mount", "mug", "organizer", "pad", "parchment", "part", "pen", "plug",
        "pot", "pouch", "protector", "rack", "remote", "replacement", "shell", "skin", "sleeve",
        "stand", "strap", "stylus", "tester", "tip", "tray",
    };

    /// <summary>
    /// Accessory-category head words (singular) used by <see cref="CategoryMatch"/> to distinguish
    /// accessory/parts categories ("Cases, Holsters &amp; Sleeves", "Screen Protectors", "Laptop Accessories")
    /// from primary product categories ("Cell Phones", "Traditional Laptops", "Computers &amp; Accessories").
    /// Deliberately excludes standalone main-product categories like "keyboard", "battery", "bag".
    /// </summary>
    internal static readonly HashSet<string> CategoryAccessoryNouns = new(StringComparer.Ordinal)
    {
        "accessory", "adapter", "antenna", "attachment", "band", "bracket", "cable", "case", "charger",
        "clamp", "cleaner", "container", "cord", "cover", "cradle", "dock", "earpad", "earpiece", "film",
        "filter", "holder", "holster", "hook", "hub", "interconnect", "lanyard", "liner", "mount",
        "organizer", "parchment", "part", "pen", "pouch", "protector", "rack", "replacement", "skin",
        "sleeve", "stand", "strap", "stylus", "tester",
    };

    /// <summary>True if the singularized word is a known accessory noun.</summary>
    internal static bool IsAccessoryWord(string word) => AccessoryNouns.Contains(CategoryMatch.Singular(word));

    /// <summary>
    /// Token index where a compatibility clause starts in `tokens`, or `tokens.Count` when none is present.
    /// Explicit phrases ("compatible with", "designed for", "replacement for", "fits", ...) match anywhere
    /// when followed by at least one token; plain "for" matches from token 1 onward so titles beginning
    /// with "For ..." stay intact.
    /// </summary>
    internal static int CompatIndex(IReadOnlyList<string> tokens)
    {
        int n = tokens.Count;
        for (int i = 0; i < n; i++)
        {
            string w = tokens[i];
            if (i + 2 < n && (w is "compatible" or "designed" or "replacement" or "suitable" or "made" or "used" or "fit" or "works"))
            {
                string next = tokens[i + 1];
                if ((w == "compatible" && next is "with" or "for")
                    || (w == "works" && next is "with" or "for")
                    || (w is "designed" or "replacement" or "suitable" or "made" or "used" or "fit" && next == "for"))
                    return i;
            }
            if (w == "fits" && i + 1 < n) return i;
            if (w == "for" && i >= 1 && i + 1 < n) return i;
        }
        return n;
    }

    /// <summary>
    /// Allocation-free compat-index check over raw title text (for SegmentWriter hot loop): returns the
    /// 0-based token index where a compatibility clause begins, or int.MaxValue if none.
    /// </summary>
    internal static int CompatIndex(string? title)
    {
        if (string.IsNullOrEmpty(title)) return int.MaxValue;
        Span<char> s0 = stackalloc char[Tokenizer.MaxTokenLen];
        var words = new Tokenizer.Words(title, s0);
        int idx = 0;
        int prevKind = 0; // 1 = compatible|works, 2 = designed|replacement|suitable|made|used|fit
        int pendingCompatAt = -1;
        while (words.Next())
        {
            var w = words.Word;
            // If we already saw a candidate marker on the previous token, this token confirms there's a target after it.
            if (pendingCompatAt >= 0) return pendingCompatAt;

            if (prevKind != 0)
            {
                bool twoWord = (prevKind == 1 && (w.SequenceEqual("with") || w.SequenceEqual("for")))
                    || (prevKind == 2 && w.SequenceEqual("for"));
                if (twoWord)
                {
                    pendingCompatAt = idx - 1;
                    prevKind = 0;
                    idx++;
                    continue;
                }
                prevKind = 0;
            }

            if (w.SequenceEqual("fits"))
                pendingCompatAt = idx;
            else if (idx >= 1 && w.SequenceEqual("for"))
                pendingCompatAt = idx;
            else if (w.SequenceEqual("compatible") || w.SequenceEqual("works"))
                prevKind = 1;
            else if (w.SequenceEqual("designed") || w.SequenceEqual("replacement") || w.SequenceEqual("suitable")
                     || w.SequenceEqual("made") || w.SequenceEqual("used") || w.SequenceEqual("fit"))
                prevKind = 2;

            idx++;
        }
        return int.MaxValue;
    }

    /// <summary>
    /// Computes a title-intent score adjustment for one hit in PostRank (negative = demote accessory/compat
    /// mismatch, 0 = neutral). Reads only <c>hit.Title</c> (already in memory, no store I/O).
    /// </summary>
    internal static double ScoreTitle(string title, Dictionary<string, uint> snippetTerms, int nGroups,
        HashSet<string> querySingulars, bool queryAsksAccessory, double penalty)
    {
        if (string.IsNullOrEmpty(title) || nGroups <= 0 || penalty <= 0) return 0;

        // Tokenize title with raw character offsets so we can detect clause boundaries (',', '-', '(', '|', '/').
        var spans = Tokenizer.Spans(title);
        int n = spans.Count;
        if (n == 0) return 0;

        var tokens = new string[n];
        for (int i = 0; i < n; i++) tokens[i] = spans[i].Term;
        int compatAt = CompatIndex(tokens);

        uint primaryMask = 0, compatMask = 0;
        uint allMask = nGroups >= 32 ? 0xffffffffu : (1u << nGroups) - 1;
        uint lastBit = 1u << Math.Min(nGroups - 1, 31);

        // Track every primary-title position where the query's last (head) group matched.
        bool anyPrimaryHead = false;
        bool anyCleanPrimaryHead = false;

        for (int i = 0; i < n; i++)
        {
            uint m = snippetTerms.TryGetValue(tokens[i], out uint gm) ? gm : 0;
            if (m == 0) continue;
            if (i < compatAt)
            {
                primaryMask |= m;
                if ((m & lastBit) != 0)
                {
                    anyPrimaryHead = true;
                    if (!queryAsksAccessory && !FollowedByAccessory(title, spans, i, compatAt, querySingulars))
                        anyCleanPrimaryHead = true;
                }
            }
            else
            {
                compatMask |= m;
            }
        }

        // 1. Title matches query terms ONLY inside the compatibility clause ("Screen Protector for iPhone 11",
        //    "Accessories Kit Compatible with GoPro") — never in the primary product name.
        if (primaryMask == 0 && compatMask != 0)
            return -penalty;

        // 2. For multi-word queries, if the primary title only matches a strict subset while the compat clause
        //    supplies the missing query terms (e.g. "Universal Smart TV Remote Control for Samsung Smart TV"
        //    doesn't hit this because both are before "for", whereas "Wireless Charger for iPhone 14" does).
        if (nGroups > 1 && primaryMask != allMask && (primaryMask | compatMask) == allMask && !queryAsksAccessory)
            return -penalty * 0.5;

        // 3. Every primary-title occurrence of the query's head term is followed (within 1-3 words before a
        //    clause break) by an unqueried accessory noun ("Air Fryer Liners", "Air Fryer Rack",
        //    "Air Fryer Silicone Pot", "AirPods Case", "Headphone Stand", "Apple Watch Bands").
        if (!queryAsksAccessory && anyPrimaryHead && !anyCleanPrimaryHead)
            return -penalty;

        return 0;
    }

    /// <summary>
    /// True when token <paramref name="pos"/> is followed within 1..3 tokens (before <paramref name="limit"/>
    /// and before any clause-breaking punctuation like ',', '-', '(', '[', '|', '/') by an accessory noun
    /// that was not requested in <paramref name="querySingulars"/>.
    /// </summary>
    static bool FollowedByAccessory(string title, List<TokenSpan> spans, int pos, int limit, HashSet<string> querySingulars)
    {
        int end = Math.Min(limit, pos + 5);
        for (int j = pos + 1; j < end; j++)
        {
            if (HasClauseBreak(title, spans[j - 1].End, spans[j].Start)) return false;
            string term = spans[j].Term;
            // "Frying Pan with Lid", "Coffee Maker with Brush", "Earbuds with Charging Case": the item
            // before "with" / "and" / "including" is the main product, not a modifier of what follows.
            if (term is "with" or "w" or "and" or "plus" or "including" or "includes" or "featuring") return false;
            string s = CategoryMatch.Singular(term);
            if (AccessoryNouns.Contains(s) && !querySingulars.Contains(s)) return true;
        }
        return false;
    }

    static bool HasClauseBreak(string text, int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            char c = text[i];
            // Note: '/' is intentionally excluded so "iPhone 6/6s Waterproof Case" stays one noun phrase.
            if (c is ',' or ';' or ':' or '(' or ')' or '[' or ']' or '|' or '–' or '—' or '，' or '【') return true;
            // Hyphen surrounded by space (" - ") or trailing (" -") is a clause break; intra-word ("non-stick") is not.
            if (c == '-' && (i > from && text[i - 1] == ' ' || i + 1 < to && text[i + 1] == ' ')) return true;
        }
        return false;
    }
}
