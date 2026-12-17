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
}
