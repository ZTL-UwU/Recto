using System.Globalization;
using Recto.Pdf;
using Recto.Services;

namespace Recto;

public static class Program
{
    /// <summary>Absolute paths of the files passed on the command line.</summary>
    internal static IReadOnlyList<string> StartupFiles { get; private set; } = [];

    /// <summary>Whether this process owns the session's single-instance lock.</summary>
    internal static bool IsPrimary { get; private set; }

    /// <summary>Whether Settings restarted Recto, which passes on the documents that were open.</summary>
    internal static bool IsRestart { get; private set; }

    /// <summary>
    /// The id of the process that restarted Recto, if it was still running when this one stopped waiting for it.
    /// This process then runs without the single-instance lock, which it takes once that one exits.
    /// </summary>
    internal static int? RestartedFrom { get; private set; }

    /// <summary>Followed by the id of the process that restarted Recto (see <see cref="App.RestartAsync"/>).</summary>
    internal const string RestartAfter = "--restart-after=";

    /// <summary>Longest to wait for the old process, which stays to finish sending a print job.</summary>
    private static readonly TimeSpan MaxRestartWait = TimeSpan.FromMinutes(2);

    [STAThread]
    private static void Main(string[] args)
    {
        StartupTrace.Mark("main");
        // A restart waits for the old process to let go of the single-instance lock, or it would hand it the files.
        if (args.FirstOrDefault(a => a.StartsWith(RestartAfter, StringComparison.Ordinal)) is { } restart
            && int.TryParse(restart.AsSpan(RestartAfter.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
        {
            IsRestart = true;
            if (!WaitForExit(pid, MaxRestartWait)) RestartedFrom = pid;
        }
        StartupFiles = args.Where(a => !a.StartsWith('-')).Select(ToFullPath).OfType<string>().Where(File.Exists).ToList();
        IsPrimary = SingleInstance.TryBecomePrimary();
        StartupTrace.Mark("primary");
        // Hand the files to the running instance. If it doesn't answer (it may be closing), carry on alone. And if
        // it's the old process, still sending a print job, carry on alone too: it would show them in the old language.
        if (!IsPrimary && RestartedFrom is null && SingleInstance.TryForward(StartupFiles)) return;
        Languages.Initialize();
        StartupTrace.Mark("languages");
        // Opening the first file doesn't need a window, so it's done while XAML starts.
        if (StartupFiles.Count > 0) _preopened = (StartupFiles[0], PreopenAsync(StartupFiles[0]));
        StartupTrace.Mark("xamlmain");
        StackSampler.Start();
        if (Environment.GetEnvironmentVariable("RECTO_EXP") is "prewarm" or "prewait") TitleBarPrewarm.Start();
        XamlGeneratedProgram.XamlGeneratedMain();
    }

    private static (string Path, Task<PdfDocument> Document)? _preopened;

    /// <summary>
    /// Opens <paramref name="path"/> and gets the page it'll show ready, which for a heavy page takes a while, so that's
    /// done by the time the window wants to show it.
    /// </summary>
    private static async Task<PdfDocument> PreopenAsync(string path)
    {
        var document = await PdfDocument.OpenAsync(path).ConfigureAwait(false);
        StartupTrace.Mark("preopen.opened");
        Controls.StartupRender.Start(document);
        StartupTrace.Mark("preopen.renderahead-queued");
        return document;
    }

    /// <summary>
    /// The document <see cref="Main"/> started opening if it was for <paramref name="path"/>, for the caller to own.
    /// Only the first caller gets it.
    /// </summary>
    internal static Task<PdfDocument>? TakePreopened(string path)
    {
        if (_preopened is not { } preopened || !string.Equals(preopened.Path, path, StringComparison.OrdinalIgnoreCase)) return null;
        _preopened = null;
        return preopened.Document;
    }

    /// <summary>
    /// Closes the document <see cref="Main"/> started opening for <paramref name="path"/> if nothing took it: the
    /// window's open of it gave up before loading it. Left there, it would be shown, as the file was then, by a later open.
    /// </summary>
    internal static void DiscardPreopened(string path)
    {
        if (TakePreopened(path) is not { } document) return;
        document.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) t.Result.Dispose();
        }, TaskScheduler.Default);
    }

    /// <summary>Waits for process <paramref name="pid"/> to exit. False if it's still running after <paramref name="timeout"/>.</summary>
    internal static bool WaitForExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.WaitForExit(timeout);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
            return true;
        }
    }

    private static string? ToFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
