using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Rapu;

internal readonly record struct TokenSpan(int Start, int End, string Term);

/// <summary>
/// Words are runs of letters/digits/marks (by code point); each word
/// is NFKD-normalized, stripped of marks and lowercased. Lengths are in UTF-16 units, like JS.
/// </summary>
internal static class Tokenizer
{
    public const int MaxTokenLen = 40;

    /// <summary>For ASCII code points: lowercase byte if word char (0-9, A-Z, a-z), else 0.</summary>
    static ReadOnlySpan<byte> AsciiLower =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        (byte)'0', (byte)'1', (byte)'2', (byte)'3', (byte)'4', (byte)'5', (byte)'6', (byte)'7', (byte)'8', (byte)'9', 0, 0, 0, 0, 0, 0,
        0, (byte)'a', (byte)'b', (byte)'c', (byte)'d', (byte)'e', (byte)'f', (byte)'g', (byte)'h', (byte)'i', (byte)'j', (byte)'k', (byte)'l', (byte)'m', (byte)'n', (byte)'o',
        (byte)'p', (byte)'q', (byte)'r', (byte)'s', (byte)'t', (byte)'u', (byte)'v', (byte)'w', (byte)'x', (byte)'y', (byte)'z', 0, 0, 0, 0, 0,
        0, (byte)'a', (byte)'b', (byte)'c', (byte)'d', (byte)'e', (byte)'f', (byte)'g', (byte)'h', (byte)'i', (byte)'j', (byte)'k', (byte)'l', (byte)'m', (byte)'n', (byte)'o',
        (byte)'p', (byte)'q', (byte)'r', (byte)'s', (byte)'t', (byte)'u', (byte)'v', (byte)'w', (byte)'x', (byte)'y', (byte)'z', 0, 0, 0, 0, 0,
    ];

    public static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        Scan(text, tokens, null);
        return tokens;
    }

    public static List<TokenSpan> Spans(string text)
    {
        var spans = new List<TokenSpan>();
        Scan(text, null, spans);
        return spans;
    }

    /// <summary>
    /// The same words as Tokenize, without a string per word: ASCII words (nearly all) are lowercased into
    /// `scratch` (at least MaxTokenLen chars); others are normalized as usual. Word is valid until Next.
    /// </summary>
    public ref struct Words(string text, Span<char> scratch)
    {
        readonly string text = text;
        readonly Span<char> scratch = scratch;
        int i;
        public int Start, End;
        public ReadOnlySpan<char> Word;

        public bool Next()
        {
            ReadOnlySpan<char> s = text;
            int n = s.Length;
            ref char s0 = ref MemoryMarshal.GetReference(s);
            ref char dst0 = ref MemoryMarshal.GetReference(scratch);
            ref byte tbl = ref MemoryMarshal.GetReference(AsciiLower);
            int idx = i;
            while (idx < n)
            {
                // Skip non-word characters (ASCII fast loop).
                while (idx < n)
                {
                    char c = Unsafe.Add(ref s0, idx);
                    if (c < 128)
                    {
                        if (Unsafe.Add(ref tbl, c) != 0) break;
                        idx++;
                    }
                    else
                    {
                        if (IsNonAsciiWordAt(text, idx, out int len)) break;
                        idx += len;
                    }
                }
                if (idx >= n) { i = n; return false; }

                int start = idx;
                int wl = 0;
                bool ascii = true;
                while (idx < n)
                {
                    char c = Unsafe.Add(ref s0, idx);
                    if (c < 128)
                    {
                        byte lc = Unsafe.Add(ref tbl, c);
                        if (lc == 0) break;
                        if (wl < MaxTokenLen) Unsafe.Add(ref dst0, wl) = (char)lc;
                        wl++;
                        idx++;
                    }
                    else
                    {
                        if (!IsNonAsciiWordAt(text, idx, out int len)) break;
                        ascii = false;
                        idx += len;
                    }
                }

                if (ascii)
                {
                    if (wl > MaxTokenLen) continue;
                    // Strip trailing possessive 's / ’s on words of length >= 2 ("men's" -> "men") so
                    // possessives don't emit a mandatory standalone "s" token.
                    int end = idx;
                    if (wl >= 2 && idx + 1 < n && s[idx] is '\'' or '\u2019' && s[idx + 1] is 's' or 'S'
                        && (idx + 2 == n || !IsWordAt(text, idx + 2, out _)))
                    {
                        idx += 2;
                        end = idx;
                    }
                    Word = scratch[..wl];
                    Start = start;
                    End = end;
                    i = idx;
                    return true;
                }
                else
                {
                    string t = NormalizeWord(s[start..idx]);
                    if (t.Length == 0 || t.Length > MaxTokenLen) continue;
                    int end = idx;
                    if (t.Length >= 2 && idx + 1 < n && s[idx] is '\'' or '\u2019' && s[idx + 1] is 's' or 'S'
                        && (idx + 2 == n || !IsWordAt(text, idx + 2, out _)))
                    {
                        idx += 2;
                        end = idx;
                    }
                    Word = t;
                    Start = start;
                    End = end;
                    i = idx;
                    return true;
                }
            }
            i = n;
            return false;
        }
    }

    /// <summary>True if the string's last code point is a word character (letter/number/mark).</summary>
    public static bool EndsWithWordChar(string s)
    {
        if (s.Length == 0) return false;
        int i = s.Length - 1;
        if (char.IsLowSurrogate(s[i]) && i > 0 && char.IsHighSurrogate(s[i - 1])) i--;
        return IsWordAt(s, i, out _);
    }

    static void Scan(string text, List<string>? tokens, List<TokenSpan>? spans)
    {
        int i = 0, n = text.Length;
        while (i < n)
        {
            int start = -1;
            while (i < n)
            {
                bool w = IsWordAt(text, i, out int len);
                if (w)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0) break;
                i += len;
            }
            if (start < 0) break;
            string t = NormalizeWord(text.AsSpan(start, i - start));
            int end = i;
            if (t.Length >= 2 && i + 1 < n && text[i] is '\'' or '\u2019' && text[i + 1] is 's' or 'S'
                && (i + 2 == n || !IsWordAt(text, i + 2, out _)))
            {
                i += 2;
                end = i;
            }
            if (t.Length > 0 && t.Length <= MaxTokenLen)
            {
                tokens?.Add(t);
                spans?.Add(new TokenSpan(start, end, t));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool IsWordAt(string s, int i, out int len)
    {
        char c = s[i];
        len = 1;
        if (c < 128) return AsciiLower[c] != 0;
        return IsNonAsciiWordAt(s, i, out len);
    }

    static bool IsNonAsciiWordAt(string s, int i, out int len)
    {
        char c = s[i];
        len = 1;
        if (char.IsSurrogate(c))
        {
            if (Rune.TryGetRuneAt(s, i, out Rune r))
            {
                len = r.Utf16SequenceLength;
                return IsWordCategory(Rune.GetUnicodeCategory(r));
            }
            return false; // lone surrogate
        }
        return IsWordCategory(char.GetUnicodeCategory(c));
    }

    // Letters (0-4), marks (5-7), numbers (8-10).
    static bool IsWordCategory(UnicodeCategory cat) => (int)cat <= (int)UnicodeCategory.OtherNumber;

    static bool IsMark(UnicodeCategory cat) =>
        cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    public static string NormalizeWord(ReadOnlySpan<char> w)
    {
        bool ascii = true;
        foreach (char c in w)
        {
            if (c > 127)
            {
                ascii = false;
                break;
            }
        }
        if (ascii)
        {
            return string.Create(w.Length, w, static (dst, src) =>
            {
                for (int i = 0; i < src.Length; i++)
                {
                    char c = src[i];
                    dst[i] = (uint)(c - 'A') <= 'Z' - 'A' ? (char)(c | 0x20) : c;
                }
            });
        }
        string nfkd = w.ToString().Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(nfkd.Length);
        foreach (Rune r in nfkd.EnumerateRunes())
        {
            if (!IsMark(Rune.GetUnicodeCategory(r))) sb.Append(r.ToString());
        }
        string lower = sb.ToString().ToLowerInvariant();
        // JS toLowerCase applies the final-sigma rule: Σ -> ς when it ends a word.
        if (lower.Contains('σ'))
        {
            var chars = lower.ToCharArray();
            string src = sb.ToString();
            for (int i = 1; i < chars.Length; i++)
            {
                if (src[i] == 'Σ' && char.IsLetter(chars[i - 1]) && (i + 1 == chars.Length || !char.IsLetter(chars[i + 1])))
                    chars[i] = 'ς';
            }
            lower = new string(chars);
        }
        return lower;
    }
}
