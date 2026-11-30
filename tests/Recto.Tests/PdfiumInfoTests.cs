using Recto.Pdf;

namespace Recto.Tests;

public sealed class PdfiumInfoTests
{
    [Fact]
    public void ReadsBundledPdfiumDll()
    {
        string dllPath = Path.Combine(AppContext.BaseDirectory, "pdfium.dll");

        var unpinned = PdfiumInfo.Read(dllPath);
        Assert.NotNull(unpinned);
        Assert.False(string.IsNullOrWhiteSpace(unpinned.Version));
        Assert.Equal(64, unpinned.Sha256.Length);
        Assert.Equal("PGO + ThinLTO build for Recto", unpinned.Details);
        Assert.Equal(unpinned.Version, unpinned.DisplayVersion);

        // Matching against a pin with the same SHA-256 attaches the branch (works with -p:RectoPdfiumDll too).
        var pinned = new PinnedPdfium(unpinned.Version!, "chromium/8154", unpinned.Sha256);
        var info = PdfiumInfo.Read(dllPath, pinned);
        Assert.NotNull(info);
        Assert.True(info.IsPinned);
        Assert.Equal("chromium/8154", info.Branch);
        Assert.Equal($"{unpinned.Version} (chromium/8154)", info.DisplayVersion);
    }

    [Fact]
    public void MismatchedPinHidesPinnedBranchAndShowsShortHash()
    {
        var pinned = new PinnedPdfium("159.0.8154", "chromium/8154", new string('A', 64));

        var info = PdfiumInfo.FromMetadata("160.0.8200", "PDFium (PGO + ThinLTO build for Recto)", "ABCDEF0123456789", pinned);

        Assert.False(info.IsPinned);
        Assert.Null(info.Branch);
        Assert.Equal("160.0.8200 · abcdef0", info.DisplayVersion);
        Assert.Equal("PGO + ThinLTO build for Recto", info.Details);
    }

    [Fact]
    public void UnversionedCustomDllFallsBackToShortHash()
    {
        var pinned = new PinnedPdfium("159.0.8154", "chromium/8154", new string('A', 64));

        var info = PdfiumInfo.FromMetadata(null, "PDFium", "1234567890ABCDEF", pinned);

        Assert.False(info.IsPinned);
        Assert.Null(info.Version);
        Assert.Null(info.Branch);
        Assert.Null(info.Details);
        Assert.Equal("1234567", info.DisplayVersion);
    }

    [Fact]
    public void WithoutPinUsesPlainVersion()
    {
        var info = PdfiumInfo.FromMetadata("159.0.8154", "PDFium (PGO + ThinLTO build for Recto)", "1234567890ABCDEF");

        Assert.False(info.HasPin);
        Assert.False(info.IsPinned);
        Assert.Null(info.Branch);
        Assert.Equal("159.0.8154", info.DisplayVersion);
    }

    [Theory]
    [InlineData("PDFium (PGO + ThinLTO build for Recto)", "PGO + ThinLTO build for Recto")]
    [InlineData("PDFium", null)]
    [InlineData("  pdfium  ", null)]
    [InlineData("PDFium (a) (b)", "(a) (b)")]
    [InlineData("Custom PDF renderer", "Custom PDF renderer")]
    [InlineData("PDFiumFork", "PDFiumFork")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExtractDetailsHandlesDescriptions(string? input, string? expected)
        => Assert.Equal(expected, PdfiumInfo.ExtractDetails(input));

    [Fact]
    public void MissingDllReturnsNull()
        => Assert.Null(PdfiumInfo.Read(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll")));

    [Fact]
    public void UnversionedFileReturnsHashWithoutVersion()
    {
        string path = Path.Combine(Path.GetTempPath(), $"recto-pdfium-test-{Guid.NewGuid():N}.dll");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            var info = PdfiumInfo.Read(path);

            Assert.NotNull(info);
            Assert.Null(info.Version);
            Assert.Null(info.Details);
            Assert.Equal(64, info.Sha256.Length);
            Assert.Equal(info.ShortSha, info.DisplayVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
