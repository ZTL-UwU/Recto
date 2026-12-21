using Recto.Services;

namespace Recto.Tests;

public sealed class NavigationHistoryTests
{
    [Fact]
    public void BackAndForward_RetraceJumps()
    {
        var history = new NavigationHistory<int>();
        Assert.False(history.TryGoBack(1, out _));
        history.Record(1);
        history.Record(2);
        // At 3: back to 2, then 1, then forward again.
        Assert.True(history.TryGoBack(3, out int place));
        Assert.Equal(2, place);
        Assert.True(history.TryGoBack(2, out place));
        Assert.Equal(1, place);
        Assert.False(history.CanGoBack);
        Assert.True(history.TryGoForward(1, out place));
        Assert.Equal(2, place);
        Assert.True(history.TryGoForward(2, out place));
        Assert.Equal(3, place);
        Assert.False(history.CanGoForward);
    }

    [Fact]
    public void Record_DropsPlacesAhead()
    {
        var history = new NavigationHistory<int>();
        history.Record(1);
        Assert.True(history.TryGoBack(2, out _));
        Assert.True(history.CanGoForward);
        history.Record(1);
        Assert.False(history.CanGoForward);
        Assert.True(history.TryGoBack(5, out int place));
        Assert.Equal(1, place);
    }

    [Fact]
    public void Record_ForgetsOldestPastCapacity()
    {
        var history = new NavigationHistory<int>(capacity: 3);
        for (int i = 1; i <= 5; i++) history.Record(i);
        int here = 6, steps = 0;
        while (history.TryGoBack(here, out int place))
        {
            here = place;
            steps++;
        }
        Assert.Equal(3, steps);
        Assert.Equal(3, here);
    }

    [Fact]
    public void SearchAcrossPagedRows_GoesBackToBeforeTheFirstHit()
    {
        var history = new NavigationHistory<int>();
        int row = 0;
        // Only the current row can be located in the layout.
        bool SamePlace(int a, int b) => a == row && b == row;
        history.JumpToSearchHit(row, () => row = 3, SamePlace);
        history.JumpToSearchHit(row, () => row = 7, SamePlace);

        Assert.True(history.TryGoBack(row, out int place));
        Assert.Equal(0, place);
        Assert.False(history.CanGoBack);
        Assert.True(history.TryGoForward(place, out place));
        Assert.Equal(7, place);
    }

    [Fact]
    public void EndSearch_NextSearchStartsAtThePreviousHit()
    {
        var history = new NavigationHistory<int>();
        history.JumpToSearchHit(0, () => 3, (a, b) => a == b);
        history.EndSearch();
        history.JumpToSearchHit(3, () => 7, (a, b) => a == b);

        Assert.True(history.TryGoBack(7, out int place));
        Assert.Equal(3, place);
        Assert.True(history.TryGoBack(place, out place));
        Assert.Equal(0, place);
    }

    [Fact]
    public void SearchAfterScrolling_GoesBackToWhereTheReaderScrolled()
    {
        var history = new NavigationHistory<int>();
        history.JumpToSearchHit(0, () => 3, (a, b) => a == b);
        history.JumpToSearchHit(4, () => 7, (a, b) => a == b);

        Assert.True(history.TryGoBack(7, out int place));
        Assert.Equal(4, place);
    }

    [Fact]
    public void Reload_RemovesDeletedPagesInBothDirections()
    {
        var history = new NavigationHistory<int>();
        // Visit 0, 8, 1, 9, 2, then go back twice to 1.
        history.Record(0);
        history.Record(8);
        history.Record(1);
        history.Record(9);
        Assert.True(history.TryGoBack(2, out int place));
        Assert.True(history.TryGoBack(place, out place));
        Assert.Equal(1, place);

        history.Reload(page => page >= 3);
        Assert.True(history.TryGoBack(place, out place));
        Assert.Equal(0, place);
        Assert.False(history.CanGoBack);
        Assert.True(history.TryGoForward(place, out place));
        Assert.Equal(1, place);
        Assert.True(history.TryGoForward(place, out place));
        Assert.Equal(2, place);
        Assert.False(history.CanGoForward);
    }
}
