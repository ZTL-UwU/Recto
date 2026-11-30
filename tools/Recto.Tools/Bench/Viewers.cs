using System.Diagnostics;

namespace Recto.Tools.Bench;

/// <summary>A PDF viewer the benchmark starts.</summary>
internal sealed class Viewer : IDisposable
{
    public static readonly string[] All = ["Recto", "Edge", "Firefox", "Acrobat", "Sumatra", "Folio"];

    public required string Name { get; init; }

    public required string Exe { get; init; }

    /// <summary>The command line that opens a file.</summary>
    public required Func<string, string> Arguments { get; init; }

    /// <summary>
    /// Names of the viewer's processes. Ones that start during a run count towards its memory even if the viewer
    /// didn't start them (brokers), and none may be running beforehand, as the viewer would hand them the file.
    /// </summary>
    public string[] Images { get; init; } = [];

    /// <summary>Only a running copy of this same executable takes the file; Recto keeps one instance per copy.</summary>
    public bool OneInstancePerCopy { get; init; }

    /// <summary>A profile or settings folder made for the benchmark, deleted afterwards.</summary>
    public string? Scratch { get; init; }

    /// <summary>
    /// A short version from the executable, such as "26.2", and the commit it was built from if it says (as Recto does,
    /// in "1.0.0+&lt;commit&gt;"), such as "1.0 · 48ea997". Read when asked, as Recto's is published after <see cref="Find"/>.
    /// </summary>
    public string? Version
    {
        get
        {
            if (!File.Exists(Exe)) return null;
            var info = FileVersionInfo.GetVersionInfo(Exe);
            if (info.FileMajorPart == 0 && info.FileMinorPart == 0) return null;
            string version = $"{info.FileMajorPart}.{info.FileMinorPart}";
            string? commit = info.ProductVersion?.Split('+') is [_, var hash] && hash.Length >= 7 ? hash[..7] : null;
            return commit is null ? version : $"{version} · {commit}";
        }
    }

    /// <summary>The viewer's processes that are running now.</summary>
    public List<Process> Running() => Images.SelectMany(Process.GetProcessesByName)
        .Where(p => !OneInstancePerCopy || string.Equals(PathOf(p), Exe, StringComparison.OrdinalIgnoreCase))
        .ToList();

    public void Dispose()
    {
        if (Scratch is not null) Files.DeleteDirectory(Scratch);
    }

