using System.Text;

namespace Recto.Pdf;

[Flags]
public enum SearchOptions
{
    None = 0,
    MatchCase = 1,
    WholeWords = 2,
    /// <summary>Straight and curly quotes match each other: don't finds the typeset form of it.</summary>
    AnyQuote = 4,
    /// <summary>Hyphens, dashes and the minus sign match each other: 1990-2000 finds it with an en dash.</summary>
    AnyDash = 8,
    /// <summary>A word hyphenated at the end of a line matches whole; otherwise the hyphen is matched as one.</summary>
    JoinHyphenated = 16,
}

/// <summary>
/// Finds a query in a page's text as <see cref="PdfDocument.GetSearchTextAsync"/> reads it: one character per
/// PDFium character index, so hits are in the indexes highlighting uses. Spaces in the query match any run of
/// spaces and line breaks. Accents count.
/// </summary>
internal static class TextSearch
{
    /// <summary>Most hits kept per page.</summary>
    public const int MaxHitsPerPage = 10000;

    /// <summary>What a page without hits gets. Read-only, as it's shared by every such page.</summary>
    internal static readonly IReadOnlyList<SearchHit> EmptyHits = Array.Empty<SearchHit>();

    /// <summary>A query folded once before scanning pages, so multi-page searches don't fold it on every page.</summary>
    internal readonly struct PreparedQuery
    {
        public string Pattern { get; init; }
        public SearchOptions Options { get; init; }
        public bool CheckStart { get; init; }
        public bool CheckEnd { get; init; }
        public bool IsEmpty => Pattern.Length == 0;
    }

    /// <summary>Scratch arrays reused across pages during one search.</summary>
    internal sealed class SearchBuffer
    {
        public char[] Chars = [];
        public int[] Map = [];

        public void EnsureCapacity(int length)
        {
            if (Chars.Length >= length) return;
            int size = Chars.Length == 0 ? length : Math.Max(length, Chars.Length * 2);
            Chars = new char[size];
            Map = new int[size];
        }
    }

    public static PreparedQuery Prepare(string query, SearchOptions options)
    {
        if (query.Length == 0) return new PreparedQuery { Pattern = "", Options = options };
        var buffer = new SearchBuffer();
        int n = Fold(query, options, buffer);
        var folded = buffer.Chars.AsSpan(0, n);
        int lead = 0, trail = n;
        while (lead < trail && folded[lead] == ' ') lead++;
        while (trail > lead && folded[trail - 1] == ' ') trail--;
        if (lead == trail) return new PreparedQuery { Pattern = "", Options = options };
        bool wholeWords = options.HasFlag(SearchOptions.WholeWords);
        // Word boundaries are where double-click selection finds them, in the characters as they were: folding makes
        // an en dash a hyphen and a curly apostrophe a straight one, which count as part of a word.
        return new PreparedQuery
        {
            Pattern = new string(folded[lead..trail]),
            Options = options,
            CheckStart = wholeWords && IsWordChar(query[buffer.Map[lead]]),
            CheckEnd = wholeWords && IsWordChar(query[buffer.Map[trail - 1]]),
        };
    }

    public static List<SearchHit> Find(string text, int pageIndex, string query, SearchOptions options)
    {
        var prepared = Prepare(query, options);
        if (prepared.IsEmpty) return [];
        // A list of its own, which the caller may change.
        return Find(text, pageIndex, prepared, new SearchBuffer()) as List<SearchHit> ?? [];
    }

    internal static IReadOnlyList<SearchHit> Find(string text, int pageIndex, in PreparedQuery prepared, SearchBuffer buffer)
    {
        if (prepared.IsEmpty || text.Length == 0) return EmptyHits;
        int n = Fold(text, prepared.Options, buffer);
        if (n < prepared.Pattern.Length) return EmptyHits;
        ReadOnlySpan<char> folded = buffer.Chars.AsSpan(0, n);
        ReadOnlySpan<char> pattern = prepared.Pattern.AsSpan();
        int[] map = buffer.Map;
        bool joined = prepared.Options.HasFlag(SearchOptions.JoinHyphenated);
        List<SearchHit>? hits = null;
        int at = 0;
        while ((hits is null || hits.Count < MaxHitsPerPage) && at <= n - pattern.Length)
        {
            int rel = folded[at..].IndexOf(pattern, StringComparison.Ordinal);
            if (rel < 0) break;
            at += rel;
            int after = at + pattern.Length;
            if (prepared.CheckStart && at > 0 && IsWordChar(text[map[at - 1]]) ||
                prepared.CheckEnd && after < n && IsWordChar(text[map[after]]))
            {
                at++;
                continue;
            }
            int start = map[at], end = map[after - 1] + 1;
            (hits ??= []).Add(new SearchHit { PageIndex = pageIndex, CharIndex = start, Length = end - start, PageText = text, JoinHyphenated = joined });
            at = after;
        }
        return (IReadOnlyList<SearchHit>?)hits ?? EmptyHits;
    }

