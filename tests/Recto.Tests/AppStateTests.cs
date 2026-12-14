using Recto.Services;

namespace Recto.Tests;

public sealed class AppStateTests
{
    [Fact]
    public void DeferredSave_RespectsChangesFromAnotherWindow()
    {
        using var folder = AppPackage.Scratch;
        var first = new RecentDocument { Path = Path.Combine(folder.Path, "first.pdf") };
        var second = new RecentDocument { Path = Path.Combine(folder.Path, "second.pdf") };
        try
        {
            AppState.RecordOpen(first);
            AppState.RecordOpen(second);
            Assert.Equal([second, first], AppState.Recent);

            // The slower first window finishes after the user cleared history in the second.
            AppState.ClearRecent();
            AppState.Save();
            AppState.SaveThumbnail(first, [1]);
            Assert.Empty(AppState.Recent);
            Assert.False(File.Exists(first.ThumbnailPath));

            var reopened = new RecentDocument { Path = first.Path };
            AppState.RecordOpen(reopened);
            AppState.SaveThumbnail(reopened, [2]);
            AppState.SaveThumbnail(first, [1]);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(reopened.ThumbnailPath));

            AppState.SetRememberRecent(false);
            AppState.SaveThumbnail(reopened, [3]);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(reopened.ThumbnailPath));
        }
        finally
        {
            AppState.Flush();
        }
    }
}