    private static string? PathOf(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The viewer called <paramref name="name"/> (one of <see cref="All"/>), or null if it isn't installed.
    /// <paramref name="folio"/> is Folio's executable, if given.
    /// </summary>
    public static Viewer? Find(string name, string recto, string? folio)
    {
        string scratch = Path.Combine(Path.GetTempPath(), $"recto-bench-{name.ToLowerInvariant()}-{Environment.ProcessId}");
        switch (name)
        {
            case "Recto":
                // Settings of its own, so it neither restores the page a benchmark document was left on nor lists the
                // documents as recent in the installed copy. Recto is started through the shell, so it gets the folder
                // from this process's environment.
                Environment.SetEnvironmentVariable("RECTO_DATA_FOLDER", scratch);
                return new Viewer { Name = name, Exe = recto, Arguments = Quote, Images = ["Recto"], OneInstancePerCopy = true, Scratch = scratch };

            case "Edge":
                if (Apps.Edge() is not { } edge) return null;
                // A blank profile of its own, which keeps it apart from an Edge that's already running (so there's nothing
                // to close) and from the user's settings and extensions. Without the other switches, Edge signs the new
                // profile in with the Windows account and downloads components and experiments, which change from one
                // session to the next.
                string flags = $"--user-data-dir={Quote(scratch)} --no-first-run --no-default-browser-check --hide-crash-restore-bubble " +
                    "--allow-browser-signin=false --disable-sync --disable-extensions --disable-default-apps " +
                    "--disable-background-networking --disable-component-update --new-window";
                return new Viewer { Name = name, Exe = edge, Arguments = f => $"{flags} {Quote(f)}", Scratch = scratch };

            case "Firefox":
                if (Apps.Firefox() is not { } firefox) return null;
                // A blank profile of its own, as for Edge: -no-remote keeps a Firefox that's already running from taking
                // the file, and the prefs skip the first-run pages and default browser prompt, and turn off what would
                // otherwise download or phone home during a run (telemetry, experiments, safe browsing lists, the
                // update and add-on timers). Runs are ended by killing it, so it mustn't offer to restore the session
                // or, after a few of them, to start in troubleshoot mode. PDFs open in its built-in viewer, PDF.js.
                Directory.CreateDirectory(scratch);
                File.WriteAllLines(Path.Combine(scratch, "user.js"), FirefoxPrefs.Select(p => $"user_pref(\"{p.Key}\", {p.Value});"));
                string profile = $"-profile {Quote(scratch)} -no-remote -new-instance";
                return new Viewer { Name = name, Exe = firefox, Arguments = f => $"{profile} {Quote(f)}", Scratch = scratch };

            case "Acrobat":
                if ((Apps.FromAppPaths("Acrobat.exe") ?? Apps.FromAppPaths("AcroRd32.exe")) is not { } acrobat) return null;
                return new Viewer { Name = name, Exe = acrobat, Arguments = Quote, Images = ["Acrobat", "AcroRd32", "AcroCEF", "RdrCEF"] };

            case "Sumatra":
                if (Apps.Sumatra() is not { } sumatra) return null;
                // Settings of its own, so a run neither restores a session nor changes the installed copy's settings.
                // A fresh settings folder would leave the update check and session restore on.
                Directory.CreateDirectory(scratch);
                File.WriteAllLines(Path.Combine(scratch, "SumatraPDF-settings.txt"),
                    ["CheckForUpdates = false", "RestoreSession = false", "ReuseInstance = false", "RememberOpenedFiles = false", "ShowStartPage = false"]);
                string options = $"-appdata {Quote(scratch)} -new-window";
                return new Viewer { Name = name, Exe = sumatra, Arguments = f => $"{options} {Quote(f)}", Images = ["SumatraPDF"], Scratch = scratch };

            case "Folio":
                if ((folio ?? Apps.Folio()) is not { } folioExe) return null;
                // It keeps no settings or reading history, and each launch is a process of its own, so it needs neither
                // a settings folder of its own nor closing a copy that's running.
                return new Viewer { Name = name, Exe = folioExe, Arguments = Quote };

            default:
                throw new ArgumentException(name);
        }
    }

    private static string Quote(string path) => $"\"{path}\"";

    /// <summary>Firefox prefs for the benchmark profile, as JavaScript values.</summary>
    private static readonly Dictionary<string, string> FirefoxPrefs = new()
    {
        // First run and startup.
        ["browser.shell.checkDefaultBrowser"] = "false",
        ["browser.aboutwelcome.enabled"] = "false",
        ["browser.startup.homepage_override.mstone"] = "\"ignore\"",
        ["startup.homepage_welcome_url"] = "\"\"",
        ["startup.homepage_welcome_url.additional"] = "\"\"",
        ["datareporting.policy.firstRunURL"] = "\"\"",
        ["datareporting.policy.dataSubmissionPolicyBypassNotification"] = "true",
        ["browser.sessionstore.resume_from_crash"] = "false",
        ["toolkit.startup.max_resumed_crashes"] = "-1",
        // Background downloads and reporting.
        ["datareporting.healthreport.uploadEnabled"] = "false",
        ["datareporting.policy.dataSubmissionEnabled"] = "false",
        ["toolkit.telemetry.enabled"] = "false",
        ["toolkit.telemetry.unified"] = "false",
        ["toolkit.telemetry.server"] = "\"\"",
        ["app.normandy.enabled"] = "false",
        ["app.shield.optoutstudies.enabled"] = "false",
        ["messaging-system.rsexperimentloader.enabled"] = "false",
        ["browser.safebrowsing.malware.enabled"] = "false",
        ["browser.safebrowsing.phishing.enabled"] = "false",
        ["browser.safebrowsing.downloads.enabled"] = "false",
        ["browser.safebrowsing.update.enabled"] = "false",
        ["network.captive-portal-service.enabled"] = "false",
        ["network.connectivity-service.enabled"] = "false",
        ["extensions.update.enabled"] = "false",
        ["extensions.getAddons.cache.enabled"] = "false",
        ["app.update.timerFirstInterval"] = "2147483647",
        ["app.update.background.scheduling.enabled"] = "false",
    };
}
