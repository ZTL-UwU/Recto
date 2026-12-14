using Recto.Pdf;

namespace Recto.Tests;

public sealed class TextSearchTests
{
    private const SearchOptions Defaults = SearchOptions.AnyQuote | SearchOptions.AnyDash | SearchOptions.JoinHyphenated;

    private static List<SearchHit> Find(string text, string query, bool matchCase = false, bool wholeWords = false, SearchOptions options = Defaults)
        => TextSearch.Find(text, 0, query, options | (matchCase ? SearchOptions.MatchCase : 0) | (wholeWords ? SearchOptions.WholeWords : 0));

    private static (int Start, int End)[] Ranges(List<SearchHit> hits) => [.. hits.Select(h => (h.CharIndex, h.CharIndex + h.Length))];

    [Fact]
    public void IgnoresCase_UnlessAskedTo()
    {
        Assert.Equal([(0, 3), (8, 11)], Ranges(Find("The cat the", "the")));
        Assert.Equal([(8, 11)], Ranges(Find("The cat the", "the", matchCase: true)));
    }

    [Fact]
    public void PagesWithoutHits_DontShareAListCallersCanChange()
    {
        var first = Find("no match here", "absent");
        first.Add(new SearchHit { PageIndex = 0, CharIndex = 0, Length = 1, PageText = "x" });
        Assert.Empty(Find("no match here", "absent"));
        var prepared = TextSearch.Prepare("absent", Defaults);
        Assert.Empty(TextSearch.Find("no match here", 0, prepared, new TextSearch.SearchBuffer()));
        Assert.Empty(TextSearch.EmptyHits);
    }

    [Fact]
    public void HitsDoNotOverlap()
    {
        Assert.Equal([(0, 2), (2, 4)], Ranges(Find("aaaaa", "aa")));
    }

    [Fact]
    public void SpacesInTheQuery_MatchLineBreaksAndRunsOfSpaces()
    {
        Assert.Equal([(0, 14)], Ranges(Find("search\r\nengine", "search engine")));
        Assert.Equal([(0, 15)], Ranges(Find("search \t engine", "  search   engine ")));
    }

    [Fact]
    public void FindsWordsHyphenatedAcrossLines()
    {
        // PDFium leaves 0x02 (or 0xFFFE) where it joined a word hyphenated at the end of a line.
        var hit = Assert.Single(Find("an exam\u0002ple of", "example"));
        Assert.Equal((3, 11), (hit.CharIndex, hit.CharIndex + hit.Length));
        Assert.Equal("example", hit.Match);
        Assert.Single(Find("docu\uFFFE\r\nment", "document"));
    }

    [Fact]
    public void WordsHyphenatedAcrossLines_MatchTheHyphen_WhenNotJoined()
    {
        const SearchOptions notJoined = SearchOptions.AnyQuote | SearchOptions.AnyDash;
        Assert.Empty(Find("an exam\u0002ple of", "example", options: notJoined));
        var hit = Assert.Single(Find("an exam\u0002ple of", "exam-", options: notJoined));
        Assert.Equal((3, 8), (hit.CharIndex, hit.CharIndex + hit.Length));
        Assert.Equal("exam-", hit.Match);
        // Like a hyphen, the marker is part of the word.
        Assert.Empty(Find("an exam\u0002ple of", "ple", wholeWords: true, options: notJoined));
        Assert.Empty(Find("an exam￾ple of", "ple", wholeWords: true, options: notJoined));
        Assert.Empty(Find("an exam-ple of", "ple", wholeWords: true, options: notJoined));
    }

    [Theory]
    [InlineData("exam\u0002\r\nple")]
    [InlineData("docu￾\r\nment")]
    [InlineData("exam\u0002ple")]
    public void QueryForSelectedText_FindsWordsHyphenatedAcrossLines(string text)
    {
        const SearchOptions notJoined = SearchOptions.AnyQuote | SearchOptions.AnyDash;
        Assert.Single(Find(text, TextSearch.QueryFor(text, Defaults)));
        Assert.Single(Find(text, TextSearch.QueryFor(text, notJoined), options: notJoined));
        Assert.Equal("document", TextSearch.QueryFor("docu￾\r\nment", Defaults));
    }

    [Fact]
    public void QueryForSelectedText_IsOnOneLine()
    {
        Assert.Equal("search engine", TextSearch.QueryFor("\r\n search\r\nengine \r\n", Defaults));
    }

