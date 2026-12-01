using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Recto.Services;

/// <summary>
/// Opt-in startup timing probe for CI benchmarks (enabled only when <c>RECTO_BENCH_OUT</c> is set).
/// Writes process-launch-relative milestones once WinUI starts rendering the frame with page 1 in it,
/// without requiring <c>Windows.Graphics.Capture</c> or reflection.
/// </summary>
/// <remarks>
/// The marks are taken in <c>CompositionTarget.Rendering</c>, which runs before that frame's layout and composition,
/// so they come slightly before the frame reaches the screen and leave out the cost of composing it.
/// </remarks>
internal static class StartupProbe
{
    private static string? _outPath;
    private static long _launchQpc;
    private static long _mainQpc;
    private static long _windowQpc;
    private static int _written;

    /// <summary>Call at the start of <c>Program.Main</c>. No-op unless <c>RECTO_BENCH_OUT</c> is set.</summary>
    public static void Initialize()
    {
        long now = Stopwatch.GetTimestamp();
        string? path = Environment.GetEnvironmentVariable("RECTO_BENCH_OUT");
        if (string.IsNullOrWhiteSpace(path)) return;
        _outPath = path;
        _mainQpc = now;
        _launchQpc = long.TryParse(Environment.GetEnvironmentVariable("RECTO_BENCH_LAUNCH_QPC"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long qpc)
            ? qpc
            : now;
    }

    /// <summary>Records when the main window's first XAML frame starts rendering.</summary>
    public static void MarkWindowShown()
    {
        if (_outPath is null) return;
        Interlocked.CompareExchange(ref _windowQpc, Stopwatch.GetTimestamp(), 0);
    }

    /// <summary>Records when the frame with page 1 in it starts rendering and writes the probe JSON atomically.</summary>
    public static void MarkFirstPageDrawn()
    {
        if (_outPath is null) return;
        if (Interlocked.Exchange(ref _written, 1) != 0) return;

        long pageQpc = Stopwatch.GetTimestamp();
        double mainMs = ElapsedMs(_launchQpc, _mainQpc);
        long windowQpc = Interlocked.Read(ref _windowQpc);
        string windowField = windowQpc != 0
            ? FormattableString.Invariant($"{ElapsedMs(_launchQpc, windowQpc):0.###}")
            : "null";
        double pageMs = ElapsedMs(_launchQpc, pageQpc);

        // Plain formatted JSON to stay zero-reflection for Native AOT.
        string json = FormattableString.Invariant(
            $$"""{"mainMs":{{mainMs:0.###}},"windowMs":{{windowField}},"pageMs":{{pageMs:0.###}}}""");

        try
        {
            string? dir = Path.GetDirectoryName(_outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = _outPath + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, _outPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static double ElapsedMs(long fromQpc, long toQpc) =>
        Math.Max(0, (toQpc - fromQpc) * 1000.0 / Stopwatch.Frequency);
}
