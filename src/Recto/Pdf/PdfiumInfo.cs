using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Recto.Pdf;

/// <summary>The PDFium release pinned in <c>build/Pdfium.props</c> when this assembly was built.</summary>
internal sealed record PinnedPdfium(string Version, string Branch, string Sha256);

/// <summary>Build information read from the <c>pdfium.dll</c> alongside the app (or already loaded).</summary>
internal sealed record PdfiumBuildInfo(
    string? Version,
    string? Branch,
    string? Details,
    string Sha256,
    bool IsPinned,
    bool HasPin)
{
    public string ShortSha => Sha256.Length >= 7 ? Sha256[..7].ToLowerInvariant() : Sha256.ToLowerInvariant();

    /// <summary>
    /// Version line for About: <c>159.0.8154 (chromium/8154)</c> for the pinned build,
    /// <c>159.0.8154 · 3f8a12c</c> for a different versioned DLL, or the short SHA-256 if unversioned.
    /// </summary>
    public string DisplayVersion => (Version, Branch, IsPinned, HasPin) switch
    {
        ({ Length: > 0 } v, { Length: > 0 } b, true, _) => $"{v} ({b})",
        ({ Length: > 0 } v, _, false, true) when ShortSha.Length > 0 => $"{v} · {ShortSha}",
        ({ Length: > 0 } v, _, _, _) => v,
        _ => ShortSha,
    };
}

/// <summary>Reads version and build details from the active <c>pdfium.dll</c>.</summary>
internal static partial class PdfiumInfo
{
    private static readonly Lazy<PdfiumBuildInfo?> Cached = new(ReadCurrent);

    /// <summary>Build info for the <c>pdfium.dll</c> this process uses, or <see langword="null"/> if not found.</summary>
    public static PdfiumBuildInfo? Current => Cached.Value;

    private static PdfiumBuildInfo? ReadCurrent()
    {
        string? dllPath = ResolveDllPath();
        return dllPath is null ? null : Read(dllPath, ReadPinned(typeof(PdfiumInfo).Assembly));
    }

    internal static PinnedPdfium? ReadPinned(Assembly assembly)
    {
        string? version = null, branch = null, sha256 = null;
        foreach (var attr in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            switch (attr.Key)
            {
                case "PdfiumVersion": version = NonEmpty(attr.Value); break;
                case "PdfiumBranch": branch = NonEmpty(attr.Value); break;
                case "PdfiumSha256": sha256 = NonEmpty(attr.Value); break;
            }
        }
        return version is not null && branch is not null && sha256 is not null
            ? new PinnedPdfium(version, branch, sha256)
            : null;
    }

    /// <summary>Reads build info from <paramref name="dllPath"/>, matching against <paramref name="pinned"/> when present.</summary>
    internal static PdfiumBuildInfo? Read(string dllPath, PinnedPdfium? pinned = null)
    {
        if (!File.Exists(dllPath)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(dllPath);
            string? version = ReadVersion(info);
            string? description = NonEmpty(info.FileDescription);
            string sha256 = ComputeSha256(dllPath);
            return FromMetadata(version, description, sha256, pinned);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static PdfiumBuildInfo FromMetadata(string? version, string? fileDescription, string sha256, PinnedPdfium? pinned = null)
    {
        bool hasPin = pinned is not null;
        bool isPinned = pinned is not null && string.Equals(sha256, pinned.Sha256, StringComparison.OrdinalIgnoreCase);
        string? resolvedVersion = NonEmpty(version) ?? (isPinned ? pinned!.Version : null);
        string? branch = isPinned ? pinned!.Branch : null;
        string? details = ExtractDetails(fileDescription);
        return new PdfiumBuildInfo(resolvedVersion, branch, details, sha256, isPinned, hasPin);
    }

    /// <summary>
    /// Pulls the build variant out of <c>FileDescription</c>, e.g.
    /// <c>"PDFium (PGO + ThinLTO build for Recto)"</c> becomes <c>"PGO + ThinLTO build for Recto"</c>,
    /// and a bare <c>"PDFium"</c> returns <see langword="null"/>.
    /// </summary>
    internal static string? ExtractDetails(string? fileDescription)
    {
        string? text = NonEmpty(fileDescription);
        if (text is null) return null;
        const string prefix = "PDFium";
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            // Only strip "PDFium" when it's a whole word, not the start of a longer name.
            if (text.Length == prefix.Length) return null;
            if (!char.IsLetterOrDigit(text[prefix.Length]))
            {
                text = text[prefix.Length..].Trim();
                if (text.Length >= 2 && text[0] == '(' && text[^1] == ')' && text.IndexOf(')', 1) == text.Length - 1)
                    text = text[1..^1].Trim();
                return NonEmpty(text);
            }
        }
        return text;
    }

    private static string? ReadVersion(FileVersionInfo info)
    {
        if (NonEmpty(info.ProductVersion) is { } product) return product;
        if (NonEmpty(info.FileVersion) is { } file) return file;
        if ((info.FileMajorPart | info.FileMinorPart | info.FileBuildPart | info.FilePrivatePart) != 0)
        {
            return info.FilePrivatePart != 0
                ? $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}"
                : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
        }
        return null;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? ResolveDllPath()
    {
        // Use the already-loaded DLL when PDFium has initialized; otherwise look next to the exe without loading it.
        IntPtr module = GetModuleHandleW("pdfium.dll");
        if (module != IntPtr.Zero)
        {
            string? loaded = GetModulePath(module);
            if (!string.IsNullOrEmpty(loaded) && File.Exists(loaded)) return loaded;
        }
        string adjacent = Path.Combine(AppContext.BaseDirectory, "pdfium.dll");
        return File.Exists(adjacent) ? adjacent : null;
    }

    private static unsafe string? GetModulePath(IntPtr module)
    {
        for (int size = 260; size <= 32768; size *= 2)
        {
            var buffer = new char[size];
            fixed (char* p = buffer)
            {
                uint len = GetModuleFileNameW(module, p, (uint)buffer.Length);
                if (len == 0) return null;
                if (len < buffer.Length) return new string(buffer, 0, (int)len);
            }
        }
        return null;
    }

    private static string? NonEmpty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim();
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string lpModuleName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetModuleFileNameW(IntPtr hModule, char* lpFilename, uint nSize);
}