    [Fact]
    public void QueryForSelectedText_IsCutBetweenCharacters()
    {
        // A math italic letter, two UTF-16 units, across the cut.
        string text = new string('a', TextSearch.MaxQueryLength - 1) + "\U0001D44E" + "b";
        string query = TextSearch.QueryFor(text, Defaults);
        Assert.Equal(new string('a', TextSearch.MaxQueryLength - 1), query);
        Assert.Single(Find(text, query));
    }

    [Fact]
    public void QueryForSelectedText_LeavesNoSpaceAtTheCut()
    {
        string text = new string('a', TextSearch.MaxQueryLength - 1) + " bcd";
        // As StartSearch keeps it, so Ctrl+F again doesn't search again.
        string query = TextSearch.QueryFor(text, Defaults);
        Assert.Equal(query.Trim(), query);
        Assert.Equal(TextSearch.MaxQueryLength - 1, query.Length);
    }

    [Fact]
    public void QueryForSelectedText_IsCutBetweenWords_ForWholeWords()
    {
        string text = new string('a', TextSearch.MaxQueryLength - 10) + " bcdefghijklmnop";
        string query = TextSearch.QueryFor(text, Defaults | SearchOptions.WholeWords);
        Assert.Equal(new string('a', TextSearch.MaxQueryLength - 10), query);
        Assert.Single(Find(text, query, wholeWords: true));
        Assert.Equal(TextSearch.MaxQueryLength, TextSearch.QueryFor(text, Defaults).Length);
    }

    [Fact]
    public void CurlyQuotesAndPlainOnesMatchEachOther_UnlessTurnedOff()
    {
        Assert.Single(Find("I don\u2019t know", "don't"));
        Assert.Single(Find("I don't know", "don\u2019t"));
        Assert.Single(Find("a \u201Cquoted\u201D word", "\"quoted\""));
        Assert.Empty(Find("I don\u2019t know", "don't", options: SearchOptions.AnyDash));
    }

    [Fact]
    public void DashesMatchEachOther_UnlessTurnedOff()
    {
        Assert.Single(Find("from 1990\u20132000", "1990-2000"));
        Assert.Single(Find("x \u2212 y", "x - y"));
        Assert.Single(Find("well-known", "well\u2014known"));
        Assert.Empty(Find("from 1990\u20132000", "1990-2000", options: SearchOptions.AnyQuote));
    }

    [Fact]
    public void AccentsCount()
    {
        Assert.Empty(Find("caf\u00E9", "cafe"));
        Assert.Single(Find("caf\u00E9", "CAF\u00C9"));
    }

    [Fact]
    public void WholeWords_SkipsMatchesInsideWords()
    {
        Assert.Equal([(0, 3)], Ranges(Find("the other theme", "the", wholeWords: true)));
        Assert.Equal([(0, 3), (5, 8), (10, 13)], Ranges(Find("the other theme", "the")));
        // Found later in the text after a match inside a word was skipped.
        Assert.Equal([(7, 10)], Ranges(Find("thecat cat", "cat", wholeWords: true)));
        Assert.Single(Find("(the)", "the", wholeWords: true));
    }

    [Fact]
    public void WholeWords_EndAtDashesAndCurlyApostrophes_AsDoubleClickDoes()
    {
        // Folding makes them a hyphen and a straight apostrophe, which double-click counts as part of a word.
        Assert.Equal([(0, 4)], Ranges(Find("1990\u20132000", "1990", wholeWords: true)));
        Assert.Equal([(0, 4)], Ranges(Find("John\u2019s book", "John", wholeWords: true)));
        Assert.Empty(Find("John's book", "John", wholeWords: true));
        Assert.Empty(Find("well-known", "well", wholeWords: true));
        // A query that starts or ends with a dash isn't held to a word boundary there.
        Assert.Single(Find("1990\u20132000", "\u20132000", wholeWords: true));
    }

    [Fact]
    public void BlankQuery_FindsNothing()
    {
        Assert.Empty(Find("some text", "   "));
        Assert.Empty(Find("some text", "\u0002"));
    }

    [Fact]
    public void Snippets_AreOneLineWithoutMarkers()
    {
        var hit = Assert.Single(Find("first line\r\nthe exam\u0002ple\r\nnext line", "example"));
        Assert.Equal("first line the ", hit.Before);
        Assert.Equal("example", hit.Match);
        Assert.Equal(" next line", hit.After);
        // The line break after the marker is left out too.
        Assert.Equal("document", Assert.Single(Find("a docu￾\r\nment here", "document")).Match);
        var end = Assert.Single(Find("a docu￾\r\nment here", "ment"));
        Assert.Equal("a docu", end.Before);
        Assert.Equal("ment", end.Match);
    }
}