    /// <summary>
    /// The text as it's compared: hyphen markers and invisible characters dropped, each run of spaces and line
    /// breaks made one space, and quotes, dashes and case folded as <paramref name="options"/> say. <c>Map</c>
    /// holds each folded character's index in <paramref name="text"/>.
    /// </summary>
    private static int Fold(string text, SearchOptions options, SearchBuffer buffer)
    {
        bool matchCase = options.HasFlag(SearchOptions.MatchCase);
        bool anyQuote = options.HasFlag(SearchOptions.AnyQuote), anyDash = options.HasFlag(SearchOptions.AnyDash);
        bool joinHyphenated = options.HasFlag(SearchOptions.JoinHyphenated);
        buffer.EnsureCapacity(text.Length);
        char[] chars = buffer.Chars;
        int[] map = buffer.Map;
        int n = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            // Fast path for printable ASCII: not a hyphen marker, invisible, whitespace, or special quote/dash.
            if (c > ' ' && c < '\u007F')
            {
                if (!matchCase && (uint)(c - 'A') <= ('Z' - 'A')) c = (char)(c | 0x20);
                chars[n] = c;
                map[n++] = i;
                continue;
            }
            // PDFium joins a word hyphenated across lines, leaving a marker (0x02 or 0xFFFE) where the hyphen was.
            if (IsHyphenMarker(c))
            {
                if (joinHyphenated)
                {
                    while (i + 1 < text.Length && text[i + 1] is '\r' or '\n') i++;
                    continue;
                }
                c = '-';
            }
            if (IsInvisible(c)) continue;
            if (c <= ' ' || char.IsWhiteSpace(c))
            {
                if (n > 0 && chars[n - 1] == ' ') continue;
                c = ' ';
            }
            else
            {
                c = c switch
                {
                    '\u2018' or '\u2019' or '\u201A' or '\u201B' or '\u02BC' or '\uFF07' when anyQuote => '\'',
                    '\u201C' or '\u201D' or '\u201E' or '\u201F' or '\uFF02' when anyQuote => '"',
                    (>= '\u2010' and <= '\u2015') or '\u2212' or '\uFE58' or '\uFE63' or '\uFF0D' when anyDash => '-',
                    _ => matchCase ? c : char.ToLowerInvariant(c),
                };
            }
            chars[n] = c;
            map[n++] = i;
        }
        return n;
    }

    private static bool IsHyphenMarker(char c) => c is '\u0002' or '\uFFFE' or '\u00AD';

    private static bool IsInvisible(char c) =>
        c is '\0' or (>= '\u200B' and <= '\u200F') or (>= '\u202A' and <= '\u202E') or (>= '\u2060' and <= '\u2069') or '\uFEFF';

    /// <summary>Most characters a query taken from selected text keeps.</summary>
    public const int MaxQueryLength = 200;

    /// <summary>
    /// A query that finds <paramref name="text"/>, a run of a page's search text: on one line, with words hyphenated
    /// across lines joined or hyphenated as <see cref="Fold"/> reads them, and cut to <see cref="MaxQueryLength"/>
    /// between characters (and between words, with <see cref="SearchOptions.WholeWords"/>).
    /// </summary>
    public static string QueryFor(string text, SearchOptions options)
    {
        bool joinHyphenated = options.HasFlag(SearchOptions.JoinHyphenated);
        var sb = new StringBuilder(Math.Min(text.Length, MaxQueryLength));
        bool cutInWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsHyphenMarker(c))
            {
                if (joinHyphenated)
                {
                    while (i + 1 < text.Length && text[i + 1] is '\r' or '\n') i++;
                    continue;
                }
                c = '-';
            }
            if (IsInvisible(c)) continue;
            if (c <= ' ' || char.IsWhiteSpace(c))
            {
                if (sb.Length == 0 || sb[^1] == ' ') continue;
                c = ' ';
            }
            bool pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            if (!pair && char.IsSurrogate(c)) continue;
            if (sb.Length + (pair ? 2 : 1) > MaxQueryLength)
            {
                cutInWord = sb.Length > 0 && IsWordChar(sb[^1]) && IsWordChar(c);
                break;
            }
            sb.Append(c);
            if (pair) sb.Append(text[++i]);
        }
        // A word cut short wouldn't match as a whole word.
        if (cutInWord && options.HasFlag(SearchOptions.WholeWords) && sb.ToString().LastIndexOf(' ') is > 0 and var space) sb.Length = space;
        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    /// <summary>Whether a character is part of a word, a hyphen marker counting as the hyphen it stands for.</summary>
    private static bool IsWordChar(char c) => IsHyphenMarker(c) || PageText.IsWordCodePoint(c);

    /// <summary>Whether the line break at <paramref name="index"/> follows a hyphen marker, so is left out of the joined word.</summary>
    private static bool FollowsHyphenMarker(string text, int index)
    {
        while (index > 0 && text[index - 1] is '\r' or '\n') index--;
        return index > 0 && IsHyphenMarker(text[index - 1]);
    }

    /// <summary>Text around a hit for the results list, on one line, with hyphen markers left out of joined words.</summary>
    public static string Context(string text, int start, int end, bool trimStart, bool joined)
    {
        var sb = new StringBuilder(Math.Max(0, end - start));
        bool lastSpace = false;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (IsHyphenMarker(c))
            {
                if (joined) continue;
                c = '-';
            }
            // As Fold leaves it out, so that a joined word shows as one.
            if (joined && c is '\r' or '\n' && FollowsHyphenMarker(text, i)) continue;
            // Bidi overrides would reorder the rest of the result row, see LaunchPolicy.StripBidiControls.
            if (c is '\0' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')) continue;
            if (c <= ' ' || c == '\u00A0')
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            lastSpace = false;
            // Append surrogates only as complete pairs.
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < end && char.IsLowSurrogate(text[i + 1])) sb.Append(c).Append(text[++i]);
                continue;
            }
            if (!char.IsLowSurrogate(c)) sb.Append(c);
        }
        var s = sb.ToString();
        if (trimStart && start > 0)
        {
            int space = s.IndexOf(' ');
            if (space >= 0 && space < s.Length - 1 && s.Length > 30) s = s[(space + 1)..];
        }
        return s;
    }
}
