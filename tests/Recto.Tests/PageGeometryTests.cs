using Recto.Pdf;
using Windows.Foundation;

namespace Recto.Tests;

public sealed class PageGeometryTests
{
    [Theory]
    [InlineData(462, 4, 2148)] // Right-hand cover at 400%.
    [InlineData(462, 2, 820)]  // The right edge of the spread limits centering.
    [InlineData(48, 2, 0)]     // The left edge limits it on the facing page.
    [InlineData(462, 1, 0)]    // The whole spread fits.
    public void CenteredPageOffset_KeepsRestoredPageInView(double left, double zoom, double expected)
    {
        var page = new Rect(left, 28, 400, 600);
        Assert.Equal(expected, PageGeometry.CenteredPageOffset(page, 910, 1000, zoom));
    }
}
