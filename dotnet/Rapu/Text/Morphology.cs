namespace Rapu;

/// <summary>
/// Lightweight, zero-dependency English morphology helpers for query-time recall:
///  - singular/plural inflection variants ("running shoes" &lt;-&gt; "running shoe", "batteries" &lt;-&gt; "battery",
///    "mens" &lt;-&gt; "men", "knives" &lt;-&gt; "knife", "cookies" &lt;-&gt; "cookie");
///  - stop-word and compound-pair guards for data-driven compound splitting/joining ("airfryer" &lt;-&gt; "air fryer",
///    "nonstick" &lt;-&gt; "non stick", "tshirt" &lt;-&gt; "t shirt", "usbc" &lt;-&gt; "usb c").
/// </summary>
static class Morphology
{
    /// <summary>English function words that should neither be inflected nor joined/split as compounds.</summary>
    static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "being", "but", "by", "can", "could",
        "did", "do", "does", "for", "from", "had", "has", "have", "he", "her", "here", "hers",
        "him", "his", "how", "if", "in", "into", "is", "it", "its", "may", "me", "more", "most",
        "my", "no", "nor", "not", "of", "off", "on", "once", "only", "or", "other", "our", "out",
        "over", "per", "she", "should", "so", "some", "such", "than", "that", "the", "their",
        "them", "then", "there", "these", "they", "this", "those", "through", "to", "too", "under",
        "up", "us", "very", "was", "we", "were", "what", "when", "where", "which", "while", "who",
        "whom", "why", "will", "with", "without", "would", "you", "your",
    };

    /// <summary>Words ending in 's' that are not regular plurals and shouldn't strip 's'.</summary>
    static readonly HashSet<string> NoSingular = new(StringComparer.Ordinal)
    {
        "across", "always", "chaos", "clothes", "gas", "goes", "jeans", "lens", "news", "pants",
        "perhaps", "pliers", "plus", "scissors", "series", "shorts", "species", "sunglasses",
        "towards", "yes",
    };

    /// <summary>Common modifiers/adjectives that shouldn't generate noisy plural forms ("smart" -/-> "smarts").</summary>
    static readonly HashSet<string> NoPlural = new(StringComparer.Ordinal)
    {
        "all", "auto", "best", "big", "black", "blue", "bluetooth", "bright", "brown", "clean",
        "clear", "cold", "cotton", "dark", "deep", "digital", "double", "dry", "dual", "easy",
        "electric", "extra", "fast", "flat", "free", "fresh", "full", "gold", "good", "gray",
        "green", "grey", "hard", "heavy", "high", "hot", "indoor", "large", "leather", "light",
        "long", "low", "magnetic", "max", "medium", "metal", "mini", "modern", "multi", "natural",
        "new", "nonstick", "old", "one", "orange", "organic", "outdoor", "pink", "plastic",
        "portable", "premium", "pro", "purple", "red", "renewed", "round", "safe", "short",
        "silicone", "silver", "single", "slim", "slow", "small", "smart", "soft", "square",
        "stainless", "super", "thick", "thin", "triple", "two", "ultra", "universal", "unlocked",
        "vintage", "waterproof", "wet", "white", "wide", "wireless", "wooden", "yellow",
    };

    internal static bool IsStopWord(string w) => StopWords.Contains(w);

    internal static bool IsAsciiLetters(string w)
    {
        for (int i = 0; i < w.Length; i++)
            if ((uint)(w[i] - 'a') > 'z' - 'a') return false;
        return w.Length > 0;
    }

    static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    /// <summary>
    /// Appends candidate singular/plural inflections of <paramref name="w"/> into <paramref name="dst"/>.
    /// Callers filter to terms that actually exist in the index.
    /// </summary>
    internal static void Inflections(string w, List<string> dst)
    {
        dst.Clear();
        int n = w.Length;
        if (n < 3 || !IsAsciiLetters(w) || StopWords.Contains(w)) return;

        // Plural -> singular (words ending in 's', excluding -ss, -us, -is, -ous, -ics and invariants).
        if (w[^1] == 's')
        {
            if (w is "lens" or "bus")
            {
                dst.Add(w + "es");
                return;
            }
            if (w.EndsWith("ss", StringComparison.Ordinal))
            {
                if (!w.EndsWith("less", StringComparison.Ordinal) && !w.EndsWith("ness", StringComparison.Ordinal) && !NoPlural.Contains(w))
                    dst.Add(w + "es");
                return;
            }
            if (NoSingular.Contains(w) || w.EndsWith("us", StringComparison.Ordinal) || w.EndsWith("is", StringComparison.Ordinal)
                || w.EndsWith("ous", StringComparison.Ordinal) || w.EndsWith("ics", StringComparison.Ordinal))
                return;

            if (n > 4 && w.EndsWith("ies", StringComparison.Ordinal))
            {
                // Try both -ies -> -y ("batteries" -> "battery") and -ies -> -ie ("cookies" -> "cookie", "hoodies" -> "hoodie").
                dst.Add(w[..^3] + "y");
                dst.Add(w[..^1]);
            }
            else if (n > 4 && w.EndsWith("ves", StringComparison.Ordinal))
            {
                // "knives" -> "knife", "shelves" -> "shelf", "sleeves" -> "sleeve".
                dst.Add(w[..^1]);
                dst.Add(w[..^3] + "f");
                dst.Add(w[..^3] + "fe");
            }
            else if (n > 4 && (w.EndsWith("ches", StringComparison.Ordinal) || w.EndsWith("shes", StringComparison.Ordinal)
                || w.EndsWith("sses", StringComparison.Ordinal) || w.EndsWith("xes", StringComparison.Ordinal) || w.EndsWith("zzes", StringComparison.Ordinal)))
            {
                dst.Add(w[..^2]);
            }
            else if (n > 4 && w.EndsWith("ses", StringComparison.Ordinal))
            {
                // "cases" -> "case", "lenses" -> "lens", "buses" -> "bus".
                dst.Add(w[..^1]);
                dst.Add(w[..^2]);
            }
            else
            {
                // "shoes" -> "shoe", "headphones" -> "headphone", "mens" -> "men", "tvs" -> "tv".
                dst.Add(w[..^1]);
            }
            return;
        }

        // Singular -> plural (skip common adjectives/participles so we don't expand "wireless"/"running"/"smart").
        if (NoPlural.Contains(w) || w.EndsWith("ing", StringComparison.Ordinal) || w.EndsWith("ed", StringComparison.Ordinal)
            || w.EndsWith("less", StringComparison.Ordinal) || w.EndsWith("ful", StringComparison.Ordinal)
            || w.EndsWith("able", StringComparison.Ordinal) || w.EndsWith("ible", StringComparison.Ordinal))
            return;

        if (n >= 3 && w[^1] == 'y' && !IsVowel(w[^2]))
        {
            dst.Add(w[..^1] + "ies");
        }
        else if (w.EndsWith("ch", StringComparison.Ordinal) || w.EndsWith("sh", StringComparison.Ordinal)
            || w[^1] is 'x' or 'z')
        {
            dst.Add(w + "es");
        }
        else if (n >= 4 && w.EndsWith("fe", StringComparison.Ordinal))
        {
            dst.Add(w[..^2] + "ves");
            dst.Add(w + "s");
        }
        else if (n >= 4 && w[^1] == 'f')
        {
            dst.Add(w[..^1] + "ves");
            dst.Add(w + "s");
        }
        else
        {
            dst.Add(w + "s");
        }
    }

    /// <summary>Whether (left, right) is a plausible compound split of a single token ("air"+"fryer", "t"+"shirt", "usb"+"c").</summary>
    internal static bool CanSplitPair(string left, string right)
    {
        if (StopWords.Contains(left) || StopWords.Contains(right)) return false;
        if (left.Length >= 2 && right.Length >= 2) return true;
        if (left.Length == 1 && left[0] is 't' or 'e' or 'v' or 'u' or 'x' && right.Length >= 3) return true;
        if (right.Length == 1 && right[0] is 'a' or 'b' or 'c' && left.Length >= 2) return true;
        return false;
    }

    /// <summary>Whether two adjacent query words are eligible to join into a single compound ("air"+"fryer" -> "airfryer").</summary>
    internal static bool CanJoinPair(string left, string right)
    {
        if (left.Length + right.Length < 4 || left.Length + right.Length > Tokenizer.MaxTokenLen) return false;
        if (StopWords.Contains(left) || StopWords.Contains(right)) return false;
        // Don't join pure numbers ("14"+"13" -> "1413").
        if (IsAllDigits(left) && IsAllDigits(right)) return false;
        return CanSplitPair(left, right);
    }

    static bool IsAllDigits(string s)
    {
        for (int i = 0; i < s.Length; i++) if ((uint)(s[i] - '0') > 9) return false;
        return s.Length > 0;
    }
}
